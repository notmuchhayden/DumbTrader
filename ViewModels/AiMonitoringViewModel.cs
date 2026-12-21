using System.Windows.Input;
using DumbTrader.Core;
using DumbTrader.Services;

namespace DumbTrader.ViewModels;

internal sealed record MonitoringEvent(DateTimeOffset At, string Market, string Target, string Kind,
    string Text, MonitoringDecision? Decision = null)
{
    public string Time => $"{TimeZoneInfo.ConvertTime(At, MarketTime.Seoul):MM/dd HH:mm:ss}";
    public string Label => Market == "Stock" ? "국내주식" : "해외선물";
}

// Only the active view owns subscriptions. Selections survive navigation, and replay
// uses a separate board so it cannot overwrite the live instrument or panel choices.
internal sealed class AiMonitoringViewModel : ViewModelBase
{
    private readonly MarketSupervisor _supervisor;
    private readonly MonitoringData _data;
    private readonly SupervisorStore _store;
    private readonly XingTrQuerySchedulerService? _scheduler;
    internal string CapacityText => _scheduler?.CapacityText ?? "";
    private readonly TimeProvider _clock;
    private readonly CodexUsageStore? _usage;
    private DateTimeOffset _nextUsage;
    private Task? _usageRefresh;
    private CodexUsageDay _today = new(0, 0, default, 0);
    public CodexUsageDay Today => _today;
    public string UsageStatus => _usageError ? "통계 읽기 실패" :
        _today.Calls == 0 ? "아직 호출 없음" :
        _today.Missing == 0 ? $"호출 {_today.Calls:N0}회" : $"호출 {_today.Calls:N0}회 · 미보고 {_today.Missing:N0}회";
    private bool _usageError;
    private CancellationTokenSource? _active;
    private long _version = -1;
    private MonitoringMarket? _detail;
    private MonitoringEvent[] _events = [];
    private string _header = "", _notice = "", _comparison = "";
    private SupervisorInstrument[] _catalog = [];
    private readonly Dictionary<string, string> _stockNames = new(StringComparer.Ordinal);

    internal string DisplayStocks(string text) => System.Text.RegularExpressions.Regex.Replace(
        text, @"Stock/[A-Za-z0-9_-]+/[A-Za-z0-9]+", match => _stockNames.GetValueOrDefault(match.Value, match.Value));
    private bool _refreshing;
    private readonly MonitoringMarket _stockPreview, _futurePreview;
    private bool _autoRoll, _marketTabSelected = true;
    private DateTimeOffset _nextIndices;
    private Task? _indices;
    private DateTimeOffset? _nextRoll;
    private IReadOnlyList<SupervisorCandidate>? _lastCandidates;
    private string _overviewHeading = "두 시장의 최근 판단";

    public AiMonitoringViewModel(MarketSupervisor supervisor, MonitoringData data, TimeProvider clock, SupervisorStore store,
        XingTrQuerySchedulerService? scheduler = null, StrategyCandidateRepository? repository = null)
    {
        _supervisor = supervisor;
        _data = data;
        _store = store;
        _scheduler = scheduler;
        _usage = repository?.CodexUsage;
        _clock = clock;
        Stock = new("Stock", supervisor.Monitoring, data, Refresh);
        Future = new("OFuture", supervisor.Monitoring, data, Refresh);
        _stockPreview = new("Stock", supervisor.Monitoring, data, Refresh, preview: true);
        _futurePreview = new("OFuture", supervisor.Monitoring, data, Refresh, preview: true);
        Navigate = new RelayCommand(x => Show(x is MonitoringMarket card ? card.Market : x as string));
        PinCurrent = new RelayCommand(_ =>
        {
            if (Detail is not { IsPreview: true } preview) return;
            (preview.IsFuture ? Future : Stock).OpenPreview(preview);
            AutoRoll = false;
        });
        ReturnLive = new RelayCommand(_ => Show(Detail?.Market));
    }

    public MonitoringMarket Stock { get; }
    internal DateTimeOffset TradeNow => TimeZoneInfo.ConvertTime(_clock.GetUtcNow(), MarketTime.Seoul);
    internal (SupervisorAccount[] Accounts,long Version) ScalpScope => _supervisor.ScalpScope;
    internal Task<ScalpMonitorRow[]> ScalpRowsAsync(SupervisorAccount[] accounts) =>
        Task.Run(() => _store.ReadScalps(accounts).Select(t=>new ScalpMonitorRow(t)).ToArray());
    internal TradeOrderRow[] ReadTradeOrders(SupervisorAccount[] accounts) => _store.ReadTradeOrders(accounts);

    public string DataDiagnostics => _data.Diagnostics + "\n" + _supervisor.RealtimeDiagnostics;
    internal async Task<string> DataReportAsync() =>
        await _data.ReportAsync(_active?.Token ?? CancellationToken.None) + "\n\n" +
        await Task.Run(_supervisor.RealtimeReport, _active?.Token ?? CancellationToken.None);
    public MonitoringMarket Future { get; }
    public MonitoringMarket OverviewStock => _nextRoll.HasValue && _stockPreview.Item != null ? _stockPreview : Stock;
    public MonitoringMarket OverviewFuture => _nextRoll.HasValue && _futurePreview.Item != null ? _futurePreview : Future;
    public string OverviewHeading { get => _overviewHeading; private set => SetProperty(ref _overviewHeading, value); }
    public bool AutoRoll
    {
        get => _autoRoll;
        set { if (SetProperty(ref _autoRoll, value)) Refresh(); }
    }
    // Keep the navigation target separate from the rotating board. Replay always owns its frame.
    public MonitoringMarket? Detail => _detail == Stock ? OverviewStock : _detail == Future ? OverviewFuture : _detail;
    public bool CanRoll => !IsReplay;
    public bool IsOverview => Detail is null;
    public bool StockOpen => Detail?.Market == "Stock";
    public bool FutureOpen => Detail?.Market == "OFuture";
    public bool IsReplay => Detail?.Frozen == true;
    public string Comparison { get => _comparison; private set => SetProperty(ref _comparison, value); }
    public string Header { get => _header; private set => SetProperty(ref _header, value); }
    public string Notice { get => _notice; private set => SetProperty(ref _notice, value); }
    public MonitoringEvent[] Events { get => _events; private set => SetProperty(ref _events, value); }
    public ICommand Navigate { get; }
    public ICommand PinCurrent { get; }
    public ICommand ReturnLive { get; }

    public sealed record CatalogRow(string Id, string Label, string Regime, string Trigger, string File,
        string Markets, string Directions, string EntryRule, string ExitRule, string BestFor, string AvoidWhen);

    public CatalogRow[] Strategies => _supervisor.Strategies.Select(row => new CatalogRow(
        row.Id,
        row.Label,
        row.Regime,
        row.Trigger == "Realtime" ? "실시간" : $"{row.IntervalMinutes}분봉",
        row.File,
        string.Join(", ", row.Markets.Select(market => market == "Stock" ? "국내주식" : "해외선물")),
        string.Join(", ", row.Directions),
        row.EntryRule ?? "—",
        row.ExitRule ?? "—",
        row.BestFor ?? "—",
        row.AvoidWhen ?? "—"
    )).ToArray();

    private string Mode => !_supervisor.AnalysisEnabled ? "AI 분석 중지" : _supervisor.Automatic ? "AI 자동매매 중" : "AI 분석 중 · 주문 전송 안 함";

    internal (string Mode, string Pipeline, string Message) OperationStatus()
    {
        var summary = _supervisor.GetPipelineSummary();
        var nextText = summary.NextAnalysisUtc is { } next
            ? $"다음 정기 분석 {TimeZoneInfo.ConvertTime(next, MarketTime.Seoul):HH:mm:ss}"
            : "정기 분석 대기";
        var killText = summary.KillSwitchActive ? "  |  ⚠ 일일 손실 한도 도달(신규 진입 차단)" : "";
        var pipeline =
            $"스캔 {summary.ScannedCandidates}건 → 유동성 통과 {summary.TradableCandidates}건 → " +
            $"AI 선정 {summary.PlannedInstruments}건 → 전략 배정 {summary.AssignedStrategies}건  |  " +
            $"보유 {summary.OpenPositions}건 · 미체결 {summary.PendingOrders}건  |  {nextText}{killText}";

        return (Mode, pipeline, _supervisor.Message);
    }

    internal string ResearchStatus()
    {
        var now = _clock.GetUtcNow();
        var items = _supervisor.Accounts.SelectMany(account =>
            _store.ResearchStatus(account.Key, now).Concat(_store.LabStatus(account.Key))).ToArray();
        return items.Length == 0 ? "재확인 조건 및 조사 결과 대기" : DisplayStocks(string.Join("\n", items));
    }

    internal string ShadowStatus()
    {
        var results = _supervisor.Accounts.SelectMany(account =>
            _store.ShadowSummary(account.Key).Concat(_store.OpportunityStatus(account.Key))).ToArray();
        var bars = _supervisor.BarChecks;
        return (results.Length == 0 ? "선택한 계좌의 비교 신호를 기다리는 중입니다." : DisplayStocks(string.Join("\n\n", results))) +
            $"\n\n이번 실행의 서버 봉 대조 {bars.Checked}건 · OHLCV 수정 {bars.Corrected}건";
    }

    internal (long Version, AiReasoningSessionLog[] Sessions) ReasoningLogs() => _supervisor.GetReasoningLogsSnapshot();
    internal void ClearReasoningLogs() => _supervisor.ClearReasoningLogs();

    internal async Task ActivateAsync()
    {
        if (_active != null) return;
        _active = new();
        _nextUsage = default;
        var token = _active.Token;
        _version = -1;
        Notice = "";
        Refresh();
        try
        {
            var items = await Task.Run(() => _data.CatalogAsync(token), token);
            if (token.IsCancellationRequested) return;
            _catalog = items;
            _version = -1;
            Refresh();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning("Monitoring catalog: {0}", ex.GetType().Name);
            if (!token.IsCancellationRequested) Notice = "종목 마스터 조회 지연 · 발표 이력 기준";
        }
    }

    private async Task RefreshUsageAsync(CodexUsageStore store, DateTimeOffset now, CancellationToken token)
    {
        try
        {
            var snapshot = await Task.Run(() => store.Read(now), token);
            if (token.IsCancellationRequested || (!_usageError && snapshot == _today)) return;
            _usageError = false;
            _today = snapshot;
            OnPropertyChanged(nameof(Today));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning("Codex 사용량 조회 실패 · {0}", ex.GetType().Name);
            _usageError = true;
        }
        OnPropertyChanged(nameof(UsageStatus));
    }

    private async Task RefreshIndicesAsync(SupervisorInstrument[] items,int minutes,CancellationToken token)
    {
        try
        {
            await Task.Run(()=>_data.CollectIndicesAsync(items,minutes,token),token);
            if (!token.IsCancellationRequested && !IsReplay && OverviewStock.Minutes==minutes)
                OverviewStock.RefreshHistory(_clock.GetUtcNow());
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("시장 지수 수집 실패 {0}",ex.GetType().Name); }
    }

    internal void Deactivate()
    {
        _active?.Cancel();
        _active?.Dispose();
        _active = null;
        StopRotation();
        Stock.Stop();
        Future.Stop();
        _data.Tape.Sync([]);
    }

    internal void Show(string? market)
    {
        _detail = market switch { "Stock" => Stock, "OFuture" => Future, _ => null };
        PageChanged();
    }

    internal void Freeze(MonitoringDecision decision)
    {
        var board = new MonitoringMarket(decision.Market, _supervisor.Monitoring, _data, Refresh);
        board.Freeze(decision, MonitoringData.Replay(decision, _supervisor.Monitoring.Snapshot(decision.DecisionId)),
            decision.Market == "Stock" ? Stock : Future);
        _detail = board;
        PageChanged();
    }

    private void PageChanged()
    {
        OnPropertyChanged(nameof(Detail));
        OnPropertyChanged(nameof(IsOverview));
        OnPropertyChanged(nameof(StockOpen));
        OnPropertyChanged(nameof(FutureOpen));
        OnPropertyChanged(nameof(IsReplay));
        OnPropertyChanged(nameof(CanRoll));
        Refresh();
    }

    internal void Refresh(bool marketTabSelected)
    {
        _marketTabSelected = marketTabSelected;
        Refresh();
    }

    private void StopRotation()
    {
        if (!_nextRoll.HasValue) return;
        var previous = Detail;
        _stockPreview.Stop();
        _futurePreview.Stop();
        _nextRoll = null;
        _lastCandidates = null;
        OverviewHeading = "두 시장의 최근 판단";
        NotifyRotation(previous);
    }

    private void NotifyRotation(MonitoringMarket? previous)
    {
        if (Detail != previous) OnPropertyChanged(nameof(Detail));
        OnPropertyChanged(nameof(OverviewStock));
        OnPropertyChanged(nameof(OverviewFuture));
    }

    private void UpdateRotation(DateTimeOffset now, bool historyChanged)
    {
        if (!AutoRoll || IsReplay || !_marketTabSelected)
        {
            StopRotation();
            return;
        }

        var scan = _supervisor.LatestScan;
        var start = !_nextRoll.HasValue;
        var advance = now >= _nextRoll;
        if (!start && !advance && !historyChanged && ReferenceEquals(_lastCandidates, scan?.Candidates)) return;
        var previous = Detail;
        var stock = _stockPreview.RotateFrom(Stock, scan, now, start, advance);
        var future = _futurePreview.RotateFrom(Future, scan, now, start, advance);
        _lastCandidates = scan?.Candidates;
        if (start || advance) _nextRoll = now.AddSeconds(5);
        OverviewHeading = $"{stock}    ·    {future}";
        NotifyRotation(previous);
    }

    internal void Refresh()
    {
        if (_active == null || _refreshing) return;
        _refreshing = true;
        try
        {
            var now = _clock.GetUtcNow();
            if (_usage != null && now >= _nextUsage && _usageRefresh is not { IsCompleted: false })
            {
                _nextUsage = now.AddSeconds(2);
                _usageRefresh = RefreshUsageAsync(_usage, now, _active.Token);
            }
            var journal = _supervisor.Monitoring;
            var version = journal.Version;
            var historyChanged = version != _version;
            if (historyChanged)
            {
                Stock.Load(journal.History("Stock"), _catalog);
                foreach (var target in Stock.Instruments)
                    _stockNames[target.Instrument.Id] = target.Instrument.DisplayLabel;
                Future.Load(journal.History("OFuture"), _catalog);
                _version = version;
            }
            UpdateRotation(now, historyChanged);
            if (!IsReplay && _marketTabSelected && _catalog.Length > 0 && now >= _nextIndices &&
                _indices is not { IsCompleted:false } && OverviewStock.Main == "시장 지수")
            {
                _nextIndices=now.AddMinutes(5);
                _indices=RefreshIndicesAsync(_catalog,OverviewStock.Minutes,_active.Token);
            }
            OnPropertyChanged(nameof(DataDiagnostics));
            // Keep manual tick history, but only subscribe to previews visible on this page.
            var stock = FutureOpen ? Stock : OverviewStock;
            var future = StockOpen ? Future : OverviewFuture;
            var detail = Detail;
            _data.Tape.Sync(new[] { Stock.Item, Future.Item, stock.Item, future.Item, detail?.Peer }
                .OfType<SupervisorInstrument>());
            RefreshMarket(Stock);
            RefreshMarket(Future);
            if (stock != Stock) RefreshMarket(stock);
            if (future != Future) RefreshMarket(future);
            void RefreshMarket(MonitoringMarket board)
            {
                try { board.Tick(now, _active.Token, board == detail ? board.Peer : null); }
                catch (Exception error)
                {
                    board.MarkDelayed();
                    System.Diagnostics.Trace.TraceWarning("Monitoring {0}: {1}", board.Market, error.GetType().Name);
                }
            }
            if (IsOverview) Comparison = AlignedReturns(OverviewStock.Plot?.Frame, OverviewFuture.Plot?.Frame, now);
            Header = IsReplay ? $"이력 고정   ·   {Detail!.Published} KST" :
                (AutoRoll && detail is { IsPreview: false } ? "후보 대기    ·    " : "") +
                $"{Mode}    ·    {TimeZoneInfo.ConvertTime(now, MarketTime.Seoul):HH:mm:ss} KST";
            var events = (Detail?.Timeline ?? Stock.Timeline.Concat(Future.Timeline))
                .OrderByDescending(e => e.At).Take(240)
                .Select(e => e.Market == "Stock" ? e with { Target = DisplayStocks(e.Target), Text = DisplayStocks(e.Text) } : e)
                .ToArray();
            if (!Events.SequenceEqual(events)) Events = events;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning("Monitoring read: {0}", ex.GetType().Name);
            Notice = "모니터링 자료 갱신 지연 · 이전 수신 시각 확인";
        }
        finally { _refreshing = false; }
    }

    // Compare percentages only when both markets cover exactly the same five completed minutes.
    internal static string AlignedReturns(MonitoringFrame? stock, MonitoringFrame? future, DateTimeOffset now)
    {
        const string waiting = "선택 대상별 발표   ·   예측 검증 중";
        if (stock?.Minutes != 1 || future?.Minutes != 1 || future.Tape.OpenedUtc == null ||
            future.Tape.ClosedUtc == null || stock.Tape.Status != "실시간" || future.Tape.Status != "실시간") return waiting;
        var end = now.UtcTicks / TimeSpan.TicksPerMinute - 1;
        string? Measure(MonitoringSnapshot data)
        {
            var bars = data.Candles.Where(c => c.Complete && c.Close > 0 && c.ReceivedAtUtc <= now).TakeLast(6).ToArray();
            if (bars.Length != 6 || bars.Where((c, i) => c.AtUtc.UtcTicks / TimeSpan.TicksPerMinute != end - 5 + i ||
                    c.AtUtc < data.OpenedUtc || c.AtUtc >= data.ClosedUtc).Any()) return null;
            var variance = bars.Zip(bars.Skip(1), (x, y) => Math.Pow(Math.Log((double)(y.Close / x.Close)), 2)).Sum();
            return $"{(bars[^1].Close / bars[0].Close - 1) * 100:+0.00;-0.00;0.00}% / {Math.Sqrt(variance) * 100:F2}%";
        }
        return Measure(stock.Tape) is { } s && Measure(future.Tape) is { } f
            ? $"동일 5분 수익률 / 실현 변동성     주식 {s}     선물 {f}" : waiting;
    }
}
