using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using DumbTrader.Models;
using DumbTrader.Services;
using Microsoft.Extensions.DependencyInjection;

namespace DumbTrader.Views;

public partial class StrategyEvolutionView : UserControl
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    public static readonly DependencyProperty InstrumentProperty = DependencyProperty.Register(
        nameof(Instrument), typeof(StrategyInstrument), typeof(StrategyEvolutionView),
        new PropertyMetadata(null, (view, _) => ((StrategyEvolutionView)view).InstrumentChanged()));

    private static IServiceProvider Services => App.ServiceProvider
        ?? throw new InvalidOperationException("앱의 전략 서비스를 사용할 수 없습니다.");
    private static StrategyCandidateRepository Repository => Services.GetRequiredService<StrategyCandidateRepository>();
    private static StrategyEvolutionCoordinator Coordinator => Services.GetRequiredService<StrategyEvolutionCoordinator>();
    private static PaperTradingService Paper => Services.GetRequiredService<PaperTradingService>();
    private static StrategyEvolutionRuntime Runtime => Services.GetRequiredService<StrategyEvolutionRuntime>();
    private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromSeconds(5) };
    private CancellationTokenSource? _run;
    private bool _updating;

    public StrategyInstrument? Instrument
    {
        get => (StrategyInstrument?)GetValue(InstrumentProperty);
        set => SetValue(InstrumentProperty, value);
    }

    private StrategyCandidate? Selected => Candidates.SelectedItem as StrategyCandidate;

    public StrategyEvolutionView()
    {
        InitializeComponent();
        StartDate.SelectedDate = DateTime.Today.AddYears(-1);
        _refresh.Tick += (_, _) => RunUi(() => Refresh());
        Loaded += (_, _) => RunUi(RefreshInstrument);
        Unloaded += (_, _) => _refresh.Stop();
    }

    internal void CancelGeneration() => _run?.Cancel();

    private void InstrumentChanged()
    {
        if (!IsLoaded) return;
        if (_run is null) Status.Text = string.Empty;
        RunUi(RefreshInstrument);
    }

    private void RefreshInstrument()
    {
        _refresh.Stop();
        var instrument = Instrument;
        GenerationControls.IsEnabled = CandidateTabs.IsEnabled = instrument is not null;
        if (instrument is null)
        {
            InstrumentTitle.Text = "왼쪽에서 해외선물 계약을 선택하세요.";
            Candidates.ItemsSource = null;
            Report.Clear();
            return;
        }

        InstrumentTitle.Text = $"{instrument.Symbol} · {instrument.Currency} · {(instrument.Market == "Stock" ? "주식" : "해외선물")} 신호 전용";
        if (Interval.ItemsSource is null)
        {
            SettingsEditor.Text = JsonSerializer.Serialize(Repository.LoadOptions(), Json);
            OFutureSimulationPeriodOption[] periods = instrument.Market == "Stock"
                ? [new("일봉", 0)] : [new("일봉", 0), new("1분봉", 1), new("10분봉", 10)];
            Interval.ItemsSource = periods;
            Interval.SelectedIndex = 0;
        }
        _refresh.Start();
        Refresh();
    }

    private async void Generate_Click(object sender, RoutedEventArgs e)
    {
        if (_run is not null || Instrument is not { } instrument
            || Interval.SelectedItem is not OFutureSimulationPeriodOption interval || StartDate.SelectedDate is not { } start) return;
        using var cancel = new CancellationTokenSource();
        _run = cancel;
        Generate.IsEnabled = false;
        CancelRun.IsEnabled = true;
        Status.Text = $"{instrument.Symbol} · Codex 후보 생성 및 검증 중";
        try
        {
            var result = await Coordinator.RunAsync(instrument, interval.IntervalMinutes, start, cancellationToken: cancel.Token);
            if (IsLoaded) Refresh(Instrument?.Symbol == instrument.Symbol ? result?.Id : null);
            var outcome = result is null ? "후보 생성 작업 없음" : $"작업 완료 · {CandidateStatusLabelConverter.Label(result.Status)}";
            Status.Text = $"{instrument.Symbol} · {outcome}";
        }
        catch (OperationCanceledException) { Status.Text = "작업 취소됨"; }
        catch (Exception ex) { Status.Text = ex.Message; }
        finally
        {
            _run = null;
            Generate.IsEnabled = true;
            CancelRun.IsEnabled = false;
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => _run?.Cancel();
    private void Refresh_Click(object sender, RoutedEventArgs e) => RunUi(() => Refresh());
    private void Candidate_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_updating) RunUi(ShowReport);
    }
    private void StartPaper_Click(object sender, RoutedEventArgs e)
    {
        if (Selected?.IsNonRecommendedStockCandidate() == true
            && MessageBox.Show(Window.GetWindow(this), "과거 데이터 평가 기준을 충족하지 못한 후보입니다. 실시간 시세로 모의 운용을 시작하시겠습니까?",
                "비추천 후보 모의 운용", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        ApplySelected(id => Runtime.StartPaper(id));
    }
    private void StopPaper_Click(object sender, RoutedEventArgs e) => RunUi(() =>
    {
        if (Instrument is not { } instrument) return;
        Paper.Stop(instrument.Market, instrument.Symbol);
        Refresh();
    });
    private void Reject_Click(object sender, RoutedEventArgs e) => ApplySelected(id =>
    {
        var selected = Repository.Get(id);
        if (Paper.Current(selected.Market, selected.Symbol) is { } current && selected.Paper?.SessionId == current.SessionId)
            Paper.Stop(selected.Market, selected.Symbol);
        Coordinator.Reject(id);
    });

    private void Approve_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not null && MessageBox.Show(Window.GetWindow(this), "모의 운용 결과와 전략 변경을 확인하고 이 신호 버전을 승인하시겠습니까?",
            "후보 승인", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            ApplySelected(id => Paper.Approve(id));
    }

    private void Activate_Click(object sender, RoutedEventArgs e) => ApplySelected(id => Paper.Activate(id, rollback: false));
    private void Rollback_Click(object sender, RoutedEventArgs e) => ApplySelected(id => Paper.Activate(id, rollback: true));

    private void ApplySelected(Action<Guid> action) => RunUi(() =>
    {
        if (Selected is not { } candidate || Instrument is not { } instrument || candidate.Market != instrument.Market
            || !string.Equals(candidate.Symbol, instrument.Symbol, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("현재 계약의 후보를 선택하세요.");
        action(candidate.Id);
        Refresh(candidate.Id);
    });

    private void SaveSettings_Click(object sender, RoutedEventArgs e) => RunUi(() => SaveSettings(ReadSettings()));

    private void SetSchedule_Click(object sender, RoutedEventArgs e) => RunUi(() =>
    {
        if (Instrument is not { } instrument) return;
        if (Interval.SelectedItem is not OFutureSimulationPeriodOption interval || StartDate.SelectedDate is not { } start)
            throw new InvalidOperationException("봉 주기와 시작일을 선택하세요.");
        SaveSettings(ReadSettings() with
        {
            ScheduleEnabled = true,
            ScheduledTarget = new(instrument, interval.IntervalMinutes, Math.Max(1, (DateTime.Today - start.Date).Days))
        });
    });

    private StrategyEvolutionOptions ReadSettings()
        => JsonSerializer.Deserialize<StrategyEvolutionOptions>(SettingsEditor.Text)
            ?? throw new InvalidOperationException("실행 설정을 입력하세요.");

    private void SaveSettings(StrategyEvolutionOptions settings)
    {
        Repository.SaveOptions(settings);
        SettingsEditor.Text = JsonSerializer.Serialize(settings, Json);
        Status.Text = "실행 설정 저장됨";
    }

    private void Refresh(Guid? id = null)
    {
        if (Instrument is not { } instrument) return;
        id ??= Selected?.Id;
        var candidates = Repository.List(instrument.Market, instrument.Symbol);
        _updating = true;
        try
        {
            Candidates.ItemsSource = candidates;
            Candidates.SelectedItem = candidates.FirstOrDefault(item => item.Id == id) ?? candidates.FirstOrDefault();
        }
        finally { _updating = false; }
        ShowReport();
    }

    private void ShowReport()
    {
        if (Instrument is not { } instrument) return;
        var repository = Repository;
        StartPaper.IsEnabled = Selected?.CanStartPaper() == true;
        var output = new StringBuilder();
        var champion = repository.Active(instrument.Market, instrument.Symbol);
        output.AppendLine(champion is null ? "활성 버전 없음 · 평가 기준은 내장 이동평균 전략" : $"활성 버전 {champion.Id}");
        if (Runtime.Latest(instrument) is { } live && (live.CandidateId == champion?.Id || live.Error is not null))
            output.AppendLine($"최근 실시간 신호 {live.QuoteUtc.ToLocalTime():g} · {live.Signal?.Action.ToString() ?? live.Error} · {live.CandidateId}");
        if (Selected is { } selected)
        {
            output.AppendLine().AppendLine($"{selected.Id} · {CandidateStatusLabelConverter.Label(selected.Status)}");
            output.AppendLine(selected.Summary);
            if (selected.IsNonRecommendedStockCandidate())
                output.AppendLine("과거 데이터 평가에서 비추천된 주식 후보입니다. 모의 운용 시작을 눌러 실시간 시세로 검증할 수 있습니다.");
            if (selected.Status == CandidateStatus.Preview)
                output.AppendLine("후보 식만 확인할 수 있습니다. 검증에 필요한 봉을 확보한 뒤 후보를 다시 생성하세요.");
            if (selected.FailureReason is { } failed) output.AppendLine(failed);
            var promptPath = Path.Combine(repository.DirectoryFor(selected.Id), "prompt-v1.txt");
            if (File.Exists(promptPath)) output.AppendLine($"생성 프롬프트 파일  {promptPath}");
            if (selected.CodeHash is not null)
            {
                var snapshot = repository.ReadSnapshot(selected.Id);
                var costs = instrument.Market == "Stock" ? snapshot.Options.StockCosts : snapshot.Options.Costs;
                output.AppendLine($"비용 모델 v1 · 편도 수수료 {costs.Commission:N2} + {costs.CommissionRate:P2} · 매도세 {costs.SellTaxRate:P2} · 슬리피지 {costs.SlippageTicks:N2}틱");
                output.AppendLine($"초기 자본 {snapshot.Options.CapitalFor(snapshot.Instrument):N2} · 최대 수량 {snapshot.Options.MaxQuantity} · 기준 낙폭 {snapshot.Options.MaxDrawdown:P1} · 구간별 최소 거래 {snapshot.Options.MinTradesPerWindow}");
                output.AppendLine("종가 신호 → 다음 봉 시가 · 미청산은 마지막 가격으로 평가");
                output.AppendLine($"비교 식  {snapshot.ChampionCode}");
                output.AppendLine($"후보 파일  {repository.CodePath(selected)}");
                try { output.AppendLine($"후보 식  {repository.ReadCode(selected)}"); }
                catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    output.AppendLine("저장된 위치에서 후보 파일을 찾을 수 없습니다.");
                }
                output.AppendLine($"SHA-256  {selected.CodeHash}");
            }
            if (selected.Evaluation is { } evaluation)
                foreach (var window in evaluation.Windows)
                {
                    output.AppendLine().AppendLine($"{window.Name} · {window.From:g} ~ {window.Through:g} · {window.Bars}봉 · {window.Regime}");
                    output.AppendLine($"후보  {Metrics(window.Candidate)}");
                    output.AppendLine($"기준  {Metrics(window.Champion)}");
                    output.AppendLine($"비용 2배 순손익 {window.DoubleCostProfit:N2}");
                }
            var running = Paper.Current(instrument.Market, instrument.Symbol);
            var paper = selected.Paper is { } saved && running?.SessionId == saved.SessionId
                ? running : repository.LatestPaperReport(selected);
            if (paper is not null)
            {
                output.AppendLine().AppendLine($"모의 운용 · 시작 {paper.StartedAtUtc.ToLocalTime():g} · {paper.Samples}봉 · 신호 차이 {paper.SignalDifferences} · 지연 {paper.LatencyMilliseconds}ms");
                output.AppendLine($"후보  {Metrics(paper.Candidate)}");
                output.AppendLine($"기준  {Metrics(paper.Champion)}");
                output.AppendLine(paper.StopReason ?? (running?.SessionId != paper.SessionId ? "세션 종료 또는 앱 재시작" : "시세 수신 중"));
            }
            output.AppendLine().AppendLine("감사 이력");
            foreach (var audit in selected.Audit)
                output.AppendLine($"{audit.AtUtc.ToLocalTime():g} · {CandidateStatusLabelConverter.Label(audit.Status)} · {audit.Reason}");
            output.AppendLine().AppendLine($"기록 폴더  {repository.DirectoryFor(selected.Id)}");
        }
        var next = output.ToString();
        if (Report.Text != next)
        {
            var offset = Report.VerticalOffset;
            Report.Text = next;
            Report.ScrollToVerticalOffset(offset);
        }
    }

    private static string Metrics(StrategyMetrics metrics) =>
        $"비용 전 {metrics.GrossProfit:N2} · 순손익 {metrics.NetProfit:N2} ({metrics.Return:P2}) · 비용 {metrics.TotalCosts:N2} · 낙폭 {metrics.MaxDrawdown:P2} · 회복 {metrics.RecoveryBars}봉 · 위험조정 {metrics.RiskAdjustedReturn:N3} · 거래 {metrics.Trades} · 평균 {metrics.AverageTrade:N2} · 최대 거래 손실 {metrics.WorstTrade:N2} · {(metrics.HasPosition ? "보유 중" : "FLAT")}";

    private void RunUi(Action action)
    {
        try { action(); }
        catch (Exception ex) { Status.Text = ex.Message; }
    }
}

public sealed class CandidateStatusLabelConverter : IValueConverter
{
    internal static string Label(CandidateStatus status) =>
        status == CandidateStatus.Rejected ? "비추천" : status.ToString();

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is CandidateStatus status ? Label(status) : DependencyProperty.UnsetValue;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
