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
                $"{action} {item.Quantity}{quantityUnit} · {item.Price:G} · {description} {item.Detail}")
                { Strategy = item.Strategy };
        }
    }

    public static IEnumerable<ChartTracePoint> MapTraces(string symbol, IEnumerable<StrategyTraceFrame> frames,
        IEnumerable<BarKey> keys, Func<DateTime, BarKey> resolve, int displayInterval = 0)
    {
        HashSet<BarKey>? available = null;
        var last = new Dictionary<(BarKey Key, string Strategy, string Series, ChartTraceKind Kind), ChartTracePoint>();
        foreach (var frame in frames.Where(f => f.Symbol == symbol).OrderBy(f => f.Timestamp))
        {
            // A completed ten-minute or daily close was not known at its first one-minute candle.
            if (displayInterval > 0 && frame.IntervalMinutes is int period && (period == 0 || period > displayInterval))
                continue;
            var key = resolve(frame.Timestamp);
            available ??= keys.ToHashSet();
            if (!available.Contains(key) || string.IsNullOrWhiteSpace(frame.Strategy)) continue;
            foreach (var value in frame.Values)
            {
                if (value is null || !value.IsValid) continue;
                var kind = value.Kind switch
                {
                    StrategyTraceKind.Step => ChartTraceKind.Step,
                    StrategyTraceKind.Condition => ChartTraceKind.Condition,
                    StrategyTraceKind.Band => ChartTraceKind.Band,
                    _ => ChartTraceKind.Line
                };
                var detail = $"{frame.Timestamp:yyyy-MM-dd HH:mm:ss}  {value.Detail}".TrimEnd();
                var point = new ChartTracePoint(key, frame.Strategy, value.Series, kind, value.Value, detail);
                if (kind == ChartTraceKind.Condition)
                {
                    if (value.Value.HasValue) yield return point;
                }
                else last[(key, frame.Strategy, value.Series, kind)] = point;
            }
        }
        foreach (var point in last.Values) yield return point;
    }
}
