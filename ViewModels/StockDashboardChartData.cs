using System.Globalization;
using DumbTrader.Charts;
using DumbTrader.Models;

namespace DumbTrader.ViewModels;

internal static class StockDashboardChartData
{
    public static ChartData Create(ChartInstrument instrument, IEnumerable<StockChartData> rows,
        IEnumerable<OFutureChartEvent> events, IEnumerable<StockStrategyPriceLevel> levels)
    {
        var bars = new List<ChartBar>();
        foreach (var row in rows)
        {
            if (!DateOnly.TryParseExact(row.date, "yyyyMMdd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var day)) continue;
            bars.Add(new(BarKey.Daily(day), row.open, row.high, row.low, row.close, row.jdiff_vol));
        }
        return new ChartData(instrument, bars, PriceAdjustment.Adjusted,
            markers: events.OrderBy(item => item.Timestamp).Select(ToMarker),
            priceGuides: levels.Where(level => level.Price > 0 && double.IsFinite(level.Price))
                .Select(level => new ChartPriceGuide(level.Price, $"{level.Label} {level.Price:G10}")));
    }

    private static ChartMarker ToMarker(OFutureChartEvent item)
    {
        var key = BarKey.Daily(DateOnly.FromDateTime(item.ProjectionTimestamp ?? item.Timestamp));
        var kind = item.Kind switch
        {
            OFutureChartEventKind.Entry => ChartMarkerKind.Entry,
            OFutureChartEventKind.Exit => ChartMarkerKind.Exit,
            _ => item.Action == "BUY" ? ChartMarkerKind.BuySignal : ChartMarkerKind.SellSignal
        };
        var action = item.Action == "BUY" ? "매수" : "매도";
        var description = item.Kind switch
        {
            OFutureChartEventKind.Entry => "진입 체결",
            OFutureChartEventKind.Exit => "청산 체결",
            _ => "신호"
        };
        return new(key, item.Price, kind,
            $"{item.Timestamp:yyyy-MM-dd HH:mm:ss} · {item.Symbol} · {item.Strategy} · {item.Source} · " +
            $"{action} {item.Quantity}주 · {item.Price:G} · {description} {item.Detail}");
    }
}
