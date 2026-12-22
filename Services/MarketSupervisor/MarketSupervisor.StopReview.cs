using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using DumbTrader.Models;

namespace DumbTrader.Services;

internal sealed record StopReview(string Instrument,string? Strategy,string? Reason,DateTimeOffset ExitAt,
    decimal Entry, decimal Exit, int Minutes, DateTimeOffset Target,decimal? Close,decimal? ReturnPercent,
    decimal? BestPercent,decimal? WorstPercent,bool? Recovered,bool Complete)
{
    internal static readonly int[] Horizons=[1,3,5,10,30];
    internal static DateTimeOffset Boundary(DateTimeOffset exit)
    {
        var ticks=exit.UtcTicks;
        return new(ticks+(TimeSpan.TicksPerMinute-ticks%TimeSpan.TicksPerMinute)%TimeSpan.TicksPerMinute,TimeSpan.Zero);
    }

    // Use only whole bars after the last execution. A missing minute must
    // never count as a failure to recover.
    internal static StopReview? Measure(SupervisorSubmission order,int minutes,SupervisorBar[] bars,DateTimeOffset now)
    {
        if (order.ExitAt is not { } exitAt || order.EntryBasis is not >0 || order.ExitAmount<=0 ||
            order.Opening || order.Filled<=0 || !Horizons.Contains(minutes)) return null;
        var start=Boundary(exitAt);
        var target=start.AddMinutes(minutes);
        if (target>now) return null;
        var price=order.ExitAmount/order.Filled;
        var entry=order.EntryBasis.Value;
        var sample=bars.Where(b=>b.ClosedAt>start && b.ClosedAt<=target).OrderBy(b=>b.ClosedAt).ToArray();
        var complete=sample.Length==minutes && sample.Select((b,i)=>b.ClosedAt==start.AddMinutes(i+1) &&
            b.Volume>0 && b.Low>0 && b.Low<=Math.Min(b.Open,b.Close) && b.High>=Math.Max(b.Open,b.Close)).All(ok=>ok);
        decimal? high=complete?sample.Max(b=>b.High):null;
        decimal? low=complete?sample.Min(b=>b.Low):null;
        decimal? close=sample.LastOrDefault(b=>b.ClosedAt==target && b.Close>0 && b.Volume>0)?.Close;
        decimal? Change(decimal? p)=>(p/price-1)*100;
        return new(order.InstrumentId,order.StrategyId,order.Order.Tag,exitAt,entry,price,minutes,target,close,
            Change(close),Change(high),Change(low),complete?high>=entry:null,complete);
    }
}

internal sealed partial class SupervisorStore
{
    internal List<(SupervisorSubmission Order,int[] Remaining)> PendingStops(string account,string env)
    {
        using var db=Open();
        using var cmd=Sql(db,"""
            SELECT o.Body,group_concat(r.Minutes) FROM SupervisorOrders o LEFT JOIN SupervisorStopReviews r
            ON o.Account=r.Account AND o.Instrument=r.Instrument AND o.Bar=r.Bar
            WHERE o.Account=$a AND o.Instrument LIKE 'Stock/%'
            AND json_extract(o.Body,'$.ReviewEnvironment')=$e AND json_extract(o.Body,'$.ExitAt') IS NOT NULL
            AND json_extract(o.Body,'$.Order.Tag') IN ('trailing-stop','hard-stop-loss','vwap-reclaim-exit','minute-breakout-exit')
            GROUP BY o.Instrument,o.Bar HAVING count(r.Minutes)<5
            """,("$a",account),("$e",env));
        using var rows=cmd.ExecuteReader();
        var result=new List<(SupervisorSubmission,int[])>();
        while (rows.Read())
        {
            var o=JsonSerializer.Deserialize<SupervisorSubmission>(rows.GetString(0))!;
            if (o.EntryBasis is not >0 || o.Filled<=0 || o.Filled!=o.KnownFilled ||
                o.Filled!=o.Order.Quantity && o.State!="cancelled") continue;
            var done=rows.IsDBNull(1)?Array.Empty<int>():rows.GetString(1).Split(',').Select(int.Parse).ToArray();
            result.Add((o,StopReview.Horizons.Except(done).ToArray()));
        }
        return result;
    }

    internal bool SaveStopReview(SupervisorSubmission order,StopReview review)
    {
        using var db=Open();
        using var cmd=Sql(db,"INSERT OR IGNORE INTO SupervisorStopReviews VALUES($a,$i,$b,$m,$v)",
            ("$a",order.AccountKey),("$i",order.InstrumentId),("$b",order.Bar),("$m",review.Minutes),
            ("$v",JsonSerializer.Serialize(review)));
        return cmd.ExecuteNonQuery()==1;
    }
}

internal sealed partial class MarketSupervisor
{
    private readonly ConcurrentDictionary<string,(SupervisorInstrument Item,long Epoch,DateTimeOffset Until)> _stopReviewTargets=new();
    private async Task ReviewStopsAsync(CancellationToken token)
    {
        var data=_calendar!;
        var dir=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"DumbTrader","supervisor");
        while (!token.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(15),_clock,token).ConfigureAwait(false);
            var config=Volatile.Read(ref _settings);
            var now=_clock.GetUtcNow();
            foreach(var old in _stopReviewTargets.Where(v=>v.Value.Until<now || v.Value.Epoch!=config.Epoch).ToArray())
                _stopReviewTargets.TryRemove(old.Key,out _);
            if (!IsCurrent(config) || config.Epoch is not long epoch || epoch!=data.Epoch) continue;
            try
            {
                foreach (var account in config.Accounts.Where(a=>a.Market=="Stock"))
                foreach (var (order,remaining) in _store.PendingStops(account.Key,data.EnvironmentId))
                {
                    if (order.InstrumentId.Split('/') is not ["Stock",var exchange,var symbol] ||
                        order.ExitAt is not { } exit) continue;
                    var item=new SupervisorInstrument(order.InstrumentId,"Stock",symbol,symbol,exchange,null);
                    var start=StopReview.Boundary(exit);
                    if (start.AddMinutes(remaining.Min())>now) continue;
                    var end=start.AddMinutes(30);
                    var result=await data.GetBarsAsync(new(item,1,30,new(start,now<end?now:end)),
                        new(MarketUse.LocalOnly,now,KnownAtUtc:now),token).ConfigureAwait(false);
                    if (!IsCurrent(config) || data.Epoch!=epoch || data.EnvironmentId!=order.ReviewEnvironment) break;
                    var bars=result.Items.Where(b=>b.Valid && b.ReceivedUtc<=now && !b.DateOnly)
                        .Select(b=>new SupervisorBar(b.ClosedUtc,b.Open,b.High,b.Low,b.Close,b.Volume))
                        .Concat(_feedCoordinator?.AnalysisBars(item,1,epoch,now)??[]).DistinctBy(b=>b.ClosedAt).ToArray();
                    bool missing=false;
                    foreach(int minutes in remaining)
                    {
                        var review=StopReview.Measure(order,minutes,bars,now);
                        if (review==null) continue;
                        if (!review.Complete && now<end.AddMinutes(10)) { missing=true; continue; }
                        if (!_store.SaveStopReview(order,review)) continue;
                        Directory.CreateDirectory(dir);
                        await File.AppendAllTextAsync(Path.Combine(dir,$"stop-review-{MarketTime.KoreaDay(exit):yyyyMMdd}.jsonl"),
                            JsonSerializer.Serialize(review,JsonSerializerOptions.Web)+Environment.NewLine,token).ConfigureAwait(false);
                    }
                    if (missing && !IsManual(item) && MarketTime.KoreaDay(exit)==MarketTime.KoreaDay(now))
                        _stopReviewTargets[item.Id]=(item,epoch,now.AddSeconds(30));
                }
            }
            catch (Exception ex) when(!token.IsCancellationRequested) { XingDiagnostics.Write($"stop_review error={ex.GetType().Name}"); }
        }
    }
}
