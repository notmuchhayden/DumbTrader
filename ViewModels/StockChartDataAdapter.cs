using System.Globalization;
using DumbTrader.Charts;
using DumbTrader.Models;

namespace DumbTrader.ViewModels;

internal static class StockChartDataAdapter
{
    public static ChartInstrument Instrument(string symbol, string name, string? market, string period) =>
        new(symbol, name, market switch { "1" => "KOSPI", "2" => "KOSDAQ", _ => "" },
            period, "원", ShowTime: period == "1분봉");

    public static ChartData Create(ChartInstrument instrument, IEnumerable<StockChartData> rows,
        IEnumerable<OFutureChartEvent>? events = null, IEnumerable<StockStrategyPriceLevel>? levels = null,
        IEnumerable<StrategyTraceFrame>? traces = null, string? guideStrategy = null)
    {
        var bars = new List<ChartBar>();
        var format = instrument.ShowTime ? "yyyyMMddHHmm" : "yyyyMMdd";
        foreach (var row in rows)
        {
            if (!DateTime.TryParseExact(row.date, format, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var start)) continue;
            var key = new BarKey(DateOnly.FromDateTime(start), start);
            bars.Add(new(key, row.open, row.high, row.low, row.close, row.jdiff_vol));
        }
        var adjustment = instrument.ShowTime ? PriceAdjustment.Unadjusted : PriceAdjustment.Adjusted;
        return new ChartData(instrument, bars, adjustment,
            markers: events is null ? null : ChartEventAdapter.Map(events, bars.Select(bar => bar.Key),
                time => Key(time, instrument.Period), "주"),
            priceGuides: levels?.Where(level => level.Price > 0 && double.IsFinite(level.Price))
                .Select(level => new ChartPriceGuide(level.Price, $"{level.Label} {level.Price:G10}") { Strategy = guideStrategy }),
            traces: traces is null ? null : ChartEventAdapter.MapTraces(instrument.Symbol, traces,
                bars.Select(bar => bar.Key), time => Key(time, instrument.Period), instrument.ShowTime ? 1 : 0));
    }

    public static DateTime BucketStart(DateTime time, string period) => period switch
    {
        "1분봉" => ChartEventAdapter.BucketStart(time, 1),
        "주봉" => time.Date.AddDays(-(((int)time.DayOfWeek + 6) % 7)),
        "월봉" => new DateTime(time.Year, time.Month, 1),
        _ => time.Date
    };

    private static BarKey Key(DateTime time, string period)
    {
        var start = BucketStart(time, period);
        return new(DateOnly.FromDateTime(start), start);
    }
}
