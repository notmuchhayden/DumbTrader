using System.IO;
using DumbTrader.Models;
using DumbTrader.Services;
using Microsoft.EntityFrameworkCore;

internal static class SignalStrategyChecks
{
    internal static async Task ReplayExistingAsync(string path)
    {
        foreach (var market in new[] { "stock", "ofuture" })
        {
            var directory = Path.Combine(AppContext.BaseDirectory, "strategy", market);
            var files = new[] { "main01.cs", "main02.cs", "main03.cs" }.Select(f => Path.Combine(directory, f)).ToArray();
            await ReplayAsync(path, files, market == "stock");
        }
    }

    public static async Task RunAsync(string? database)
    {
        CheckHistoryAndStops();
        await ExistingSignalChecks.RunAsync();
        var runner = new RoslynScriptRunner();
        var guide = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "strategy", "STRATEGY_GUIDE.md"));
        foreach (var (section, globals) in new[] { ("### 8.1 ", typeof(StrategyGlobals)), ("### 8.2 ", typeof(OFutureStrategyGlobals)) })
        {
            var code = guide.Split(section)[1].Split("```csharp")[1].Split("```")[0];
            var errors = runner.DiagnoseStrategy(code, globals, default);
            if (errors.Count != 0) throw new Exception(section + string.Join(Environment.NewLine, errors));
        }
        foreach (var market in new[] { "stock", "ofuture" })
        {
            var directory = Path.Combine(AppContext.BaseDirectory, "strategy", market);
            var scripts = Directory.GetFiles(directory, "*.cs").Order()
                .Where(file => File.ReadAllText(file).Contains("SignalWindow.")).ToArray();
            if (scripts.Length != 20) throw new Exception($"{market}: expected 20 scripts, found {scripts.Length}");
            foreach (var file in scripts)
            {
                Console.WriteLine(Path.GetFileName(file));
                await CheckAsync(runner, File.ReadAllText(file), market == "stock");
            }
            if (database != null)
                await ReplayAsync(Path.GetFullPath(database), scripts, market == "stock");
        }
    }

    private static void CheckHistoryAndStops()
    {
        using var db = new DumbTraderDbContext(new DbContextOptionsBuilder<DumbTraderDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        db.Database.OpenConnection();
        db.Database.EnsureCreated();
        var today = DateTime.UtcNow.AddHours(9).Date;
        for (var i = -14; i <= 1; ++i)
        {
            var date = today.AddDays(i).ToString("yyyyMMdd");
            var price = i < 0 ? 100 : 999;
            db.StockChartDatas.Add(new() { shcode = "T", date = date, open = price, high = price + 1,
                low = price - 1, close = price, jdiff_vol = 10 });
            db.OFutureDailyBars.Add(new() { Symbol = "F", TradeDate = date, Open = price, High = price + 1,
                Low = price - 1, Close = price, Volume = 10 });
            db.OFutureMinuteBars.Add(new() { Symbol = "F", IntervalMinutes = 5, TradeDate = "20240102",
                TradeTime = today.AddHours(12).AddMinutes(5 * i).ToString("HHmmss"),
                Open = price, High = price + 1, Low = price - 1, Close = price, Volume = 10 });
        }
        db.OFutureMinuteBars.Add(new() { Symbol = "F", IntervalMinutes = 5, TradeDate = "20240102",
            TradeTime = "115900", Open = 999, High = 999, Low = 999, Close = 999, Volume = 0 });
        db.SaveChanges();
        var state = new Dictionary<string, object>();
        var tick = new RealS3_K3_Data { price = 100, volume = 20 };
        var stock = new StockInfo { shcode = "T" };
        static ScriptResult Enter(SignalWindow w, int side) =>
            w.Decide(side, false, true, "test", "mean", w.Mean(14), "level", 100, 2, 8);
        var live = SignalWindow.Stock("test", 14, stock, tick, db, state, false, 0, null)!;
        if (Enter(live, 1).Message != "HOLD") throw new Exception("Missing risk must block entry");
        var shares = new StrategyInstrument("T", "KRW", 1, 1, 1, "Stock");
        new ScriptRiskSettings(new(), shares, new(), 10000).Attach(state);
        live = SignalWindow.Stock("test", 14, stock, tick, db, state, false, 0, null)!;
        if (live.Mean(14, 1) != 100 || Enter(live, 1) is not { Message: "BUY", Count: 5 })
            throw new Exception("Stock warmup or live sizing");
        if (Enter(live,1).Count!=0) throw new Exception("Unfilled entry repeated on the same tick");
        state["HasPosition"] = true;
        state["PositionQuantity"] = 5L;
        new ScriptRiskSettings(new(), shares, new(), 10000, 102).Attach(state);
        tick.price = 102;
        live = SignalWindow.Stock("test", 14, stock, tick, null, state, false, 0, null)!;
        if (live.Side != 1 || live[1].Close != 100 || live.Price != 102 || Enter(live, 1).Count != 0)
            throw new Exception("Tick replacement or duplicate stock entry");
        state["PositionQuantity"]=2L;
        tick.price=90;
        SignalWindow CurrentStock() => SignalWindow.Stock("test",14,stock,tick,null,state,false,0,null)!;
        if (Enter(CurrentStock(),1) is not {Message:"SELL",Count:2} || Enter(CurrentStock(),1).Count!=0)
            throw new Exception("Same-day stop must close the confirmed quantity once");
        state["HasPosition"]=false;
        state["PositionQuantity"]=0L;
        if (Enter(CurrentStock(),1).Count!=0) throw new Exception("Re-entry after same-day stop");

        var contract = new OFutureContract { Symbol = "F" };
        var trade = new OFutureRealData { OverseasDate = today.ToString("yyyyMMdd"), Price = 100, TotalQuantity = 20 };
        var contracts = new StrategyInstrument("F", "USD", 1, 1, 1000);
        bool filled = false;
        SignalWindow? Future(int? interval) => SignalWindow.Future("test", 14, contract, trade, db, state,
            interval.HasValue, interval, filled ? "SHORT" : "FLAT", filled ? 1 : 0, null,
            new ScriptRiskSettings(new(), contracts, new(), 100000, filled ? 100 : 0));
        var shortWindow = Future(null)!;
        if (shortWindow.Mean(14, 1) != 100 || Enter(shortWindow, -1).Message != "SELL")
            throw new Exception("Future warmup or live short");
        filled = true;
        _ = Future(null);
        trade.Price=110;
        if (Enter(Future(null)!,-1) is not {Message:"BUY",Count:1} || Enter(Future(null)!,-1).Count!=0)
            throw new Exception("Same-bar ATR stop must cover the short once");
        trade.OverseasDate = today.AddDays(1).ToString("yyyyMMdd");
        trade.Price = 110;
        if (Enter(Future(null)!, -1).Message != "BUY")
            throw new Exception("ATR stop did not close live short");
        trade.OverseasDate = "20240102";
        trade.TradeTime = "120000";
        trade.Price = 100;
        if (Future(5)!.Mean(14, 1) != 100 || Future(10) != null)
            throw new Exception("Minute look-ahead or mixed intervals");
        trade.Price = double.NaN;
        if (Future(5) != null) throw new Exception("Invalid price accepted");
    }

    private static async Task CheckAsync(RoslynScriptRunner runner, string code, bool stock)
    {
        var type = stock ? typeof(StrategyGlobals) : typeof(OFutureStrategyGlobals);
        var errors = runner.DiagnoseStrategy(code, type, default);
        if (errors.Count != 0) throw new Exception(string.Join(Environment.NewLine, errors));

        var context = new Dictionary<string, object>();
        var random = new Random(171);
        long last = 10000, position = 0;
        var signals = 0;
        for (int i = 0; i < 2200; ++i)
        {
            var date = new DateTime(2010, 1, 4).AddDays(i + 2 * (i / 5)).ToString("yyyyMMdd");
            long open = last + random.Next(-150, 151);
            long close = Math.Max(1500, open + random.Next(-350, 351) + (i % 200 < 100 ? 40 : -40));
            long high = Math.Max(open, close) + random.Next(10, 230);
            long low = Math.Min(open, close) - random.Next(10, 230);
            long volume = random.Next(1, 500) * (i % 19 == 0 ? 5 : 1);
            // Exercise outliers, price gaps and changes in range as well as ordinary random walks.
            if (i % 97 == 0)
            {
                open = last * 11 / 10;
                low = open - 1;
                close = open + 100;
                high = close + 1;
                volume = 5000;
            }
            if (i % 97 == 42)
            {
                close = Math.Max(1500, last * 9 / 10);
                low = Math.Min(open, close) - Math.Abs(open - close);
                high = Math.Max(high, close);
                volume = 5000;
            }
            context["HasPosition"] = position != 0;
            context["PositionQuantity"] = Math.Abs(position);
            context["AvailableCapital"] = 10000000d;
            new ScriptRiskSettings(new(Contracts: 3), stock ? new("TEST", "KRW", 1, 1, 1, "Stock")
                : new("TEST", "USD", 1, 1, 1000), new(), 10000000).Attach(context);
            object globals = stock ? new StrategyGlobals
            {
                Stock = new() { shcode = "TEST" }, IsSimulation = true, Context = context,
                RealData = new() { chetime = date, open = open, high = high, low = low, price = close, volume = volume }
            } : new OFutureStrategyGlobals
            {
                Contract = new() { Symbol = "TEST" }, IsSimulation = true, Context = context,
                PositionSide = position > 0 ? "LONG" : position < 0 ? "SHORT" : "FLAT",
                PositionQuantity = Math.Abs(position), CompletedBarIntervalMinutes = 0,
                RealData = new() { OverseasDate = date, Open = open, High = high, Low = low, Price = close, TradeQuantity = volume }
            };
            var result = (ScriptResult)(await runner.RunScriptAsync(code, globals))!;
            if (!result.Success || result.Message is not ("BUY" or "SELL" or "HOLD")
                || result.Traces.Any(x => !x.IsValid) || result.Count < 0
                || (result.Message == "HOLD") != (result.Count == 0))
                throw new Exception($"Invalid signal at {date}");
            if (i == 0 && (result.Count != 0 || result.Traces.Count != 0))
                throw new Exception("Unexpected warmup signal");
            if (i >= 800 && (Enum.GetValues<StrategyTraceKind>().Any(k => !result.Traces.Any(t => t.Kind == k))
                || (stock ? result.StockPriceLevels.Count == 0 : result.FuturePriceLevels == null)))
                throw new Exception("Missing chart data");
            if (result.Traces.Count(t => t.Kind == StrategyTraceKind.Condition && t.Value == close)
                != (result.Count > 0 ? 1 : 0))
                throw new Exception("Event marker disagrees with order");
            if (result.Count > 0)
            {
                if (await runner.RunScriptAsync(code, globals) is not ScriptResult { Message: "HOLD", Count: 0 })
                    throw new Exception("Repeated same-bar order");
                int direction = result.Message == "BUY" ? 1 : -1;
                if ((stock && position == 0 && direction < 0) || position * direction > 0
                    || (position != 0 && result.Count != Math.Abs(position)))
                    throw new Exception("Invalid position transition");
                position = position == 0 ? direction * result.Count : 0;
                signals++;
            }
            last = close;
        }
        Console.WriteLine($"  synthetic signals = {signals}");
    }

    // Optional read-only local replay. Use the same next-open fills and costs as the dashboard.
    private static async Task ReplayAsync(string path, string[] files, bool stock)
    {
        var factory = new MarketReadContextFactory(path);
        using var db = factory.CreateDbContext();
        var log = new LoggingService();
        var start = new DateTime(2000, 1, 1);
        if (stock)
        {
            var simulator = new SimulationService(factory, new StrategyService(factory, log, null!), log);
            var codes = db.StockChartDatas.GroupBy(x => x.shcode).Where(g => g.Count() >= 1000)
                .Select(g => g.Key).OrderBy(x => x).ToArray();
            foreach (string file in files)
            foreach (string symbol in codes)
            {
                var item = new StrategyStockInfo { Stock = new() { shcode = symbol },
                    Strategy = new() { MainStrategyPath = Path.GetFileName(file) } };
                var result = await simulator.RunAsync(item, 10000000, start);
                if (result == null || result.ChartTraces.Count == 0) throw new Exception($"No traces: {file}");
                Print(file, symbol, 0, result.TotalTrades, result.ProfitRate, result.HasOpenPosition);
            }
        }
        else
        {
            var simulator = new OFutureSimulationService(factory, new OFutureStrategyService(factory, log));
            var contracts = db.OFutureMasterContracts.OrderBy(c => c.Symbol)
                .Where(c => db.OFutureDailyBars.Count(b => b.Symbol == c.Symbol && b.Volume > 0) >= 40)
                .ToArray().Select(x => x.ToContract()).ToArray();
            foreach (string file in files)
            foreach (var contract in contracts)
            {
                var item = new OFutureStrategyAssignment { Contract = contract, MainStrategyPath = Path.GetFileName(file) };
                var result = await simulator.RunAsync(item, 100000, start, 0, 1);
                Print(file, contract.Symbol, 0, result.CompletedTrades, result.ProfitRate, result.HasOpenPosition);
                foreach (int minutes in new[] { 1, 5, 10 })
                {
                    // The simulator also builds 5m bars from the 1m history.
                    var source = minutes == 5 ? 1 : minutes;
                    if (db.OFutureMinuteBars.Count(b => b.Symbol == contract.Symbol && b.IntervalMinutes == source) < 500)
                        continue;
                    result = await simulator.RunAsync(item, 100000, start, minutes, 1);
                    Print(file, contract.Symbol, minutes, result.CompletedTrades, result.ProfitRate, result.HasOpenPosition);
                }
            }
        }
    }

    private static void Print(string file, string symbol, int minutes, int trades, double rate, bool open) =>
        Console.WriteLine(FormattableString.Invariant($"REPLAY,{Path.GetFileNameWithoutExtension(file)},{symbol},{minutes},{trades},{rate:F8},{open}"));
}
