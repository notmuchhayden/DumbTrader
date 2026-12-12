using System.IO;
using DumbTrader.Models;
using DumbTrader.Services;

internal static class SupervisorCatalogReplay
{
    internal static async Task RunAsync(string path, bool existing = false)
    {
        var factory = new MarketReadContextFactory(path);
        using var db = factory.CreateDbContext();
        var catalog = new SupervisorCatalog(Path.Combine(AppContext.BaseDirectory, "strategy", "supervisor"));
        string[] ids = existing
            ? ["opening-breakout", "trend-long", "pullback-long", "breakout", "range", "trend-short",
                "breakout-short", "squeeze-breakout", "vwap-reclaim", "mean-reversion-long", "pullback-short", "range-short"]
            : SupervisorEntryChecks.Ids;
        var strategies = ids.Select(id => catalog.Strategies[id]).ToArray();
        var research = new SupervisorResearchData(factory);
        var now = DateTimeOffset.UtcNow;
        var from = new DateOnly(2000, 1, 1);
        var to = DateOnly.FromDateTime(now.UtcDateTime);
        var options = new StrategyEvolutionOptions();
        var stocks = db.StockMinuteBars.Select(b => b.Symbol).Distinct().OrderBy(s => s).ToArray()
            .Select(s => new SupervisorInstrument("Stock/" + s, "Stock", s, s, "KRX", null) { Currency = "KRW" });
        var futures = db.OFutureMasterContracts.Where(c => c.TickSize > 0 && c.TickValue > 0 && c.OpeningMargin > 0
            && db.OFutureMinuteBars.Count(b => b.Symbol == c.Symbol && b.IntervalMinutes == 1) >= 500)
            .OrderBy(c => c.Symbol).ToArray().Select(c => new SupervisorInstrument(
                "OFuture/" + c.Symbol, "OFuture", c.Symbol, c.Name, c.ExchangeCode, c.MaturityYear + c.MaturityMonth)
            {
                MasterTick = (decimal)c.TickSize, TickValue = (decimal)c.TickValue,
                Margin = (decimal)c.OpeningMargin, Currency = c.CurrencyCode
            });

        foreach (var instrument in stocks.Concat(futures))
        foreach (int interval in strategies.Select(s => s.IntervalMinutes).Distinct())
        {
            var bars = await research.BarsAsync(instrument, interval, from, to, now, default);
            Console.WriteLine($"BARS,{instrument.Symbol},{interval},{bars.Length},{bars.FirstOrDefault()?.ClosedAt:O},{bars.LastOrDefault()?.ClosedAt:O}");
            if (bars.Length == 0) continue;
            var rows = bars.Select(b => new LabBar(b, null, null, null)).ToArray();
            var stock = instrument.Market == "Stock";
            foreach (var s in strategies.Where(s => s.IntervalMinutes == interval && s.Markets.Contains(instrument.Market)))
            {
                var assignment = await catalog.AssignAsync("offline", instrument.Id, s, now, default);
                var spec = new LabSpec(s.Id, "offline", "local", s.Label, "OHLCV", null, instrument, null,
                    assignment, "volume_surge", 0, interval, 0, from, to, 1, 1,
                    stock ? 10000000 : 100000, stock ? options.StockCosts : options.Costs, []);
                // One uninterrupted historical window. Only the unfiltered baseline arm is reported.
                var result = await SupervisorLabReplay.RunAsync(spec, rows, catalog, default, forward: true);
                var m = result.Windows.Single().Baseline;
                var open = result.Trades.Count(t => t.Arm == "기준" && t.Entry.HasValue && !t.Exit.HasValue);
                Console.WriteLine(FormattableString.Invariant($"LAB,{s.Id},{instrument.Symbol},{interval},{m.Signals},{m.Trades},{open},{m.Net:F3},{m.Stress:F3}"));
            }
        }

        // Daily simulations use dashboard next-open pricing and position sizing, not the intraday lab.
        var log = new LoggingService();
        var simulator = new SimulationService(factory, new StrategyService(factory, log, null!), log);
        var codes = db.StockChartDatas.GroupBy(b => b.shcode).Where(g => g.Count() >= 1000)
            .Select(g => g.Key).OrderBy(s => s).ToArray();
        foreach (var s in strategies.Where(s => s.Markets.Contains("Stock")))
        foreach (var symbol in codes)
        {
            var item = new StrategyStockInfo { Stock = new() { shcode = symbol },
                Strategy = new() { MainStrategyPath = SupervisorCatalog.SimulationFileName(s) } };
            var result = await simulator.RunAsync(item, 10000000, from.ToDateTime(TimeOnly.MinValue));
            if (result == null || result.ChartTraces.Count == 0) throw new Exception($"No traces for {s.Id}");
            Console.WriteLine(FormattableString.Invariant($"DAY,{s.Id},{symbol},{result.TotalTrades},{result.HasOpenPosition},{result.ProfitRate:P3}"));
        }

        var futureSimulator = new OFutureSimulationService(factory, new OFutureStrategyService(factory, log));
        var contracts = db.OFutureMasterContracts.Where(c => c.TickSize > 0 && c.TickValue > 0 && c.OpeningMargin > 0
            && db.OFutureDailyBars.Count(b => b.Symbol == c.Symbol && b.Volume > 0) >= 40)
            .OrderBy(c => c.Symbol).ToArray().Select(c => c.ToContract()).ToArray();
        foreach (var s in strategies.Where(s => s.Markets.Contains("OFuture")))
        foreach (var contract in contracts)
        {
            var item = new OFutureStrategyAssignment { Contract = contract,
                MainStrategyPath = SupervisorCatalog.SimulationFileName(s) };
            var result = await futureSimulator.RunAsync(item, 100000, from.ToDateTime(TimeOnly.MinValue), 0, 1);
            Console.WriteLine(FormattableString.Invariant($"DAY,{s.Id},{contract.Symbol},{result.CompletedTrades},{result.HasOpenPosition},{result.ProfitRate:P3}"));
        }
    }
}
