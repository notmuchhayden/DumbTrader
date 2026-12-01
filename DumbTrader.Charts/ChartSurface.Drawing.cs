using System.Windows;
using System.Windows.Media;

namespace DumbTrader.Charts;

internal sealed partial class ChartSurface
{
    internal static readonly Brush Ink = ColorBrush(28, 42, 62);
    internal static readonly Brush Muted = ColorBrush(84, 100, 120);
    private static readonly Brush Rise = ColorBrush(201, 44, 52);
    private static readonly Brush Fall = ColorBrush(38, 92, 189);
    private static readonly Brush RiseVolume = ColorBrush(201, 44, 52, 75);
    private static readonly Brush FallVolume = ColorBrush(38, 92, 189, 75);
    private static readonly Brush FlatVolume = ColorBrush(84, 100, 120, 75);
    private static readonly Brush Ema = ColorBrush(160, 94, 13);
    private static readonly Brush Sma50 = ColorBrush(37, 127, 95);
    private static readonly Brush Sma200 = ColorBrush(122, 71, 163);
    private static readonly Brush Relative = ColorBrush(17, 115, 128);
    private static readonly Brush Macd = ColorBrush(59, 87, 166);
    private static readonly Brush Signal = ColorBrush(166, 88, 20);
    private static readonly Brush Guide = ColorBrush(37, 99, 63);
    private static readonly Brush Buy = ColorBrush(13, 106, 73);
    private static readonly Brush Sell = ColorBrush(143, 33, 104);
    private static readonly Brush LegendBackground = ColorBrush(244, 247, 251);
    private static readonly Pen GridLine = MakePen(ColorBrush(228, 234, 242));
    private static readonly Pen Boundary = MakePen(ColorBrush(199, 210, 224));
    private static readonly Pen ZeroLine = MakePen(ColorBrush(137, 152, 174), 1, DashStyles.Dash);
    private static readonly Pen CursorLine = MakePen(ColorBrush(72, 92, 119), 1, DashStyles.Dash);
    private static readonly Pen GuideLine = MakePen(Guide, 1, DashStyles.Dash);
    private static readonly Pen ShortGuideLine = MakePen(Sell, 1, DashStyles.Dash);
    private static readonly Pen ExitGuideLine = MakePen(Signal, 1, DashStyles.Dash);
    private static readonly Pen RiseLine = MakePen(Rise);
    private static readonly Pen FallLine = MakePen(Fall);
    private static readonly Pen FlatLine = MakePen(Muted);
    private static readonly Pen EmaLine = MakePen(Ema, 1.35);
    private static readonly Pen Sma50Line = MakePen(Sma50, 1.35);
    private static readonly Pen Sma200Line = MakePen(Sma200, 1.35);
    private static readonly Pen RelativeLine = MakePen(Relative, 1.65);
    private static readonly Pen MacdLine = MakePen(Macd, 1.45);
    private static readonly Pen SignalLine = MakePen(Signal, 1.35);

    private readonly record struct Axis(double Low, double High)
    {
        public double Pixel(double value, Rect bounds) => bounds.Bottom - bounds.Height * (value - Low) / (High - Low);

        public static Axis Padded(double low, double high, double minimum)
        {
            var padding = Math.Max(minimum, (high - low) * 0.07);
            return new(low - padding, high + padding);
        }

        public IEnumerable<double> Ticks(double height, double minimumStep = 0)
        {
            var step = (High - Low) / Math.Max(2, Math.Floor(height / 33));
            var scale = Math.Pow(10, Math.Floor(Math.Log10(step)));
            var normalized = step / scale;
            step = scale * (normalized < 1.5 ? 1 : normalized < 3 ? 2 : normalized < 7 ? 5 : 10);
            step = Math.Max(step, minimumStep);
            var first = Math.Ceiling(Low / step);
            var last = Math.Floor(High / step);
            for (var i = first; i <= last && i - first < 40; i++)
                yield return i == 0 ? 0 : i * step;
        }
    }

    private sealed record Panel(Rect Legend, Rect Bounds, Axis Axis, bool DrawZero);
    private sealed record Layout(Panel? Comparison, Panel Price, Panel? Macd, Rect PlotArea, Rect TimeAxis, Rect Volume)
    {
        public double Left => Price.Bounds.Left;
        public double Width => Price.Bounds.Width;
    }
    private readonly record struct AxisLabel(double Value, string Text, Brush Brush);
    private readonly record struct ValueBadge(AxisLabel Label, double Center, double Height, double FontSize);
    private readonly record struct TimeTick(int Index, string Text, int Priority);
    private Layout? _layout;

    internal Rect PlotArea => _layout?.PlotArea ?? Rect.Empty;
    internal bool HasComparisonPanel => _layout?.Comparison is not null;

    private double X(int index, Layout layout) => layout.Left + layout.Width * _view.Fraction(index + 0.5);

    private void PaintChart()
    {
        _shownMarkers.Clear();
        VisibleMarkerCount = 0;
        using var grid = _grid.RenderOpen();
        using var prices = _prices.RenderOpen();
        grid.DrawRectangle(Brushes.White, null, new Rect(RenderSize));
        _layout = null;
        var count = Series.Bars.Count;
        if (count == 0) return;
        var indicators = _owner.ShowIndicators;
        if (ActualWidth < (_owner.Compact ? 170 : 240) || ActualHeight < (indicators ? 140 : 58))
        {
            DrawText(grid, "차트 영역을 넓혀 주세요", Muted, 12, 8, 5);
            return;
        }

        var (first, last) = _view.Visible(count);
        var (price, comparison, macd, maxVolume) = Ranges(first, last);
        var priceLabels = PriceLabels(first, last);
        var comparisonLabels = VisibleLabel(first, last, Series.ComparisonAt, ComparisonText, Relative);
        var macdLabels = indicators ? new[]
        {
            LastLabel(first, last, i => Series.At(i).Macd, MacdText, Macd),
            LastLabel(first, last, i => Series.At(i).Signal, MacdText, Signal),
            LastLabel(first, last, i => Series.At(i).Histogram, MacdText, Muted)
        }.OfType<AxisLabel>().ToArray() : [];

        var hasComparison = Series.ComparisonBaseDay.HasValue;
        var compact = ActualHeight < 245;
        var timeHeight = _owner.Compact ? 22d : 27d;
        var available = ActualHeight - timeHeight;
        var compareHeight = hasComparison ? available * (compact ? 0.23 : 0.20) : 0;
        var macdHeight = indicators ? available * (compact ? 0.28 : 0.25) : 0;
        var priceHeight = available - compareHeight - macdHeight;
        var leftSample = _owner.Compact ? "거래량" : "0000.00만";
        var left = 13 + Math.Max(Text(leftSample, Muted, 10).Width, Text(VolumeText(maxVolume, maxVolume), Muted, 10).Width);
        var priceStep = Math.Pow(10, -PriceDecimals);
        var priceTicks = price.Ticks(priceHeight, priceStep).Select(PriceText);
        var compareTicks = hasComparison ? comparison.Ticks(compareHeight).Select(ComparisonText) : [];
        var macdTicks = indicators ? macd.Ticks(macdHeight).Select(MacdText) : [];
        var right = Math.Max(_owner.Compact ? 56 : 76, 17 + priceTicks.Concat(compareTicks).Concat(macdTicks)
            .Concat(priceLabels.Concat(comparisonLabels).Concat(macdLabels).Select(label => label.Text))
            .Select(value => Text(value, Ink, 11).Width).DefaultIfEmpty().Max());
        var width = ActualWidth - left - right;
        if (width < (_owner.Compact ? 48 : 70))
        {
            DrawText(grid, "차트 영역을 넓혀 주세요", Muted, 12, 8, 5);
            return;
        }

        Panel CreatePanel(double y, double height, Axis axis, bool zero, double legendHeight)
        {
            legendHeight = Math.Min(legendHeight, height - 15);
            return new(new Rect(left, y, width, legendHeight),
                new Rect(left, y + legendHeight, width, height - legendHeight), axis, zero);
        }
        var comparePanel = hasComparison ? CreatePanel(0, compareHeight, comparison, true, !compact && width < 520 ? 40 : 22) : null;
        var guideLegendHeight = 0d;
        var guides = VisibleGuides;
        if (guides.Count > 0)
        {
            var legendWidth = guides.Sum(guide => Text(guide.Label, Guide, 11).Width + 15);
            guideLegendHeight = guides.Count > 1 && legendWidth > ActualWidth - 16 && priceHeight >= 96 ? 38 : 22;
        }
        var priceLegendHeight = indicators ? (!compact && width < 370 ? 40 : 22) : guideLegendHeight;
        if (_traces.Length > 0)
        {
            var key = Series.Bars[last].Key;
            var legendWidth = _traces.Sum(trace => Text(TraceLabel(trace, trace.Value(key)), Ink, 11).Width + 15);
            legendWidth += indicators ? 380 : guides.Sum(guide => Text(guide.Label, Guide, 11).Width + 15);
            var legendRows = Math.Clamp(Math.Ceiling(legendWidth / Math.Max(1, width - 14)), 1, compact ? 2 : 3);
            priceLegendHeight = Math.Min(priceHeight * 0.42, 4 + 18 * legendRows);
        }
        var pricePanel = CreatePanel(compareHeight, priceHeight, price, false, priceLegendHeight);
        var macdPanel = indicators ? CreatePanel(compareHeight + priceHeight, macdHeight, macd, true,
            !compact && width < 490 ? 40 : 22) : null;
        var plotTop = comparePanel?.Bounds.Top ?? pricePanel.Bounds.Top;
        var volume = new Rect(left, pricePanel.Bounds.Bottom - pricePanel.Bounds.Height * 0.25, width, pricePanel.Bounds.Height * 0.25);
        var layout = new Layout(comparePanel, pricePanel, macdPanel, new Rect(left, plotTop, width, available - plotTop),
            new Rect(left, available, width, timeHeight), volume);
        _layout = layout;
        var timeTicks = CollectTimeTicks(first, last, layout);
        var priceBadges = PlaceBadges(pricePanel, priceLabels);
        var comparisonBadges = comparePanel is null ? [] : PlaceBadges(comparePanel, comparisonLabels);
        if (comparePanel is not null)
            DrawPanel(grid, comparePanel, ComparisonText, timeTicks, layout, comparisonBadges);
        DrawPanel(grid, pricePanel, PriceText, timeTicks, layout, priceBadges, priceStep);
        DrawVolumeAxis(grid, layout.Volume, maxVolume);
        DrawTimeAxis(grid, layout, timeTicks);

        if (comparePanel is not null)
        {
            prices.PushClip(new RectangleGeometry(comparePanel.Bounds));
            DrawSeries(prices, layout, comparePanel, first, last, Series.ComparisonAt, RelativeLine);
            prices.Pop();
            DrawValueLabels(prices, comparePanel, comparisonBadges);
        }
        DrawPrices(prices, layout, first, last, maxVolume);
        DrawValueLabels(prices, pricePanel, priceBadges);
        if (macdPanel is not null)
        {
            var macdBadges = PlaceBadges(macdPanel, macdLabels);
            DrawPanel(grid, macdPanel, MacdText, timeTicks, layout, macdBadges);
            DrawMacd(prices, layout, macdPanel, first, last);
            DrawValueLabels(prices, macdPanel, macdBadges);
        }
    }

    private (Axis Price, Axis Comparison, Axis Macd, long MaxVolume) Ranges(int first, int last)
    {
        var low = double.PositiveInfinity;
        var high = double.NegativeInfinity;
        var compLow = 0d;
        var compHigh = 0d;
        var macdLow = 0d;
        var macdHigh = 0d;
        long maxVolume = 0;
        for (var i = first; i <= last; i++)
        {
            var bar = Series.Bars[i];
            var values = Series.At(i);
            low = Math.Min(low, bar.Low);
            high = Math.Max(high, bar.High);
            if (_owner.ShowIndicators)
            {
                Include(values.Ema20, ref low, ref high);
                Include(values.Sma50, ref low, ref high);
                Include(values.Sma200, ref low, ref high);
                Include(values.Macd, ref macdLow, ref macdHigh);
                Include(values.Signal, ref macdLow, ref macdHigh);
                Include(values.Histogram, ref macdLow, ref macdHigh);
            }
            foreach (var marker in _markers[bar.Key])
                Include(marker.Price, ref low, ref high);
            foreach (var trace in _traces)
            {
                if (trace.Occurrences is { } hits)
                {
                    foreach (var hit in hits[bar.Key]) Include(hit.Value, ref low, ref high);
                }
                else if (trace.Kind != ChartTraceKind.Band)
                    Include(trace.Value(bar.Key), ref low, ref high);
            }
            Include(Series.ComparisonAt(i), ref compLow, ref compHigh);
            maxVolume = Math.Max(maxVolume, bar.Volume);
        }
        if (_owner.IncludePriceGuidesInRange)
            foreach (var guide in VisibleGuides)
                Include(guide.Price, ref low, ref high);
        var minPrice = Math.Pow(10, -PriceDecimals);
        return (Axis.Padded(low, high, minPrice), Axis.Padded(compLow, compHigh, 0.1),
            Axis.Padded(macdLow, macdHigh, minPrice * 0.1), maxVolume);
    }

    private static void Include(double? value, ref double min, ref double max)
    {
        if (value is not double number || !double.IsFinite(number)) return;
        min = Math.Min(min, number);
        max = Math.Max(max, number);
    }

    private void DrawPanel(DrawingContext dc, Panel panel, Func<double, string> format,
        IReadOnlyList<TimeTick> timeTicks, Layout layout, IReadOnlyList<ValueBadge> badges, double minimumStep = 0)
    {
        var bounds = panel.Bounds;
        dc.DrawRectangle(LegendBackground, null, new Rect(0, panel.Legend.Top, ActualWidth, panel.Legend.Height));
        var previousBottom = double.NegativeInfinity;
        foreach (var value in panel.Axis.Ticks(bounds.Height, minimumStep).Reverse())
        {
            var y = panel.Axis.Pixel(value, bounds);
            dc.DrawLine(GridLine, new(bounds.Left, y), new(bounds.Right, y));
            var label = Text(format(value), Muted, 10);
            var top = Math.Clamp(y - label.Height / 2, bounds.Top, bounds.Bottom - label.Height);
            var bottom = top + label.Height;
            if (top <= previousBottom + 2 || badges.Any(badge =>
                bottom + 2 >= badge.Center - badge.Height / 2 && top - 2 <= badge.Center + badge.Height / 2))
                continue;
            dc.DrawText(label, new Point(bounds.Right + 7, top));
            previousBottom = bottom;
        }

        dc.PushClip(new RectangleGeometry(bounds));
        foreach (var tick in timeTicks)
        {
            var x = X(tick.Index, layout);
            dc.DrawLine(tick.Priority > 1 ? Boundary : GridLine, new(x, bounds.Top), new(x, bounds.Bottom));
        }
        if (panel.DrawZero)
        {
            var zero = panel.Axis.Pixel(0, bounds);
            dc.DrawLine(ZeroLine, new(bounds.Left, zero), new(bounds.Right, zero));
        }
        dc.Pop();
        dc.DrawRectangle(null, Boundary, bounds);
    }

    private void DrawVolumeAxis(DrawingContext dc, Rect bounds, long maximum)
    {
        var label = Text("거래량", Muted, 10);
        dc.DrawText(label, new Point(bounds.Left - 7 - label.Width, Math.Max(0, bounds.Top - label.Height - 8)));
        if (bounds.Height < 28) return;
        DrawVolume(maximum, bounds.Top);
        if (maximum > 0)
        {
            if (bounds.Height >= 54 && maximum > 1) DrawVolume(maximum / 2, bounds.Top + bounds.Height / 2);
            DrawVolume(0, bounds.Bottom);
        }

        void DrawVolume(long value, double y)
        {
            var text = Text(VolumeText(value, maximum), Muted, 10);
            dc.DrawLine(Boundary, new Point(bounds.Left - 4, y), new Point(bounds.Left, y));
            dc.DrawText(text, new Point(bounds.Left - 7 - text.Width, Math.Min(y - text.Height / 2, bounds.Bottom - text.Height)));
        }
    }

    private void DrawPrices(DrawingContext dc, Layout layout, int first, int last, long maxVolume)
    {
        var bounds = layout.Price.Bounds;
        var axis = layout.Price.Axis;
        var half = Math.Clamp(layout.Width / _view.Span * 0.32, 0.5, 15);
        dc.PushClip(new RectangleGeometry(bounds));
        DrawBands(dc, layout, first, last);
        for (var i = first; i <= last; i++)
        {
            var bar = Series.Bars[i];
            var x = X(i, layout);
            var volumeHeight = maxVolume == 0 ? 0 : layout.Volume.Height * bar.Volume / maxVolume;
            var volumeColor = bar.Close > bar.Open ? RiseVolume : bar.Close < bar.Open ? FallVolume : FlatVolume;
            if (volumeHeight > 0)
                dc.DrawRectangle(volumeColor, null, new Rect(x - half, bounds.Bottom - volumeHeight, half * 2, volumeHeight));
        }
        foreach (var guide in VisibleGuides)
        {
            var y = axis.Pixel(guide.Price, bounds);
            if (y < bounds.Top || y > bounds.Bottom) continue;
            var pen = PriceGuidePen(guide.Kind);
            dc.DrawLine(pen, new(bounds.Left, y), new(bounds.Right, y));
            if (_owner.ShowIndicators)
                DrawText(dc, guide.Label, pen.Brush, 10, bounds.Left + 6, Math.Max(bounds.Top, y - 16));
        }
        for (var i = first; i <= last; i++)
        {
            var bar = Series.Bars[i];
            var x = X(i, layout);
            var pen = bar.Close > bar.Open ? RiseLine : bar.Close < bar.Open ? FallLine : FlatLine;
            var open = axis.Pixel(bar.Open, bounds);
            var close = axis.Pixel(bar.Close, bounds);
            dc.DrawLine(pen, new(x, axis.Pixel(bar.High, bounds)), new(x, axis.Pixel(bar.Low, bounds)));
            if (Math.Abs(close - open) < 1)
                dc.DrawLine(pen, new(x - half, close), new(x + half, close));
            else
                dc.DrawRectangle(pen.Brush, null, new Rect(x - half, Math.Min(open, close), half * 2, Math.Abs(close - open)));
        }
        if (_owner.ShowIndicators)
        {
            DrawSeries(dc, layout, layout.Price, first, last, i => Series.At(i).Ema20, EmaLine);
            DrawSeries(dc, layout, layout.Price, first, last, i => Series.At(i).Sma50, Sma50Line);
            DrawSeries(dc, layout, layout.Price, first, last, i => Series.At(i).Sma200, Sma200Line);
        }
        DrawPriceTraces(dc, layout, first, last);
        DrawMarkers(dc, layout, first, last);
        dc.Pop();
    }

    private void DrawMarkers(DrawingContext dc, Layout layout, int first, int last)
    {
        for (var i = first; i <= last; i++)
        {
            var events = _markers[Series.Bars[i].Key];
            foreach (var group in events.GroupBy(marker => marker.Price))
            {
                var point = new Point(X(i, layout), layout.Price.Axis.Pixel(group.Key, layout.Price.Bounds));
                if (!layout.Price.Bounds.Contains(point)) continue;
                var kinds = group.Select(marker => marker.Kind).Distinct().ToArray();
                for (var j = 0; j < kinds.Length; j++)
                {
                    var center = new Point(point.X + (j - (kinds.Length - 1) / 2.0) * 8, point.Y);
                    DrawMarker(dc, center, kinds[j]);
                }
                _shownMarkers.Add((point, string.Join(Environment.NewLine, group.Select(marker => marker.Detail))));
                VisibleMarkerCount++;
            }
        }
    }

    private static void DrawMarker(DrawingContext dc, Point point, ChartMarkerKind kind)
    {
        const double size = 4.5;
        var outline = MakePen(Brushes.White, 1.25);
        if (kind == ChartMarkerKind.Entry)
        {
            dc.DrawEllipse(Buy, outline, point, size, size);
            return;
        }
        var shape = new StreamGeometry();
        using (var geometry = shape.Open())
        {
            if (kind == ChartMarkerKind.Exit)
            {
                geometry.BeginFigure(new(point.X, point.Y - size), true, true);
                geometry.PolyLineTo([new(point.X + size, point.Y), new(point.X, point.Y + size), new(point.X - size, point.Y)], true, false);
            }
            else
            {
                var offset = kind == ChartMarkerKind.BuySignal ? size : -size;
                geometry.BeginFigure(new(point.X, point.Y - offset), true, true);
                geometry.PolyLineTo([new(point.X + size, point.Y + offset), new(point.X - size, point.Y + offset)], true, false);
            }
        }
        dc.DrawGeometry(kind == ChartMarkerKind.BuySignal ? Buy : Sell, outline, shape);
    }

    private void DrawMacd(DrawingContext dc, Layout layout, Panel panel, int first, int last)
    {
        var bounds = panel.Bounds;
        var zero = panel.Axis.Pixel(0, bounds);
        var half = Math.Clamp(layout.Width / _view.Span * 0.32, 0.5, 15);
        dc.PushClip(new RectangleGeometry(bounds));
        for (var i = first; i <= last; i++)
        {
            if (Series.At(i).Histogram is not double histogram || histogram == 0) continue;
            var y = panel.Axis.Pixel(histogram, bounds);
            dc.DrawRectangle(histogram > 0 ? RiseVolume : FallVolume, null,
                new Rect(X(i, layout) - half, Math.Min(y, zero), 2 * half, Math.Abs(y - zero)));
        }
        DrawSeries(dc, layout, panel, first, last, i => Series.At(i).Macd, MacdLine);
        DrawSeries(dc, layout, panel, first, last, i => Series.At(i).Signal, SignalLine);
        dc.Pop();
    }

    private void DrawSeries(DrawingContext dc, Layout layout, Panel panel, int first, int last, Func<int, double?> value,
        Pen pen, bool stepped = false)
    {
        var path = new StreamGeometry();
        Point? start = null;
        var connected = false;
        using (var ctx = path.Open())
        {
            for (var i = Math.Max(0, first - 1); i <= Math.Min(Series.Bars.Count - 1, last + 1); i++)
            {
                if (value(i) is not double number || !double.IsFinite(number))
                {
                    if (!connected && start is Point isolated)
                        dc.DrawEllipse(pen.Brush, null, isolated, 1.4, 1.4);
                    start = null;
                    connected = false;
                    continue;
                }
                var point = new Point(X(i, layout), panel.Axis.Pixel(number, panel.Bounds));
                if (start is null)
                {
                    start = point;
                    ctx.BeginFigure(point, false, false);
                }
                else
                {
                    if (stepped) ctx.LineTo(new Point(point.X, start.Value.Y), true, false);
                    ctx.LineTo(point, true, false);
                    start = point;
                    connected = true;
                }
            }
        }
        if (!connected && start is Point finalPoint)
            dc.DrawEllipse(pen.Brush, null, finalPoint, 1.4, 1.4);
        path.Freeze();
        dc.DrawGeometry(null, pen, path);
    }

    private AxisLabel[] PriceLabels(int first, int last)
    {
        var close = new AxisLabel(Series.Bars[last].Close, PriceText(Series.Bars[last].Close), Ink);
        if (!_owner.ShowIndicators) return [close];
        return new AxisLabel?[]
        {
            close,
            LastLabel(first, last, i => Series.At(i).Ema20, PriceText, Ema),
            LastLabel(first, last, i => Series.At(i).Sma50, PriceText, Sma50),
            LastLabel(first, last, i => Series.At(i).Sma200, PriceText, Sma200)
        }.OfType<AxisLabel>().ToArray();
    }

    private static AxisLabel[] VisibleLabel(int first, int last, Func<int, double?> value, Func<double, string> format, Brush brush) =>
        LastLabel(first, last, value, format, brush) is AxisLabel label ? [label] : [];

    private static AxisLabel? LastLabel(int first, int last, Func<int, double?> value, Func<double, string> format, Brush brush)
    {
        for (var i = last; i >= first; i--)
            if (value(i) is double number && double.IsFinite(number))
                return new AxisLabel(number, format(number), brush);
        return null;
    }

    private ValueBadge[] PlaceBadges(Panel panel, IReadOnlyList<AxisLabel> labels)
    {
        if (labels.Count == 0) return [];
        var bounds = panel.Bounds;
        var sorted = labels.OrderByDescending(label => label.Value).ToArray();
        var fontSize = 11d;
        var available = bounds.Bottom - panel.Legend.Top;
        var height = Text("0", Ink, fontSize).Height + 3;
        while (fontSize > 8 && (height + 1) * sorted.Length > available)
        {
            fontSize--;
            height = Text("0", Ink, fontSize).Height + 2;
        }
        var spacing = height + 1;
        var top = Math.Min(bounds.Top, Math.Max(panel.Legend.Top, bounds.Bottom - spacing * sorted.Length));
        var badges = new ValueBadge[sorted.Length];
        for (var i = 0; i < badges.Length; i++)
        {
            var min = i == 0 ? top + height / 2 : badges[i - 1].Center + spacing;
            var max = bounds.Bottom - height / 2 - (badges.Length - 1 - i) * spacing;
            var center = Math.Clamp(panel.Axis.Pixel(sorted[i].Value, bounds), min, Math.Max(min, max));
            badges[i] = new(sorted[i], center, height, fontSize);
        }
        return badges;
    }

    private void DrawValueLabels(DrawingContext dc, Panel panel, IReadOnlyList<ValueBadge> badges)
    {
        var bounds = panel.Bounds;
        foreach (var badge in badges)
        {
            var value = badge.Label;
            var label = Text(value.Text, Brushes.White, badge.FontSize);
            var y = panel.Axis.Pixel(value.Value, bounds);
            var x = bounds.Right + 9;
            dc.DrawLine(MakePen(value.Brush), new(bounds.Right, y), new(x, badge.Center));
            dc.DrawRoundedRectangle(value.Brush, null, new Rect(x, badge.Center - badge.Height / 2, label.Width + 8, badge.Height), 3, 3);
            dc.DrawText(label, new(x + 4, badge.Center - label.Height / 2));
        }
    }

    private IReadOnlyList<TimeTick> CollectTimeTicks(int first, int last, Layout layout)
    {
        var candidates = new List<TimeTick>();
        var bars = Series.Bars;
        var time = _data!.Instrument.ShowTime;
        var monthTicks = false;
        for (var i = first; i <= last; i++)
        {
            var day = bars[i].Key.TradingDay;
            var prior = i > 0 ? bars[i - 1].Key.TradingDay : default;
            if (i == 0 || day.Year != prior.Year)
                candidates.Add(new(i, day.ToString("yyyy", Korean), 3));
            else if (day.Month != prior.Month)
            {
                candidates.Add(new(i, day.ToString("MM'월'", Korean), 2));
                monthTicks = true;
            }
        }
        if (time || !monthTicks || _view.Span < 35)
        {
            var step = Math.Max(1, (int)Math.Ceiling(_view.Span * 80 / layout.Width));
            for (var i = first; i <= last; i += step)
            {
                var key = bars[i].Key;
                var label = time && i > 0 && bars[i - 1].Key.TradingDay == key.TradingDay
                    ? key.StartTime.ToString("HH:mm", Korean) : key.TradingDay.ToString("MM/dd", Korean);
                candidates.Add(new(i, label, 1));
            }
        }
        var selected = new List<TimeTick>();
        var occupied = new List<(double Left, double Right)>();
        foreach (var tick in candidates.OrderByDescending(tick => tick.Priority))
        {
            var x = X(tick.Index, layout);
            if (x < layout.Left || x > layout.TimeAxis.Right) continue;
            var width = Text(tick.Text, Muted, 10).Width;
            var left = Math.Clamp(x - width / 2, layout.Left, layout.TimeAxis.Right - width);
            var right = left + width;
            if (occupied.Any(range => left < range.Right + 11 && right > range.Left - 11)) continue;
            occupied.Add((left, right));
            selected.Add(tick);
        }
        return selected;
    }

    private void DrawTimeAxis(DrawingContext dc, Layout layout, IReadOnlyList<TimeTick> ticks)
    {
        foreach (var tick in ticks)
        {
            var x = X(tick.Index, layout);
            var y = layout.TimeAxis.Top;
            var text = Text(tick.Text, Muted, 10);
            dc.DrawLine(Boundary, new(x, y), new(x, y + 4));
            dc.DrawText(text, new(Math.Clamp(x - text.Width / 2, layout.Left, layout.TimeAxis.Right - text.Width), y + 6));
        }
    }

    private void PaintSelection()
    {
        using var dc = _selection.RenderOpen();
        var count = Series.Bars.Count;
        var selected = _selectedKey is BarKey key ? Series.LowerBound(key) : -1;
        if (selected >= count || (selected >= 0 && Series.Bars[selected].Key != _selectedKey)) selected = -1;
        var layout = _layout;
        if (layout is not null && _pointer is Point pointer && layout.PlotArea.Contains(pointer) &&
            (selected < 0 || X(selected, layout) < layout.Left || X(selected, layout) > layout.TimeAxis.Right))
            selected = _view.Nearest((pointer.X - layout.Left) / layout.Width, count);
        if (layout is not null && selected >= 0 && _pointer is Point mouse && layout.PlotArea.Contains(mouse))
            DrawCrosshair(dc, layout, selected, mouse);

        var current = selected >= 0 ? selected : count - 1;
        if (_summaryIndex != current || _summaryAtLatest != _view.AtLatest)
        {
            _summaryIndex = current;
            _summaryAtLatest = _view.AtLatest;
            _owner.UpdateSummary(current, _view.AtLatest);
        }
        if (layout is not null && current >= 0) DrawLegends(dc, layout, current);
    }

    private void DrawCrosshair(DrawingContext dc, Layout layout, int index, Point pointer)
    {
        var x = Math.Clamp(X(index, layout), layout.Left, layout.TimeAxis.Right);
        dc.DrawLine(CursorLine, new(x, layout.PlotArea.Top), new(x, layout.TimeAxis.Top));
        if (layout.Price.Bounds.Contains(pointer) || layout.Macd?.Bounds.Contains(pointer) == true ||
            layout.Comparison?.Bounds.Contains(pointer) == true)
            dc.DrawLine(CursorLine, new(layout.Left, pointer.Y), new(layout.TimeAxis.Right, pointer.Y));
        var selected = Text(FormatDay(Series.Bars[index].Key, _data!.Instrument.ShowTime), Brushes.White, 10);
        var width = selected.Width + 12;
        var left = Math.Clamp(x - width / 2, 0, Math.Max(0, ActualWidth - width));
        var top = layout.TimeAxis.Top + 3;
        dc.DrawRoundedRectangle(Ink, null, new Rect(left, top, width, selected.Height + 4), 3, 3);
        dc.DrawText(selected, new(left + 6, top + 2));
        if (_owner.Compact && layout.Price.Bounds.Contains(pointer))
            DrawCompactDetails(dc, Series.Bars[index], x, pointer.Y, layout.Price.Bounds);
    }

    private void DrawCompactDetails(DrawingContext dc, ChartBar bar, double x, double y, Rect bounds)
    {
        var prices = Text($"시가 {PriceText(bar.Open)}  고가 {PriceText(bar.High)}\n" +
            $"저가 {PriceText(bar.Low)}  종가 {PriceText(bar.Close)}\n거래량 {bar.Volume.ToString("N0", Korean)}", Ink, 10);
        var width = prices.Width + 12;
        var height = prices.Height + 7;
        var left = x + width + 11 <= ActualWidth ? x + 11 : Math.Max(0, x - width - 11);
        var top = Math.Clamp(y + 9, bounds.Top, Math.Max(bounds.Top, bounds.Bottom - height));
        dc.DrawRoundedRectangle(Brushes.White, Boundary, new Rect(left, top, width, height), 3, 3);
        dc.DrawText(prices, new(left + 6, top + 3));
    }

    private void DrawLegends(DrawingContext dc, Layout layout, int index)
    {
        var values = Series.At(index);
        if (layout.Comparison is { } comparison && Series.ComparisonBaseDay is DateOnly baseDay)
        {
            var date = baseDay.ToString("yyyy-MM-dd", Korean);
            DrawLegend(dc, comparison.Legend, ("비교 성과", Ink),
                ($"{_data!.Benchmark!.Name} {Value(Series.ComparisonAt(index), ComparisonText)}", Relative),
                ($"기준일(종목·벤치마크) {date}", Muted));
        }
        var unit = _data!.Instrument.PriceUnit;
        var key = Series.Bars[index].Key;
        var priceEntries = new List<(string Text, Brush Brush)>();
        foreach (var trace in _traces)
            priceEntries.Add((TraceLabel(trace, trace.Value(key)), trace.Style.Stroke.Brush));
        if (layout.Macd is not { } macd)
        {
            priceEntries.AddRange(VisibleGuides.Select(guide => (guide.Label, PriceGuidePen(guide.Kind).Brush)));
            if (priceEntries.Count > 0)
            {
                var bounds = new Rect(0, layout.Price.Legend.Top, ActualWidth, layout.Price.Legend.Height);
                DrawLegend(dc, bounds, priceEntries.ToArray());
            }
            return;
        }
        priceEntries.AddRange([(unit.Length > 0 ? $"가격 ({unit})" : "가격", Ink),
            ($"EMA(20) {Value(values.Ema20, PriceText)}", Ema),
            ($"SMA(50) {Value(values.Sma50, PriceText)}", Sma50), ($"SMA(200) {Value(values.Sma200, PriceText)}", Sma200)]);
        DrawLegend(dc, layout.Price.Legend, priceEntries.ToArray());
        DrawLegend(dc, macd.Legend, (unit.Length > 0 ? $"MACD ({unit})" : "MACD", Ink),
            ($"MACD(12, 26) {Value(values.Macd, MacdText)}", Macd), ($"시그널(9) {Value(values.Signal, MacdText)}", Signal),
            ($"히스토그램 {Value(values.Histogram, MacdText)}", Muted));
    }

    private static Pen PriceGuidePen(ChartPriceGuideKind kind) => kind switch
    {
        ChartPriceGuideKind.Short => ShortGuideLine,
        ChartPriceGuideKind.Exit => ExitGuideLine,
        _ => GuideLine
    };

    private void DrawLegend(DrawingContext dc, Rect bounds, params (string Text, Brush Brush)[] entries)
    {
        dc.PushClip(new RectangleGeometry(bounds));
        var x = bounds.Left + 7;
        var y = bounds.Top + 3;
        foreach (var (text, brush) in entries)
        {
            var label = Text(text, brush, 11);
            if (x > bounds.Left + 7 && x + label.Width > bounds.Right)
            {
                x = bounds.Left + 7;
                y += label.Height + 2;
            }
            if (y + label.Height > bounds.Bottom) break;
            label.MaxTextWidth = Math.Max(1, bounds.Right - x);
            label.Trimming = TextTrimming.CharacterEllipsis;
            dc.DrawText(label, new(x, y));
            x += label.Width + 15;
        }
        dc.Pop();
    }

    private int PriceDecimals => Math.Clamp(_data!.Instrument.PriceDecimals, 0, 8);
    private string PriceText(double number) => number.ToString($"N{PriceDecimals}", Korean);
    private string MacdText(double number) => number.ToString($"N{Math.Min(8, Math.Max(2, PriceDecimals + 1))}", Korean);
    private static string ComparisonText(double number) => Signed(number, 2) + "%p";
    private static string Value(double? number, Func<double, string> format) =>
        number is double value && double.IsFinite(value) ? format(value) : "—";

    private static string VolumeText(long value, long maximum) => value == 0 ? "0" : maximum >= 100_000_000
        ? (value / 100_000_000d).ToString("0.##", Korean) + "억"
        : maximum >= 10_000 ? (value / 10_000d).ToString("0.##", Korean) + "만" : value.ToString("N0", Korean);

    private FormattedText Text(string value, Brush brush, double size) =>
        new(value, Korean, FlowDirection.LeftToRight,
            new Typeface(_owner.FontFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal),
            size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);

    private void DrawText(DrawingContext dc, string value, Brush brush, double size, double x, double y) =>
        dc.DrawText(Text(value, brush, size), new(x, y));

    private static Brush ColorBrush(byte red, byte green, byte blue, byte alpha = 255)
    {
        var brush = new SolidColorBrush(Color.FromArgb(alpha, red, green, blue));
        brush.Freeze();
        return brush;
    }

    private static Pen MakePen(Brush brush, double thickness = 1, DashStyle? dash = null)
    {
        var pen = new Pen(brush, thickness);
        if (dash is not null) pen.DashStyle = dash;
        pen.Freeze();
        return pen;
    }
}
