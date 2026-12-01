using System.Windows;
using System.Windows.Controls;
using DumbTrader.Charts;
using DumbTrader.Models;
using DumbTrader.Services;
using Microsoft.Extensions.DependencyInjection;

namespace DumbTrader.Views;

public partial class PerformanceLedgerPanel : UserControl
{
    public static readonly DependencyProperty ReportProperty = DependencyProperty.Register(nameof(Report),
        typeof(ExecutionReport), typeof(PerformanceLedgerPanel), new PropertyMetadata(null, (d, e) =>
            ((PerformanceLedgerPanel)d).ShowReport((ExecutionReport?)e.NewValue)));
    public ExecutionReport? Report { get => (ExecutionReport?)GetValue(ReportProperty); set => SetValue(ReportProperty, value); }
    public bool CurrentRunOnly { get; set; }
    private ExecutionReport? _selected;
    private int _generation;
    private ExecutionLedgerArchive? Archive => App.ServiceProvider?.GetService<ExecutionLedgerArchive>();

    public PerformanceLedgerPanel() => InitializeComponent();

    private async void PanelLoaded(object sender, RoutedEventArgs e)
    {
        ArchiveControls.Visibility = CurrentRunOnly ? Visibility.Collapsed : Visibility.Visible;
        if (CurrentRunOnly) ShowReport(Report);
        else await ReloadAsync();
    }

    private async void ReloadClick(object sender, RoutedEventArgs e) => await ReloadAsync();
    private void FeesClick(object sender, RoutedEventArgs e)
    {
        if (Archive is not { } archive) return;
        try { new ExecutionFeeWindow(archive, _selected?.Instrument) { Owner = Window.GetWindow(this) }.ShowDialog(); }
        catch (Exception ex) { ShowError(ex); }
    }

    private async Task ReloadAsync()
    {
        if (Archive is not { } archive) { ShowReport(null); return; }
        var prior = (RunPicker.SelectedItem as ExecutionChoice)?.Id;
        var generation = ++_generation;
        try
        {
            var choices = await Task.Run(archive.Choices);
            if (generation != _generation) return;
            RunPicker.ItemsSource = choices;
            RunPicker.SelectedItem = choices.FirstOrDefault(r => r.Id == prior) ?? choices.FirstOrDefault();
            if (choices.Length == 0) ShowReport(null);
        }
        catch (Exception ex) { if (generation == _generation) ShowError(ex); }
    }

    private async void RunChanged(object sender, SelectionChangedEventArgs e)
    {
        var generation = ++_generation;
        WindowPicker.ItemsSource = null;
        if (RunPicker.SelectedItem is not ExecutionChoice choice || Archive is not { } archive) { ShowReport(null); return; }
        try
        {
            var reports = await Task.Run(() => archive.Load(choice));
            if (generation != _generation) return;
            WindowPicker.ItemsSource = reports;
            WindowPicker.SelectedIndex = reports.Length - 1;
            WindowPicker.Visibility = reports.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
            if (reports.Length == 0) ShowReport(null);
        }
        catch (Exception ex) { if (generation == _generation) ShowError(ex); }
    }

    private void ShowError(Exception ex) { ShowReport(null); Summary.Text = $"거래 원장을 읽을 수 없습니다. {ex.Message}"; }
    private void WindowChanged(object sender, SelectionChangedEventArgs e) => ShowReport(WindowPicker.SelectedItem as ExecutionReport);

    private void ShowReport(ExecutionReport? value)
    {
        if (Orders is null) return;
        _selected = value;
        Depth.IsExpanded = false;
        Depth.Visibility = value is null ? Visibility.Collapsed : Visibility.Visible;
        Orders.ItemsSource = value?.Orders;
        Orders.SelectedIndex = value?.Orders.Length > 0 ? 0 : -1;
        if (value is null)
        {
            Summary.Text = CurrentRunOnly ? "시뮬레이션을 실행하면 거래별 원장이 표시됩니다." : "저장된 거래 원장이 없습니다.";
            Policy.Text = CurrentRunOnly ? "" : "종목 상세에서 시뮬레이션을 실행하거나 연구 검증·로컬 모의운용 결과를 선택하세요.";
            Hashes.Text = "";
        }
        else
        {
            var c = value.Fees;
            Summary.Text = $"{value.Instrument.Symbol}   ·   {value.Instrument.ContractName ?? value.Strategy}     " +
                $"최종 자산 {value.Final:N2} {value.Instrument.Currency}    순손익 {value.Final - value.Initial:+#,##0.00;-#,##0.00;0.00}";
            Policy.Text = $"¹ {value.Clock}   ·   {value.Policy}   ·   동결 비용 일정 {value.FeeTerms.Length}건   ·   " +
                $"상한 {value.MaxQuantity}   ·   기본 수수료 {c.Commission:G4} + {c.CommissionRate:P3}   ·   매도세 {c.SellTaxRate:P3}   ·   " +
                $"슬리피지 {c.SlippageTicks:G4}틱   ·   1틱 {value.Instrument.TickSize:G6} / {value.Instrument.TickValue:G6} {value.Instrument.Currency}";
            Hashes.Text = $"전략   {value.Strategy}   {value.SourceHash}\n데이터   {value.DatasetHash}";
        }
        ShowOrder();
    }

    private void OrderChanged(object sender, SelectionChangedEventArgs e) => ShowOrder();
    private async void DepthExpanded(object sender, RoutedEventArgs e)
    {
        if (_selected is not { } report || Archive is not { } archive) return;
        DepthGrid.ItemsSource = null;
        DepthInfo.Text = "저장된 호가를 집계하고 있습니다.";
        try
        {
            var rows = await Task.Run(() => archive.DepthSessions(report.Instrument));
            if (_selected != report) return;
            DepthGrid.ItemsSource = rows;
            DepthInfo.Text = rows.Length == 0 ? "이 종목의 저장된 호가가 없습니다." :
                $"최근 관측 48시간 · 같은 호가에서 양방향 주문을 체결할 때의 수량별 평균 가격 비용 ({report.Instrument.Currency}). 괄호는 해당 수량을 체결할 수 있었던 호가 수입니다.";
        }
        catch (Exception ex) { if (_selected == report) DepthInfo.Text = ex.Message; }
    }
    private static string Number(double? value) => value?.ToString("#,##0.####") ?? "—";
    private static string Time(DateTimeOffset? time) => time?.ToString("MM-dd HH:mm:ss") ?? "—";

    private void ShowOrder()
    {
        if (TradeChart is null) return;
        if (Orders.SelectedItem is not ExecutionOrder row || _selected is not { } report)
        {
            Detail.Text = _selected is null ? "" : "이 실행에는 매수·매도 신호가 없습니다.";
            TradeChart.Data = null;
            TradeChart.Visibility = Visibility.Collapsed;
            return;
        }
        Detail.Text = $"{row.Direction}  ·  {row.Label}     봉 {Time(row.BarOpen)}   가용 {Time(row.Available)}   " +
            $"주문 가능 {Time(row.Eligible)}   체결 {Time(row.FillAt)}\n" +
            $"기준 {Number(row.Reference)}   예상 {Number(row.Expected)} ({row.PriceModel})   관측 {Number(row.Observed)}   " +
            $"방향 보정 차이 {Number(row.ExecutionDifference)}   호가 매수/매도 {Number(row.Bid)} / {Number(row.Ask)} ({Time(row.BookAt)})\n" +
            $"거래량 {row.Volume?.ToString("N0") ?? "—"}   잔량 {row.Remaining}   취소·축소 {row.Cancelled}   수수료 {Number(row.Commission)}   " +
            $"세금 {Number(row.Tax)}   슬리피지 {Number(row.Slippage)}   청산 순손익 {Number(row.ClosedProfit)}" +
            (row.AppliedTerm is { } term ? $"   ·   비용 일정 {term.Effective:yy.MM.dd} {term.Scope}" : "   ·   기본 비용");
        var chart = DetailChart(report, row);
        TradeChart.Visibility = chart is null ? Visibility.Collapsed : Visibility.Visible;
        TradeChart.Data = chart;
    }

    internal static ChartData? DetailChart(ExecutionReport report, ExecutionOrder row)
    {
        static BarKey Key(DateTimeOffset t) => new(DateOnly.FromDateTime(t.Date), t.DateTime);
        var bars = report.Bars.OrderBy(b => b.OpenAt).ToList();
        var markers = new List<ChartMarker>();
        if (row.Reference is { } reference)
            markers.Add(new(Key(row.BarOpen), reference, row.Action == "BUY" ? ChartMarkerKind.BuySignal : ChartMarkerKind.SellSignal, "신호"));
        if (row.FillAt is { } time && (row.Observed ?? row.Expected) is { } price)
        {
            var candle = bars.FirstOrDefault(b => b.OpenAt <= time && time < b.CloseAt);
            if (candle is null)
            {
                candle = new(time, time.AddTicks(1), price, price, price, price, row.Volume ?? 0);
                bars.Add(candle);
                bars.Sort((a,b) => a.OpenAt.CompareTo(b.OpenAt));
            }
            markers.Add(new(Key(candle.OpenAt), price, Math.Abs(row.After ?? 0) < Math.Abs(row.Before ?? 0)
                ? ChartMarkerKind.Exit : ChartMarkerKind.Entry, $"{row.Label} {row.Filled:N0}"));
        }
        if (bars.Count == 0) return null;
        var start = Math.Max(0, bars.FindIndex(b => b.OpenAt >= row.BarOpen) - 6);
        var end = Math.Max(start + 10, bars.FindLastIndex(b => b.OpenAt <= (row.FillAt ?? row.SignalAt)) + 5);
        return new(new(report.Instrument.Symbol, report.Strategy, report.Origin, "선택 거래", report.Instrument.Currency,
                report.Instrument.Market == "Stock" ? 0 : 4, true),
            bars.Skip(start).Take(end - start).Select(b => new ChartBar(Key(b.OpenAt), b.Open, b.High, b.Low, b.Close, b.Volume)),
            markers: markers);
    }
}
