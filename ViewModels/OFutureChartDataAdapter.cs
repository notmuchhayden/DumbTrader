using System.Globalization;
using DumbTrader.Charts;
using DumbTrader.Models;

namespace DumbTrader.ViewModels;

internal static class OFutureChartDataAdapter
{
    public static ChartData Daily(OFutureContract contract, IEnumerable<OFutureChartData> rows,
        IEnumerable<OFutureChartEvent>? events = null, OFuturePriceGuide? guide = null,
        IEnumerable<StrategyTraceFrame>? traces = null)
    {
        var bars = new List<ChartBar>();
        foreach (var row in rows)
        {
            if (!DateOnly.TryParseExact(row.Date, "yyyyMMdd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var day) || !HasFinitePrices(row.Open, row.High, row.Low, row.Close)) continue;
            bars.Add(new(BarKey.Daily(day), row.Open, Math.Max(row.High, Math.Max(row.Open, row.Close)),
                Math.Min(row.Low, Math.Min(row.Open, row.Close)), row.Close, row.Volume));
        }
        return Create(contract, "일봉", 0, bars, events, guide, traces);
    }

    public static ChartData Minute(OFutureContract contract, int interval, IEnumerable<OFutureMinuteChartData> rows,
        IEnumerable<OFutureChartEvent>? events = null, OFuturePriceGuide? guide = null,
        IEnumerable<StrategyTraceFrame>? traces = null)
    {
        var bars = new List<ChartBar>();
        foreach (var row in rows)
        {
            if (!DateTime.TryParseExact(row.Date + row.Time, "yyyyMMddHHmmss", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var start) || !HasFinitePrices(row.Open, row.High, row.Low, row.Close)) continue;
            bars.Add(new(Key(start), row.Open, row.High, row.Low, row.Close, row.Volume));
        }
        return Create(contract, $"{interval}분봉", interval, bars, events, guide, traces);
    }

    public static ChartData Simulation(OFutureContract contract, OFutureSimulationRunResult result)
    {
        var interval = result.IntervalMinutes;
        var bars = result.ChartBars.Select(bar =>
            new ChartBar(Key(interval == 0 ? bar.Timestamp.Date : bar.Timestamp),
                bar.Open, bar.High, bar.Low, bar.Close, bar.Volume));
        return Create(contract, result.PeriodName, interval, bars.ToArray(), result.ChartEvents, result.PriceGuide,
            result.ChartTraces, exactEventTime: true);
    }

    internal static ChartPriceGuide[] PriceGuides(OFuturePriceGuide? guide)
    {
        if (guide is null) return [];
        ChartPriceGuide Level(double price, string label, ChartPriceGuideKind kind = ChartPriceGuideKind.Default) =>
            new(price, $"{label} {price:G10}", kind) { Strategy = guide.Strategy };
        ChartPriceGuide[] levels = guide.Position == 0
            ? [Level(guide.Levels.LongEntry, "Long entry >="),
                Level(guide.Levels.ShortEntry, "Short entry <=", ChartPriceGuideKind.Short)]
            : [Level(guide.Levels.ExitBoundary, guide.Position > 0 ? "Long exit <" : "Short exit >", ChartPriceGuideKind.Exit)];
        return levels.Where(level => double.IsFinite(level.Price) && level.Price > 0).ToArray();
    }

    private static ChartData Create(OFutureContract contract, string period, int interval, IReadOnlyList<ChartBar> bars,
        IEnumerable<OFutureChartEvent>? events, OFuturePriceGuide? guide, IEnumerable<StrategyTraceFrame>? traces,
        bool exactEventTime = false)
    {
        var decimals = 4;
        if (contract.TickSize > 0 && double.IsFinite(contract.TickSize))
        {
            var tick = contract.TickSize.ToString("0.########", CultureInfo.InvariantCulture);
            var separator = tick.IndexOf('.');
            decimals = separator < 0 ? (tick == "0" ? 8 : 0) : tick.Length - separator - 1;
        }
        var instrument = new ChartInstrument(contract.Symbol, contract.Name,
            string.IsNullOrWhiteSpace(contract.ExchangeCode) ? contract.ExchangeName : contract.ExchangeCode,
            period, contract.CurrencyCode, decimals, ShowTime: interval != 0);
        BarKey Resolve(DateTime time) =>
            Key(exactEventTime && interval != 0 ? time : ChartEventAdapter.BucketStart(time, interval));
        return new ChartData(instrument, bars, PriceAdjustment.Unadjusted,
            markers: events is null ? null : ChartEventAdapter.Map(events, bars.Select(bar => bar.Key),
                Resolve, "계약"),
            priceGuides: PriceGuides(guide),
            traces: traces is null ? null : ChartEventAdapter.MapTraces(contract.Symbol, traces,
                bars.Select(bar => bar.Key), Resolve, interval));
    }

    private static bool HasFinitePrices(double open, double high, double low, double close) =>
        double.IsFinite(open) && double.IsFinite(high) && double.IsFinite(low) && double.IsFinite(close);

    private static BarKey Key(DateTime start) => new(DateOnly.FromDateTime(start), start);
}
