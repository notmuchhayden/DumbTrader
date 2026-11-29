using DumbTrader.Charts;
using DumbTrader.Models;

namespace DumbTrader.ViewModels;

internal static class ChartEventAdapter
{
    public static DateTime BucketStart(DateTime timestamp, int intervalMinutes) =>
        intervalMinutes == 0 ? timestamp.Date :
        timestamp.Date.AddMinutes((int)timestamp.TimeOfDay.TotalMinutes / intervalMinutes * intervalMinutes);

    public static IEnumerable<ChartMarker> Map(IEnumerable<OFutureChartEvent> events,
        IEnumerable<BarKey> keys, Func<DateTime, BarKey> resolve, string quantityUnit)
    {
        HashSet<BarKey>? available = null;
        foreach (var item in events.OrderBy(item => item.Timestamp))
        {
            var key = resolve(item.ProjectionTimestamp ?? item.Timestamp);
            available ??= keys.ToHashSet();
            if (!available.Contains(key) || !double.IsFinite(item.Price)) continue;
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
            yield return new(key, item.Price, kind,
                $"{item.Timestamp:yyyy-MM-dd HH:mm:ss} · {item.Symbol} · {item.Strategy} · {item.Source} · " +
                $"{action} {item.Quantity}{quantityUnit} · {item.Price:G} · {description} {item.Detail}");
        }
    }
}
