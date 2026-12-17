using System.IO;
using DumbTrader.Models;
using DumbTrader.Services;

internal static class ExistingSignalChecks
{
    internal static async Task RunAsync()
    {
        var runner = new RoslynScriptRunner();
        for (int i = 1; i <= 3; i++)
        {
            string Read(string market) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory,
                "strategy", market, $"main0{i}.cs"));
            await VerifyStockAsync(runner, Read("stock"), i);
            await VerifyFuturesAsync(runner, Read("ofuture"), i);
        }
        Console.WriteLine("Stock and futures main01–03 position, fill and protection checks passed.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static async Task<ScriptResult> RunAsync(RoslynScriptRunner runner, string code, object globals)
    {
        var result = await runner.RunScriptAsync(code, globals);
        return result is ScriptResult { Success: true } signal
            ? signal : throw new InvalidOperationException($"Main script failed: {result}");
    }

    private static async Task VerifyStockAsync(RoslynScriptRunner runner, string code, int i)
    {
        string name = $"stock/main0{i}";
        Dictionary<string, object> Seed() => new()
        {
            ["ClosePrices"] = new Queue<long>(Enumerable.Repeat(100L, 20)),
            ["Main02ClosePrices"] = Enumerable.Repeat(100L, 19).Append(99L).ToList(),
            ["Main03DailyBars"] = Enumerable.Range(0, 200).Select(_ =>
                new StockChartData { open = 100, high = 100, low = 100, close = 100 }).ToList()
        };
        Task<ScriptResult> Evaluate(Dictionary<string, object> state, long close, bool live = false,
            string date = "20261102", long open = 100, long high = 101)
        {
            new ScriptRiskSettings(new(), new("TEST", "KRW", 1, 1, 1, "Stock"), new(),
                state.GetValueOrDefault("AvailableCapital") is double cash ? cash : 0).Attach(state);
            return RunAsync(runner, code, new StrategyGlobals
            {
                Stock = new() { shcode = "TEST" }, IsSimulation = !live, Context = state,
                RealData = new() { chetime = live ? "103000" : date, price = close, open = open,
                    high = Math.Max(high, Math.Max(open, close)), low = Math.Min(99, close), volume = 100 }
            });

        }
        var price = i == 2 ? 95 : 105;
        var live = Seed();
        Check((await Evaluate(live, price, true)).Message == "HOLD", $"{name} missing capital");
        live["AvailableCapital"] = 10000d;
        Check(await Evaluate(live, price, true) is { Message: "BUY" } entry && entry.Count == 500 / price, $"{name} live entry");
        live["HasPosition"] = true;
        live["PositionQuantity"] = 1L;
        Check((await Evaluate(live, price, true)).Message == "HOLD", $"{name} duplicate entry");
        Check(await Evaluate(live, 80, true) is { Message: "SELL", Count: 1 }, $"{name} same-day stop");
        live["HasPosition"] = false;
        live["PositionQuantity"] = 0L;
        Check((await Evaluate(live, price, true)).Message == "HOLD", $"{name} same-day re-entry");

        var paper = Seed();
        paper["AvailableCapital"] = 10000d;
        paper["HasPosition"] = false;
        paper["PositionQuantity"] = 0L;
        Check((await Evaluate(paper, price, true)).Message == "BUY", $"{name} paper signal");
        Check((await Evaluate(paper, 80, true)).Message == "HOLD", $"{name} no phantom paper position");
        paper["HasPosition"] = true;
        paper["PositionQuantity"] = 3L;
        paper["PaperEntryPrice"] = (double)price;
        Check(await Evaluate(paper, 79, true) is { Message: "SELL", Count: 3 }, $"{name} paper exit quantity");

        var state = Seed();
        state["AvailableCapital"] = 0d;
        Check((await Evaluate(state, price)).Message == "HOLD", $"{name} no capital");
        state["AvailableCapital"] = 10000d;
        Check((await Evaluate(state, price, date: "20261101")).Message == "HOLD", $"{name} stale date");
        Check((await Evaluate(state, price)).Message == "BUY", $"{name} funded signal");
        state["HasPosition"] = true;
        state["PositionQuantity"] = 7L;
        if (i == 2)
        {
            // Signal at 95, next open 105. The 5% stop must be based on the fill.
            Check(await Evaluate(state, 96, date: "20261103", open: 105) is { Message: "SELL", Count: 7 },
                $"{name} filled price and exit size");
        }
        else
        {
            var first = await Evaluate(state, 107, date: "20261103", open: 105);
            var second = await Evaluate(state, 107, date: "20261104", open: 107, high: 180);
            double Stop(ScriptResult r) => r.Traces.Single(t => t.Series == "ATR 추적 손절가").Value!.Value;
            Check(Stop(second) >= Stop(first), $"{name} ATR stop loosened");
        }
    }

    private static async Task VerifyFuturesAsync(RoslynScriptRunner runner, string code, int i)
    {
        string name = $"ofuture/main0{i}";
        string prefix = $"OFutMain0{i}_";
        var bars = Enumerable.Range(0, 60).Select(n =>
        {
            double p = i == 2 ? 40 + n : 100;
            return (Open: p, High: p + 1, Low: p - 1, Close: p, Volume: 100L);
        }).ToList();
        if (i == 2) bars[^1] = (99, 100, 95, 99, 100);
        if (i == 3) bars[^1] = (97, 98, 95, 96, 100);
        Dictionary<string, object> Seed() => new() { [prefix + "Bars"] = bars.ToList() };
        Task<ScriptResult> Evaluate(Dictionary<string, object> state, double close, bool live = false,
            string side = "FLAT", double open = 100, double capital = 100000, string date = "20261102")
        {
            new ScriptRiskSettings(new(Contracts: 3), new("TEST", "USD", .25, 5, 1000), new(), capital).Attach(state);
            return RunAsync(runner, code, new OFutureStrategyGlobals
            {
                Contract = new() { Symbol = "TEST", OpeningMargin = 1000, TickSize = 0.25, TickValue = 5 },
                IsSimulation = !live, Context = state, SeedMoney = capital,
                CompletedBarIntervalMinutes = live ? null : 0, PositionSide = side,
                PositionQuantity = side == "FLAT" ? 0 : 3,
                RealData = new() { OverseasDate = date, Price = close, Open = open,
                    High = Math.Max(open, close) + 0.25, Low = Math.Min(open, close) - 0.25,
                    TotalQuantity = 100, TradeQuantity = 2 }
            });

        }
        double price = i == 3 ? 97 : 102;
        double open = i == 3 ? 96 : 100;
        var live = Seed();
        Check(await Evaluate(live, price, true, open: open) is { Message: "BUY", Count: 3 }, $"{name} OVC entry");
        Check((await Evaluate(live, price, true, open: open)).Message == "HOLD", $"{name} repeated OVC entry");
        Check(await Evaluate(live, 80, true, side: "LONG", open: open) is { Message: "SELL", Count: 3 }, $"{name} OVC stop");
        Check((await Evaluate(live, price, true, open: open)).Message == "HOLD", $"{name} OVC re-entry");

        var state = Seed();
        Check((await Evaluate(state, price, open: open, capital: 500)).Message == "HOLD", $"{name} insufficient margin");
        Check((await Evaluate(state, price, open: open)).Message == "BUY", $"{name} simulation entry");
        var entryAtr = state.GetValueOrDefault(prefix + "EntryAtr");
        Check((await Evaluate(state, price, open: open)).Message == "HOLD", $"{name} duplicate entry");
        if (i != 1)
        {
            await Evaluate(state, price + 2, side: "LONG", open: price + 1, date: "20261103");
            Check(entryAtr is double initial && (double)state[prefix + "EntryAtr"] == initial &&
                (double)state[prefix + "Entry"] == price + 1, $"{name} fill price and signal ATR");
        }
        if (i == 2)
        {
            bars[^1] = (99, 100, 96, 99, 100);
            // Prior EMA9 is 95. The current impulse must not turn a prior low of 96 into a pullback.
            Check((await Evaluate(Seed(), 105)).Message == "HOLD", $"{name} prior EMA");
        }
        if (i != 3) return;

        // Isolate the ATR stop from the three-bar boundary in both directions.
        bars[^1] = (100, 105, 95, 100, 100);
        foreach (var direction in new[] { 1, -1 })
        {
            var holding = Seed();
            holding[prefix + "EntryAtr"] = 2d;
            var result = await Evaluate(holding, 100 - 4 * direction, side: direction == 1 ? "LONG" : "SHORT");
            Check(result.Message == (direction == 1 ? "SELL" : "BUY") && result.Count == 3 &&
                result.FuturePriceLevels?.ExitBoundary == 100 - 3 * direction, $"{name} nearer stop {direction}");
        }
    }
}
