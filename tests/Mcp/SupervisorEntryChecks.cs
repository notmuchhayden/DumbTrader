using DumbTrader.Models;
using DumbTrader.Services;

internal static class SupervisorEntryChecks
{
    internal static readonly string[] Ids =
    [
        "drift-breadth", "inventory-overhang", "volatility-budget", "downside-skew", "variance-fade",
        "spring-test", "double-bottom", "engulfing-turn", "failed-auction", "gap-exhaustion",
        "regression-trend", "path-efficiency", "directional-strength", "aroon-transition", "scaled-macd",
        "chaikin-pressure", "obv-disagreement", "volume-node", "force-recovery", "quiet-advance"
    ];

    internal static async Task RunAsync(SupervisorCatalog catalog)
    {
        var now = new DateTimeOffset(2026, 11, 3, 3, 0, 0, TimeSpan.Zero);
        string[] regimes = ["TrendUp", "Breakout", "Pullback", "Range", "TrendDown", "Weakness"];
        foreach (var id in Ids)
        {
            var strategy = catalog.Strategies[id];
            var assignment = await catalog.AssignAsync("test", "test", strategy, now, default);
            bool sell = strategy.Directions.Contains("short");
            var side = sell ? SupervisorOrderSide.Sell : SupervisorOrderSide.Buy;
            void Check(bool valid, string purpose)
            {
                if (!valid) throw new InvalidOperationException($"{id} failed: {purpose}");
            }

            Check(catalog.TryGetBySimulationFile(SupervisorCatalog.SimulationFileName(strategy), out var resolved)
                && resolved == strategy, "catalog simulation name");
            var header = assignment.Source.Split("*/")[0];
            Check(header.Contains(id) && header.Contains(strategy.Label) && header.Contains("https://")
                && header.Contains($"{strategy.IntervalMinutes}분"), "header and source");
            Check(strategy.HoldingSides.SequenceEqual(new[] { sell ? "short" : "long" })
                && strategy.Directions.Contains("hold") && strategy.Directions.Contains(sell ? "short" : "buy")
                && (!sell || !strategy.Markets.Contains("Stock")), "directions");

            var fixture = EntryBars(id);
            SupervisorBar[] At(DateTimeOffset end) => fixture.Select((b, i) => b with
                { ClosedAt = end.AddMinutes((i + 1 - fixture.Length) * strategy.IntervalMinutes) }).ToArray();
            var bars = At(now);
            foreach (var market in new[] { "Stock", "OFuture", "" })
            {
                bool supported = market == "" || strategy.Markets.Contains(market);
                if (market != "")
                    Check(regimes.Any(r => MarketRegimeAnalyzer.RecommendStrategies(market, r, catalog).Contains(id))
                        == supported, $"regime visibility {market}");

                SupervisorScriptInput Input(SupervisorBar[] source, bool held = false, bool enabled = true,
                    long buy = 0, long ask = 0, bool wide = false, long sellable = 2) =>
                    new(source, source.LastOrDefault()?.Close ?? 0m, 0.01m,
                        held && !sell ? 3 : 0, held && sell ? 3 : 0, held && !sell ? sellable : 0,
                        buy, ask, held ? bars[^1].Close : 0, enabled && !sell, enabled && sell)
                    {
                        Market = market, Symbol = "TEST",
                        BestBid = wide ? 100m : 0m, BestAsk = wide ? 101m : 0m
                    };
                Task<SupervisorScriptOrder?> Evaluate(SupervisorScriptInput input) =>
                    catalog.EvaluateAsync(assignment, input, default);
                var insufficient = Input(bars[..2]);
                Check(await Evaluate(insufficient) == null && insufficient.EntryWaitReason?.Contains("완성봉 부족") == true,
                    "incomplete bars logged");
                var candidate = Input(bars);
                var entry = await Evaluate(candidate);
                if (!supported)
                {
                    Check(entry == null, "wrong market entry");
                    continue;
                }
                Check(entry is { AutoSize: true, StopLossPrice: > 0, TrailingStopPercent: > 0,
                    AllocationHint: >= 0.1m and <= 2m } && entry.Side == side
                    && entry.LimitPrice == (sell ? candidate.SellLimit : candidate.BuyLimit)
                    && (sell ? entry.StopLossPrice > entry.LimitPrice : entry.StopLossPrice < entry.LimitPrice),
                    $"entry and protection {market}");
                Check(candidate.RecordedTraces.All(t => t.IsValid) &&
                    candidate.RecordedTraces.Any(t => t.Kind == StrategyTraceKind.Condition && t.Value == (double)bars[^1].Close),
                    "entry marker");
                Check(await Evaluate(Input([])) == null && await Evaluate(Input(bars[..1])) == null
                    && await Evaluate(Input([.. bars[..^1], bars[^1] with { Close = 0 }])) == null, "invalid bars");
                Check(await Evaluate(Input(bars, enabled: false)) == null
                    && await Evaluate(Input(bars, buy: 1)) == null && await Evaluate(Input(bars, ask: 1)) == null,
                    "entry permission and pending guards");
                Check(await Evaluate(Input(bars, held: true)) is not { AutoSize: true }, "no duplicate entry");
                if (id is "spring-test" or "failed-auction" or "gap-exhaustion")
                {
                    var tight = (SupervisorBar[])bars.Clone();
                    if (id == "gap-exhaustion") tight[^1] = tight[^1] with { High = 104m };
                    else tight[8] = tight[0] with { ClosedAt = tight[8].ClosedAt };
                    Check(await Evaluate(Input(tight)) == null, "insufficient room to target");
                }
                var wide = Input(bars, wide: true);
                Check(await Evaluate(wide) == null && wide.RecordedTraces.All(t => t.IsValid)
                    && new[] { StrategyTraceKind.Line, StrategyTraceKind.Step, StrategyTraceKind.Band }
                        .All(k => wide.RecordedTraces.Any(t => t.Kind == k)), "wide-spread HOLD traces");
                if (market == "Stock")
                    foreach (int minute in new[] { 10, 35 })
                        Check(await Evaluate(Input(At(now.AddHours(3).AddMinutes(minute)))) == null, "closing window");

                // Force a move through the invalidation level at 15:15 KST with a wide spread.
                var shock = sell ? Bar(100, 111, 99, 110, 1000) : Bar(100, 101, 89, 90, 1000);
                var end = now.AddHours(3).AddMinutes(15);
                SupervisorBar[] reversal = [.. At(end.AddMinutes(-strategy.IntervalMinutes)), shock with { ClosedAt = end }];
                var holding = Input(reversal, held: true, enabled: false, wide: true);
                var exit = await Evaluate(holding);
                Check(exit is { AutoSize: false } && exit.Side != side && exit.Quantity == (sell ? 3 : 2)
                    && holding.RecordedTraces.Any(t => t.Kind == StrategyTraceKind.Condition && t.Value == (double)shock.Close),
                    "unblocked exit and quantity");
                Check(await Evaluate(Input(reversal, held: true, buy: 1)) == null
                    && await Evaluate(Input(reversal, held: true, ask: 1)) == null, "pending exit");
                if (!sell) Check(await Evaluate(Input(reversal, held: true, sellable: 0)) == null, "locked stock");
            }
        }
        Console.WriteLine($"Supervisor entry/exit fixtures and risk guards passed for {Ids.Length} strategies.");
    }

    private static SupervisorBar Bar(decimal open, decimal high, decimal low, decimal close, long volume = 100) =>
        new(default, open, high, low, close, volume);

    private static SupervisorBar[] Flat(int length, decimal price = 100m) =>
        Enumerable.Repeat(Bar(price, price + 0.2m, price - 0.2m, price), length).ToArray();

    private static SupervisorBar[] EntryBars(string id)
    {
        switch (id)
        {
            case "spring-test":
            {
                var bars = Flat(18);
                bars[8] = Bar(100m, 104m, 99.9m, 100m);
                bars[^2] = Bar(99m, 100m, 98m, 99.9m, 70);
                bars[^1] = Bar(99.9m, 100.1m, 99.5m, 100m, 120);
                return bars;
            }
            case "double-bottom":
            {
                var bars = Flat(25);
                bars[4] = Bar(100m, 100.1m, 99m, 99.7m);
                bars[12] = Bar(100m, 100.7m, 99.9m, 100.4m);
                bars[20] = Bar(100m, 100.1m, 99.1m, 99.8m);
                bars[^1] = Bar(100m, 101m, 99.9m, 100.9m, 150);
                return bars;
            }
            case "engulfing-turn":
            {
                var bars = Flat(11);
                bars[^2] = Bar(98m, 99m, 96m, 97m);
                bars[^1] = Bar(96.8m, 99m, 96m, 98.5m, 140);
                return bars;
            }
            case "failed-auction":
            {
                var bars = Flat(18);
                bars[8] = Bar(100m, 100.1m, 93m, 100m);
                bars[^2] = Bar(100m, 102m, 99m, 101.5m, 150);
                bars[^1] = Bar(101.3m, 102m, 100m, 100.05m, 120);
                return bars;
            }
            case "gap-exhaustion":
            {
                var bars = Flat(9);
                bars[^2] = Bar(100m, 102m, 99m, 101.9m, 120);
                bars[^1] = Bar(102.2m, 102.4m, 101.5m, 101.8m, 180);
                return bars;
            }

            case "regression-trend":
            {
                var bars = Flat(24);
                for (int i = 0; i < bars.Length; i++)
                {
                    var c = 100m + 0.1m * i;
                    bars[i] = Bar(c - 0.1m, c + 0.1m, c - 0.2m, c);
                }
                return bars;
            }
            case "path-efficiency":
            {
                var bars = Flat(30);
                bars[^1] = Bar(100m, 101.2m, 99.9m, 101m);
                return bars;
            }
            case "directional-strength":
            {
                var bars = Flat(32);
                for (int i = 27; i < 32; i++)
                {
                    var c = 100m + (i - 26) * 0.2m;
                    bars[i] = Bar(c - 0.2m, c + 0.1m, c - 0.3m, c);
                }
                return bars;
            }
            case "aroon-transition":
            {
                var bars = Flat(22);
                bars[^11] = Bar(100m, 102m, 99.8m, 100.5m);
                bars[^1] = Bar(100m, 100m, 98.8m, 99m);
                return bars;
            }
            case "scaled-macd":
            {
                var bars = Flat(40);
                bars[^1] = Bar(100m, 100.1m, 98.9m, 99m);
                return bars;
            }

            case "chaikin-pressure":
            {
                var bars = Flat(21);
                bars[^1] = Bar(100m, 101m, 99.9m, 101m, 200);
                return bars;
            }
            case "obv-disagreement":
            {
                var bars = Flat(15);
                bars[^14] = Bar(102m, 102.2m, 101.8m, 102m);
                bars[^10] = Bar(100m, 102m, 99.8m, 101m, 600);
                bars[^1] = Bar(100m, 100.6m, 99.9m, 100.5m);
                return bars;
            }
            case "volume-node":
            {
                var bars = Flat(25);
                bars[0] = Bar(99m, 99.1m, 98.9m, 99m);
                bars[1] = Bar(101m, 101.1m, 100.9m, 101m);
                bars[^1] = Bar(100m, 100.6m, 99.9m, 100.5m, 150);
                return bars;
            }
            case "force-recovery":
            {
                var bars = Flat(25);
                bars[^3] = Bar(100m, 101.1m, 99.9m, 101m);
                bars[^2] = Bar(101m, 101.1m, 100.4m, 100.5m);
                bars[^1] = Bar(100.5m, 101.1m, 100.4m, 101m);
                return bars;
            }
            case "quiet-advance":
            {
                var bars = Flat(25);
                for (int i = 19; i < 25; i++)
                    bars[i] = Bar(100m, 100.2m, 99.8m, 100m + 0.02m * (i - 18), 60);
                return bars;
            }
            case "drift-breadth":
                return Enumerable.Range(0, 21).Select(i =>
                {
                    var p = 100m + 0.1m * i;
                    return Bar(p - 0.1m, p + 0.1m, p - 0.2m, p);
                }).ToArray();
            case "inventory-overhang":
            {
                var bars = Flat(21);
                bars[^1] = Bar(100m, 101.1m, 99.9m, 101m, 150);
                return bars;
            }
            case "volatility-budget":
            {
                var bars = Flat(25);
                bars[0] = Bar(99m, 99.2m, 98.8m, 99m);
                for (int i = 1; i < 18; i += 2)
                    bars[i] = Bar(100m, 100.1m, 99.4m, 99.5m);
                for (int i = 19; i < 25; i++)
                {
                    var p = 100m + 0.1m * (i - 18);
                    bars[i] = Bar(p - 0.1m, p + 0.1m, p - 0.2m, p);
                }
                return bars;
            }
            case "downside-skew":
            {
                var bars = Flat(22);
                bars[^2] = Bar(96.5m, 97m, 96m, 96.8m);
                bars[^1] = Bar(96.8m, 98.2m, 96.5m, 98m);
                return bars;
            }
            case "variance-fade":
            {
                var bars = Flat(24);
                for (int i = 1; i < 22; i += 2)
                    bars[i] = Bar(100m, 100.1m, 98.9m, 99m);
                bars[^2] = Bar(99m, 103.1m, 98.9m, 103m);
                bars[^1] = Bar(103m, 103.1m, 101.4m, 101.5m);
                return bars;
            }
            default: throw new ArgumentOutOfRangeException(nameof(id));
        }
    }
}
