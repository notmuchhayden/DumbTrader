using System.Windows;
using System.Windows.Media;

namespace DumbTrader.Charts;

internal sealed partial class ChartSurface
{
    private sealed record TraceStyle(Pen Stroke, Brush Fill);
    private sealed record Trace(string Strategy, string Name, ChartTraceKind Kind, TraceStyle Style,
        Dictionary<BarKey, ChartTracePoint> Points, ILookup<BarKey, ChartTracePoint>? Occurrences)
    {
        public double? Value(BarKey key) => Points.TryGetValue(key, out var point) ? point.Value : null;
    }

    private static readonly TraceStyle[] LightTraceStyles =
    [
        CreateTraceStyle(27, 118, 143), CreateTraceStyle(151, 66, 133), CreateTraceStyle(145, 85, 18),
        CreateTraceStyle(44, 99, 180), CreateTraceStyle(43, 121, 73), CreateTraceStyle(139, 76, 49)
    ];
    private static readonly TraceStyle[] DarkTraceStyles =
    [
        CreateTraceStyle(95, 210, 226), CreateTraceStyle(246, 143, 221), CreateTraceStyle(249, 189, 102),
        CreateTraceStyle(135, 181, 255), CreateTraceStyle(114, 224, 166), CreateTraceStyle(255, 159, 136)
    ];

    private static TraceStyle CreateTraceStyle(byte red, byte green, byte blue) =>
        new(MakePen(ColorBrush(red, green, blue), 1.7), ColorBrush(red, green, blue, 34));

    private Trace[] _traces = [];
    internal IReadOnlyList<ChartPriceGuide> VisibleGuides { get; private set; } = [];

    internal void RefreshFilter()
    {
        FilterOverlays();
        ToolTip = null;
        _summaryIndex = -2;
        ScheduleFrame();
    }

    private void FilterOverlays()
    {
        var traceStyles = _owner.IsDarkTheme ? DarkTraceStyles : LightTraceStyles;
        bool Visible(string? name) => _owner.StrategySelector.Includes(name);
        _markers = (_data?.Markers ?? []).Where(marker => Visible(marker.Strategy)).ToLookup(marker => marker.Key);
        VisibleGuides = (_data?.PriceGuides ?? []).Where(guide => Visible(guide.Strategy)).ToArray();
        _traces = (_data?.Traces ?? []).Where(point => Visible(point.Strategy))
            .GroupBy(point => (point.Strategy, point.Series, point.Kind))
            .Select(group =>
            {
                var (strategy, name, kind) = group.Key;
                var points = new Dictionary<BarKey, ChartTracePoint>();
                foreach (var point in group) points[point.Key] = point;
                uint hash = 2166136261;
                foreach (var c in strategy + "\n" + name)
                    hash = unchecked((hash ^ c) * 16777619);
                var hits = kind == ChartTraceKind.Condition
                    ? group.Where(p => p.Value.HasValue).ToLookup(p => p.Key) : null;
                return new Trace(strategy, name, kind, traceStyles[hash % traceStyles.Length], points, hits);
            }).ToArray();
    }

    internal string? TraceDetail(Point mouse)
    {
        if (_traces.Length == 0 || _layout is not { } layout || !layout.Price.Bounds.Contains(mouse)) return null;
        var index = _view.Nearest((mouse.X - layout.Left) / layout.Width, Series.Bars.Count);
        var key = Series.Bars[index].Key;
        var lines = new List<string>();
        foreach (var trace in _traces)
        {
            if (trace.Occurrences is { } hits)
            {
                foreach (var hit in hits[key]) lines.Add(PointDetail(trace, hit));
                continue;
            }
            if (!trace.Points.TryGetValue(key, out var point) || point.Value is null) continue;
            lines.Add(PointDetail(trace, point));
        }
        return lines.Count == 0 ? null : string.Join(Environment.NewLine, lines);
    }

    private string PointDetail(Trace trace, ChartTracePoint point)
    {
        var label = TraceLabel(trace, point.Value);
        return string.IsNullOrWhiteSpace(point.Detail) ? label : $"{label} · {point.Detail}";
    }

    private string TraceLabel(Trace trace, double? value)
    {
        var text = value is null ? "—" : trace.Kind == ChartTraceKind.Band
            ? (value == 1 ? "충족" : "미충족") : PriceText(value.Value);
        return $"{_owner.StrategyLabel(trace.Strategy)} · {trace.Name} {text}";
    }

    private void DrawBands(DrawingContext dc, Layout layout, int first, int last)
    {
        var half = layout.Width / _view.Span / 2;
        var bounds = layout.Price.Bounds;
        foreach (var trace in _traces)
        {
            if (trace.Kind != ChartTraceKind.Band) continue;
            var index = first;
            while (index <= last)
            {
                if (trace.Value(Series.Bars[index].Key) != 1) { index++; continue; }
                var left = X(index, layout) - half;
                do index++; while (index <= last && trace.Value(Series.Bars[index].Key) == 1);
                var right = X(index - 1, layout) + half;
                dc.DrawRectangle(trace.Style.Fill, null, new Rect(left, bounds.Top, right - left, bounds.Height));
            }
        }
    }

    private void DrawPriceTraces(DrawingContext dc, Layout layout, int first, int last)
    {
        foreach (var trace in _traces)
        {
            if (trace.Kind is ChartTraceKind.Line or ChartTraceKind.Step)
            {
                DrawSeries(dc, layout, layout.Price, first, last, i => trace.Value(Series.Bars[i].Key),
                    trace.Style.Stroke, trace.Kind == ChartTraceKind.Step);
            }
            else if (trace.Occurrences is { } hits)
            {
                for (var i = first; i <= last; i++)
                foreach (var hit in hits[Series.Bars[i].Key])
                {
                    var price = hit.Value!.Value;
                    var point = new Point(X(i, layout), layout.Price.Axis.Pixel(price, layout.Price.Bounds));
                    if (!layout.Price.Bounds.Contains(point)) continue;
                    dc.DrawRectangle(SurfaceBrush, trace.Style.Stroke, new Rect(point.X - 3.5, point.Y - 3.5, 7, 7));
                    _shownMarkers.Add((point, PointDetail(trace, hit)));
                }
            }
        }
    }
}
