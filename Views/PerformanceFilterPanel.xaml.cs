using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using DumbTrader.Services;
using Microsoft.Extensions.DependencyInjection;

namespace DumbTrader.Views;

public partial class PerformanceFilterPanel : UserControl
{
    private ResearchStore? _store;
    private FilterReport? _report;
    private int _request;
    private bool _loaded;

    public PerformanceFilterPanel() => InitializeComponent();

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_loaded) return;
        _loaded = true;
        _store ??= App.ServiceProvider?.GetService<ResearchStore>();
        await Reload();
    }

    private async Task Reload(Guid? selected = null)
    {
        try
        {
            var items = _store is null ? [] : await Task.Run(() => _store.FilterStudies());
            Studies.ItemsSource = items;
            Studies.SelectedItem = items.FirstOrDefault(x => x.Id == selected) ?? items.FirstOrDefault();
            if (items.Length == 0) Display(null, null);
        }
        catch (Exception ex) { Display(null, null); Description.Text = ex.Message; }
    }

    private async void StudyChanged(object sender, SelectionChangedEventArgs e)
    {
        var revision = ++_request;
        if (Studies.SelectedItem is not FilterStudy study || _store is null) { Display(null, null); return; }
        try
        {
            var report = await Task.Run(() => _store.FilterResult(study.Id));
            if (revision == _request) Display(study, report);
        }
        catch (Exception ex) { if (revision == _request) Description.Text = ex.Message; }
    }

    private async void RegisterClick(object sender, RoutedEventArgs e)
    {
        if (_store is null || App.ServiceProvider is null) { Description.Text = "연구 저장소에 연결할 수 없습니다."; return; }
        var dialog = new FilterRegistrationWindow(_store, App.ServiceProvider) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() == true) await Reload(dialog.StudyId);
    }

    private async void EvaluateClick(object sender, RoutedEventArgs e)
    {
        if (Studies.SelectedItem is not FilterStudy study || _store is null) return;
        EvaluateButton.IsEnabled = false;
        var revision = ++_request;
        try
        {
            var report = await Task.Run(() => _store.EvaluateFilter(study.Id, DateTimeOffset.UtcNow));
            if (revision == _request) Display(study, report);
        }
        catch (Exception ex) { if (revision == _request) Description.Text = ex.Message; }
        finally { if (revision == _request) EvaluateButton.IsEnabled = _report is null; }
    }

    private void ExampleClick(object sender, RoutedEventArgs e)
    {
        Studies.SelectedItem = null;
        ++_request;
        var (study, report) = FilterExample.Create();
        Display(study, report, true);
    }

    internal void Display(FilterStudy? study, FilterReport? result, bool example = false)
    {
        _report = result;
        Headline.Text = study is null ? "진입 필터 실험" : $"{(example ? "예시 시세  ·  " : "")}{study.Instrument.Symbol}   {study.Rule}";
        EvaluateButton.IsEnabled = study is not null && result is null && !example;
        Description.Text = study is null ? "실험을 등록하면 구독한 종목의 시세를 모읍니다. 예시 보기로 네 구간의 비교와 제외 신호를 확인할 수 있습니다." :
            $"{study.Hypothesis}   ·   {result?.Status ?? "시세 수집 대기"}   ·   {study.Start:yyyy.MM.dd} – {study.End:yyyy.MM.dd}   ·   " +
            (result is null ? $"임계값 {string.Join(", ", study.Thresholds)}" : $"선택 기준 {result.Threshold?.ToString("G") ?? "미선정"}   /   원신호 {result.Traces.Length}건   /   {study.Instrument.Currency}");
        if (result?.LostObservations > 0) Description.Text += $"   ·   수집 누락 {result.LostObservations:N0}건";
        Signals.ItemsSource = result?.Traces;
        Attempts.ItemsSource = result?.Attempts;
        Metrics.ItemsSource = result?.Splits.SelectMany(split => new[] { (Label: "기준", M: split.Baseline), (Label: "필터", M: split.Filtered) }.Select(pair => new
        {
            Name = $"{split.Name} / {pair.Label}",
            split.Status,
            pair.M.Trades,
            Allow = pair.M.AllowRate.ToString("P0"),
            Wins = pair.M.WinRate.ToString("P0"),
            Coverage = split.FeatureCoverage.ToString("P0"),
            Days = $"{split.CoveredWeekdays}/{split.CalendarWeekdays}",
            split.CoverageReason,
            Gain = pair.M.MeanWin.ToString("N2"),
            Loss = pair.M.MeanLoss.ToString("N2"),
            Expect = pair.M.MeanNet.ToString("N2"),
            Drawdown = pair.M.Drawdown.ToString("P2"),
            Stress = pair.M.StressNet.ToString("N2"),
            Worst = pair.M.WorstDay.ToString("N2"),
            Idle = pair.M.IdleDays,
            Interval = pair.Label == "필터" && split.Lower.HasValue ? $"{split.Lower:N2} ~ {split.Upper:N2}" : "—"
        })).ToArray();
        Evidence.Text = result?.Traces.Length > 0 ? "신호 점을 선택하면 당시의 관측값과 등록 임계값을 볼 수 있습니다." : "";
        Draw();
    }

    private void PlotResized(object sender, SizeChangedEventArgs e) => Draw();
    private void SignalSelected(object sender, SelectionChangedEventArgs e)
    {
        if (Signals.SelectedItem is FilterTrace t) ShowTrace(t);
    }
    private void ShowTrace(FilterTrace t)
    {
        Signals.SelectedItem = t;
        Evidence.Text = $"{t.Signal.Day:MM.dd}  {t.Decision}   ·   {t.Signal.Evidence}   ·   관측 {t.Signal.Feature?.ToString("N3") ?? "결측"} / 기준 {t.Threshold:G}";
    }
    private void Draw()
    {
        if (Plot is null) return;
        Plot.Children.Clear();
        var w = Plot.ActualWidth - 18;
        var h = Plot.ActualHeight - 15;
        if (w < 12 || h < 8) return;
        for (var i = 0; i <= 3; i++)
        {
            var gridLine = new Line { X1 = 8, Y1 = 6 + h * i / 3, X2 = w + 8, Y2 = 6 + h * i / 3, Opacity = .65, StrokeDashArray = [2, 5] };
            gridLine.SetResourceReference(Shape.StrokeProperty, "Perf.Edge");
            Plot.Children.Add(gridLine);
        }
        if (_report is not { Traces.Length: > 0 } r) { PlotRange.Text = "표시할 원신호가 없습니다."; return; }
        var baseline = new double[r.Traces.Length + 1];
        var filtered = new double[baseline.Length];
        for (var i = 1; i < baseline.Length; i++)
        {
            var trace = r.Traces[i - 1];
            var closedProfit = trace.Signal.Net.GetValueOrDefault();
            baseline[i] = baseline[i - 1] + closedProfit;
            filtered[i] = filtered[i - 1] + (trace.Allowed ? closedProfit : 0);
        }
        var lo = Math.Min(baseline.Min(), filtered.Min());
        var hi = Math.Max(baseline.Max(), filtered.Max());
        double X(int i) => 8 + w * i / (baseline.Length - 1);
        double Y(double value) => hi == lo ? 6 + h / 2 : 6 + h - (value - lo) * h / (hi - lo);
        foreach (var (series, key) in new[] { (baseline, "Perf.Violet"), (filtered, "Perf.Accent") })
        {
            var line = new Polyline { StrokeThickness = 2 };
            line.SetResourceReference(Shape.StrokeProperty, key);
            for (var i = 0; i < series.Length; i++) line.Points.Add(new(X(i), Y(series[i])));
            Plot.Children.Add(line);
        }
        for (var i = 0; i < r.Traces.Length; i++)
        {
            var t = r.Traces[i];
            var dot = new Ellipse
            {
                Width = 9,
                Height = 9,
                StrokeThickness = 1,
                Cursor = System.Windows.Input.Cursors.Hand,
                ToolTip = $"{t.Signal.Day:MM.dd}  {t.Decision} · {t.Signal.Evidence}"
            };
            dot.SetResourceReference(Shape.FillProperty, t.Allowed ? "Perf.Accent" : "Perf.Rose");
            dot.SetResourceReference(Shape.StrokeProperty, "Brush.CardAlt");
            Canvas.SetLeft(dot, X(i + 1) - 4.5);
            Canvas.SetTop(dot, Y(filtered[i + 1]) - 4.5);
            dot.MouseLeftButtonUp += (_, _) => ShowTrace(t);
            Plot.Children.Add(dot);
        }
        PlotRange.Text = $"{r.Traces[0].Signal.Day:yyyy.MM.dd} – {r.Traces[^1].Signal.Day:yyyy.MM.dd}    ·    순손익 범위 {lo:N2} ~ {hi:N2}";
    }
}
