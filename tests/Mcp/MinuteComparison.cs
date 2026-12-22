using System.IO;
using System.Text.Json;
using DumbTrader.Models;
using DumbTrader.Services;
using Microsoft.Data.Sqlite;

// Historical OHLCV replay, independent of receipt latency. No broker, accounts or live orders.
internal static class MinuteComparison
{
    internal static async Task RunAsync(string database,bool study=false)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource=database, Mode=SqliteOpenMode.ReadOnly, Pooling=false }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT Environment,Target,Payload FROM (
                SELECT Environment,Target,Payload,EventUtc,
                    row_number() OVER (PARTITION BY SeriesId,EventUtc ORDER BY ReceivedUtc,Revision) AS n
                FROM MarketBars JOIN MarketSeries ON Id=SeriesId
                WHERE Minutes=1 AND Spec='regular/krx-close/v2' AND ReceivedUtc>=EndUtc
                    AND EndUtc-EventUtc=600000000 AND Target LIKE 'Stock/%'
            ) WHERE n=1 ORDER BY Environment,Target,EventUtc
            """;
        using var reader = cmd.ExecuteReader();
        var runs = new List<List<SupervisorBar>>();
        string? previous=null;
        while (reader.Read())
        {
            var key=reader.GetString(0)+"/"+reader.GetString(1);
            var b=JsonSerializer.Deserialize<MarketBar>(reader.GetString(2))!;
            var end=b.ClosedUtc.ToOffset(TimeSpan.FromHours(9));
            if (end.TimeOfDay<=TimeSpan.FromHours(9) || end.TimeOfDay>new TimeSpan(15,20,0) ||
                b.Low<=0 || b.High<Math.Max(b.Open,b.Close) || b.Low>Math.Min(b.Open,b.Close) || b.Volume<=0) continue;
            if (key!=previous || runs[^1][^1].ClosedAt.AddMinutes(1)!=end)
            {
                if (end.Minute%5!=1) continue;
                runs.Add([]);
                previous=key;
            }
            runs[^1].Add(new(end,b.Open,b.High,b.Low,b.Close,b.Volume));
        }
        var sample=runs.Where(r=>r.Count>=61).ToArray();
        if (sample.Length==0) throw new InvalidDataException("No continuous common sample");
        Console.WriteLine($"KST {sample.Min(r=>r[0].ClosedAt):yyyy-MM-dd} ~ {sample.Max(r=>r[^1].ClosedAt):yyyy-MM-dd}, runs={sample.Length}, minutes={sample.Sum(r=>r.Count)}");
        var catalog=new SupervisorCatalog(Path.Combine(AppContext.BaseDirectory,"strategy","supervisor"));
        foreach (var id in new[]{"vwap-reclaim","minute-breakout"})
        {
            var strategy=catalog.Strategies[id];
            var assignment=await catalog.AssignAsync("offline","offline",strategy,DateTimeOffset.UtcNow,default);
            if (study)
            {
                await StudyAsync(catalog,assignment,strategy.IntervalMinutes,sample);
                continue;
            }
            int signals=0, filled=0, forced=0;
            var returns=new List<decimal>();
            foreach(var run in sample)
            {
                var completed=new List<SupervisorBar>();
                decimal entry=0, stop=0, trail=0;
                SupervisorScriptOrder? pending=null;
                for(int i=0;i<run.Count;i++)
                {
                    var b=run[i];
                    // One-minute limit validity. Update trailing protection for the next minute only.
                    if (pending?.Side==SupervisorOrderSide.Buy && b.Low<=pending.LimitPrice)
                    {
                        entry=Math.Min(b.Open,pending.LimitPrice);
                        stop=pending.StopLossPrice??0;
                        trail=pending.TrailingStopPercent??0;
                        filled++;
                    }
                    else if (pending?.Side==SupervisorOrderSide.Sell && b.Open>=pending.LimitPrice) Close(b.Open);
                    if (entry>0 && b.Low<=stop) Close(Math.Min(b.Open,stop));
                    if (entry>0 && pending?.Side==SupervisorOrderSide.Sell && b.High>=pending.LimitPrice) Close(pending.LimitPrice);
                    if (entry>0 && trail>0) stop=Math.Max(stop,b.High*(1-trail/100));
                    pending=null;
                    if (i==run.Count-1) { if(entry>0) { Close(b.Close); forced++; } break; }
                    int width=strategy.IntervalMinutes;
                    if ((i+1)%width!=0) continue;
                    var group=run.GetRange(i+1-width,width);
                    completed.Add(new(b.ClosedAt,group[0].Open,group.Max(x=>x.High),group.Min(x=>x.Low),b.Close,group.Sum(x=>x.Volume)));
                    if(i<59) continue;
                    int held=entry>0?1:0;
                    var input=new SupervisorScriptInput(completed.ToArray(),b.Close,1,held,0,held,0,0,entry,held==0,false)
                        { Market="Stock", Symbol="REPLAY",BestBid=b.Close,BestAsk=b.Close*1.001m };
                    pending=await catalog.EvaluateAsync(assignment,input,default);
                    if(pending?.Side==SupervisorOrderSide.Buy) signals++;
                }
                void Close(decimal price) { returns.Add((price/entry-1)*100); entry=0; }
            }
            Console.WriteLine($"{id} signals={signals} fills={filled} endOfRun={forced}");
            foreach(decimal cost in new[]{0m,0.20m,0.35m})
                if(returns.Count>0) Console.WriteLine($"cost={cost}% mean={returns.Average()-cost:F3}% worst={returns.Min()-cost:F3}% losses={returns.Count(r=>r<cost)}/{returns.Count}");
        }
    }

    private static async Task StudyAsync(SupervisorCatalog catalog,SupervisorAssignment strategy,int width,List<SupervisorBar>[] sample)
    {
        var outcomes=new List<StockStopStudy.Observation>();
        foreach(var run in sample)
        {
            var study=new StockStopStudy();
            var completed=new List<SupervisorBar>();
            var history=new List<SupervisorBar>();
            for(int i=0;i<run.Count;i++)
            {
                var b=run[i];
                history.Add(b);
                SupervisorScriptOrder? buy=null;
                bool sell=false;
                var tick=SupervisorOrderRules.StockTick(b.Close,false);
                if ((i+1)%width==0)
                {
                    var group=run.GetRange(i+1-width,width);
                    completed.Add(new(b.ClosedAt,group[0].Open,group.Max(x=>x.High),group.Min(x=>x.Low),b.Close,group.Sum(x=>x.Volume)));
                    if (i<59) continue;
                    SupervisorScriptInput Input(int held)=>new(completed.ToArray(),b.Close,tick,held,0,held,0,0,
                        held*b.Close,held==0,false) { Market="Stock",Symbol="STUDY",BestBid=b.Close,BestAsk=b.Close+tick };
                    buy=await catalog.EvaluateAsync(strategy,Input(0),default);
                    if (study.Holding)
                        sell=(await catalog.EvaluateAsync(strategy,Input(1),default))?.Side==SupervisorOrderSide.Sell;
                }
                if(i>=59) outcomes.AddRange(study.Step(history,buy,sell,tick,tick,i==run.Count-1));
            }
        }
        Console.WriteLine(strategy.StrategyId);
        foreach(var p in StockStopStudy.Policies)
        {
            var trades=outcomes.Where(o=>o.Policy==p.Name && o.Event=="exit").ToArray();
            if (trades.Length==0) { Console.WriteLine($"{p.Name} trades=0"); continue; }
            Console.WriteLine($"{p.Name} n={trades.Length} forced={trades.Count(t=>t.Reason=="end")} "+
                $"mean={trades.Average(t=>t.NetPercent):F3}% worst={trades.Min(t=>t.NetPercent):F3}% "+
                $"scaled={trades.Average(t=>t.NetPercent*t.SizeRatio):F3}% loss={trades.Count(t=>t.NetPercent<0)}");
        }
    }
}
