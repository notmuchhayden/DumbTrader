using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace DumbTrader.Charts.Demo;

internal static class ChartVerification
{
    public static string Run(string output)
    {
        VerifyIndicators();
        VerifyComparison();
        VerifyViewportAndUpdates();
        VerifyStrategyTraces(output);
        VerifyDemoWindow();

        var data = SampleData.Create(420);
        foreach (var scale in new[] { 1d, 1.5, 2 })
        {
            var chart = Arrange(data, 1130, 640, scale);
            var plot = chart.Surface.PlotArea;
            chart.Surface.PointAt(new Point(plot.Left + plot.Width * 0.65, plot.Top + plot.Height * 0.45));
            Capture(chart, output, $"standard-{scale * 100:0}", scale);
        }
        Capture(Arrange(SampleData.Create(70, alternate: true), 500, 445, 2), output, "short-200", 2);
        Capture(Arrange(SampleData.Create(420, compare: false), 750, 380, 1), output, "no-benchmark-100", 1);
        var constant = new ChartData(data.Instrument, data.Bars.Select(bar => bar with
            { Open = 100_000, High = 100_000, Low = 100_000, Close = 100_000, Volume = 0 }));
        Capture(Arrange(constant, 750, 380, 1.5), output, "equal-labels-150", 1.5);
        return "PASS: calculations, comparison gaps, viewport, revisions, rollover, strategy traces and filtering, and 100/150/200% WPF renders.";
    }

    private static void VerifyDemoWindow()
    {
        var window = new MainWindow();
        var chart = window.Chart;
        var surface = chart.Surface;
        var before = surface.Series.Bars[^1];
        window.ReviseButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        surface.RenderFrame();
        Require(surface.Series.Bars.Count == 420 && surface.Series.Bars[^1].Close != before.Close, "Demo revision button.");
        window.AppendButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        surface.RenderFrame();
        Require(surface.Series.Bars.Count == 421 && surface.Series.Bars[^1].Key.TradingDay > before.Key.TradingDay, "Demo append button.");
        window.Scenario.SelectedIndex = 1;
        Require(surface.Series.Bars.Count == 70 && chart.Data!.Instrument.Symbol == "DEMO02", "Demo instrument switch.");
        window.Scenario.SelectedIndex = 4;
        Require(surface.Series.Bars.Count == 0 && !window.AppendButton.IsEnabled, "Demo empty scenario.");
    }

    private static void VerifyStrategyTraces(string output)
    {
        var sample = SampleData.Create(70, compare: false);
        var key = sample.Bars[^1].Key;
        var price = sample.Bars[^1].Close;
        var markers = new[] { new ChartMarker(key, price, ChartMarkerKind.BuySignal, "A 신호") { Strategy = "A" } };
        var guides = new[] { new ChartPriceGuide(price, "B 기준가") { Strategy = "B" } };
        var data = new ChartData(sample.Instrument, sample.Bars, markers: markers, priceGuides: guides, traces: [
            new(sample.Bars[^2].Key, "A", "평균선", ChartTraceKind.Line, price - 10),
            new(key, "A", "평균선", ChartTraceKind.Line, price),
            new(key, "A", "추세", ChartTraceKind.Band, 1),
            new(key, "A", "돌파", ChartTraceKind.Condition, price, "첫 관측"),
            new(key, "A", "돌파", ChartTraceKind.Condition, price + 2, "두 번째 관측"),
            new(key, "B", "손절선", ChartTraceKind.Step, price - 20),
            new(sample.Bars[^2].Key, "B", "손절선", ChartTraceKind.Step, double.NaN),
            new(key, "C", "추세선", ChartTraceKind.Line, price - 8)
        ]);
        var chart = Arrange(data, 950, 530, 1);
        chart.ShowIndicators = false;
        var surface = chart.Surface;
        surface.RenderFrame();
        var selector = chart.StrategySelector;
        MenuItem Choice(string label) => selector.ContextMenu!.Items.OfType<MenuItem>()
            .Single(item => Equals(item.Header, label));
        void Select(string label)
        {
            Choice(label).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            surface.RenderFrame();
        }
        string? DetailsAt(int index)
        {
            var area = surface.PlotArea;
            return surface.TraceDetail(new Point(area.Left + surface.Viewport.Fraction(index + 0.5) * area.Width,
                area.Top + area.Height * 0.5));
        }
        var detail = DetailsAt(69);
        Require(Choice("A").IsChecked && Choice("B").IsChecked && Choice("C").IsChecked &&
            surface.VisibleMarkerCount == 1 && surface.VisibleConditionCount == 2 && surface.VisibleGuides.Count == 1 &&
            detail is not null && detail.Contains("첫 관측") && detail.Contains("두 번째 관측") && detail.Contains("충족"),
            "All strategies should preserve separate observations even when built-in indicators are hidden.");
        var plot = surface.PlotArea;
        var signalX = plot.Left + surface.Viewport.Fraction(69.5) * plot.Width;
        Require(Enumerable.Range((int)plot.Top, (int)plot.Height).Select(y => surface.MarkerDetail(new Point(signalX, y)))
            .Any(value => value is not null && value.Contains("첫 관측") && value.Contains("A 신호")),
            "A condition and a signal rendered at one price share a tooltip, retaining both details.");
        Select("B");
        detail = DetailsAt(69);
        Require(surface.VisibleMarkerCount == 1 && surface.VisibleConditionCount == 2 && surface.VisibleGuides.Count == 0 &&
            Choice("A").IsChecked && !Choice("B").IsChecked && Choice("C").IsChecked &&
            detail is not null && detail.Contains("A ·") && !detail.Contains("B ·") && detail.Contains("C ·"),
            "Select A and C together while hiding B and its price guide.");
        var updated = new ChartData(data.Instrument, data.Bars, markers: markers, priceGuides: guides,
            traces: [.. data.Traces, new(key, "D", "신규선", ChartTraceKind.Line, price)]);
        chart.Data = updated;
        surface.RenderFrame();
        Require(Choice("A").IsChecked && !Choice("B").IsChecked && Choice("C").IsChecked && !Choice("D").IsChecked &&
            DetailsAt(69)?.Contains("D ·") == false, "Preserve the explicit subset and keep new names unchecked.");
        Select("모두 숨김");
        Require(surface.VisibleMarkerCount == 0 && surface.VisibleGuides.Count == 0 && DetailsAt(69) is null,
            "Hide strategy overlays while retaining candles.");
        Select("B");
        Require(surface.VisibleMarkerCount == 0 && surface.VisibleGuides.Count == 1 &&
            DetailsAt(69)?.Contains("B · 손절선") == true && DetailsAt(68) is null, "Single strategy and missing values.");
        chart.Data = data;
        Select("전체 표시");
        chart.Data = updated;
        surface.RenderFrame();
        Require(Choice("D").IsChecked && DetailsAt(69)?.Contains("D ·") == true,
            "All-strategies mode should automatically show new arrivals.");
        chart.Compact = true;
        chart.Measure(new Size(220, 130));
        chart.Arrange(new Rect(0, 0, 220, 130));
        chart.UpdateLayout();
        surface.RenderFrame();
        Require(!surface.PlotArea.IsEmpty && surface.VisibleMarkerCount == 1 && surface.VisibleConditionCount == 2 &&
            selector.ActualWidth > 0 && selector.ActualWidth < 110, "Compact strategy selector leaves a usable 220x130 chart.");
        var demo = SampleData.Create(420);
        Capture(Arrange(SampleData.WithStrategyTraces(demo, demo.Bars), 1130, 640, 1), output, "strategy-traces", 1);
    }

    private static void VerifyIndicators()
    {
        var flat = Enumerable.Range(0, 221).Select(i => Bar(i, 100)).ToArray();
        var series = new ChartSeries();
        series.Replace(flat, null);
        for (var i = 0; i < flat.Length; i++)
        {
            var row = series.At(i);
            Require(row.Ema20 == (i >= 19 ? 100 : null), $"EMA20 warm-up at {i}");
            Require(row.Sma50 == (i >= 49 ? 100 : null), $"SMA50 warm-up at {i}");
            Require(row.Sma200 == (i >= 199 ? 100 : null), $"SMA200 warm-up at {i}");
            Require(row.Macd == (i >= 25 ? 0 : null), $"MACD warm-up at {i}");
            Require(row.Signal == (i >= 33 ? 0 : null) && row.Histogram == row.Signal, $"Signal warm-up at {i}");
        }
        var closes = Enumerable.Range(0, 225).Select(i => (double)(i < 110 ? 100 + i * 3 : 430 - i)).ToArray();
        series.Replace(closes.Select((close, i) => Bar(i, close)).ToArray(), null);
        // The reference uses direct averaging and a weighted sum that does not share the library's recurrence.
        var macd = Enumerable.Range(25, closes.Length - 25)
            .Select(i => ReferenceEma(closes, i, 12) - ReferenceEma(closes, i, 26)).ToArray();
        for (var i = 199; i < closes.Length; i++)
        {
            var row = series.At(i);
            var expectedSignal = ReferenceEma(macd, i - 25, 9);
            Near(row.Ema20, ReferenceEma(closes, i, 20), "EMA20");
            Near(row.Sma50, closes.Skip(i - 49).Take(50).Average(), "SMA50");
            Near(row.Sma200, closes.Skip(i - 199).Take(200).Average(), "SMA200");
            Near(row.Macd, macd[i - 25], "MACD");
            Near(row.Signal, expectedSignal, "Signal");
            Near(row.Histogram, macd[i - 25] - expectedSignal, "Histogram");
        }
    }

    private static double ReferenceEma(double[] values, int index, int period)
    {
        var weight = 2.0 / (period + 1);
        var decay = 1 - weight;
        var seed = values.Take(period).Average() * Math.Pow(decay, index - period + 1);
        return seed + Enumerable.Range(period, index - period + 1)
            .Sum(i => values[i] * weight * Math.Pow(decay, index - i));
    }

    private static void VerifyComparison()
    {
        var series = new ChartSeries();
        var bars = new[] { Bar(0, 0), Bar(1, 100), Bar(2, 109), Bar(3, 110) };
        var benchmark = new ChartBenchmark("비교 지수", [
            new(bars[0].Key.TradingDay, 200), new(bars[1].Key.TradingDay, 200), new(bars[3].Key.TradingDay, 210)
        ]);
        series.Replace(bars, benchmark);
        Require(series.ComparisonBaseDay == bars[1].Key.TradingDay && series.ComparisonAt(2) is null,
            "Skip the zero baseline and leave missing observations blank.");
        Near(series.ComparisonAt(3), 5, "Relative return");
        var revised = bars[1] with { Close = 0 };
        series.Upsert([revised]);
        Require(series.ComparisonBaseDay == bars[3].Key.TradingDay && series.ComparisonAt(1) is null,
            "A correction must recalculate the baseline when it invalidates the old one.");
    }

    private static void VerifyViewportAndUpdates()
    {
        var data = SampleData.Create(420);
        var chart = Arrange(data, 1000, 490, 1);
        var surface = chart.Surface;
        var view = surface.Viewport;
        var series = surface.Series;
        var friday = Enumerable.Range(0, data.Bars.Count - 1).First(i =>
            data.Bars[i + 1].Key.TradingDay.DayNumber - data.Bars[i].Key.TradingDay.DayNumber == 3);
        surface.PanTo(0);
        surface.RenderFrame();
        Point At(int i) => new(surface.PlotArea.Left + view.Fraction(i + 0.5) * surface.PlotArea.Width,
            surface.PlotArea.Top + 7);
        var renderCount = surface.PriceRenderCount;
        AssertBar(0);
        AssertBar(friday);
        AssertBar(friday + 1);
        Require(surface.PriceRenderCount == renderCount, "Pointer selection must leave the price layer unchanged.");

        const double fraction = 0.55;
        var anchoredPosition = view.Position(fraction);
        surface.ZoomAt(fraction, 0.8);
        surface.RenderFrame();
        Near(view.Position(fraction), anchoredPosition, "Zoom anchor");
        var left = view.Left;
        var span = view.Span;
        var expected = data.Bars.ToList();
        expected[^1] = SampleData.Revise(expected[^1], 1);
        chart.UpsertBar(data, expected[^1]);
        Require(series.Bars.Count == 420, "Bar updates should be queued.");
        surface.RenderFrame();
        Require(series.Bars.Count == 420 && series.Bars[^1] == expected[^1], "Same-key revision must keep the bar count.");
        expected.Add(SampleData.Append(expected[^1]));
        var correction = expected[65];
        expected[65] = correction with { Close = correction.Close - 3 };
        chart.UpsertBar(data, expected[^1]);
        chart.UpsertBar(data, expected[65]);
        surface.RenderFrame();
        Require(series.Bars.SequenceEqual(expected), "Revised and appended bars mismatch.");
        var rebuilt = new ChartSeries();
        rebuilt.Replace(expected, data.Benchmark);
        Require(Enumerable.Range(0, expected.Count).All(i => series.At(i) == rebuilt.At(i) &&
            series.ComparisonAt(i) == rebuilt.ComparisonAt(i)), "Incremental values must match a full calculation.");
        Near(view.Left, left, "History position");
        Near(view.Span, span, "History zoom");
        var visibleDay = series.Bars[view.Visible(series.Bars.Count).First].Key;
        chart.UpsertBar(data, SampleData.Create(421).Bars[0]);
        surface.RenderFrame();
        Require(series.Bars[view.Visible(series.Bars.Count).First].Key == visibleDay, "Prepending must preserve the visible day.");

        chart.GoToLatest();
        chart.UpsertBar(data, SampleData.Append(expected[^1]));
        surface.RenderFrame();
        Require(view.AtLatest && view.Right == series.Bars.Count, "Follow the newest bar after returning to the end.");
        AssertBar(series.Bars.Count - 1);
        var one = SampleData.Create(1, compare: false, alternate: true);
        chart.Data = one;
        chart.UpsertBar(data, expected[^1]);
        surface.RenderFrame();
        Require(series.Bars.Count == 1 && !surface.HasComparisonPanel, "Ignore obsolete updates and fold the comparison panel.");
        AssertBar(0);
        chart.Data = SampleData.Create(0);
        surface.RenderFrame();
        Require(series.Bars.Count == 0 && chart.SummaryText.Contains("데이터가 없습니다"), "Empty data should have an explicit state.");

        void AssertBar(int index)
        {
            surface.PointAt(At(index));
            var bar = surface.Series.Bars[index];
            var format = $"N{chart.Data!.Instrument.PriceDecimals}";
            string Price(double n) => n.ToString(format, ChartSurface.Korean);
            Require(chart.SummaryText.Contains($"{bar.Key.TradingDay:yyyy-MM-dd}   시가 {Price(bar.Open)}   " +
                $"고가 {Price(bar.High)}   저가 {Price(bar.Low)}   종가 {Price(bar.Close)}") &&
                chart.SummaryText.EndsWith(bar.Volume.ToString("N0", ChartSurface.Korean)),
                $"Selection summary mismatch at bar {index}.");
        }
    }

    public static string Benchmark()
    {
        const int width = 1130, height = 640;
        var data = SampleData.Create(100_000);
        var chart = Arrange(data, width, height, 1, 500);
        var surface = chart.Surface;
        var last = data.Bars[^1];
        var dragAndWheel = Measure(frame =>
        {
            surface.PanTo(98_500 + frame % 125);
            surface.ZoomAt(0.65, frame % 2 == 0 ? 0.8 : 1.25);
            surface.RenderFrame();
        });
        chart.GoToLatest();
        surface.RenderFrame();
        var updates = Measure(frame =>
        {
            last = SampleData.Revise(last, frame);
            chart.UpsertBar(data, last);
            surface.RenderFrame();
        });
        var start = surface.PriceRenderCount;
        var plot = surface.PlotArea;
        for (var i = 0; i < 500; i++)
            surface.PointAt(new Point(plot.Left + i * plot.Width / 500, plot.Top + 5));
        var pointerRenders = surface.PriceRenderCount - start;
        var cpu = Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0",
            "ProcessorNameString", "Unknown");
        Require(pointerRenders == 0, "Crosshair triggered price rendering.");
        return $"{cpu}\n{width} × {height} DIP, 96 DPI, 100,000 bars, last 500 initially visible\n" +
            $"Drag + wheel p95: {dragAndWheel:F2} ms\nLast-bar update p95: {updates:F2} ms\n" +
            $"Price layer renders for 500 crosshair moves: {pointerRenders}\n" +
            $"33 ms target: {(dragAndWheel <= 33 && updates <= 33 ? "PASS" : "FAIL")}";
    }

    private static double Measure(Action<int> draw)
    {
        for (var i = 0; i < 25; i++) draw(i);
        var times = new List<double>();
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < TimeSpan.FromSeconds(10))
        {
            var start = Stopwatch.GetTimestamp();
            draw(times.Count);
            times.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }
        times.Sort();
        return times[(int)Math.Ceiling(times.Count * 0.95) - 1];
    }

    private static ChartBar Bar(int offset, double close)
    {
        var day = new DateOnly(2025, 1, 2).AddDays(offset);
        return new(BarKey.Daily(day), close, close, close, close, 0);
    }

    private static StockChart Arrange(ChartData data, int width, int height, double scale, int bars = 160)
    {
        var chart = new StockChart { InitialVisibleBars = bars, Data = data };
        chart.ApplyTemplate();
        chart.Measure(new Size(width, height));
        chart.Arrange(new Rect(0, 0, width, height));
        VisualTreeHelper.SetRootDpi(chart, new DpiScale(scale, scale));
        chart.Measure(new Size(width, height));
        chart.Arrange(new Rect(0, 0, width, height));
        chart.UpdateLayout();
        chart.Surface.RenderFrame();
        chart.UpdateLayout();
        chart.Surface.RenderFrame();
        var actual = VisualTreeHelper.GetDpi(chart.Surface).PixelsPerDip;
        Require(actual == scale, $"DPI did not reach the chart surface ({actual} instead of {scale}).");
        return chart;
    }

    private static void Capture(StockChart chart, string directory, string name, double scale)
    {
        chart.UpdateLayout();
        var image = new RenderTargetBitmap((int)(chart.ActualWidth * scale), (int)(chart.ActualHeight * scale),
            scale * 96, scale * 96, PixelFormats.Pbgra32);
        image.Render(chart);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var file = File.Create(Path.Combine(directory, name + ".png"));
        encoder.Save(file);
    }

    private static void Near(double? actual, double expected, string message) =>
        Require(actual is double number && Math.Abs(number - expected) < 1e-8, $"{message}: {actual} != {expected}");

    private static void Require(bool passed, string message)
    {
        if (!passed) throw new InvalidOperationException(message);
    }
}
