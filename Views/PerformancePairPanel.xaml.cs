using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DumbTrader.Services;
using Microsoft.Extensions.DependencyInjection;

namespace DumbTrader.Views;

public partial class PerformancePairPanel : UserControl
{
    private sealed record Pilot(Guid Id, string Label);
    private ResearchStore? _store;
    private StrategyOperationsService? _operations;
    private TimeProvider _clock = TimeProvider.System;
    private bool _loading;
    private int _request;
    private PairComparison? _report;

    public PerformancePairPanel() => InitializeComponent();

    internal void Initialize(ResearchStore store, StrategyOperationsService operations, TimeProvider clock)
    { _store = store; _operations = operations; _clock = clock; }

    private async void Panel_Loaded(object sender, RoutedEventArgs e)
    {
        if (_store is null && App.ServiceProvider is { } services)
            Initialize(services.GetRequiredService<ResearchStore>(), services.GetRequiredService<StrategyOperationsService>(), services.GetRequiredService<TimeProvider>());
        var today = DailyResearchMemory.KoreaDay(_clock.GetUtcNow()).ToDateTime(TimeOnly.MinValue);
        EndDate.SelectedDate ??= today.AddDays(30);
        CostDay.SelectedDate ??= today;
        await ReloadAsync();
    }

    private async Task ReloadAsync(Guid? preferred = null)
    {
        if (_store is null || _loading) return;
        _loading = true;
        try
        {
            var chosen = preferred ?? (Experiments.SelectedItem as PaperPair)?.Id;
            var pilot = (Pilots.SelectedItem as Pilot)?.Id;
            var (pilots, pairs) = await Task.Run(() => (_store.QualifiedPairPilots().Select(r =>
                new Pilot(r.Definition.ValidationId, $"{r.Definition.Target.Instrument.Symbol} · {r.Definition.Target.Interval} · {r.Definition.SourceHash[..8]}")).ToArray(), _store.Pairs()));
            Pilots.ItemsSource = pilots;
            Pilots.SelectedItem = pilots.FirstOrDefault(p => p.Id == pilot) ?? pilots.FirstOrDefault();
            PilotHint.Text = pilots.Length == 0 ? "그림자 운용에서 24시간·완성봉 10개·신호 2개 이상과 전부 일치를 확인하면 여기에서 판본을 선택할 수 있습니다." : "";
            Experiments.ItemsSource = pairs;
            Experiments.SelectedItem = pairs.FirstOrDefault(p => p.Id == chosen) ?? pairs.FirstOrDefault();
        }
        catch (Exception ex) { Status.Text = ex.Message; return; }
        finally { _loading = false; }
        await ShowReportAsync();
    }

    private async Task ShowReportAsync()
    {
        var request = ++_request;
        Results.Visibility = Visibility.Collapsed;
        StopButton.IsEnabled = false;
        if (Experiments.SelectedItem is not PaperPair pair || _store is null)
        { Status.Text = "아직 비교 실험이 없습니다. 검증 판본과 종료일을 선택해 첫 실험을 시작하세요."; return; }
        try
        {
            var report = await Task.Run(() => _store.PairReport(pair.Id, _clock.GetUtcNow()));
            if (request != _request) return;
            _report = report;
            StopButton.IsEnabled = pair.State is "waiting" or "running";
            Status.Text = pair.State switch { "waiting" => "동시 운용 12개 중 두 자리가 확보되면 양쪽 계정을 함께 시작합니다.",
                "stopping" => "신규 진입이 종료됐습니다. 보유 포지션의 청산을 기다립니다.",
                _ when report.Opportunities.Length == 0 => "아직 관측된 원신호가 없습니다.", _ => "" };
            Results.Visibility = Visibility.Visible;
            var currency = pair.A.Target.Instrument.Currency;
            Definition.Text = $"실험 {pair.Id:D}   ·   {pair.A.StartedAtUtc.ToLocalTime():yyyy.MM.dd HH:mm} – {pair.A.Pair!.ThroughUtc.ToLocalTime():yyyy.MM.dd HH:mm}\n" +
                $"{pair.A.Target.InstrumentId} / {pair.A.Target.Interval}   ·   {pair.PriceSource}   ·   초기 자본 {pair.A.Policy.Capital:N2} {currency}   ·   최대 수량 {pair.A.Policy.MaxQuantity}\n" +
                $"검증 {pair.ValidationPolicy}   ·   모의 체결 {pair.PaperPolicy}   ·   수수료 {pair.A.Policy.Costs.Commission:N2} + {pair.A.Policy.Costs.CommissionRate:P3}   ·   슬리피지 {pair.A.Policy.Costs.SlippageTicks:N2}틱   ·   매도세 {pair.A.Policy.Costs.SellTaxRate:P3}\n" +
                $"전략 {pair.A.SourceHash}   ·   데이터 {pair.DatasetHash}\n계정 {pair.A.Account}  /  {pair.B.Account}";
            ANav.Text = $"{report.A.Equity:N2} {currency}"; BNav.Text = $"{report.B.Equity:N2} {currency}";
            AMetrics.Text = Metrics(report.A, report.Opportunities.Length); BMetrics.Text = Metrics(report.B, report.Opportunities.Length);
            Attribution.Text = $"피한 손실  {report.AvoidedLoss:N2}     놓친 이익  {report.MissedProfit:N2}     공통 체결 지연 비용  {report.DelayCost:N2} {currency}";
            Counts.Text = $"원신호 {report.Opportunities.Length}건   ·   " + string.Join("   ·   ", new[] { "양쪽 체결", "A만 체결", "B만 체결", "양쪽 미체결" }
                .Select(g => $"{g} {report.Opportunities.Count(o => o.Group == g)}")) +
                $"   ·   AI 허용 {report.B.Approved} / 거절 {report.B.Denied} / 만료 {report.B.Expired} / 결측 {report.B.Missing}";
            SignalGrid.ItemsSource = report.Opportunities.Reverse().Select(o => new { Time = o.ConfirmedUtc.ToLocalTime().ToString("MM.dd HH:mm:ss"),
                o.Action, o.Group, o.A, o.B, ANet = Number(o.ANet), BNet = Number(o.BNet), Delay = Number(o.DelaySeconds),
                Cost = Number(o.DelayCost), o.OriginId, o.DecisionId }).ToArray();
            if (SignalGrid.Items.Count > 0) SignalGrid.SelectedIndex = 0;
            DayGrid.ItemsSource = report.Days.Reverse();
            AiTotal.Text = $"확인된 비용 {report.Days.Sum(d => d.AiCost ?? 0):N2} {currency} 차감 · 미집계 {report.UnpricedDays}일. 해당 날짜에 실제 발생한 비용을 계정 통화로 입력하세요.";
            CurveDates.Text = report.Days.Length > 0 ? $"{report.Days[0].Day:yyyy.MM.dd}   —   {report.Days[^1].Day:yyyy.MM.dd}  (KST)" : "";
            DrawCurve();
        }
        catch (Exception ex) { if (request == _request) Status.Text = ex.Message; }
    }

    private static string Number(double? v) => v?.ToString("N2") ?? "—";
    private static string Metrics(PairArmMetrics m, int signals) =>
        $"수익률 {m.Return:P2}  ·  최대낙폭 {m.Drawdown:P2}\n최악 일손익 {m.WorstDay:N2}  ·  노출 {m.Exposure:N2}\n" +
        $"청산 {m.Completed}건  ·  승률 {(m.Completed == 0 ? "—" : ((double)m.Wins / m.Completed).ToString("P1"))}  ·  기대손익 {Number(m.Expectancy)}\n" +
        $"거래비용 {m.TransactionCosts:N2}  ·  미실현 {m.Unrealized:N2}\n" +
        $"진입 체결 {m.FilledOrigins}/{signals}  ·  부분 체결 주문 {m.PartialOrders}/{m.FilledOrders}  ·  단위당 불리분 {Number(m.Slippage)}";

    private void DrawCurve()
    {
        if (CurveA is null || CurveB is null || Axis is null) return;
        if (_report is not { Days.Length: > 0 } r) { CurveA.Points = new(); CurveB.Points = new(); Axis.Text = ""; return; }
        var a = r.Days.Select(d => d.EquityA).Prepend(r.Pair.A.Policy.Capital).ToArray();
        var b = r.Days.Select(d => d.EquityB).Prepend(r.Pair.B.Policy.Capital).ToArray();
        var min = Math.Min(a.Min(), b.Min()); var max = Math.Max(a.Max(), b.Max());
        var w = Math.Max(1, Curve.ActualWidth - 4); var h = Math.Max(1, Curve.ActualHeight - 16);
        PointCollection Line(double[] values) => new(values.Select((value, index) =>
            new Point(2 + w * index / (values.Length - 1), max == min ? h / 2 : 8 + h * (max - value) / (max - min))));
        CurveA.Points = Line(a); CurveB.Points = Line(b); Axis.Text = $"{min:N2} – {max:N2}";
    }

    private async void Create_Click(object sender, RoutedEventArgs e)
    {
        if (_operations is null || Pilots.SelectedItem is not Pilot pilot || EndDate.SelectedDate is not { } date)
        { Status.Text = "검증 판본과 종료일을 선택하세요."; return; }
        var button = (Button)sender; button.IsEnabled = false;
        try { var end = DailyResearchMemory.Start(DateOnly.FromDateTime(date).AddDays(1));
            var pair = await Task.Run(() => _operations.StartPair(pilot.Id, end, Guid.NewGuid())); await ReloadAsync(pair.Id); }
        catch (Exception ex) { Status.Text = ex.Message; }
        finally { button.IsEnabled = true; }
    }
    private async void Stop_Click(object sender, RoutedEventArgs e)
    {
        if (_store is null || Experiments.SelectedItem is not PaperPair pair) return;
        try { await Task.Run(() => _store.StopPair(pair.Id, _clock.GetUtcNow())); await ReloadAsync(pair.Id); }
        catch (Exception ex) { Status.Text = ex.Message; }
    }
    private async void Cost_Click(object sender, RoutedEventArgs e)
    {
        if (_store is null || Experiments.SelectedItem is not PaperPair pair || CostDay.SelectedDate is not { } date) return;
        var text = CostAmount.Text.Trim();
        if (text.Length > 0 && !double.TryParse(text, NumberStyles.Number, CultureInfo.CurrentCulture, out _))
        { Status.Text = "일별 비용을 숫자로 입력하세요."; return; }
        double? value = text.Length == 0 ? null : double.Parse(text, NumberStyles.Number, CultureInfo.CurrentCulture);
        try { await Task.Run(() => _store.SavePairCost(pair.Id, DateOnly.FromDateTime(date), value, _clock.GetUtcNow())); await ShowReportAsync(); }
        catch (Exception ex) { Status.Text = ex.Message; }
    }
    private async void Pair_Changed(object sender, SelectionChangedEventArgs e) { if (!_loading) await ShowReportAsync(); }
    private void Signal_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (DetailGrid is null) return;
        var opportunity = SignalGrid.SelectedValue is Guid id ? _report?.Opportunities.FirstOrDefault(o => o.OriginId == id) : null;
        if (opportunity is null) { DetailGrid.ItemsSource = null; return; }
        var rows = opportunity.EventsA.Select(v => (Arm: "A", Event: v)).Concat(opportunity.EventsB.Select(v => (Arm: "B", Event: v)));
        DetailGrid.ItemsSource = rows.OrderBy(r => r.Event.AtUtc).ThenBy(r => r.Arm).Select(r => new {
            r.Arm, Time = r.Event.AtUtc.ToLocalTime().ToString("MM.dd HH:mm:ss.fff"), State = r.Event.Status switch {
                "confirmed" => "원신호 확정", "queued" => "주문 대기", "filled" => "전량 체결", "partial" => "부분 체결",
                "ai_preapproved" => "사전 허용", "ai_delayed" => "지연 허용", "ai_denied" => "진입 거절",
                "ai_waiting" => "판단 대기", "ai_missing" => "응답 없음", "ai_wait_expired" or "ai_expired" => "판단 만료",
                "unavailable" => "진입 제약", "portfolio_rejected" => "포트폴리오 한도 거절", "portfolio_reduced" => "포트폴리오 한도 축소",
                "protective_cancel" => "보호 청산 전 잔량 취소", var status => status }, r.Event.Action, r.Event.Quantity, Price = Number(r.Event.Price),
            Cost = Number(r.Event.Cost), Net = Number(r.Event.Realized), Holding = r.Event.PositionAfter, Decision = r.Event.DecisionId }).ToArray();
    }
    private async void Refresh_Click(object sender, RoutedEventArgs e) => await ReloadAsync();
    private void Curve_Changed(object sender, SizeChangedEventArgs e) => DrawCurve();
}
