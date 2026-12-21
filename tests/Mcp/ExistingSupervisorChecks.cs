using DumbTrader.Models;
using DumbTrader.Services;

internal static class ExistingSupervisorChecks
{
    private static readonly DateTimeOffset End = new(2026, 11, 3, 0, 55, 0, TimeSpan.Zero); // 09:55 KST

    internal static async Task RunAsync(SupervisorCatalog catalog)
    {
        string[] entries =
        [
            "opening-breakout", "breakout", "breakout-short", "squeeze-breakout", "vwap-reclaim",
            "trend-long", "trend-short", "pullback-long", "pullback-short",
            "range", "range-short", "mean-reversion-long"
        ];
        foreach (var id in entries)
        {
            var strategy = catalog.Strategies[id];
            var assignment = await catalog.AssignAsync("test", "test", strategy, End, default);
            var sell = id.EndsWith("-short", StringComparison.Ordinal);
            var bars = EntryBars(id, sell, strategy.IntervalMinutes);
            var side = sell ? SupervisorOrderSide.Sell : SupervisorOrderSide.Buy;
            Task<SupervisorScriptOrder?> Evaluate(SupervisorScriptInput input) =>
                catalog.EvaluateAsync(assignment, input, default);

            var insufficient = Input(bars[..2], sell);
            Check(await Evaluate(insufficient) == null && insufficient.EntryWaitReason?.Contains("완성봉 부족") == true,
                id, "incomplete bars logged");
            if (id is "opening-breakout" or "vwap-reclaim")
            {
                var quiet = Input([.. bars[..^1], bars[^1] with { Volume = 1 }], sell);
                Check(await Evaluate(quiet) == null && quiet.EntryWaitReason?.Contains("거래량") == true,
                    id, "low volume logged");
                var wide = Input(bars, sell) with { BestBid = 100, BestAsk = 102 };
                Check(await Evaluate(wide) == null && wide.EntryWaitReason?.Contains("스프레드") == true,
                    id, "spread logged");
                if (id == "opening-breakout")
                {
                    var late = Input(bars.Select(b => b with { ClosedAt = b.ClosedAt.AddMinutes(10) }).ToArray(), sell)
                        with { Market = "Stock" };
                    Check(await Evaluate(late) == null && late.EntryWaitReason?.Contains("시간") == true, id, "late entry");
                }
            }
            var signal = Input(bars, sell);
            var entry = await Evaluate(signal);
            Check(entry is { AutoSize: true, StopLossPrice: > 0, TrailingStopPercent: > 0 } &&
                entry.Side == side && entry.LimitPrice == signal.LastPrice &&
                (sell ? entry.StopLossPrice > entry.LimitPrice : entry.StopLossPrice < entry.LimitPrice),
                id, "entry side and protection");
            var stop = entry!.StopLossPrice!.Value;
            Check(await Evaluate(Input(bars, sell) with { LastPrice = stop }) == null,
                id, "tick-rounded limit at or beyond stop");
            Check(await Evaluate(Input(bars, sell) with { TickSize = 0 }) == null, id, "invalid limit");
            if (sell)
                Check(await Evaluate(Input(bars, sell) with { Market = "Stock" }) == null, id, "no stock shorts");

            // Entry-only checks must not block liquidation on an adverse move.
            var adverse = ReplaceLast(bars, sell ? 110m : 90m);
            var holding = Input(adverse, sell, held: true) with { BestBid = 100, BestAsk = 102 };
            var exit = await Evaluate(holding);
            Check(exit is { AutoSize: false } && exit.Side != side && exit.Quantity == (sell ? 3 : 2),
                id, "exit despite spread, using available quantity");
            Check(await Evaluate(Input(adverse, sell, held: true) with { PendingBuy = 1 }) == null,
                id, "pending order");

            if (id is "trend-long" or "trend-short" or "pullback-long" or "pullback-short")
            {
                Check(await Evaluate(Input(bars[1..], sell)) == null, id, "no entry before previous MA20");
                Check(await Evaluate(Input(adverse[1..], sell, held: true)) is { AutoSize: false },
                    id, "exit with 20 bars");
                if (id.StartsWith("trend-", StringComparison.Ordinal))
                {
                    // Replacing only bar 1 makes previous and current 20-bar averages equal.
                    SupervisorBar[] flatSlope = [bars[^1] with { ClosedAt = bars[0].ClosedAt }, .. bars[1..]];
                    Check(await Evaluate(Input(flatSlope, sell)) == null, id, "flat MA20 slope");
                }
                else
                {
                    var priorFive = bars[^6..^1];
                    var mean = bars[1..].Average(b => b.Close);
                    var nearerStop = sell ? Math.Min(priorFive.Max(b => b.High), mean * 1.008m)
                                          : Math.Max(priorFive.Min(b => b.Low), mean * 0.992m);
                    Check(stop == nearerStop, id, "nearer pullback stop");
                }
            }

            if (id is "opening-breakout" or "breakout" or "breakout-short" or "squeeze-breakout" or "vwap-reclaim")
            {
                var dry = bars.Select(b => b with { Volume = 0 }).ToArray();
                Check(await Evaluate(Input(dry, sell)) == null, id, "no volume");
                var dryExit = ReplaceLast(dry, sell ? 110m : 90m);
                Check(await Evaluate(Input(dryExit, sell, held: true)) is { AutoSize: false },
                    id, "support or resistance exit without volume");
                if (id == "vwap-reclaim")
                {
                    var vwap = bars.Sum(b => (b.High + b.Low + b.Close) / 3m * b.Volume) / bars.Sum(b => b.Volume);
                    Check(stop == Math.Max(vwap * 0.995m, bars[^5..^1].Min(b => b.Low)), id, "nearer VWAP stop");
                }
                else
                {
                    var wick = bars.ToArray();
                    wick[^1] = sell ? wick[^1] with { Low = 94m } : wick[^1] with { High = 106m };
                    Check(await Evaluate(Input(wick, sell)) == null, id, "failed breakout wick");
                }
            }

            if (id is "range" or "range-short" or "mean-reversion-long")
            {
                var target = id == "mean-reversion-long" ? bars[..^1].Average(b => b.Close)
                    : sell ? 98.8m : 101.2m;
                Check(await Evaluate(Input(bars, sell) with { LastPrice = target }) == null,
                    id, "no entry at profit target");
                if (id == "mean-reversion-long") continue;

                var wrongColor = bars.ToArray();
                wrongColor[^1] = wrongColor[^1] with { Open = sell ? 101.4m : 98.6m };
                Check(await Evaluate(Input(wrongColor, sell)) == null, id, "reversal candle required");
                var narrow = bars.Select(b => new SupervisorBar(b.ClosedAt, 100, 100.2m, 99.8m, 100, 100)).ToArray();
                foreach (var price in new[] { 99.7m, 100.3m })
                {
                    var held = Input(ReplaceLast(narrow, price), sell, held: true);
                    Check(await Evaluate(held) is { AutoSize: false } &&
                        held.RecordedTraces.Any(t => t.Kind == StrategyTraceKind.Step) &&
                        held.RecordedTraces.Any(t => t.Kind == StrategyTraceKind.Condition && t.Value == (double)price),
                        id, "four-tick box still allows both exits and chart markers");
                }
            }
        }

        foreach (var id in new[] { "defensive", "profit-lock" })
        {
            var assignment = await catalog.AssignAsync("test", "test", catalog.Strategies[id], End, default);
            var bars = Enumerable.Range(0, id == "defensive" ? 2 : 10)
                .Select(i => new SupervisorBar(End.AddMinutes(i * 5), 100, 100.4m, 99.6m, 100, 100)).ToArray();
            foreach (var sell in new[] { false, true })
            {
                var holding = Input(bars, sell, held: true) with { AveragePrice = sell ? 99.9m : 100.1m };
                var exit = await catalog.EvaluateAsync(assignment, holding, default);
                Check(exit is { AutoSize: false } && exit.Side == (sell ? SupervisorOrderSide.Buy : SupervisorOrderSide.Sell)
                    && exit.Quantity == (sell ? 3 : 2), id, "entry price alone triggers exit");
                if (id == "profit-lock")
                    Check(holding.RecordedTraces.Any(t => t.Kind == StrategyTraceKind.Step &&
                        t.Series.Contains("보호") && t.Value == (double)holding.AveragePrice),
                        id, "displayed protection level includes entry price");
                Check(await catalog.EvaluateAsync(assignment, Input(bars, sell), default) == null,
                    id, "exit-only strategy");
            }
        }
        Console.WriteLine("Existing supervisor strategy checks passed for 12 entry and 2 exit-only strategies.");
    }

    private static void Check(bool pass, string id, string reason)
    {
        if (!pass) throw new InvalidOperationException($"{id} failed: {reason}");
    }

    private static SupervisorScriptInput Input(SupervisorBar[] bars, bool sell, bool held = false) =>
        new(bars, bars[^1].Close, 0.1m, held && !sell ? 3 : 0, held && sell ? 3 : 0,
            held && !sell ? 2 : 0, 0, 0, 0, !held && !sell, !held && sell)
        { Market = sell ? "OFuture" : "Stock", Symbol = "TEST" };

    private static SupervisorBar[] ReplaceLast(SupervisorBar[] bars, decimal close) =>
        [.. bars[..^1], new(bars[^1].ClosedAt, 100, Math.Max(100, close), Math.Min(100, close), close, bars[^1].Volume)];

    private static SupervisorBar[] EntryBars(string id, bool sell, int interval)
    {
        var length = id == "opening-breakout" ? 10 : 21;
        var bars = new SupervisorBar[length];
        for (int i = 0; i < length; i++)
        {
            var at = End.AddMinutes((i + 1 - length) * interval);
            bool last = i == length - 1;
            SupervisorBar bar;
            if (id is "range" or "range-short")
                bar = last ? new(at, 98.2m, 98.6m, 98.1m, 98.5m, 100)
                    : new(at, 100, 102, 98, i == length - 2 ? 98.2m : 100m, 100);
            else if (id is "trend-long" or "trend-short" or "pullback-long" or "pullback-short")
            {
                var p = 98m + i * 0.1m;
                bar = last ? new(at, 99.9m, 100.5m, 99.8m, 100.4m, 100)
                    : new(at, p - 0.1m, p + 0.2m, p - 0.3m, p, 100);
            }
            else if (id == "mean-reversion-long")
            {
                var p = 104m - i * 0.2m;
                bar = last ? new(at, 100.2m, 100.6m, 100.1m, 100.5m, 100)
                    : new(at, p + 0.1m, p + 0.2m, p - 0.1m, p, 100);
            }
            else
                bar = last ? new(at, 100.1m, 101.2m, 99.9m, 101m, 200)
                    : new(at, 100, 100.5m, 99.5m, i % 2 == 0 ? 100.1m : 99.9m, 100);
            // Mirror prices around 100 so short and long fixtures have the same risk distances.
            bars[i] = sell ? new(at, 200 - bar.Open, 200 - bar.Low, 200 - bar.High, 200 - bar.Close, bar.Volume) : bar;
        }
        return bars;
    }
}
