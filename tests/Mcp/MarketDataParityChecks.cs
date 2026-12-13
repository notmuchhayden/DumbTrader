using System.Globalization;
using System.IO;
using System.Text.Json;
using DumbTrader.Models;
using DumbTrader.Services;
using Microsoft.EntityFrameworkCore;

internal static class MarketDataParityChecks
{
    private static string[] Scripts(string market) => Directory.GetFiles(
        Path.Combine(AppContext.BaseDirectory,"strategy",market),"*.cs")
        .Where(path=>File.ReadAllText(path).Contains("SignalWindow."))
        .OrderBy(path=>path,StringComparer.Ordinal).Select(path=>Path.GetFileName(path)).ToArray();

    private sealed class Totals
    {
        internal int Runs, Traces, Orders, Fills;
        internal void Compare(ExecutionReport old,ExecutionReport next,object before,object after,
            IEnumerable<OFutureChartEvent> original,IEnumerable<OFutureChartEvent> updated,int traces)
        {
            static ExecutionOrder Order(ExecutionOrder o) => o with { SignalId=Guid.Empty };
            static OFutureChartEvent Event(OFutureChartEvent e) =>
                e with { Id=Guid.Empty, RunId=Guid.Empty, SignalId=e.SignalId.HasValue ? Guid.Empty : null };
            void Check(bool ok,string field)
            {
                if (!ok) throw new Exception($"{old.Origin} {old.Strategy} {field} discrepancy");
            }
            Check(old.Bars.Length>0 && old.Bars.SequenceEqual(next.Bars) && old.DatasetHash==next.DatasetHash,"dataset");
            Check(old.SourceHash==next.SourceHash && old.Fees==next.Fees && old.Policy==next.Policy,"policy");
            Check(JsonSerializer.Serialize(before)==JsonSerializer.Serialize(after),"indicators");
            Check(original.Select(Event).SequenceEqual(updated.Select(Event)),"events");
            Check(old.Orders.Select(Order).SequenceEqual(next.Orders.Select(Order)),"orders");
            Check(old.Final==next.Final,"result");
            Runs++; Traces+=traces; Orders+=old.Orders.Length; Fills+=old.Orders.Count(o=>o.Filled>0);
        }
        internal void Report(string market,int samples)
        {
            Console.WriteLine($"{market} {samples} bars, {Runs} scripts, {Traces} traces, {Orders} orders, {Fills} fills, differences 0");
            if (Runs!=20 || Traces==0 || Fills==0) throw new Exception("insufficient parity sample");
        }
    }

    // Two fresh databases. The Enabled side has no rows in the old price tables.
    // Only anonymous price observations leave the read-only source connection.
    internal static async Task RunAsync(string path)
    {
        var root=Directory.CreateTempSubdirectory("dt-parity-");
        var baseline=new MarketDataChecks.Factory(Path.Combine(root.FullName,"baseline.db"));
        var archive=new MarketDataChecks.Factory(Path.Combine(root.FullName,"archive.db"));
        var flags=new[]{"DUMBTRADER_MARKET_STOCK_SIM","DUMBTRADER_MARKET_OFUTURE_SIM"};
        var previous=flags.ToDictionary(name=>name,Environment.GetEnvironmentVariable);
        var token=CancellationToken.None;
        var clock=new MarketDataChecks.Clock(DateTimeOffset.UtcNow);
        try
        {
            foreach (var name in flags) Environment.SetEnvironmentVariable(name,"Enabled");
            await using var source=new MarketReadContextFactory(path).CreateDbContext();
            await using var db=baseline.CreateDbContext();
            db.EnsureCreatedAndExtended();

            var symbol=await source.StockChartDatas.Where(b=>b.low>0 && b.jdiff_vol>0)
                .GroupBy(b=>b.shcode).OrderByDescending(g=>g.Count()).ThenBy(g=>g.Key).Select(g=>g.Key).FirstAsync();
            var stock=new StockInfo { shcode="123456",gubun="1" };
            using (var empty=archive.CreateDbContext())
            {
                empty.EnsureCreatedAndExtended();
                empty.Stocks.Add(stock);
                await empty.SaveChangesAsync();
            }
            var stockId=MarketReadService.InstrumentId(stock);
            var item=new SupervisorInstrument(stockId,"Stock",stock.shcode,"fixture",stockId.Split('/')[1],null);
            var contract=new OFutureContract { Symbol="TESTH27",ExchangeCode="CME",MaturityYear="2027",
                MaturityMonth="03",CurrencyCode="USD",TickSize=0.25,TickValue=1.25,OpeningMargin=1000 };
            var future=XingSupervisorBroker.FutureInstrument(contract) ?? throw new Exception("invalid fixture master");
            var stocks=await source.StockChartDatas.AsNoTracking().Where(b=>b.shcode==symbol && b.low>0 && b.jdiff_vol>0)
                .OrderByDescending(b=>b.date).Take(300).Select(b=>new StockChartData { shcode=stock.shcode,
                    date=b.date,open=b.open,high=b.high,low=b.low,close=b.close,jdiff_vol=b.jdiff_vol,
                    value=b.value,sign=b.sign }).ToArrayAsync();
            var candidates=source.OFutureMinuteBars.AsNoTracking().Where(b=>b.IntervalMinutes==1 && b.Low>0 && b.Volume>0);
            var code=await candidates.GroupBy(b=>b.Symbol).OrderByDescending(g=>g.Count()).ThenBy(g=>g.Key)
                .Select(g=>g.Key).FirstAsync();
            var minutes=await candidates.Where(b=>b.Symbol==code).OrderByDescending(b=>b.TradeDate)
                .ThenByDescending(b=>b.TradeTime).Take(400).Select(b=>new OFutureMinuteBar {
                    Symbol=contract.Symbol,TradeDate=b.TradeDate,TradeTime=b.TradeTime,
                    IntervalMinutes=1,Open=b.Open,High=b.High,Low=b.Low,Close=b.Close,Volume=b.Volume }).ToArrayAsync();
            var sample=new List<StoredSample>();
            var seen=clock.Now.AddSeconds(-1);
            foreach (var b in stocks.Reverse())
            {
                if (MonitoringResearch.Time(b.date,"090000",MarketTime.Seoul) is not { } at || at.AddHours(6.5)>seen) continue;
                var bar=new MarketBar(at,at.AddHours(6.5),b.open,b.high,b.low,b.close,b.jdiff_vol,"t8410",seen)
                    { Turnover=b.value,ChangeSign=b.sign };
                if (!bar.Valid) continue;
                sample.Add(MarketDataStore.Bar(MarketDataService.BarsKey("local",new(item,1440)),bar));
                b.ReceivedAtUtc=seen.UtcDateTime;
                db.StockChartDatas.Add(b);
            }
            var stockCount=sample.Count;
            var zone=MarketTime.FutureZone(contract.ExchangeCode)!;
            foreach (var b in minutes.Reverse())
            {
                b.TradeTime=b.TradeTime.PadRight(6,'0');
                if (MonitoringResearch.Time(b.TradeDate,b.TradeTime,zone) is not { } at || at.AddMinutes(1)>seen) continue;
                var bar=new MarketBar(at,at.AddMinutes(1),(decimal)b.Open,(decimal)b.High,(decimal)b.Low,
                    (decimal)b.Close,b.Volume,"o3103",seen);
                if (!bar.Valid) continue;
                sample.Add(MarketDataStore.Bar(MarketDataService.BarsKey("local",new(future,1)),bar));
                b.ReceivedAtUtc=seen.UtcDateTime;
                db.OFutureMinuteBars.Add(b);
            }
            Console.WriteLine($"Stock {stockCount}, futures {sample.Count-stockCount}, fixture metadata, source read-only");
            await db.SaveChangesAsync();
            using var service=new MarketDataService(new(archive),new(archive),clock);
            await service.Store.SaveAsync(sample,clock.Now,token);
            var log=new LoggingService();
            var start=new DateTime(2000,1,1);
            var stockChart=await service.StockChartAsync(stock.shcode,[],start,clock.Now.Date,token);
            var futureChart=await service.FutureChartAsync(future,start,clock.Now.Date,token);
            var originalStock=await LocalMarketReader.StockDays(db,stock.shcode).OrderBy(x=>x.date).ToArrayAsync();
            var originalFuture=await LocalMarketReader.FutureMinutes(db,contract.Symbol,1)
                .OrderBy(x=>x.TradeDate).ThenBy(x=>x.TradeTime).ToArrayAsync();
            static object Daily(StockChartData b) => new { b.date,b.open,b.high,b.low,b.close,b.jdiff_vol };
            static object Minute(OFutureMinuteBar b) => new { b.TradeDate,b.TradeTime,b.Open,b.High,b.Low,b.Close,b.Volume };
            if (!stockChart.Select(Daily).SequenceEqual(originalStock.Select(Daily)) ||
                !futureChart.Minutes.Select(Minute).SequenceEqual(originalFuture.Select(Minute)))
                throw new Exception("chart OHLCV or timestamp mismatch");
            Console.WriteLine($"Chart timestamps and OHLCV: stock {stockChart.Count}, futures {futureChart.Minutes.Length}, differences 0");
            var a=new SimulationService(baseline,new StrategyService(baseline,log,null!),log);
            var bsim=new SimulationService(archive,new StrategyService(archive,log,null!),log) { MarketData=service };
            var stockStats=new Totals();
            foreach (var file in Scripts("stock"))
            {
                var assignment=new StrategyStockInfo { Stock=stock,Strategy=new() { MainStrategyPath=file }};
                var x=(await a.RunAsync(assignment,10000000,start))!;
                var y=(await bsim.RunAsync(assignment,10000000,start))!;
                stockStats.Compare(x.Ledger!,y.Ledger!,x.ChartTraces,y.ChartTraces,x.ChartEvents,y.ChartEvents,x.ChartTraces.Count);
            }
            stockStats.Report("Stock",stockCount);
            var old=new OFutureSimulationService(baseline,new OFutureStrategyService(baseline,log));
            var updated=new OFutureSimulationService(archive,new OFutureStrategyService(archive,log)) { MarketData=service };
            var stats=new Totals();
            foreach (var file in Scripts("ofuture"))
            {
                var assignment=new OFutureStrategyAssignment { Contract=contract,MainStrategyPath=file };
                var x=await old.RunAsync(assignment,100000,start,1,1);
                var y=await updated.RunAsync(assignment,100000,start,1,1);
                stats.Compare(x.Ledger!,y.Ledger!,x.ChartTraces,y.ChartTraces,x.ChartEvents,y.ChartEvents,x.ChartTraces.Count);
            }
            stats.Report("OFuture",sample.Count-stockCount);
        }
        finally
        {
            foreach (var pair in previous) Environment.SetEnvironmentVariable(pair.Key,pair.Value);
            root.Delete(true);
        }
    }
}
