using System.Collections.Concurrent;
using DumbTrader.Models;

namespace DumbTrader.Services;

internal interface ISupervisorAnalyst
{
    Task<SupervisorPlan[]> PlanAsync(SupervisorAccountState account, SupervisorUniverse universe, CancellationToken token);
}

internal sealed partial class MarketSupervisor : IDisposable, IAsyncDisposable
{
    private sealed class AnalysisRun
    {
        internal AnalysisRun(DateTimeOffset startedAt)
        {
            StartedAt = startedAt;
            Token = Cancellation.Token;
        }

        internal DateTimeOffset StartedAt { get; }
        internal CancellationTokenSource Cancellation { get; } = new();
        internal CancellationToken Token { get; }
    }

    private sealed record Settings(SupervisorAccount[] Accounts, long? Epoch, bool Auto, AnalysisRun? Analysis);

    private readonly ISupervisorBroker _broker;
    private readonly ISupervisorAnalyst _analyst;
    private readonly SupervisorStore _store;
    private readonly SupervisorCatalog _catalog;
    private readonly StrategyCandidateRepository? _costOptions;
    private readonly ResearchStore? _research;
    private readonly TimeProvider _clock;
    private readonly LoggingService _log;
    private readonly MarketReadState? _market;
    private readonly MarketFeedCoordinator? _feedCoordinator;
    private readonly SupervisorOrderManager _orderManager;
    private readonly SupervisorAccountReader _accounts;
    private readonly AccountService? _accountService;
    private readonly SupervisorReasoningLogBuffer? _reasoningLogs;

    private readonly object _settingsGate = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _executionSignal = new(0, 1);
    private readonly ConcurrentDictionary<(string Account, string Instrument), SupervisorStatus> _rows = new();
    private readonly ConcurrentDictionary<(string Account, string Instrument), SupervisorInstrument> _activeInstruments = new();
    private readonly ConcurrentDictionary<(string Account, string Instrument), (SupervisorPosition Position, SupervisorPositionProtection? Protection)> _positionSnapshots = new();
    private readonly ConcurrentDictionary<string, List<OFutureChartEvent>> _chartEvents = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, List<StrategyTraceFrame>> _chartTraces = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _analyzed = new();
    private readonly ConcurrentDictionary<string, byte> _analyzingAccounts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SupervisorAccountState> _lastAccountStates = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, FeedExposure> _feedExposure = new(StringComparer.Ordinal);

    // Only for subscriptions. Never supply a cached position to order sizing or execution.
    internal sealed record FeedExposure(long Epoch, DateTimeOffset At, HashSet<string> Holdings,
        HashSet<string> Pending, SupervisorInstrument[] Items)
    {
        internal static FeedExposure Update(FeedExposure? prior, SupervisorAccountState state, SupervisorUniverse scan)
        {
            if (prior?.Epoch != state.Epoch) prior = null;
            if (prior != null && prior.At > state.ObservedAt) return prior;
            var holdings = state.Positions.Values.Where(p => p.LongQuantity > 0 || p.ShortQuantity > 0)
                .Select(p => p.Symbol).ToHashSet();
            var pending = state.Orders.Where(o => o.Remaining > 0).Select(o => o.Symbol).ToHashSet();
            if (prior != null)
            {
                if (state.Incomplete) holdings.UnionWith(prior.Holdings);
                if (state.Incomplete || state.Account.Market == "Stock" && !state.StockOrdersVerified)
                    pending.UnionWith(prior.Pending);
            }
            var items = holdings.Count == 0 && pending.Count == 0 ? [] :
                scan.Instruments.Values.Concat(prior?.Items ?? [])
                    .Where(i => i.Market == state.Account.Market && (holdings.Contains(i.Symbol) || pending.Contains(i.Symbol)))
                    .DistinctBy(i => i.Symbol).ToArray();
            return new(state.Epoch,state.ObservedAt,holdings,pending,items);
        }
    }

    private void RememberAccount(SupervisorAccountState state, SupervisorUniverse scan)
    {
        var key = state.Account.Key;
        _feedExposure.AddOrUpdate(key, _ => FeedExposure.Update(null,state,scan),
            (_,prior) => FeedExposure.Update(prior,state,scan));
        _lastAccountStates[key] = state;
    }
    private readonly ConcurrentDictionary<string, (DateTimeOffset At, double Price)> _tradeBaselines = new();

    private Settings _settings = new([], null, false, null);
    private SupervisorUniverse? _universe;
    private SupervisorRiskSettings _riskSettings;
    private int _runAnalysis;
    private int _started;
    private int _disposed;
    private Task[] _workers = [];
    private readonly ConcurrentDictionary<Task,byte> _signalJobs = new();

    private readonly ConcurrentDictionary<(string Account,string Instrument),DateTimeOffset> _deadlines = new();
    private long _lastTickWakeTicks;
    private string _message = "운용할 계좌를 선택하세요.";

    public event Action? StateChanged;

    private readonly SupervisorEntryLog? _entryLog;

    public MarketSupervisor(
        ISupervisorBroker broker,
        ISupervisorAnalyst analyst,
        SupervisorStore store,
        SupervisorCatalog catalog,
        TimeProvider clock,
        LoggingService log,
        MarketReadState? market = null,
        MarketFeedCoordinator? feedCoordinator = null,
        SupervisorOrderManager? orderManager = null,
        AccountService? accountService = null,
        SupervisorReasoningLogBuffer? reasoningLogs = null,
        StrategyCandidateRepository? costOptions = null, ResearchStore? research = null, SupervisorLab? lab = null, MarketDataService? calendar = null,
        SupervisorEntryLog? entryLog = null)
    {
        _entryLog = entryLog;
        _broker = broker;
        _calendar = calendar;
        _controls = new(clock, () => XingBridge.Real());
        _controls.Notice += EnqueueNotice;
        _controls.Fault += MarkLost;
        _controls.Reset += Invalidate;
        _controls.LimitChanged += (symbol, entering) =>
        {
            if (entering) _limitCandidates[symbol] = clock.GetUtcNow().AddMinutes(5);
            else _limitCandidates.TryRemove(symbol,out _);
        };
        _accounts = new(broker, clock);
        _analyst = analyst;
        _store = store;
        _catalog = catalog;
        _costOptions = costOptions;
        _research = research;
        _lab = lab;
        _clock = clock;
        Monitoring = new(this, store, clock, broker);
        _log = log;
        _market = market;
        _feedCoordinator = feedCoordinator;
        _orderManager = orderManager ?? new SupervisorOrderManager(store, log);
        _accountService = accountService;
        _reasoningLogs = reasoningLogs;
        _riskSettings = store.LoadRiskSettings();
        try { _preferences = store.LoadCodexSettings() ?? new(null, null); }
        catch (System.Text.Json.JsonException)
        {
            _preferences = new(null,null) { StockHorizon = "", FutureHorizon = "" };
            _message = "매매 성향·기간 설정 오류 · 다시 저장할 때까지 신규 진입 보류";
        }
        _feedCoordinator?.ApplyLimits(_preferences);
    }

    internal string WatchCounts => _feedCoordinator?.WatchCounts ?? "";
    private bool IsFeedTarget(SupervisorInstrument item) =>
        _feedCoordinator?.HasFeed(item.Market) != true || _feedCoordinator.IsSelected(item);

    private SupervisorCodexSettings _preferences;
    private readonly ConcurrentDictionary<string, TradingProfile> _appliedProfiles = new();
    internal TradingProfile Profile(string market) => Volatile.Read(ref _preferences).Profile(market);
    internal string ProfileStatus => (_calendar == null ? "" : _calendar.CalendarNotice + "\n") + string.Join("\n", new[] { "Stock", "OFuture" }.Select(m =>
    {
        var current = _appliedProfiles.GetValueOrDefault(m);
        var next = Profile(m);
        return (m == "Stock" ? "국내주식" : "해외선물") + $" 적용 {current?.Description ?? "대기"}" +
            (current == next ? "" : $" → 다음 분석 {next.Description}");
    }));

    internal void UpdatePreferences(SupervisorCodexSettings next)
    {
        lock (_settingsGate)
        {
            var revised = next.Revise(_preferences);
            _store.SaveCodexSettings(revised);
            Volatile.Write(ref _preferences, revised);
            _feedCoordinator?.ApplyLimits(revised);
            _feedCoordinator?.RestrictExploration(Accounts.Where(a=>ExploreRealtime(a.Market))
                .Select(a=>a.Market).ToArray());
            foreach (var (key,w) in _watches)
                if (!w.Protecting && !w.PendingEntry && (!CurrentProfile(w.Plan,key.Market) || !IsFeedTarget(w.Item)))
                    _watches.TryRemove(key,out _);
        }
        WakeExecution();
    }

    private bool ExploreRealtime(string market) => Profile(market).Horizon=="Scalp" ||
        Profile(market).Horizon=="Auto" && string.Equals(_calendar?.EnvironmentId,
            ViewModels.LoginViewModel.DemoServer.Host,StringComparison.OrdinalIgnoreCase);

    private bool CurrentProfile(SupervisorPlan plan, string market) =>
        Profile(market) is { Valid: true } profile && (plan.Profile ?? TradingProfile.Default).Requested == profile;

    internal IReadOnlyCollection<SupervisorStrategy> Strategies => _catalog.Strategies.Values.Concat(RealtimeStrategies.All).ToArray();
    internal SupervisorAccount[] Accounts => Volatile.Read(ref _settings).Accounts;
    internal bool AnalysisEnabled => Volatile.Read(ref _settings) is { Analysis: not null } options && IsCurrent(options);
    internal MonitoringDecisionJournal Monitoring { get; }
    internal SupervisorUniverse? LatestScan => Volatile.Read(ref _universe);

    internal bool IsMonitoringCurrent(MonitoringDecision decision)
    {
        var config = Volatile.Read(ref _settings);
        return (decision.Profile == null || decision.Profile.Requested == Profile(decision.Market)) && config.Analysis is { } analysis && analysis.StartedAt <= decision.StartedAtUtc && IsAnalysisCurrent(config)
            && config.Accounts.Any(a => a.Market == decision.Market && MonitoringDecisionJournal.Key(a) == decision.AccountKey)
            && !IsManual(decision.Instrument) && Monitoring.IsActive(decision);
    }
    internal bool Automatic => Volatile.Read(ref _settings) is { Auto: true } options && IsCurrent(options);
    internal (long Checked, long Corrected) BarChecks => _feedCoordinator?.BarChecks ?? default;
    internal string Message => Volatile.Read(ref _message);
    internal SupervisorRiskSettings RiskSettings => Volatile.Read(ref _riskSettings);
    internal (long Version, AiReasoningSessionLog[] Sessions) GetReasoningLogsSnapshot() =>
        _reasoningLogs?.Snapshot() ?? (0, []);
    internal void ClearReasoningLogs() => _reasoningLogs?.Clear();
    internal Task<SupervisorAccount[]> ListAccountsAsync(CancellationToken token) => _broker.ListAccountsAsync(token);

    internal void UpdateRiskSettings(SupervisorRiskSettings settings)
    {
        var normalized = settings.Normalize();
        _store.SaveRiskSettings(normalized);
        Volatile.Write(ref _riskSettings, normalized);
        WakeExecution();
        NotifyStateChanged();
    }

    internal void ResetKillSwitch()
    {
        foreach (var account in Accounts)
            _orderManager.ResetKillSwitch(account.Key);
        WakeExecution();
        NotifyStateChanged();
    }

    internal SupervisorStatus[] GetStatus(string? instrumentId = null)
    {
        var keys = Accounts.Select(row => row.Key).ToHashSet(StringComparer.Ordinal);
        var registered = _feedCoordinator?.RegisteredIds("Stock");
        registered?.UnionWith(_feedCoordinator!.RegisteredIds("OFuture"));
        return _rows.Where(row => keys.Contains(row.Key.Account) && (instrumentId is null || row.Key.Instrument == instrumentId))
            .Select(row => row.Value with { Subscribed = registered?.Contains(row.Key.Instrument) == true })
            .OrderByDescending(row => row.Subscribed).ThenBy(row => row.AccountLabel).ThenBy(row => row.InstrumentId).ToArray();
    }

    internal SupervisorInstrument[] PendingFutureItems()
    {
        if (!AnalysisEnabled || !Accounts.Any(a => a.Market == "OFuture") || _feedCoordinator == null) return [];
        var registered = _feedCoordinator.RegisteredIds("OFuture");
        return _feedCoordinator.AnalysisTargets("OFuture").Where(i => registered.Contains(i.Id)).ToArray();
    }

    internal (SupervisorInstrument Instrument, SupervisorStatus Status)[] GetActiveMarketItems(string market)
    {
        var keys = Accounts.Where(a => a.Market == market).Select(a => a.Key).ToHashSet(StringComparer.Ordinal);
        if (keys.Count == 0) return [];

        var list = new List<(SupervisorInstrument, SupervisorStatus)>();
        var registered = _feedCoordinator?.RegisteredIds(market);
        foreach (var (key, status) in _rows)
        {
            if (!keys.Contains(key.Account) || registered?.Contains(key.Instrument) == false) continue;
            if (!_activeInstruments.TryGetValue(key, out var inst) || inst.Market != market || IsManual(inst)) continue;
            if (status.Direction == "watch" && status.Strategy is null && status.Holding == "보유 없음" &&
                !(market == "OFuture" && AnalysisEnabled && status.ExpiresAt > _clock.GetUtcNow())) continue;
            list.Add((inst, status));
        }
        return list.OrderBy(x => x.Item1.Symbol, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal IReadOnlyList<StockStrategyPriceLevel> GetStockChartLevels(string symbol)
    {
        var levels = new List<StockStrategyPriceLevel>();
        foreach (var ((accountKey, instId), snapshot) in _positionSnapshots)
        {
            if (!Accounts.Any(a => a.Key == accountKey) ||
                !_activeInstruments.TryGetValue((accountKey, instId), out var inst) ||
                inst.Market != "Stock" || !string.Equals(inst.Symbol, symbol, StringComparison.OrdinalIgnoreCase))
                continue;

            if (snapshot.Position.LongQuantity > 0 && snapshot.Position.AveragePrice > 0)
                levels.Add(new("AI 보유 평균가", (double)snapshot.Position.AveragePrice));
            if (snapshot.Protection?.StopLossPrice is > 0 and var stop)
                levels.Add(new("AI 손절 방어선", (double)stop));
            if (snapshot.Protection?.TrailingStopPercent is > 0 and var trail &&
                snapshot.Protection.PeakPrice > 0 && snapshot.Position.LongQuantity > 0)
                levels.Add(new("AI 트레일링 청산선", (double)(snapshot.Protection.PeakPrice * (1m - trail / 100m))));
        }
        return levels;
    }

    internal OFuturePriceGuide? GetFuturePriceGuide(string symbol)
    {
        foreach (var ((accountKey, instId), snapshot) in _positionSnapshots)
        {
            if (!Accounts.Any(a => a.Key == accountKey) ||
                !_activeInstruments.TryGetValue((accountKey, instId), out var inst) ||
                inst.Market != "OFuture" || !string.Equals(inst.Symbol, symbol, StringComparison.OrdinalIgnoreCase))
                continue;

            var pos = snapshot.Position.LongQuantity > 0
                ? snapshot.Position.LongQuantity
                : snapshot.Position.ShortQuantity > 0 ? -snapshot.Position.ShortQuantity : 0L;
            if (pos == 0 && snapshot.Protection?.StopLossPrice is null) continue;

            var stop = (double)(snapshot.Protection?.StopLossPrice ?? 0m);
            var avg = (double)snapshot.Position.AveragePrice;
            _rows.TryGetValue((accountKey, instId), out var status);
            return new OFuturePriceGuide(
                new OFuturePriceLevels(pos >= 0 ? avg : 0, pos < 0 ? avg : 0, stop),
                pos)
            {
                Strategy = status?.Strategy is { } s ? $"AI:{s}" : "AI 운용"
            };
        }
        return null;
    }

    internal IReadOnlyList<OFutureChartEvent> GetChartEvents(string market, string symbol)
    {
        var key = $"{market}/{symbol.ToUpperInvariant()}";
        if (!_chartEvents.TryGetValue(key, out var list)) return [];
        lock (list) return list.ToArray();
    }

    internal IReadOnlyList<StrategyTraceFrame> GetChartTraces(string market, string symbol)
    {
        var key = $"{market}/{symbol.ToUpperInvariant()}";
        if (!_chartTraces.TryGetValue(key, out var list)) return [];
        lock (list) return list.ToArray();
    }

    internal SupervisorPipelineSummary GetPipelineSummary()
    {
        var config = Volatile.Read(ref _settings);
        var universe = LatestScan;
        var activeKeys = config.Accounts.Select(a => a.Key).ToHashSet(StringComparer.Ordinal);
        var activeStatuses = _rows.Where(r => activeKeys.Contains(r.Key.Account)).Select(r => r.Value).ToArray();
        var planned = activeStatuses.Count(s => s.Direction != "watch");
        var assigned = activeStatuses.Count(s => !string.IsNullOrWhiteSpace(s.Strategy));

        var openPos = 0;
        var pendingOrd = 0;
        var killSwitch = false;
        var risk = RiskSettings;
        foreach (var key in activeKeys)
        {
            if (_lastAccountStates.TryGetValue(key, out var st))
            {
                openPos += st.Positions.Values.Count(p => p.LongQuantity > 0 || p.ShortQuantity > 0);
                pendingOrd += st.Orders.Count(o => o.Remaining > 0);
                killSwitch |= _orderManager.IsKillSwitchActive(st, risk);
            }
        }

        DateTimeOffset? nextAnalysis = null;
        if (config.Analysis is not null && IsAnalysisCurrent(config) && config.Accounts.Length > 0)
        {
            var earliest = config.Accounts
                .Select(a => _analyzed.TryGetValue(a.Key, out var last) ? StockAnalysisPolicy.NextScan(a.Market,last) : _clock.GetUtcNow())
                .Min();
            nextAnalysis = earliest;
        }

        return new SupervisorPipelineSummary(
            ScannedCandidates: universe?.RawScannedCount ?? universe?.Candidates.Count ?? 0,
            TradableCandidates: universe?.Candidates.Count ?? 0,
            PlannedInstruments: planned,
            AssignedStrategies: assigned,
            OpenPositions: openPos,
            PendingOrders: pendingOrd,
            KillSwitchActive: killSwitch,
            NextAnalysisUtc: nextAnalysis);
    }

    internal void Configure(SupervisorAccount[] accounts, bool auto, bool analyze = true)
    {
        var epoch = _broker.Epoch;
        if (epoch is null && accounts.Length > 0) throw new InvalidOperationException("Xing 로그인 상태를 확인하세요.");
        if (accounts.GroupBy(row => row.Market).Any(group => group.Count() > 1))
            throw new InvalidOperationException("시장별 계좌를 하나씩 선택하세요.");
        // Stopping automatic trading must remain possible even after a password was removed.
        if (analyze && (auto || !AnalysisEnabled))
            foreach (var account in accounts) _broker.ValidateCredentials(account);
        lock (_settingsGate)
        {
            var previous = _settings;
            _accounts.Clear();
            _riskLogs.Clear();
            var analysis = analyze && accounts.Length > 0
                ? previous.Epoch == epoch && previous.Accounts.SequenceEqual(accounts) && previous.Analysis is { } running
                    ? running : new AnalysisRun(_clock.GetUtcNow())
                : null;
            Volatile.Write(ref _settings, new(accounts.ToArray(), epoch, auto && analysis is not null, analysis));
            if (!previous.Accounts.SequenceEqual(accounts))
            {
                // Drop disabled markets immediately, but keep the remaining market's
                // position monitoring alive while the next scan is loading.
                var markets = accounts.Select(a => a.Market).ToHashSet();
                if (_universe is { } prior)
                    Volatile.Write(ref _universe, prior.ForMarkets(markets));
            }
            if (!ReferenceEquals(previous.Analysis, analysis))
            {
                if (previous.Analysis != null) Monitoring.Interrupted(previous.Accounts);
                _controls.Sync(-1,[],false);
                _limitCandidates.Clear();
                Monitoring.Reset();
                _appliedProfiles.Clear();
                _deadlines.Clear();
                _watches.Clear();
                previous.Analysis?.Cancellation.Cancel();
                previous.Analysis?.Cancellation.Dispose();
                _conditions.Clear();
                _reviewQueue.Clear();
                _reviewTimes.Clear();
                _requestedBars.Clear();
                _feedCoordinator?.ClearResearch();
                if (analysis is not null) RequestAnalysis();
            }
            if (!previous.Accounts.SequenceEqual(accounts))
                _feedCoordinator?.RetainMarkets(accounts.Select(a => a.Market).ToHashSet());
            SetMessage(analysis is not null
                ? (auto ? "AI 자동매매 중" : "AI 분석 중 · 주문 전송 안 함")
                : accounts.Length == 0 ? "운용할 계좌를 선택하세요." : "AI 분석 중지");
            _store.SaveSelectedAccounts(accounts.Select(a => new SupervisorSavedAccountSelection(a.Market, a.Number)));
        }
        WakeExecution();
        NotifyStateChanged();
    }

    internal void StopAnalysis()
    {
        lock (_settingsGate)
        {
            var previous = _settings;
            Volatile.Write(ref _settings, previous with { Analysis = null, Auto = false });
            previous.Analysis?.Cancellation.Cancel();
            previous.Analysis?.Cancellation.Dispose();
            SetMessage("AI 분석 중지");
            if (previous.Analysis != null) Monitoring.Interrupted(previous.Accounts);
            Monitoring.Reset();
            _watches.Clear();
            _controls.Sync(-1,[],false);
            _conditions.Clear();
            _reviewQueue.Clear();
            _reviewTimes.Clear();
            _requestedBars.Clear();
        }
        _feedCoordinator?.ClearResearch();
        if (IsCurrent(Volatile.Read(ref _settings))) _feedCoordinator?.RetainProtected();
        else _feedCoordinator?.SyncActiveInstruments([]);
        NotifyStateChanged();
    }

    internal void TriggerImmediateAnalysis()
    {
        var config = Volatile.Read(ref _settings);
        if (config.Analysis is null || !IsAnalysisCurrent(config)) return;
        RequestAnalysis();
    }

    private void RequestAnalysis() => Interlocked.Exchange(ref _runAnalysis, 1);

    private void OnRegistrationsChanged(bool addedActive)
    {
        _log.Log($"[AI 운용] {WatchCounts}");
        if (addedActive) WakeExecution();
        NotifyStateChanged();
    }

    // A deferred price check can return the same previously amended order
    // every pass. Only a new cancellation or amendment needs a fresh poll.
    internal static bool NeedsOrderRefresh(SupervisorSubmission? before, SupervisorSubmission? after) =>
        before!=null && after!=null && (after.State=="cancelled" && before.State!="cancelled" ||
            after.ReplaceAttempts>before.ReplaceAttempts);

    private void WakeExecution()
    {
        try
        {
            if (_executionSignal.CurrentCount == 0)
                _executionSignal.Release();
        }
        catch (ObjectDisposedException) { }
        catch (SemaphoreFullException) { }
    }

    internal void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return;
        if (_market is not null)
        {
            _market.TradeObserved += OnTrade;
            _market.WatchlistChanged += OnWatchlistChanged;
        }
        if (_feedCoordinator is not null)
        {
            _feedCoordinator.BarCompleted += OnCompletedBar;
            _feedCoordinator.LiveTickObserved += OnLiveTick;
            _feedCoordinator.Sample += OnSample;
            _feedCoordinator.RegistrationsChanged += OnRegistrationsChanged;
        }
        if (_accountService is not null)
        {
            _accountService.StockBrokerEventObserved += OnStockBrokerEvent;
            _accountService.StockBrokerEventMissed += OnStockBrokerEventMissed;
        }
        _workers =
        [
            _lab == null ? Task.CompletedTask : Task.Run(() => LabLoopAsync(_stop.Token)),
            Task.Run(() => ConsumeProtectionAsync(_stop.Token)),
            Task.Run(() => ConsumeSamplesAsync(_stop.Token)),
            Task.Run(() => ConsumeNoticesAsync(_stop.Token)),
            Task.Run(() => ConsumeHistoryAsync(_stop.Token)),
            _calendar==null ? Task.CompletedTask : Task.Run(()=>ReviewStopsAsync(_stop.Token)),
            _calendar==null || _feedCoordinator==null ? Task.CompletedTask : Task.Run(()=>ObserveMinuteStrategyAsync(_stop.Token)),
            Task.Run(() => SaveTapeAsync(_stop.Token)),
            Task.Run(() => AnalysisLoopAsync(_stop.Token)),
            _calendar==null ? Task.CompletedTask : Task.Run(() => RotateMinutesAsync(_stop.Token)),
            Task.Run(() => ReviewLoopAsync(_stop.Token)),
            Task.Run(() => ExecutionLoopAsync(_stop.Token))
        ];
    }

    private bool IsManual(SupervisorInstrument item) =>
        item.IsWatchlist || _market?.IsManual(item.Market, item.Symbol) == true;

    // Only the analyst gets a filtered copy. Keep the complete balance for account risk limits.
    private SupervisorAccountState ForAnalysis(SupervisorAccountState state)
    {
        if (_market is null) return state;
        return state with
        {
            Positions = state.Positions.Where(p => !_market.IsManual(state.Account.Market, p.Key)).ToDictionary(),
            Orders = state.Orders.Where(o => !_market.IsManual(state.Account.Market, o.Symbol)).ToArray()
        };
    }

    private void OnWatchlistChanged(string market)
    {
        lock (_settingsGate)
        {
            var previous = _settings;
            if (!previous.Accounts.Any(a => a.Market == market)) return;

            if (_universe is { } scan)
                Volatile.Write(ref _universe, scan.ExcludingManual(_market));

            // Invalidate pending reviews, scans and dispatch callbacks. Preserve the
            // original start time so other instruments keep their valid plans.
            if (previous.Analysis is { } run)
            {
                Volatile.Write(ref _settings, previous with { Analysis = new AnalysisRun(run.StartedAt) });
                run.Cancellation.Cancel();
                run.Cancellation.Dispose();
                RequestAnalysis();
            }
            foreach (var (key, item) in _activeInstruments)
            {
                if (!IsManual(item)) continue;
                _activeInstruments.TryRemove(key, out _);
                _rows.TryRemove(key, out _);
                _positionSnapshots.TryRemove(key, out _);
                _deadlines.TryRemove(key, out _);
            }
            foreach (var (key, watch) in _watches)
                if (IsManual(watch.Item)) _watches.TryRemove(key, out _);
            foreach (var (key, review) in _conditions)
                if (IsManual(review.Instrument)) _conditions.TryRemove(key, out _);
            foreach (var (key, review) in _reviewQueue)
                if (IsManual(review.Instrument)) _reviewQueue.TryRemove(key, out _);
        }
        _feedCoordinator?.RefreshWatchlists();
        WakeExecution();
        NotifyStateChanged();
    }

    private void OnCompletedBar(string market, string symbol, int intervalMinutes, SupervisorBar completed)
    {
        var options = Volatile.Read(ref _settings);
        if (_market?.IsManual(market, symbol) == true || !IsCurrent(options) || !options.Accounts.Any(a => a.Market == market)) return;
        if (market=="Stock" && intervalMinutes==1 && options.Analysis!=null && _calendar!=null)
            _paperMinutes.Writer.TryWrite((options,symbol,completed));
        ObserveRechecks(options, market, symbol, intervalMinutes, completed);
        WakeExecution();
    }

    private void OnLiveTick(string market, string symbol, decimal price, DateTimeOffset observedAt)
    {
        var options = Volatile.Read(ref _settings);
        if (!options.Auto || !IsCurrent(options) || _market?.IsManual(market, symbol) == true) return;

        if (!_protectionTicks.Writer.TryWrite((options,market,symbol,price,observedAt)))
            MarkLost(market);
    }

    private async Task ConsumeProtectionAsync(CancellationToken token)
    {
        await foreach (var (options,market,symbol,price,observedAt) in _protectionTicks.Reader.ReadAllAsync(token))
        {
            if (!IsCurrent(options)) continue;
            try { CheckProtectionTick(market,symbol,price,observedAt); }
            catch (Exception error) { MarkLost(market); Report("보호 시세 처리",error); }
        }
    }

    private void CheckProtectionTick(string market, string symbol, decimal price, DateTimeOffset observedAt)
    {
        foreach (var ((accountKey, instId), snapshot) in _positionSnapshots)
        {
            if (!_activeInstruments.TryGetValue((accountKey, instId), out var inst) ||
                inst.Market != market || !string.Equals(inst.Symbol, symbol, StringComparison.OrdinalIgnoreCase))
                continue;
            if (snapshot.Position.LongQuantity <= 0 && snapshot.Position.ShortQuantity <= 0)
                continue;

            if (!Accounts.Any(a=>a.Key==accountKey)) continue;
            var updatedProt = _orderManager.UpdateAndGetProtection(accountKey, instId, snapshot.Position, price, observedAt);
            _positionSnapshots.TryUpdate((accountKey, instId),(snapshot.Position,updatedProt),snapshot);
            var tickSize = market == "Stock" ? SupervisorOrderRules.StockTick(price, inst.IsEtf) :
                inst.MasterTick > 0 ? inst.MasterTick : 0.01m;
            if (_orderManager.CheckProtectiveStop(snapshot.Position, updatedProt, price, tickSize) is not null)
            {
                _urgentProtection.TryAdd(accountKey,observedAt);
                var prev = Volatile.Read(ref _lastTickWakeTicks);
                if (observedAt.UtcTicks - prev >= TimeSpan.FromSeconds(2).Ticks &&
                    Interlocked.CompareExchange(ref _lastTickWakeTicks, observedAt.UtcTicks, prev) == prev)
                {
                    WakeExecution();
                }
            }
        }
    }

    private void OnStockBrokerEventMissed(object? sender, AccountInfo info)
    {
        foreach (var account in Volatile.Read(ref _settings).Accounts)
            if (account.Market == "Stock" && account.Number.Replace("-", "") == info.AccountNumber.Replace("-", ""))
            {
                _reconcile[account.Key] = Interlocked.Increment(ref _lost);
                _accounts.Invalidate(account.Key);
                WakeExecution();
            }
    }

    private void OnStockBrokerEvent(object? sender, StockBrokerOrderEvent update)
    {
        var symbol = StockAccountSnapshot.Symbol(update.Symbol);
        EnqueueNotice(new("Stock",update.Account,symbol,update.TradeDate,update.Code,
            update.OrderNumber.ToString(),update.OriginalOrderNumber.ToString(),update.ExecutionNumber.ToString(),
            update.Quantity,update.Price,update.Side,update.Code == "SC4",_clock.GetUtcNow()));
    }

    private void OnTrade(OperationTrade trade)
    {
        var options = Volatile.Read(ref _settings);
        if (options.Analysis is null || !IsCurrent(options) || !options.Accounts.Any(row => row.Market == trade.Market) || trade.Price <= 0) return;
        if (_market?.IsManual(trade.Market, trade.Symbol) == true) return;
        var key = trade.Market + "/" + trade.Symbol;
        var sample = (trade.ReceivedAtUtc, trade.Price);
        var baseline = _tradeBaselines.GetOrAdd(key, sample);
        if (sample.ReceivedAtUtc - baseline.At >= TimeSpan.FromMinutes(5))
        {
            _tradeBaselines[key] = sample;
            return;
        }
        if (Math.Abs(sample.Price / baseline.Price - 1) < 0.015) return;
        if (!_tradeBaselines.TryUpdate(key, sample, baseline)) return;
        var universe = Volatile.Read(ref _universe);
        var item = universe?.Candidates.FirstOrDefault(c=>c.Instrument.Symbol==trade.Symbol && c.Instrument.Market==trade.Market)?.Instrument;
        if (item is null) return;
        foreach (var account in options.Accounts.Where(a => a.Market == trade.Market))
            QueueReview(options,account,item,null,sample.ReceivedAtUtc,$"5분 내 가격 변화 {baseline.Price} → {sample.Price}");
    }

    private bool StockScanAllowed(DateTimeOffset now, bool warm = true) =>
        _calendar == null || StockAnalysisPolicy.ScanAllowed(now,_calendar.StockCalendar(now),warm);

    // Rotate one chart at a time between scans. This loop never evaluates or submits an order.
    private async Task RotateMinutesAsync(CancellationToken token)
    {
        if (_calendar==null || _feedCoordinator==null) return;
        var last = new Dictionary<string,DateTimeOffset>();
        int rotation=0;
        var delay = TimeSpan.FromSeconds(5);
        while (!token.IsCancellationRequested)
        {
            await Task.Delay(delay,_clock,token).ConfigureAwait(false);
            delay = TimeSpan.FromSeconds(5);
            var config = Volatile.Read(ref _settings);
            if (config.Analysis is not { } analysis || !IsAnalysisCurrent(config)) continue;
            var now = _clock.GetUtcNow();
            bool Quiet() => IsCurrent(config) && !analysis.Token.IsCancellationRequested &&
                _analyzingAccounts.IsEmpty && _urgentProtection.IsEmpty &&
                config.Accounts.All(a=>a.Market=="Stock" && !StockScanAllowed(_clock.GetUtcNow()) ||
                    _analyzed.TryGetValue(a.Key,out var at) &&
                    StockAnalysisPolicy.NextScan(a.Market,at)>_clock.GetUtcNow().AddSeconds(8));
            try
            {
                if (!Quiet()) continue;
                if (now.Second<2) { delay=TimeSpan.FromSeconds(2); continue; }
                var pool = config.Accounts.SelectMany(account=>_feedCoordinator.AnalysisTargets(account.Market))
                    .Where(i=>!IsManual(i) && (i.Market!="Stock" || StockScanAllowed(now)))
                    .DistinctBy(i=>i.Id).ToArray();
                foreach (var old in last.Where(x=>now-x.Value>TimeSpan.FromMinutes(10)).ToArray()) last.Remove(old.Key);
                bool Held(SupervisorInstrument i) => config.Accounts.Any(a=>a.Market==i.Market &&
                    _lastAccountStates.TryGetValue(a.Key,out var s) && (s.Positions.ContainsKey(i.Symbol) ||
                        s.Orders.Any(o=>o.Symbol==i.Symbol && o.Remaining>0)));
                // Every third slot is oldest-first so a large active set cannot
                // permanently starve the rest of the candidates.
                var priority = ++rotation%3!=0;
                var review=_stopReviewTargets.Values.Where(v=>v.Until>=now && !IsManual(v.Item) && StockScanAllowed(now,false) &&
                    v.Epoch==config.Epoch && now-last.GetValueOrDefault(v.Item.Id)>=TimeSpan.FromSeconds(55))
                    .OrderBy(v=>last.GetValueOrDefault(v.Item.Id)).Select(v=>v.Item).FirstOrDefault();
                var item = pool.Where(i=>now-last.GetValueOrDefault(i.Id)>=TimeSpan.FromSeconds(55) &&
                        !_feedCoordinator.FreshMinute(i,config.Epoch!.Value,now))
                    .OrderByDescending(i=>priority && Held(i))
                    .ThenByDescending(i=>priority && _feedCoordinator.IsSelected(i))
                    .ThenBy(i=>last.GetValueOrDefault(i.Id)).ThenBy(i=>i.Id,StringComparer.Ordinal)
                    .FirstOrDefault();
                if (review!=null && (item==null || rotation%5==0 && !Held(item))) item=review;
                if (item==null) continue;
                last[item.Id]=now;
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(token,analysis.Token);
                stop.CancelAfter(TimeSpan.FromSeconds(5));
                bool Current() => Quiet() && !IsManual(item) && _broker.Epoch==_calendar.Epoch &&
                    (item.Market!="Stock" || StockScanAllowed(_clock.GetUtcNow()));
                delay = await _calendar.RotateMinuteAsync(item,Current,stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                delay = TimeSpan.FromSeconds(20);
                System.Diagnostics.Trace.TraceWarning("분봉 순환 보류 {0}",ex.GetType().Name);
            }
        }
    }

    private async Task AnalysisLoopAsync(CancellationToken token)
    {
        var running = new Dictionary<string, Task>();
        var pending = new Dictionary<string, DateTimeOffset>();
        async Task RunAccountAsync(Settings settings, SupervisorAccount account, SupervisorUniverse scan)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, settings.Analysis!.Token);
            try
            {
                if (account.Market=="OFuture" && settings.Accounts.Any(a=>a.Market=="Stock") &&
                    _analyzingAccounts.Count>0 && _calendar!=null)
                    await Task.Delay(TimeSpan.FromSeconds(6),_clock,linked.Token).ConfigureAwait(false);
                if (IsAnalysisCurrent(settings)) await AnalyzeAsync(settings, account, scan, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
            catch (Exception ex) { Report($"{account.Market} 정기 분석", ex); }
        }

        try { await RunLoopAsync().ConfigureAwait(false); }
        finally { await Task.WhenAll(running.Values).ConfigureAwait(false); }

        async Task RunLoopAsync()
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    var config = Volatile.Read(ref _settings);
                    if (config.Analysis is { } analysis && IsAnalysisCurrent(config))
                    {
                        var now = _clock.GetUtcNow();
                        var requested = Interlocked.Exchange(ref _runAnalysis, 0) != 0;
                        if (requested)
                        {
                            pending.Clear();
                            foreach (var account in config.Accounts) pending[account.Key] = now;
                        }
                        var scanStocks = StockScanAllowed(now);
                        var initialize = !scanStocks && config.Accounts.Any(a=>a.Market=="Stock") &&
                            (LatestScan == null || !LatestScan.Instruments.Values.Any(i=>i.Market=="Stock")) &&
                            (!_analyzed.TryGetValue("stock-master",out var loaded) || now-loaded >= TimeSpan.FromMinutes(5));
                        var due = config.Accounts.Where(account =>
                            (account.Market != "Stock" || scanStocks) &&
                            running.GetValueOrDefault(account.Key)?.IsCompleted != false &&
                            (pending.ContainsKey(account.Key) || !_analyzed.TryGetValue(account.Key, out var last) || now >= StockAnalysisPolicy.NextScan(account.Market,last))).ToArray();
                        if (due.Length > 0 || initialize)
                        {
                            using var run = CancellationTokenSource.CreateLinkedTokenSource(token, analysis.Token);
                            try
                            {
                                foreach (var account in due) Monitoring.UpdateStage(account.Market, "시장 탐색 중");
                                if (initialize) _analyzed["stock-master"] = now;
                                var markets = config.Accounts.Select(a => a.Market).ToHashSet();
                                var universe = await _broker.ReadUniverseAsync(markets, run.Token).ConfigureAwait(false);
                                lock (_settingsGate)
                                {
                                    if (!IsAnalysisCurrent(config)) continue;
                                    universe = universe.ExcludingManual(_market);
                                    Volatile.Write(ref _universe, universe);
                                }
                                var scalpMarkets = config.Accounts.Where(a=>a.Market!="Stock" || scanStocks).Select(a => a.Market)
                                    .Where(m => ExploreRealtime(m)).ToArray();
                                foreach (var key in _limitCandidates.Where(p=>p.Value<=now).Select(p=>p.Key))
                                    _limitCandidates.TryRemove(key,out _);
                                var nearLimit = universe.Instruments.Values.Where(i=>i.Market=="Stock" &&
                                    _limitCandidates.ContainsKey(i.Symbol) && scalpMarkets.Contains(i.Market))
                                    .OrderBy(i => i.Id,StringComparer.Ordinal).Take(5);
                                _feedCoordinator?.Explore(scalpMarkets,nearLimit.Concat(
                                    MarketFeedCoordinator.RankCandidates(universe.Candidates)));
                                foreach (var account in due.OrderBy(a=>a.Market=="Stock" ? 0 : 1))
                                {
                                    if (!IsAnalysisCurrent(config)) break;
                                    if (account.Market=="Stock" && !StockScanAllowed(_clock.GetUtcNow())) continue;
                                    var queuedAt = pending.Remove(account.Key, out var at) ? at :
                                        _analyzed.TryGetValue(account.Key, out var previous) ? StockAnalysisPolicy.NextScan(account.Market,previous) : now;
                                    running[account.Key] = RunAccountAsync(config, account, universe with { RequestedAt = queuedAt });
                                }
                                WakeExecution();
                                NotifyStateChanged();
                            }
                            catch (OperationCanceledException) when (!token.IsCancellationRequested && run.IsCancellationRequested) { }
                            catch (Exception) when (!IsAnalysisCurrent(config)) { }
                            catch
                            {
                                foreach (var account in due) Monitoring.UpdateStage(account.Market, "시장 탐색 실패");
                                throw;
                            }
                        }
                    }
                    await Task.Delay(TimeSpan.FromSeconds(2), _clock, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    Report("시장 탐색", ex);
                    try { await Task.Delay(TimeSpan.FromSeconds(20), _clock, token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                }
            }
        }
    }

    private async Task AnalyzeAsync(Settings config, SupervisorAccount account, SupervisorUniverse universe, CancellationToken token)
    {
        var profile = Profile(account.Market);
        var started = _clock.GetUtcNow();
        _analyzed[account.Key] = started;
        _analyzingAccounts[account.Key] = 1;
        var applied = new HashSet<string>(StringComparer.Ordinal);
        var excluded = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            var state = await _accounts.ReadAsync(account, token).ConfigureAwait(false);
            RememberAccount(state,universe);
            lock (_settingsGate)
            {
                if (!IsAnalysisCurrent(config)) return;
                Monitoring.UpdateStage(account.Market, "분석 중");
                SetMessage($"{universe.Status} · {account.Market} 운용안 분석 중");
            }
            NotifyStateChanged();

            void Apply(SupervisorPlan[] values, bool final)
            {
                lock (_settingsGate)
                {
                    if (token.IsCancellationRequested || !IsAnalysisCurrent(config) || state.Epoch != config.Epoch) return;
                    if (Profile(account.Market) != profile || values.Any(p => !CurrentProfile(p, account.Market))) return;
                    var now = _clock.GetUtcNow();
                    var existing = _store.Plans(account.Key).ToDictionary(p => p.Selection.InstrumentId);
                    var fresh = values.Where(p => !applied.Contains(p.Selection.InstrumentId) &&
                        !excluded.Contains(p.Selection.InstrumentId)).ToArray();
                    if (fresh.Any(p => p.AccountKey != account.Key || p.ExpiresAt <= now ||
                        p.IssuedAt < config.Analysis!.StartedAt ||
                        !universe.Instruments.TryGetValue(p.Selection.InstrumentId, out var item) || item.Market != account.Market))
                        throw new InvalidOperationException("만료되거나 현재 계좌·종목 상태와 맞지 않는 분석 응답 제외");

                    fresh = fresh.Where(p =>
                    {
                        var id=p.Selection.InstrumentId;
                        if (CanApplyPlan("정기 분석",p,existing.GetValueOrDefault(id),false,universe.Instruments[id],state))
                            return true;
                        excluded.Add(id);
                        return false;
                    }).ToArray();
                    var publications = Monitoring.Prepare(state, universe, fresh);
                    var planned = fresh.ToDictionary(p => p.Selection.InstrumentId,
                        p => p.ContinueBuy(existing.GetValueOrDefault(p.Selection.InstrumentId),now),StringComparer.Ordinal);
                    if (final)
                    {
                        // Keep the latest stored version of streamed decisions, including subsequent reviews.
                        foreach (var (id, prior) in existing)
                            if (universe.Instruments.ContainsKey(id) && CurrentProfile(prior,account.Market) &&
                                (applied.Contains(id) || prior.IssuedAt >= started || HasRecheck(config, account, prior) ||
                                    excluded.Contains(id) && prior.ExpiresAt > now))
                                planned.TryAdd(id, prior);
                    }
                    if (token.IsCancellationRequested || !IsAnalysisCurrent(config)) return;
                    _store.SavePlans(account.Key, planned.Values, replaceAll: final);
                    _appliedProfiles[account.Market] = profile;
                    foreach (var p in fresh)
                    {
                        applied.Add(p.Selection.InstrumentId);
                        UpdateRecheck(config, account, p, universe);
                        Monitoring.SetActive(account, p);
                    }
                    if (final)
                    {
                        foreach (var key in _conditions.Keys.Where(k => k.Account == account.Key && !planned.ContainsKey(k.Id)))
                            _conditions.TryRemove(key, out _);
                        Monitoring.ReplaceActive(account, planned.Values);
                    }
                    if (fresh.Length > 0) Monitoring.Publish(account.Market, publications);
                    Monitoring.UpdateStage(account.Market, !final ? $"분석 중 · {applied.Count}건 반영" :
                        excluded.Count == 0 ? "분석 완료" : $"부분 완료 · {applied.Count}건 반영 · {excluded.Count}건 제외");
                    SetMessage(final
                        ? $"{universe.Status} · {account.Market} 선정 {planned.Values.Count(v => v.Selection.Direction != "watch")}건 (전체 검토 {values.Length}건)"
                        : $"{universe.Status} · {account.Market} 분석 중 · {applied.Count}건 반영");
                }
                WakeExecution();
                NotifyStateChanged();
            }

            var input = universe with
            {
                CompareResearch = !config.Auto, ReadMonitoring = Monitoring.Context,
                FeedContextFor = _controls.Context,
                OnSelectionsExcluded = excluded.UnionWith,
                OnPlansReady = batch => Apply(batch, final: false)
            };
            if (account.Market=="Stock" && !StockScanAllowed(_clock.GetUtcNow())) return;
            var values = await _analyst.PlanAsync(ForAnalysis(state), input, token).ConfigureAwait(false);
            Apply(values, final: true);
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            lock (_settingsGate)
                if (IsAnalysisCurrent(config))
                {
                    var status = applied.Count == 0 ? "분석 실패" : $"부분 완료 · {applied.Count}건 반영";
                    Monitoring.UpdateStage(account.Market, status);
                    Monitoring.Record(account, "", status, "미완료 종목은 직전 발표 유지");
                    Report($"{account.Market} 운용안 분석", ex);
                }
        }
        finally
        {
            _analyzingAccounts.TryRemove(account.Key, out _);
        }
    }

    private async Task ExecutionLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                var config = Volatile.Read(ref _settings);
                var universe = Volatile.Read(ref _universe);
                if (IsCurrent(config) && universe is not null)
                {
                    var feedTargets = new List<SupervisorInstrument>();
                    var decisions = new MarketFeedCoordinator.FeedDecisions();
                    foreach (var account in config.Accounts.OrderByDescending(a =>
                        !_lastAccountStates.TryGetValue(a.Key, out var prior) || prior.Positions.Count != 0 ||
                        prior.Orders.Any(o => o.Remaining > 0) || _store.HasUnresolvedOrder(a.Key)))
                    {
                        if (!IsCurrent(config)) break;
                        var gate = AccountLock(account.Key);
                        await gate.WaitAsync(token).ConfigureAwait(false);
                        try { feedTargets.AddRange(await ProcessAccountAsync(config, universe, account, decisions, token).ConfigureAwait(false)); }
                        finally { gate.Release(); }
                    }
                    if (!IsCurrent(config)) continue;
                    var required = new HashSet<string>();
                    foreach (var account in config.Accounts)
                    {
                        required.UnionWith(_store.UnresolvedOrders(account.Key).Select(o => o.InstrumentId));
                        if (!_feedExposure.TryGetValue(account.Key,out var exposure) || exposure.Epoch != config.Epoch) continue;
                        foreach (var item in exposure.Items.Where(i => !IsManual(i)))
                        {
                            required.Add(item.Id);
                            if (!feedTargets.Any(i => i.Id == item.Id)) feedTargets.Add(item);
                        }
                    }
                    foreach (var item in feedTargets)
                        if (_watches.TryGetValue((item.Market,item.Symbol),out var watch) &&
                            (watch.Protecting || watch.PendingEntry)) required.Add(item.Id);
                    foreach (var id in required.Except(feedTargets.Select(i => i.Id)).ToArray())
                        if (universe.Instruments.TryGetValue(id,out var item) && !IsManual(item)) feedTargets.Add(item);
                    _feedCoordinator?.SyncActiveInstruments(feedTargets,required,decisions);
                    SyncWatches(config,feedTargets);
                    NotifyStateChanged();
                }
                else if (config.Accounts.Length > 0 && !IsCurrent(config))
                {
                    lock (_settingsGate)
                    {
                        if (!ReferenceEquals(config,_settings)) continue;
                        if (config.Analysis is not null) StopAnalysis();
                        _feedCoordinator?.ClearResearch();
                        _controls.Sync(-1,[],false);
                        _feedCoordinator?.SyncActiveInstruments([]);
                        SetMessage("Xing 연결이 변경되었습니다. 계좌를 다시 선택하세요.");
                    }
                    NotifyStateChanged();
                }

                var now = _clock.GetUtcNow();
                var wake = _deadlines.Values.Where(t=>t>now).Append(now.AddSeconds(10)).Min();
                await WaitExecutionCycleAsync(wake-now, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception ex) { Report("전략 실행", ex); }
        }
    }

    private async Task WaitExecutionCycleAsync(TimeSpan delay, CancellationToken token)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        var delayTask = Task.Delay(delay, _clock, timeoutCts.Token);
        var signalTask = _executionSignal.WaitAsync(timeoutCts.Token);
        await Task.WhenAny(delayTask, signalTask).ConfigureAwait(false);
        timeoutCts.Cancel();
        token.ThrowIfCancellationRequested();
    }

    private readonly ConcurrentDictionary<(string Account, string Instrument), (DateTimeOffset At, string Reason)> _riskLogs = new();

    private void RiskLog(string account, string instrument, string reason)
    {
        var now = _clock.GetUtcNow();
        var key = (account, instrument);
        if (_riskLogs.TryGetValue(key, out var last) && last.Reason == reason && now - last.At < TimeSpan.FromSeconds(30)) return;
        _riskLogs[key] = (now, reason);
        if (instrument.StartsWith("OFuture/",StringComparison.Ordinal) && reason.StartsWith("과거 주문",StringComparison.Ordinal))
            XingDiagnostics.Write($"future_history symbol={instrument.Split('/').Last().Split('@')[0]} {reason}");
        var category = instrument.StartsWith("Stock/",StringComparison.Ordinal) ? "주식 청산" : "해외선물 대사";
        _log.Log($"[AI 운용 {category}] {instrument} · {reason}");
    }

    private async Task<SupervisorInstrument[]> ProcessAccountAsync(Settings config, SupervisorUniverse universe, SupervisorAccount account,
        MarketFeedCoordinator.FeedDecisions decisions, CancellationToken token)
    {
        var activeForFeed = new List<SupervisorInstrument>();
        try
        {
            var urgent = _urgentProtection.GetValueOrDefault(account.Key);
            if (urgent != default) RecordProtectionWait(account.Market,urgent);
            var loss = _reconcile.GetValueOrDefault(account.Key);
            var now = _clock.GetUtcNow();
            var future = account.Market == "OFuture";
            var unresolved = future ? _store.UnresolvedOrders(account.Key) : [];
            // Restore the reason before the first account poll. Otherwise the first instrument
            // pass discovers an already-expired deadline and immediately repeats the same lookup.
            var due = _deadlines.Any(d => d.Key.Account == account.Key && d.Value <= now) ||
                unresolved.Length > 0 && _store.Assignments(account.Key).Any(a =>
                    a.ExitBy <= now && unresolved.Any(o => o.InstrumentId == a.InstrumentId));
            var immediate = urgent != default || loss != 0 || due;
            var force = immediate || (future ? unresolved.Length > 0 : _store.HasUnresolvedOrder(account.Key));
            var aged = loss == 0 && urgent == default && unresolved.Length > 0 &&
                unresolved.All(o => now - o.At >= TimeSpan.FromSeconds(45));
            var cause = loss != 0 ? "통보 누락" : due ? "청산·취소 시한" : urgent != default ? "보호 조건" : "미확정 주문";
            var riskCause = loss == 0 && unresolved.Length > 0 &&
                unresolved.All(o => o.Opening && now - o.At >= TimeSpan.FromSeconds(45))
                ? cause + string.Join(",", unresolved.Select(o => $"{o.InstrumentId}/{o.Bar}/{o.State}/{o.KnownFilled}")) : null;
            var cached = force ? null : _accounts.RecentHolding(account);
            var state = cached ?? await _accounts.ReadAsync(account, token, execution: true,
                unresolved: force, agedFuture: aged, riskCause: riskCause).ConfigureAwait(false);
            var newSnapshot = !ReferenceEquals(state, _lastAccountStates.GetValueOrDefault(account.Key));
            RememberAccount(state,universe);
            if (future && force && newSnapshot)
                RiskLog(account.Key, "계좌 조회", $"{cause} · 미확정 {unresolved.Length}건 · 보유 {state.Positions.Count}종목 · 미체결 {state.Orders.Count(o => o.Remaining > 0)}건");
            if (unresolved.Length > 0 && !state.Incomplete && newSnapshot)
            {
                var today = state.TradeDay.ToString("yyyyMMdd",System.Globalization.CultureInfo.InvariantCulture);
                foreach (var local in unresolved.Where(o => o.TradingDay == today))
                {
                    var updated = SupervisorOrderRules.ReconcileFuture(local,state,state.Orders);
                    if (updated != local && _accounts.IsCurrent(state))
                    {
                        _store.RecordOrder(updated);
                        RiskLog(account.Key,local.InstrumentId,$"당일 대사 · {updated.State} · 체결 {updated.KnownFilled}");
                    }
                    else if (updated == local)
                    {
                        var match = SupervisorOrderRules.Match(local,state.Orders,SupervisorOrderRules.FutureSymbol(local) ?? "");
                        RiskLog(account.Key,local.InstrumentId,match == null ? "일치하는 주문 내역 없음" :
                            $"대사 대기 · 주문 {match.Quantity} 체결 {match.Executed} 취소 {match.Cancelled} 거부 {match.Rejected} 잔량 {match.Remaining}");
                    }
                }
            }
            if (!state.Incomplete && _accounts.IsCurrent(state) &&
                state.ConnectionGeneration == _broker.ConnectionGeneration)
                _reconcile.TryRemove(new KeyValuePair<string,long>(account.Key,loss));
            var risk = RiskSettings;
            var killSwitch = _orderManager.IsKillSwitchActive(state, risk);

            var plans = _store.Plans(account.Key).ToDictionary(row => row.Selection.InstrumentId);
            foreach (var p in plans.Values)
            {
                UpdateRecheck(config,account,p,universe);
                var recheck = HasRecheck(config,account,p);
                if (!p.Omitted && config.Analysis is { } run && p.IssuedAt >= run.StartedAt &&
                    CurrentProfile(p,account.Market) && (recheck || p.ExpiresAt > _clock.GetUtcNow()))
                    decisions.Add(p.Selection,recheck);
            }
            var assignments = _store.Assignments(account.Key).ToDictionary(row => row.InstrumentId);
            var positions = universe.Instruments.Values.Where(row => row.Market == account.Market &&
                state.Positions.ContainsKey(row.Symbol)).Select(row => row.Id);
            var observing = !config.Auto && config.Analysis is not null;
            var shadow = observing ? _store.OpenShadowPairs(account.Key).ToDictionary(p => p.Instrument) : [];
            var exposed = universe.Instruments.Values.Where(i=>i.Market==account.Market &&
                state.Orders.Any(o=>o.Symbol==i.Symbol && o.Remaining>0)).Select(i=>i.Id);
            // An interrupted submission can outlive its plan and have no remaining quantity.
            // Keep its symbol in the reconciliation pass even when it is flat.
            var interrupted = !future && force
                ? _store.UnresolvedOrders(account.Key).Select(o => o.InstrumentId)
                : Enumerable.Empty<string>();
            // The in-memory timers are empty on restart. Service expired holdings before
            // scans and new entries, even when an earlier position needs chart data.
            var ids = positions.Concat(exposed).Concat(interrupted).Concat(shadow.Keys).Concat(plans.Keys).Concat(assignments.Keys)
                .Distinct().OrderByDescending(id => assignments.GetValueOrDefault(id)?.ExitBy <= now &&
                    universe.Instruments.TryGetValue(id,out var item) && state.Positions.ContainsKey(item.Symbol)).ToArray();

            foreach (var old in _rows.Keys.Where(row => row.Account == account.Key &&
                (!ids.Contains(row.Instrument) || !universe.Instruments.ContainsKey(row.Instrument))).ToArray())
            {
                _rows.TryRemove(old, out _);
                _activeInstruments.TryRemove(old, out _);
                _positionSnapshots.TryRemove(old, out _);
                _deadlines.TryRemove(old,out _);
            }

            foreach (var id in ids)
            {
                if (!IsCurrent(config)) break;
                var pendingPair = shadow.GetValueOrDefault(id);
                if (!universe.Instruments.TryGetValue(id, out var item))
                {
                    if (pendingPair is not null) AdvanceShadow(pendingPair, null);
                    continue;
                }
                if (IsManual(item)) continue;
                _activeInstruments[(account.Key, id)] = item;

                var plan = plans.GetValueOrDefault(id);
                var assignment = assignments.GetValueOrDefault(id);
                if (pendingPair is not null || plan is not null && HasRecheck(config,account,plan) || observing && plan?.RuleStrategyId is not null ||
                    state.Positions.ContainsKey(item.Symbol) || state.Orders.Any(o=>o.Symbol==item.Symbol && o.Remaining>0) ||
                    assignment != null && RealtimeStrategies.Find(assignment.StrategyId) == null && Profile(item.Market).Horizon == "Auto" ||
                    plan != null && CurrentProfile(plan,item.Market) && plan.ExpiresAt > _clock.GetUtcNow() &&
                    plan.Selection.Direction is "buy" or "short" or "sell" or "hold")
                {
                    activeForFeed.Add(item);
                }

                try
                {
                    await ProcessInstrumentAsync(config, state, item, plan, assignment, risk, killSwitch, token,
                        cachedHolding: cached != null).ConfigureAwait(false);
                    if (observing && (item.Market!="Stock" || StockScanAllowed(_clock.GetUtcNow(),false)) && IsCurrent(config) && (pendingPair != null || plan?.Profile?.Horizon != "Scalp"))
                        await ObserveShadowAsync(config, state, item, plan, pendingPair, token).ConfigureAwait(false);
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    var position = state.Positions.GetValueOrDefault(item.Symbol);
                    if (!IsCurrent(config) || IsManual(item)) continue;
                    _rows[(account.Key, id)] = Status(state, item, plan, assignment,
                        position, null, null, $"실행 대기 · {ex.Message}", _store.LastOrder(account.Key, id));
                }
            }
            if (newSnapshot)
            {
                try { _store.SaveScalpAmounts(state); }
                catch (Microsoft.Data.Sqlite.SqliteException error) { Report("단타 체결금액 기록", error); }
            }
            if (future && unresolved.Length > 0 && newSnapshot && IsCurrent(config))
                ScheduleHistory(config,state);
            if (urgent != default)
                _urgentProtection.TryRemove(new KeyValuePair<string,DateTimeOffset>(account.Key,urgent));
        }
        catch (OrderReadDeferredException) { /* The original response error was already reported. */ }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            Report($"{account.Market} 계좌 조회", ex);
        }
        return activeForFeed.ToArray();
    }

    private async Task ProcessInstrumentAsync(Settings config, SupervisorAccountState account, SupervisorInstrument instrument,
        SupervisorPlan? plan, SupervisorAssignment? assignment, SupervisorRiskSettings risk, bool killSwitch, CancellationToken token,
        Trigger? signal = null, bool cachedHolding = false)
    {
        if (!IsCurrent(config) || IsManual(instrument)) return;
        var key = (account.Account.Key, instrument.Id);
        var now = _clock.GetUtcNow();
        var position = account.Positions.GetValueOrDefault(instrument.Symbol) ?? new(instrument.Symbol, 0, 0, 0, 0);
        var hasPosition = position.LongQuantity > 0 || position.ShortQuantity > 0;
        var orders = account.Orders.Where(row => row.Symbol == instrument.Symbol).ToArray();
        var pendingBuy = orders.Where(row => row.Side == SupervisorOrderSide.Buy).Sum(row => row.Remaining);
        var pendingSell = orders.Where(row => row.Side == SupervisorOrderSide.Sell).Sum(row => row.Remaining);
        var storedOrder = _store.LastOrder(key.Key, key.Id);
        if (instrument.Market != "OFuture" && SupervisorOrderRules.InFlight(storedOrder))
        {
            if ((account.TradeDay == default || storedOrder!.TradingDay == null ||
                storedOrder.TradingDay == account.TradeDay.ToString("yyyyMMdd")) &&
                SupervisorOrderRules.Match(storedOrder!, orders, instrument.Symbol) is { } confirmed)
            {
                storedOrder = storedOrder! with
                {
                    State = confirmed.Remaining == 0 ? "reconciled" : "accepted",
                    ReportedFilled = confirmed.Executed <= storedOrder.Order.Quantity
                        ? Math.Max(storedOrder.ReportedFilled,confirmed.Executed) : storedOrder.ReportedFilled,
                    BrokerNumber = confirmed.Number
                };
                _store.RecordOrder(storedOrder);
            }
            else if (storedOrder!.State == "accepted" && storedOrder.SignalId == null && !account.Incomplete &&
                account.StockOrdersVerified && (storedOrder.ScalpTradeId == null || !hasPosition) &&
                now - storedOrder.At > TimeSpan.FromSeconds(45) && orders.All(o => o.Remaining == 0))
            {
                // 당일 미체결 목록에 더 이상 남아있지 않고 충분한 대사 시간이 지난 주문은 정리 완료 처리
                storedOrder = storedOrder with { State = "reconciled" };
                _store.RecordOrder(storedOrder);
            }
        }

        // A crash can leave the order journal ahead of the assignment. Never
        // recompute a confirmed Day entry's original deadline from today's session.
        if (hasPosition && instrument.Market=="Stock" && assignment is { Profile.Horizon:"Day", ExitBy:null } &&
            storedOrder is { Opening:true, Horizon:"Day", KnownFilled:>0, PlannedExit:{ } originalExit } &&
            storedOrder.At >= assignment.AppliedAt && storedOrder.StrategyId==assignment.StrategyId &&
            storedOrder.SourceHash==assignment.SourceHash)
        {
            assignment=assignment with { ExitBy=originalExit };
            _store.Assign(assignment);
        }
        var expiredDay = hasPosition && instrument.Market=="Stock" && assignment?.Profile?.Horizon=="Day" &&
            assignment.ExitBy <= now;
        if (expiredDay)
            RiskLog(key.Key,key.Id,$"당일 청산 기한 경과 · {assignment!.ExitBy:O} · 보유 {position.LongQuantity} · 미체결 {pendingBuy+pendingSell} · 자동주문 {config.Auto}");

        // Start the holding clock from the first execution even when balances lag SC1/TC3.
        var entryFill = storedOrder is { Opening:true, KnownFilled: >0 } &&
            storedOrder.ScalpTradeId != null && storedOrder.ScalpTradeId == assignment?.ScalpTradeId;
        if ((hasPosition || entryFill) && assignment?.Profile is { Horizon: not "Auto" } held &&
            assignment.FirstFill == null)
        {
            var first = storedOrder?.FirstFill ?? storedOrder?.At ?? now;
            var deadline = assignment.ExitBy;
            if (held.Horizon == "Scalp" && (deadline == null || first + Policy.MaxHold < deadline))
                deadline = first + Policy.MaxHold;
            assignment = assignment with { FirstFill = first, ExitBy = deadline };
            _store.Assign(assignment);
        }
        if ((hasPosition || entryFill || pendingBuy + pendingSell > 0) && assignment?.ExitBy is { } due)
            _deadlines[key] = assignment.Profile?.Horizon == "Scalp" && assignment.FirstFill is { } start &&
                start.AddSeconds(45) > now && start.AddSeconds(45) < due ? start.AddSeconds(45) : due;
        else _deadlines.TryRemove(key,out _);
        if (storedOrder is { Opening:true, State:"accepted" } pendingEntry)
        {
            var cancelAt = pendingEntry.At.AddSeconds(risk.UnfilledEntryCancelSeconds);
            if (cancelAt > now && (!_deadlines.TryGetValue(key,out var existing) || cancelAt < existing))
                _deadlines[key] = cancelAt;
        }

        // Cancellation uses a positively identified outstanding order, not the lagging balance.
        bool CanManageOrder() => IsCurrent(config) && config.Auto && !IsManual(instrument) &&
            account.ConnectionGeneration == _broker.ConnectionGeneration &&
            ((RealtimeStrategies.Find(storedOrder?.StrategyId) == null && storedOrder?.SignalId == null &&
              assignment?.Profile?.Horizon != "Scalp") || _broker.CanSubmitScalp(account.Account,account.Epoch));
        if (CanManageOrder() && (pendingBuy > 0 || pendingSell > 0))
        {
            _accounts.Invalidate(key.Key);
            var (managedOrder, actionStatus) = await _orderManager.ManageUnfilledOrderAsync(
                _broker, account, instrument, position, orders, storedOrder, risk, now,
                CanManageOrder, token, assignment?.ExitBy <= now, _clock).ConfigureAwait(false);
            var refresh=NeedsOrderRefresh(storedOrder,managedOrder);
            storedOrder = managedOrder;
            if (!IsCurrent(config) || IsManual(instrument)) return;
            if (actionStatus is not null)
            {
                if (refresh)
                {
                    _accountService?.NotifyAccountTraded(account.Account.Number);
                    WakeExecution();
                }
                var livePrice = _feedCoordinator?.LatestPrice(instrument.Market, instrument.Symbol);
                _rows[key] = Status(account, instrument, plan, assignment, position,
                    _store.LoadProtection(key.Key, key.Id), livePrice, actionStatus, storedOrder);
                return;
            }
        }

        if (account.Incomplete || storedOrder != null && SupervisorOrderRules.AwaitingScalpBalance(storedOrder,position))
        {
            _accounts.Invalidate(key.Key);
            var waiting = account.Incomplete ? "계좌 잔고 재확인 대기" : "단타 체결 통보 수신 · 잔고 반영 대기";
            if (signal != null) signal.Outcome = waiting;
            _rows[key] = Status(account,instrument,plan,assignment,position,
                _store.LoadProtection(key.Key,key.Id),null,waiting,storedOrder);
            return;
        }
        if (storedOrder is { ScalpTradeId: not null, QuantityBeforeScalpOrder: not null } filledOrder &&
            filledOrder.KnownFilled > filledOrder.BalanceConfirmedFills)
        {
            var visible = filledOrder.Order.Side == SupervisorOrderSide.Buy ? position.LongQuantity : position.ShortQuantity;
            var confirmed = filledOrder.Opening ? Math.Min(visible,filledOrder.KnownFilled) : filledOrder.KnownFilled;
            storedOrder = filledOrder with { BalanceConfirmedFills = Math.Max(filledOrder.BalanceConfirmedFills,confirmed) };
            _store.RecordOrder(storedOrder);
        }
        if ((entryFill || storedOrder is { Opening:true, AutoSessions:not null, KnownFilled:>0 } &&
            storedOrder.StrategyId==assignment?.StrategyId && storedOrder.SourceHash==assignment?.SourceHash) &&
            hasPosition && _store.LoadProtection(key.Key,key.Id)==null)
            _orderManager.RecordEntryProtection(key.Key,key.Id,storedOrder!.Order.LimitPrice,storedOrder.Order,now);

        var profile = plan?.Profile ?? TradingProfile.Default;
        var scalp = profile.Horizon == "Scalp";
        // A pending analysis cannot extend authority for a new entry.
        var grace = !scalp && hasPosition && _analyzingAccounts.ContainsKey(account.Account.Key)
            ? TimeSpan.FromMinutes(5) : TimeSpan.Zero;
        var valid = config.Analysis is { } analysis && plan is not null &&
            plan.IssuedAt >= analysis.StartedAt && plan.ExpiresAt + grace > now && CurrentProfile(plan,instrument.Market);

        var requested = valid && plan!.Selection.StrategyId is { } id
            ? _catalog.Eligible(instrument.Market,profile).FirstOrDefault(s => s.Id == id &&
                SupervisorCatalog.Supports(s,instrument.Market,plan.Selection.Direction) &&
                (s.Trigger != "Realtime" || !string.IsNullOrEmpty(plan.RealtimeSource)) &&
                (plan.PolicyHash == null ? profile == TradingProfile.Default : plan.PolicyHash == _catalog.PolicyHash(s,profile,plan.RealtimeSource)))
            : null;
        var sliceEligible = hasPosition && instrument.Market == "Stock" && !killSwitch &&
            requested is { Trigger: not "Realtime" } && plan?.Selection.Direction == "buy" &&
            assignment?.StrategyId == requested.Id && assignment.Profile == profile && plan.ExpiresAt > now &&
            !plan.NeedsBarRefresh && storedOrder?.SourceHash==assignment.SourceHash &&
            storedOrder?.PlanIssuedAt>=config.Analysis?.StartedAt && StockScanAllowed(now,false) &&
            StockSlice.CanContinue(storedOrder, position.LongQuantity, plan.IssuedAt, requested.Id, now,plan.BuySince);
        if (hasPosition && requested?.Trigger == "Realtime") requested = null;
        if (hasPosition && assignment != null &&
            ((assignment.Profile ?? TradingProfile.Default) != profile || assignment.Profile?.Horizon is "Day" or "Swing" or "Scalp"))
            requested = null;

        var blocked = pendingBuy > 0 || pendingSell > 0 || SupervisorOrderRules.InFlight(storedOrder);
        var watchKey = (instrument.Market,instrument.Symbol);
        var realtime = requested?.Trigger == "Realtime";
        if (hasPosition && assignment != null && RealtimeStrategies.Find(assignment.StrategyId) != null)
        {
            // Restore the original holding policy even if a new analysis no longer selects this symbol.
            Watch Protect()
            {
                var original = new SupervisorPlan(key.Key, new(key.Id,"hold",assignment.StrategyId,"보유 보호",[]),
                    assignment.AppliedAt,assignment.ExitBy ?? now,[])
                    { Profile = assignment.Profile, PolicyHash = assignment.PolicyHash, RealtimeSource = assignment.Source };
                return new(instrument,original,account.Epoch,_clock) { Protecting = true };
            }
            try
            {
                var watch = _watches.AddOrUpdate(watchKey,_ => Protect(),(_,old) =>
                    old.Plan.AccountKey == key.Key && old.Epoch == account.Epoch && old.Item.Id == key.Id &&
                    old.Plan.PolicyHash == assignment.PolicyHash ? old : Protect());
                watch.Holding = new(position.LongQuantity > 0 ? 1 : -1,position.AveragePrice,
                    assignment.EntryLevel ?? position.AveragePrice,assignment.FirstFill ?? now);
                watch.Protecting = true;
                watch.PendingEntry = false;
            }
            catch (Exception error)
            {
                // A damaged strategy snapshot must never disable the holding timer or stop loss.
                _watches.TryRemove(watchKey,out _);
                Report("보유 단타 스크립트 복원 실패",error);
            }
        }
        else if (!hasPosition && blocked && storedOrder?.Opening == true && _watches.TryGetValue(watchKey,out var pendingWatch))
        {
            // Preserve the warm window for a possible first fill, but issue no new entry signals.
            pendingWatch.PendingEntry = true;
        }
        else if (!realtime || hasPosition || blocked || plan?.Selection.Direction is not ("buy" or "short") ||
            !IsFeedTarget(instrument) ||
            // Entry is suspended account-wide during reconciliation. Keep the holding
            // and pending-fill watches above, but do not fetch entry specifications.
            instrument.Market == "OFuture" && _store.HasUnresolvedOrder(key.Key))
            _watches.TryRemove(watchKey,out _);
        else if (signal == null)
        {
            var (window,basis,retryAt) = await PrepareScalpAsync(config,account,instrument,plan,now,token);
            if (!IsCurrent(config) || !CurrentProfile(plan,instrument.Market) || !IsFeedTarget(instrument)) return;
            var watch = _watches.AddOrUpdate(watchKey, _ => new(instrument,plan,account.Epoch,_clock),
                (_,old) => !old.Protecting && !old.PendingEntry && old.Plan.IssuedAt == plan.IssuedAt && old.Plan.PolicyHash == plan.PolicyHash && old.Invalid == null && old.Epoch == account.Epoch &&
                    old.Item == instrument && old.Session?.Session == window?.Session && old.Plan.AccountKey == key.Key
                    ? old : new(instrument,plan,account.Epoch,_clock));
            watch.Basis = basis;
            watch.SpecRetryAt = retryAt;
            watch.Session = window;
        }
        if (signal != null && (!realtime || hasPosition || pendingBuy + pendingSell > 0 ||
            await ConfirmSignalAsync(signal, token).ConfigureAwait(false) is null))
        {
            signal.Outcome ??= hasPosition ? "이미 보유 중" : pendingBuy + pendingSell > 0 ? "기존 미체결 주문 있음" : "유효한 단타 배정 없음";
            return;
        }

        // 재시작 후 보유분은 있으나 전략이 미배정된 경우 하락 방어 전략으로 자동 보호 연결
        if (hasPosition && assignment is null && requested is null &&
            _catalog.Strategies.TryGetValue("defensive", out var fallbackDef) &&
            SupervisorCatalog.CanManage(fallbackDef, position))
        {
            requested = fallbackDef;
        }

        var switching = requested is not null && (requested.Id != assignment?.StrategyId ||
            !hasPosition && (assignment!.SourceHash != (realtime ? RoslynScriptRunner.ComputeHash(plan!.RealtimeSource!) : _catalog.SourceHashes[requested.Id]) ||
                assignment.Profile != plan?.Profile || assignment.FirstFill != null));
        var currentLivePrice = _feedCoordinator?.LatestPrice(instrument.Market, instrument.Symbol);
        var protection = !hasPosition && blocked && storedOrder?.Opening == true
            ? _store.LoadProtection(key.Key,key.Id)
            : _orderManager.UpdateAndGetProtection(key.Key, key.Id, position, currentLivePrice ?? position.AveragePrice, now);
        _positionSnapshots[key] = (position, protection);

        SupervisorBar[]? entryBars = null;
        SupervisorScriptInput? entryInput = null;
        StockDepth? entryDepth = null;
        SupervisorBar? confirmMinute = null;
        StockSlice? slice = null;
        var continuing = false;
        var stage = "eligibility";
        void RecordEntry(string reason)
        {
            if (hasPosition && !continuing && instrument.Market=="Stock" && stage!="submit" &&
                storedOrder is { Opening:true, Slice: { } child, StrategyId: { } original, PlanIssuedAt: { } issued })
            {
                var why = blocked ? "미체결 또는 대사 대기" :
                    child.Before+storedOrder.KnownFilled>=child.Target ? "목표 수량 도달" :
                    child.Number>=3 ? "최대 분할 횟수 도달" :
                    plan?.Selection.Direction!="buy" ? $"AI 판단 변경 · {plan?.Selection.Direction ?? "운용안 없음"}" :
                    plan.Selection.StrategyId!=original ? "AI 전략 변경" :
                    !sliceEligible ? "운용안 연속성·보유 수량·진입 시간 확인 필요" :
                    stage=="strategy" ? "추가 매수 신호·가격·보호 조건 미충족" : reason;
                _entryLog?.Write(_clock.GetUtcNow(),key.Key,instrument.Id,original,plan?.IssuedAt ?? issued,
                    "slice-review",why,entryBars,entryInput,entryDepth,child,child.FilledPercent(storedOrder.KnownFilled));
            }
            if ((!hasPosition || continuing) && plan?.Selection.Direction is "buy" or "short" &&
                plan.Selection.StrategyId is { } selected && (!realtime || signal != null))
                _entryLog?.Write(_clock.GetUtcNow(), key.Key, instrument.Id, selected, plan.IssuedAt,
                    stage, reason, entryBars, entryInput, entryDepth, slice);
        }

        void Publish(string status, decimal? observedPrice = null)
        {
            if (signal != null && signal.Outcome == null) signal.Outcome = status;
            if (IsManual(instrument)) return;
            if (stage != "submit") RecordEntry(status);
            if (expiredDay && config.Auto && stage!="submit")
                status = $"당일 청산 기한 경과 · {status} · 다음 계좌 점검 시 재확인";
            _rows[key] = Status(account, instrument, plan, assignment, position, protection, observedPrice ?? currentLivePrice, status, storedOrder);
        }

        if (switching && !blocked && SupervisorCatalog.CanManage(requested!, position) && (!realtime ||
            signal != null && config.Auto && _broker.CanSubmitScalp(account.Account,account.Epoch)))
        {
            assignment = realtime
                ? new(key.Key,key.Id,requested!.Id,plan!.RealtimeSource!,RoslynScriptRunner.ComputeHash(plan.RealtimeSource!),now)
                : await _catalog.AssignAsync(key.Key, key.Id, requested!, now, token).ConfigureAwait(false);
            assignment = assignment with { Profile = requested!.Id == plan?.Selection.StrategyId ? plan.Profile : null,
                PolicyHash = requested.Id == plan?.Selection.StrategyId ? plan.PolicyHash : null };
            if (!IsCurrent(config) || !hasPosition && plan != null && !CurrentProfile(plan,instrument.Market)) return;
            _store.Assign(assignment);
            switching = false;
        }

        if (!hasPosition && instrument.Market == "OFuture" && _store.HasUnresolvedOrder(key.Key))
        {
            Publish("해외선물 주문 대사 대기 · 신규 진입 보류");
            return;
        }
        if (!hasPosition && blocked && realtime)
        {
            Publish("단타 실행 중지 · 미체결 또는 접수 대사 대기");
            return;
        }
        if (!hasPosition && storedOrder?.SignalId != null && !blocked &&
            now - storedOrder.At < Policy.Cooldown) { Publish("단타 재진입 대기"); return; }
        if (!hasPosition && realtime && signal == null)
        {
            var mode = config.Auto && _broker is XingSupervisorBroker &&
                _broker.CanSubmitScalp(account.Account,account.Epoch) ? "단타 모의투자" : "단타 관찰";
            Publish(_watches.TryGetValue(watchKey,out var watch) ? $"{mode} · {Describe(watch)}" : "단타 배정 대기");
            return;
        }
        var strategy = assignment == null ? null : RealtimeStrategies.Find(assignment.StrategyId) ??
            _catalog.Strategies.GetValueOrDefault(assignment.StrategyId);
        if (assignment?.ExitBy != null && hasPosition && !config.Auto)
        {
            Publish(assignment.ExitBy <= now ? "청산 기한 경과 · 자동주문 꺼짐" : $"자동주문 꺼짐 · 청산 기한 {assignment.ExitBy:O}");
            return;
        }
        if (!config.Auto || assignment is null || strategy == null)
        {
            Publish(blocked ? "미체결 또는 접수 대사 대기" :
                config.Auto && plan?.NeedsBarRefresh == true ? "관망 · 전략 분봉 보충 대상" :
                config.Auto ? "전략 선택 대기" :
                config.Analysis is null ? "AI 분석 중지" : "분석 전용");
            return;
        }
        if (blocked && instrument.Market == "OFuture" && hasPosition && storedOrder is { Opening: true })
        {
            // Assess protection even when we cannot attribute the holding yet. The account
            // reconciliation above is the only path that releases an unconfirmed entry.
            var frame = _watches.GetValueOrDefault(watchKey)?.Frame;
            var stopPrice = currentLivePrice ?? 0;
            if (frame?.BookAt is { } book && book <= now && now - book <= Policy.MaxBookAge &&
                frame.Bid > 0 && frame.Ask > frame.Bid)
                stopPrice = position.ShortQuantity > 0 ? frame.Ask : frame.Bid;
            var stop = _orderManager.CheckProtectiveStop(position, protection, stopPrice, instrument.MasterTick);
            var trigger = stop?.Tag ?? (assignment.ExitBy <= now ? "holding-deadline" : null);
            if (trigger != null)
            {
                var why = pendingBuy + pendingSell > 0 ? "미체결 잔량 확인 필요" :
                    position.LongQuantity + (decimal)position.ShortQuantity > storedOrder.Order.Quantity
                        ? $"보유 수량이 주문 수량 초과 · 주문 {storedOrder.Order.Quantity}계약 · 롱 {position.LongQuantity} 숏 {position.ShortQuantity}계약 · 계좌 확인 필요"
                        : "진입 체결 증거 대기";
                var message = $"보호 청산 보류 · {trigger} · {why}";
                RiskLog(key.Key, key.Id + " 보호", message);
                Publish(message, stopPrice);
                return;
            }
        }
        if (blocked)
        {
            Publish(switching ? "교체 대기 · 미체결 또는 접수 대사" : "미체결 또는 접수 대사 대기");
            return;
        }

        if (!hasPosition && instrument.Market=="Stock" && !StockScanAllowed(now,false))
        {
            Publish("국내주식 신규 진입 시간 외 · 보유 및 미체결 관리");
            return;
        }
        var canEnter = !killSwitch && valid && !switching && requested?.Id == assignment.StrategyId;
        if (!hasPosition && storedOrder is { Slice: not null, Opening:true } && storedOrder.PlanIssuedAt == plan?.IssuedAt)
        {
            Publish("기존 분할 진입 종료 · 새 운용안 대기");
            return;
        }
        if (!hasPosition && !canEnter)
        {
            Publish(killSwitch ? "일일 손실 한도 도달 · 신규 진입 차단" :
                plan?.ExpiresAt <= now ? "전략 배정 만료 · 재평가 대기" :
                plan?.NeedsBarRefresh == true ? "분봉 보충 대기" : "신규 진입 보류");
            return;
        }

        var applied = assignment.Profile ?? TradingProfile.Default;
        var scalpOrder = strategy.Trigger == "Realtime" || applied.Horizon == "Scalp";
        if (scalpOrder && !_broker.CanSubmitScalp(account.Account,account.Epoch))
        {
            Publish("단타 주문 차단 · 모의투자 로그인과 계좌 확인 필요");
            return;
        }
        TradingWindow? session = null;
        if (applied.Horizon != "Auto")
        {
            var windowProfile=hasPosition && applied is { Horizon:"Swing",HoldingSessions:not null } && assignment.ExitBy!=null
                ? applied with { Horizon="Day",HoldingSessions=1 } : applied;
            session = scalpOrder ? signal?.Watch.Session : await WindowAsync(instrument,windowProfile,now,token);
            if (!IsCurrent(config) || IsManual(instrument)) return;
            if (!hasPosition && (session == null || now >= session.EntryUntil ||
                scalpOrder && signal == null))
            {
                Publish(instrument.Market == "Stock" && _calendar != null && _broker is not IRealtimeSimulation
                    ? session == null ? "진입 세션 미확인 · " + _calendar.CalendarNotice : "신규 진입 마감"
                    : "세션·진입 기한 확인 대기");
                return;
            }
            if (hasPosition && (assignment.FirstFill == null || assignment.ExitBy == null))
            {
                var first = storedOrder?.FirstFill ?? storedOrder?.At ?? now;
                assignment = assignment with { FirstFill = first, SessionId = assignment.SessionId ?? session?.Session,
                    ExitBy = applied.Horizon == "Scalp"
                        ? new[] { first + Policy.MaxHold, assignment.ExitBy ?? DateTimeOffset.MaxValue }.Min()
                        : assignment.ExitBy ?? session?.ExitBy(first,applied,Policy) };
                _store.Assign(assignment);
            }
        }

        stage = "quote";
        var quote = scalpOrder
            ? await ScalpQuoteAsync(instrument,account.Epoch,signal,token).ConfigureAwait(false)
            : expiredDay
            ? await _broker.ReadScalpQuoteAsync(instrument,account.Epoch,token).ConfigureAwait(false)
            : await ReadSupervisorQuoteAsync(instrument, strategy.IntervalMinutes, token).ConfigureAwait(false);
        if (!IsCurrent(config) || IsManual(instrument)) return;
        if (quote.Instrument.Id != key.Id) { Publish("시세 종목 불일치"); return; }
        if (signal != null)
        {
            if (await ConfirmSignalAsync(signal, token).ConfigureAwait(false) is not { } observed) return;
            quote = ApplyFrame(quote, observed);
        }
        if (!hasPosition && applied.Horizon != "Auto" && instrument.Market == "OFuture" &&
            (quote.FinalTradeDay == null || MarketTime.FutureZone(instrument.Exchange) is not { } zone ||
             DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(session!.Flatten,zone).Date) >= quote.FinalTradeDay))
        {
            Publish("월물·최종 거래일 확인 대기");
            return;
        }
        now = _clock.GetUtcNow();
        protection = _orderManager.UpdateAndGetProtection(key.Key, key.Id, position, quote.LastPrice, now);
        _positionSnapshots[key] = (position, protection);

        // 1순위: 보유 포지션 실시간 하드 손절 / 트레일링 스탑 즉시 반응
        SupervisorScriptOrder? order = null;
        var isProtectiveStop = false;
        if (hasPosition)
        {
            var tickSize = instrument.Market == "Stock" ? SupervisorOrderRules.StockTick(quote.LastPrice, quote.IsFund) : quote.TickSize;
            var stopPrice = applied.Horizon != "Scalp" ? quote.LastPrice :
                position.LongQuantity > 0 ? Math.Min(quote.LastPrice,quote.BestBid) : Math.Max(quote.LastPrice,quote.BestAsk);
            order = _orderManager.CheckProtectiveStop(position, protection, stopPrice, tickSize);
            if (applied.Horizon == "Scalp" && order != null)
                order = order with { LimitPrice = order.Side == SupervisorOrderSide.Sell ? quote.BestBid : quote.BestAsk };
            var reverse = applied.Horizon == "Scalp" && _watches.TryGetValue(watchKey,out var currentWatch) &&
                currentWatch is { Protecting: true, Invalid: null, Frame: { } latest } && latest.ValidUntil > now &&
                latest.Direction == (position.LongQuantity > 0 ? -1 : 1);
            var stalled = applied.Horizon == "Scalp" && assignment.FirstFill is { } filled &&
                now >= filled.AddSeconds(45) && position.AveragePrice > 0 &&
                (position.LongQuantity > 0 ? quote.BestBid > 0 && quote.BestBid <= position.AveragePrice :
                    quote.BestAsk >= position.AveragePrice);
            if (applied.Horizon == "Scalp" && (order != null || reverse || stalled || assignment.ExitBy <= now) &&
                (quote.ObservedAt > now || now-quote.ObservedAt > Policy.MaxTradeAge ||
                 quote.BookObservedAt is not { } observed || observed > now || now-observed > Policy.MaxBookAge ||
                 quote.BestBid <= 0 || quote.BestAsk <= quote.BestBid))
            {
                Publish("단타 미청산 · 신선한 양방향 호가 대기");
                return;
            }
            if (applied.Horizon == "Scalp" && position.LongQuantity > 0 && position.SellableQuantity <= 0)
            {
                Publish("단타 보유 · 매도 가능 수량 대기",quote.LastPrice);
                return;
            }
            var targetHit=AutoHorizon.Reached(assignment.ProfitTarget,position,quote,now);
            if (order == null && (reverse || stalled || assignment.ExitBy <= now || targetHit ||
                applied.Horizon == "Swing" && instrument.Market == "OFuture" &&
                (quote.EntryMargin <= 0 || quote.FinalTradeDay == null || session == null)))
            {
                var buy = position.ShortQuantity > 0;
                order = new SupervisorScriptOrder(buy ? SupervisorOrderSide.Buy : SupervisorOrderSide.Sell,
                    buy ? position.ShortQuantity : position.SellableQuantity, buy ? quote.BestAsk : quote.BestBid)
                    { Tag = assignment.ExitBy <= now ? "holding-deadline" : reverse ? "strategy-invalidated" : stalled ? "no-progress" : targetHit ? "profit-target" : "session-risk" };
            }
            isProtectiveStop = order is not null;
        }

        Func<bool>? accountCurrent = null;
        entryBars = quote.Bars;
        stage = "bars";
        SupervisorBar? decisionBar = quote.Bars.LastOrDefault();
        if (!isProtectiveStop)
        {
            if (signal == null && (decisionBar is not { } bar || now - bar.ClosedAt > TimeSpan.FromMinutes(strategy.IntervalMinutes + 2)))
            {
                Publish("최신 완성봉 대기", quote.LastPrice);
                return;
            }
            if (signal == null && storedOrder?.Bar >= decisionBar!.ClosedAt.UtcTicks)
            {
                Publish("완성봉 처리 완료", quote.LastPrice);
                return;
            }

            var input = new SupervisorScriptInput(quote.Bars, quote.LastPrice, quote.TickSize,
                position.LongQuantity, position.ShortQuantity, position.SellableQuantity, pendingBuy, pendingSell, position.AveragePrice,
                canEnter && plan?.Selection.Direction == "buy", canEnter && plan?.Selection.Direction == "short")
            {
                Market = instrument.Market,
                Symbol = instrument.Symbol,
                BestBid = quote.BestBid,
                BestAsk = quote.BestAsk
            };
            stage = "strategy";
            entryInput = input;
            if (signal != null)
            {
                var buy = signal.Frame.Direction > 0;
                if (buy ? !input.CanEnterLong : !input.CanEnterShort) { Publish("배정 방향으로 신규 진입 불가"); return; }
                var limit = buy ? quote.BestAsk : quote.BestBid;
                order = new(buy ? SupervisorOrderSide.Buy : SupervisorOrderSide.Sell,1,limit)
                { AutoSize = true, StopLossPrice = limit + (buy ? -3 : 3) * quote.TickSize, Tag = assignment.StrategyId };
            }
            else if (strategy.Trigger != "Realtime")
            {
                try { order = await _catalog.EvaluateAsync(assignment, input, token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    RecordEntry($"전략 실행 실패 · {ex.GetType().Name}");
                    throw;
                }
            }
            if (!IsCurrent(config) || IsManual(instrument)) return;
            // Exit/stop decisions always win. Recheck the original entry signal on the next closed bar.
            if (order == null && sliceEligible && !switching && protection != null &&
                position.SellableQuantity == position.LongQuantity && position.ShortQuantity == 0 &&
                (applied.Horizon == "Auto" || session != null && now < session.EntryUntil) &&
                quote.LastPrice <= storedOrder!.Order.LimitPrice && quote.LastPrice > protection.StopLossPrice)
            {
                var probe = new SupervisorScriptInput(quote.Bars,quote.LastPrice,quote.TickSize,0,0,0,0,0,0,true,false)
                    { Market=instrument.Market, Symbol=instrument.Symbol, BestBid=quote.BestBid, BestAsk=quote.BestAsk };
                var next = await _catalog.EvaluateAsync(assignment,probe,token).ConfigureAwait(false);
                if (next is { Side: SupervisorOrderSide.Buy, AutoSize:true } &&
                    next.LimitPrice <= storedOrder.Order.LimitPrice && next.StopLossPrice <= protection.StopLossPrice &&
                    next.LimitPrice > protection.StopLossPrice)
                {
                    continuing = true;
                    input = input with { CanEnterLong=true };
                    entryInput = probe;
                    order = next;
                }
            }
            if (hasPosition && instrument.Market == "Stock" && order?.Side == SupervisorOrderSide.Buy && !continuing)
            { Publish("기존 보유분 추가 진입 차단"); return; }
            if (input.RecordedTraces.Count > 0)
            {
                RecordChartTrace(instrument, assignment.StrategyId, decisionBar!.ClosedAt, input.RecordedTraces.ToArray());
            }
            if (order is null)
            {
                Publish(switching ? "교체 대기 · 기존 전략이 보유분 관리" :
                    $"전략 실행 중 ({strategy.Label}) · {input.EntryWaitReason ?? "조건 대기"}", quote.LastPrice);
                return;
            }

            if (!hasPosition || continuing)
            {
                stage = "preflight";
                // Revalidate the order history before sizing, even on the fast demo path.
                if (signal != null && await ConfirmSignalAsync(signal, token).ConfigureAwait(false) is null) return;
                // Bound only the read. Never cancel an order in flight when its signal expires.
                (SupervisorAccountState fresh, Func<bool> current, bool reusedBalance) check;
                if (signal == null)
                    check = await _accounts.PreflightAsync(account.Account,token).ConfigureAwait(false);
                else
                {
                    signal.Preflight = _clock.GetUtcNow();
                    var remaining = signal.Frame.ValidUntil!.Value - signal.Preflight.Value;
                    if (remaining <= TimeSpan.Zero) { signal.Outcome = "신호 만료"; return; }
                    using var deadline = new CancellationTokenSource(remaining,_clock);
                    using var read = CancellationTokenSource.CreateLinkedTokenSource(token,deadline.Token);
                    var started = System.Diagnostics.Stopwatch.GetTimestamp();
                    try
                    {
                        check = await _accounts.PreflightAsync(account.Account,read.Token,
                            fastDemo: account.Account.Market == "Stock" && profile.Style == "공격적" &&
                                !_store.HasUnresolvedOrder(account.Account.Key)).ConfigureAwait(false);
                        signal.ReusedBalance = check.reusedBalance;
                    }
                    catch (OperationCanceledException) when (deadline.IsCancellationRequested && !token.IsCancellationRequested)
                    {
                        signal.Outcome = "계좌 검사 중 신호 만료";
                        return;
                    }
                    finally { signal.AccountCheckMs = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds; }
                }
                var (fresh, current, _) = check;
                accountCurrent = current;
                var freshPosition = fresh.Positions.GetValueOrDefault(instrument.Symbol);
                var changedPosition = continuing ? freshPosition != position :
                    freshPosition is { LongQuantity: not 0 } or { ShortQuantity: not 0 };
                if (fresh.Incomplete || fresh.EntryRestricted || !current() || fresh.Epoch != config.Epoch || fresh.Account.Key != key.Key || fresh.TradeDay != account.TradeDay ||
                    changedPosition ||
                    fresh.Orders.Any(o => o.Symbol == instrument.Symbol && o.Remaining > 0) ||
                    risk != RiskSettings || _orderManager.IsKillSwitchActive(fresh, risk))
                {
                    _accounts.Invalidate(key.Key);
                    Publish(fresh.Incomplete || fresh.EntryRestricted ? "계좌 평가액·잔고 확인 대기" : fresh.Epoch != config.Epoch || fresh.Account.Key != key.Key || fresh.TradeDay != account.TradeDay
                        ? "계좌 또는 거래일 변경" :
                        changedPosition ? "계좌 재조회 시 보유 상태 변경" :
                        fresh.Orders.Any(o => o.Symbol == instrument.Symbol && o.Remaining > 0) ? "계좌 재조회 시 미체결 주문 있음" :
                        risk != RiskSettings ? "리스크 설정 변경" : !current() ? "계좌 조회 후 상태 변경" :
                        "일일 손실 한도 도달", quote.LastPrice);
                    return;
                }
                account = fresh;
                if (LatestScan is { } scan) RememberAccount(fresh,scan);
                else _lastAccountStates[key.Key] = fresh;
                if (signal != null)
                {
                    if (await ConfirmSignalAsync(signal, token).ConfigureAwait(false) is not { } latest) return;
                    quote = ApplyFrame(quote, latest);
                }
            }
            if ((!hasPosition || continuing) && applied.HoldingSessions!=null &&
                (order.StopLossPrice is not >0 || applied.TargetR!=null && AutoHorizon.Target(applied,order,quote.TickSize)==null))
            { Publish("자동 투자 기간 · 전략 보호선 또는 목표가 미확인"); return; }
            stage = "sizing";
            var (sizedOrder, sizingRejection) = PositionSizer.SizeOrder(account, quote, input, order, risk);
            if (sizedOrder is null)
            {
                Publish(sizingRejection ?? "자금 배분 기준 미충족", quote.LastPrice);
                return;
            }
            order = sizedOrder;
            if ((!hasPosition || continuing) && instrument.Market == "Stock" && !scalpOrder)
            {
                stage = "entry-book";
                if (assignment.StrategyId=="vwap-reclaim" && decisionBar is { } basis &&
                    _clock.GetUtcNow()-basis.ClosedAt>=TimeSpan.FromMinutes(1))
                {
                    var asOf=_clock.GetUtcNow();
                    if (asOf-basis.ClosedAt>=TimeSpan.FromMinutes(2))
                    { Publish("진입 신호 기한 경과 · 새 완성봉 대기"); return; }
                    confirmMinute=_feedCoordinator?.AnalysisBars(instrument,1,account.Epoch,asOf).LastOrDefault();
                    if (_calendar!=null && (confirmMinute==null || asOf-confirmMinute.ClosedAt>=TimeSpan.FromMinutes(1)))
                    {
                        var local=await _calendar.GetBarsAsync(new(instrument,1,1),
                            new(MarketUse.LocalOnly,asOf,KnownAtUtc:asOf),token).ConfigureAwait(false);
                        if (local.Items.LastOrDefault() is { Valid:true, DateOnly:false } b && b.ReceivedUtc<=asOf)
                            confirmMinute=new(b.ClosedUtc,b.Open,b.High,b.Low,b.Close,b.Volume);
                    }
                }
                // t1101 only, no second chart request. Never increase the strategy's limit.
                var snapshot = await _broker.ReadScalpQuoteAsync(instrument,account.Epoch,token).ConfigureAwait(false);
                entryDepth = new(account.Epoch,snapshot.BookObservedAt,snapshot.BookReceivedAt ?? DateTimeOffset.MinValue,
                    snapshot.BestBid,snapshot.BestAsk,snapshot.BidDepth,snapshot.AskDepth);
                var checkedAt = _clock.GetUtcNow();
                if (snapshot.Instrument.Id != instrument.Id || !snapshot.Tradable || !IsCurrent(config))
                { Publish("진입 호가 종목·거래 상태 미확인"); return; }
                if (entryDepth.Reject(checkedAt,order.LimitPrice,0) is { } invalid)
                { Publish(invalid); return; }
                if (order.StopLossPrice is { } stop && (snapshot.LastPrice <= stop || entryDepth.Bid <= stop))
                { Publish("주문 전 손절 기준 도달"); return; }
                if (StockEntrySignal.Reject(assignment.StrategyId,decisionBar!,checkedAt,
                    Math.Min(snapshot.LastPrice,entryDepth.Bid),order.StopLossPrice,confirmMinute) is { } failure)
                { Publish(failure); return; }
                slice = StockSlice.Create(order.Quantity,entryDepth,quote.Bars,strategy.IntervalMinutes,checkedAt,
                    continuing ? storedOrder!.Slice : null);
                if (slice == null) { Publish("분할 진입 한도 또는 최근 거래량 부족"); return; }
                order = order with { Quantity=slice.Quantity };
                quote = snapshot with { Bars=quote.Bars };
            }
            if (!hasPosition && signal != null)
            {
                if (await ConfirmSignalAsync(signal, token).ConfigureAwait(false) is not { } depth) return;
                var available = Math.Min(signal.Frame.EntryDepth, depth.EntryDepth);
                if (available <= 0) { Publish("진입 최우선 호가 잔량 확인 대기"); return; }
                order = order with { Quantity = Math.Min(order.Quantity,available) };
            }

            stage = "risk";
            if (SupervisorOrderRules.Reject(account, quote, input, order, _clock.GetUtcNow()) is { } rejection)
            {
                Publish(rejection, quote.LastPrice);
                return;
            }
        }
        else
        {
            var stopInput = new SupervisorScriptInput(quote.Bars, quote.LastPrice, quote.TickSize,
                position.LongQuantity, position.ShortQuantity, position.SellableQuantity, pendingBuy, pendingSell, position.AveragePrice,
                false, false);
            if (SupervisorOrderRules.Reject(account, quote, stopInput, order!, _clock.GetUtcNow()) is { } stopRejection)
            {
                Publish(stopRejection, quote.LastPrice);
                return;
            }
        }

        var opening = continuing || position.LongQuantity == 0 && position.ShortQuantity == 0;
        var verifyExit = !opening && (cachedHolding || instrument.Market == "OFuture" ||
            applied.Horizon=="Day" && assignment.ExitBy <= _clock.GetUtcNow());
        if (verifyExit)
        {
            var check = await _accounts.PreflightAsync(account.Account, token, exit: true).ConfigureAwait(false);
            var canExit=SupervisorAccountReader.CanExitHolding(account,check.State,position,out var exposureChanged);
            var current=check.StillCurrent();
            if (!current || !canExit ||
                SupervisorOrderRules.InFlight(_store.LastOrder(key.Key, key.Id)) ||
                !SupervisorOrderRules.Reduces(position, order!))
            {
                Publish("청산 보류 · 잔고 변동 또는 중복 주문 확인 필요");
                if (current && exposureChanged) WakeExecution();
                return;
            }
            account = check.State;
            accountCurrent = check.StillCurrent;
            var checkedAt = _clock.GetUtcNow();
            if (instrument.Market == "OFuture" && scalpOrder && isProtectiveStop &&
                (checkedAt - quote.ObservedAt > Policy.MaxTradeAge || quote.BookObservedAt is not { } bookAt ||
                 checkedAt - bookAt > Policy.MaxBookAge))
            {
                quote = await ScalpQuoteAsync(instrument, account.Epoch, null, token).ConfigureAwait(false);
                if (quote.BestBid <= 0 || quote.BestAsk <= quote.BestBid) { Publish("보호 청산 호가 확인 대기"); return; }
                order = order! with { LimitPrice = order!.Side == SupervisorOrderSide.Buy ? quote.BestAsk : quote.BestBid };
                var input = new SupervisorScriptInput(quote.Bars, quote.LastPrice, quote.TickSize,
                    position.LongQuantity, position.ShortQuantity, position.SellableQuantity, 0, 0, position.AveragePrice, false, false);
                if (SupervisorOrderRules.Reject(account, quote, input, order, _clock.GetUtcNow()) is { } why)
                { Publish(why); return; }
            }
        }
        var barStamp = isProtectiveStop || signal != null
            ? Math.Max((storedOrder?.Bar ?? 0) + 1, _clock.GetUtcNow().UtcTicks)
            : decisionBar!.ClosedAt.UtcTicks;

        bool Current()
        {
            bool Block(string reason)
            {
                if (signal != null) signal.Outcome ??= reason;
                RecordEntry(reason);
                return false;
            }

            if (IsManual(instrument)) return Block("사용자 관심 목록에 등록되어 AI 운용 제외");
            if (opening && assignment.StrategyId=="minute-breakout" && !_broker.CanSubmitScalp(account.Account,account.Epoch))
                return Block("1분 거래량 돌파는 모의투자 전용");
            if (account.Incomplete || opening && account.EntryRestricted) return Block("계좌 평가액·잔고 확인 대기");
            if (account.ConnectionGeneration != _broker.ConnectionGeneration) return Block("통신 복구 후 계좌 재조회 필요");
            if (!IsCurrent(config) || !config.Auto) return Block("자동매매 설정 또는 로그인 변경");
            var at = _clock.GetUtcNow();
            if (!opening && (at < quote.SessionOpen || at >= quote.SessionClose)) return Block("청산 가능 세션 외");
            if (expiredDay && !SupervisorOrderRules.DayExitBookReady(quote,instrument,at))
                return Block("당일 청산 보류 · 최신 매수 호가 확인 필요");
            if (scalpOrder)
            {
                if (!_broker.CanSubmitScalp(account.Account,account.Epoch)) return Block("모의투자 서버·계좌 변경");
                if (at >= quote.SessionClose) return Block("거래 세션 종료");
                if (signal == null && (at-quote.ObservedAt > Policy.MaxTradeAge || !(at-quote.BookObservedAt <= Policy.MaxBookAge)))
                    return Block("체결·호가 유효시간 경과");
            }
            if (at-account.ObservedAt >= TimeSpan.FromMinutes(2)) return Block("계좌 조회 유효시간 경과");
            if (at-quote.ObservedAt >= TimeSpan.FromMinutes(2)) return Block("시세 유효시간 경과");
            if (!opening && order?.Tag=="profit-target" &&
                !AutoHorizon.Reached(assignment.ProfitTarget,position,_feedCoordinator?.WithLatestBook(quote) ?? quote,at))
                return Block("목표가 청산 호가 변경 또는 지연");
            if (!opening) return !verifyExit || accountCurrent?.Invoke() == true &&
                (instrument.Market != "OFuture" || at >= account.ObservedAt && at - account.ObservedAt < TimeSpan.FromSeconds(10));
            if (_reconcile.ContainsKey(key.Key)) return Block("계좌 대사 대기");
            if (instrument.Market=="Stock" && _store.UnresolvedOrders(key.Key).Any(o =>
                o.State is "pending" or "unknown" && (o.InstrumentId != key.Id || o.Bar != barStamp)))
                return Block("이전 전송 결과 미확인 · 주문 대사 대기");
            if (_urgentProtection.ContainsKey(key.Key)) return Block("보유 포지션 보호 우선");
            if (instrument.Market=="Stock" && _deadlines.Any(d=>d.Key.Account==key.Key && d.Value<=at))
                return Block("청산·취소 기한 경과 건 확인 우선");
            if (accountCurrent?.Invoke() != true) return Block("전송 전 계좌 상태 변경");
            if (!SupervisorOrderRules.FutureBookAllowsEntry(_feedCoordinator?.WithLatestBook(quote) ?? quote,_clock.GetUtcNow()))
                return Block("해외선물 호가 지연 또는 스프레드 초과");
            if (risk != RiskSettings || killSwitch) return Block("리스크 설정 또는 손실 한도 변경");
            if (plan == null || !CurrentProfile(plan,instrument.Market)) return Block("투자 설정 변경 또는 배정 없음");
            if (at >= session?.EntryUntil) return Block("신규 진입 마감");
            if (session != null && instrument.Market == "Stock" && _calendar != null && _broker is not IRealtimeSimulation)
            {
                var currentWindow = TradingWindow.Resolve(instrument,applied,_calendar.StockCalendar(at),at,Policy);
                if (currentWindow == null || currentWindow.EntryUntil < session.EntryUntil ||
                    currentWindow.Flatten < session.Flatten) return Block("전송 전 KRX 거래 시간 변경");
            }
            if (signal != null)
            {
                var latest = signal.Watch.Frame;
                if (!SignalCurrent(signal, latest)) return false;
                if (latest!.EntryDepth < order!.Quantity) return Block("전송 직전 최우선 호가 잔량 감소");
            }
            if (instrument.Market == "Stock" && !StockScanAllowed(at,false)) return Block("국내주식 신규 진입 시간 종료");
            if (entryDepth != null)
            {
                var live = _feedCoordinator?.LatestEntryDepth(instrument.Symbol,account.Epoch);
                if (live != null && live.ReceivedAt > entryDepth.ReceivedAt) entryDepth = live;
                if (StockEntrySignal.Reject(assignment.StrategyId,decisionBar!,at,entryDepth.Bid,
                    order!.StopLossPrice,confirmMinute) is { } stale) return Block(stale);
                if (order!.StopLossPrice is { } stop && entryDepth.Bid <= stop)
                    return Block("전송 전 손절 기준 도달");
                if (entryDepth.Reject(_clock.GetUtcNow(),order.LimitPrice,order.Quantity) is { } invalid)
                    return Block(invalid);
            }
            if (plan.ExpiresAt <= _clock.GetUtcNow()) return Block("전략 배정 만료");
            return _store.Plans(key.Key).Any(row => row.Selection.InstrumentId == key.Id && row.IssuedAt == plan.IssuedAt &&
                (applied.HoldingSessions==null || row.Profile==applied && row.PolicyHash==assignment.PolicyHash &&
                    row.Selection.Direction==plan.Selection.Direction && row.Selection.StrategyId==assignment.StrategyId))
                || Block("전략 재배정");
        }

        if (signal != null && await ConfirmSignalAsync(signal, token).ConfigureAwait(false) is null) return;
        if (!Current())
        {
            if (expiredDay && IsCurrent(config)) Publish("전송 직전 계좌·호가 재확인 필요");
            return;
        }

        storedOrder = new(key.Key, key.Id, barStamp, _clock.GetUtcNow(), order!, null, "pending")
        { Slice = slice, StrategyId = assignment.StrategyId, Horizon = assignment.Profile?.Horizon, SourceHash = assignment.SourceHash, PlanIssuedAt = plan?.IssuedAt, Opening = opening, SignalId = signal?.SignalId,
            AutoSessions=applied.HoldingSessions,
            ProfitTarget=opening && !continuing ? AutoHorizon.Target(applied,order!,quote.TickSize) : assignment.ProfitTarget,
            PlannedExit=opening && !continuing ? session?.Flatten : assignment.ExitBy,
            ScalpTradeId = signal?.SignalId ?? (scalpOrder && !opening ? assignment.ScalpTradeId : null),
            EntryBasis = !opening && instrument.Market=="Stock" ? position.AveragePrice : null,
            ReviewEnvironment = !opening && instrument.Market=="Stock" ? _calendar?.EnvironmentId : null,
            QuantityBeforeScalpOrder = scalpOrder || instrument.Market == "OFuture" ? Math.Max(position.LongQuantity,position.ShortQuantity) : null,
            TradingDay = account.TradeDay != default ? account.TradeDay.ToString("yyyyMMdd") :
                instrument.Market == "Stock" ? _clock.GetUtcNow().ToOffset(TimeSpan.FromHours(9)).ToString("yyyyMMdd") :
                session?.Session.Split('/')[0].Replace("-","") };
        stage = "submit";
        if (signal == null)
        {
            if (!_store.Reserve(storedOrder)) { RecordEntry("주문 예약 중복"); return; }
        }
        else
        {
            storedOrder = _store.ReserveSignal(storedOrder);
            if (storedOrder == null) { signal.Outcome = "중복 신호 또는 처리 중인 주문 존재"; RecordEntry(signal.Outcome); return; }
        }
        try
        {
            if (opening && !continuing && session != null)
            {
                var reference = signal?.Frame.Windows.FirstOrDefault(w=>w.Seconds==10);
                var level = reference == null ? (decimal?)null :
                    (assignment.StrategyId == RealtimeStrategies.PullbackId) == (signal!.Frame.Direction > 0)
                        ? reference.Low : reference.High;
                assignment = assignment with { SessionId = session.Session, ExitBy = session.Flatten, EntryLevel = level,
                    ProfitTarget=storedOrder.ProfitTarget,
                    ScalpTradeId = signal?.SignalId };
                _store.Assign(assignment);
                _deadlines[key] = session.Flatten;
            }
            if (!Current())
            {
                storedOrder = storedOrder with { State = "unsent", LastOrderIssue = signal?.Outcome ?? "전송 직전 주문 조건 변경" };
                return;
            }
            var dispatch = _clock.GetUtcNow();
            var response = await _broker.SubmitAsync(account, quote, order!, Current, token).ConfigureAwait(false);
            // A failed validation is unsent. Without a receipt after Request we
            // still require reconciliation, even if a broker message was received.
            var issue = response.BrokerNumber != null ? null :
                response.Attempted ? (response.Reason == null ? "응답 불명" : $"접수 미확인 · {response.Reason}") :
                signal?.Outcome ?? response.Reason ?? "브로커 전송 전 검사 미통과";
            if (signal != null)
            {
                if (response.Attempted) signal.Dispatch = dispatch;
                signal.Outcome = issue ?? "접수";
            }
            storedOrder = storedOrder with
            {
                BrokerNumber = response.BrokerNumber,
                LastOrderIssue = issue,
                State = response.BrokerNumber is not null ? "accepted" : response.Attempted ? "unknown" : "unsent"
            };

            if (signal != null && storedOrder.State is "accepted" or "unknown")
                signal.Watch.PendingEntry = true;
            if (storedOrder.State == "accepted")
            {
                if (opening)
                {
                    var cancelAt = storedOrder.At.AddSeconds(risk.UnfilledEntryCancelSeconds);
                    if (!_deadlines.TryGetValue(key,out var existing) || existing > cancelAt) _deadlines[key] = cancelAt;
                }
                Monitoring.Record(account.Account, instrument.Id, "주문 접수",
                    order!.Side == SupervisorOrderSide.Buy ? "매수 접수" : "매도 접수");
                if (opening && !continuing)
                    _orderManager.RecordEntryProtection(key.Key, key.Id, order!.LimitPrice, order, _clock.GetUtcNow());
                // Keep protection until the account confirms that the exit actually filled.

                RecordChartEvent(
                    instrument.Market,
                    instrument.Symbol,
                    (double)order!.LimitPrice,
                    order.Quantity,
                    order.Side == SupervisorOrderSide.Buy ? "BUY" : "SELL",
                    opening ? OFutureChartEventKind.Entry : OFutureChartEventKind.Exit,
                    assignment.StrategyId,
                    isProtectiveStop ? $"AI 방어청산({order.Tag})" : $"AI 주문접수 #{storedOrder.BrokerNumber}");

                _accountService?.NotifyAccountTraded(account.Account.Number);
                WakeExecution();
            }
        }
        catch
        {
            if (signal != null) signal.Outcome = "응답 불명";
            storedOrder = storedOrder with { State = "unknown" };
            throw;
        }
        finally
        {
            _accounts.Invalidate(key.Key);
            _store.RecordOrder(storedOrder);
            RecordEntry(storedOrder.State);
            if (storedOrder.LastOrderIssue is { } detail)
            {
                var orderStage = storedOrder.State == "unsent" ? "주문 미전송" : "주문 확인 필요";
                _log.Log($"[AI 운용 {orderStage}] {instrument.Symbol} · {detail}");
                Monitoring.Record(account.Account, instrument.Id, orderStage, detail);
            }
        }
        Publish(storedOrder.State == "accepted"
            ? (isProtectiveStop ? "손절·방어 주문 접수 · 대사 대기" : $"주문 접수({order!.Quantity}단위) · 대사 대기")
            : storedOrder.LastOrderIssue ?? "주문 전송 상태 확인", quote.LastPrice);
    }

    private void RecordChartEvent(string market, string symbol, double price, long quantity, string action,
        OFutureChartEventKind kind, string strategy, string detail)
    {
        var key = $"{market}/{symbol.ToUpperInvariant()}";
        var list = _chartEvents.GetOrAdd(key, _ => new List<OFutureChartEvent>());
        var localTime = market == "Stock"
            ? TimeZoneInfo.ConvertTime(_clock.GetUtcNow(), MarketTime.Seoul).DateTime
            : DateTime.Now;
        var ev = new OFutureChartEvent(Guid.NewGuid(), localTime, price, quantity, action, kind, symbol,
            $"AI:{strategy}", "AI운용", Detail: detail)
        {
            PublishedAtUtc = DateTime.UtcNow
        };
        lock (list)
        {
            list.Add(ev);
            if (list.Count > 100)
                list.RemoveAt(0);
        }
    }

    private void RecordChartTrace(SupervisorInstrument instrument, string strategyId, DateTimeOffset closedAtUtc,
        StrategyTraceValue[] values)
    {
        var key = $"{instrument.Market}/{instrument.Symbol.ToUpperInvariant()}";
        var list = _chartTraces.GetOrAdd(key, _ => new List<StrategyTraceFrame>());
        DateTime localTime;
        if (instrument.Market == "Stock")
        {
            localTime = TimeZoneInfo.ConvertTime(closedAtUtc, MarketTime.Seoul).DateTime;
        }
        else
        {
            var zone = MarketTime.FutureZone(instrument.Exchange);
            localTime = zone is not null
                ? TimeZoneInfo.ConvertTime(closedAtUtc, zone).DateTime
                : closedAtUtc.LocalDateTime;
        }

        var frame = new StrategyTraceFrame(instrument.Symbol, $"AI:{strategyId}", localTime, values);
        lock (list)
        {
            list.Add(frame);
            if (list.Count > 300)
                list.RemoveAt(0);
        }
    }

    private static SupervisorStatus Status(SupervisorAccountState account, SupervisorInstrument instrument, SupervisorPlan? plan,
        SupervisorAssignment? assignment, SupervisorPosition? position, SupervisorPositionProtection? protection,
        decimal? lastPrice, string state, SupervisorSubmission? order) =>
        new(instrument.Id, instrument.Name, account.Account.Label, plan?.Selection.Direction ?? "watch",
            (assignment?.Profile is { HoldingSessions:not null } held && position is { LongQuantity:>0 } or { ShortQuantity:>0 }
                ? $"보유 {held.Label}" + (assignment.ExitBy is { } due ? $" · 청산 {TimeZoneInfo.ConvertTime(due,MarketTime.Seoul):MM/dd HH:mm} KST" : "") +
                    (assignment.ProfitTarget is { } target ? $" · 목표가 {target:G10}" : "") + " / " : "") +
            (plan?.Selection.Reason ?? "운용안 대기"),
            plan?.ExpiresAt, assignment?.StrategyId, state, order is null ? null :
            $"{order.Order.Side} {order.Order.Quantity} @ {order.Order.LimitPrice} · {order.State} · 체결 {order.Filled}",
            position is null || (position.LongQuantity == 0 && position.ShortQuantity == 0)
                ? "보유 없음"
                : $"매수 {position.LongQuantity} · 매도 {position.ShortQuantity} (평단 {position.AveragePrice:G8})",
            plan?.Evidence ?? [])
        {
            ScalpMonitoring = plan?.Profile?.Horizon == "Scalp",
            StopLossPrice = protection?.StopLossPrice,
            TrailingStopPercent = protection?.TrailingStopPercent,
            LastPrice = lastPrice
        };

    private bool IsCurrent(Settings config) => ReferenceEquals(config, Volatile.Read(ref _settings)) &&
        config.Epoch is not null && _broker.Epoch == config.Epoch && !_stop.IsCancellationRequested;

    private bool IsAnalysisCurrent(Settings config) => config.Analysis is not null &&
        ReferenceEquals(config.Analysis, Volatile.Read(ref _settings).Analysis) &&
        config.Epoch is not null && _broker.Epoch == config.Epoch && !_stop.IsCancellationRequested;

    private void SetMessage(string message) => Volatile.Write(ref _message, message);

    private void NotifyStateChanged()
    {
        try { StateChanged?.Invoke(); }
        catch { }
    }

    private void Report(string operation, Exception ex)
    {
        SetMessage($"{operation} · {ex.Message}");
        var detail = ex.InnerException is { } inner ? $"{ex.Message} ({inner.GetType().Name}: {inner.Message})" : ex.Message;
        _log.Log($"AI 운용 {operation} · {ex.GetType().Name}: {detail}");
        NotifyStateChanged();
    }

    public async ValueTask DisposeAsync()
    {
        Dispose();
        try { await Task.WhenAll(_workers).ConfigureAwait(false); }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        try { await Task.WhenAll(_signalJobs.Keys).ConfigureAwait(false); }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed,1) != 0) return;
        if (_market is not null)
        {
            _market.TradeObserved -= OnTrade;
            _market.WatchlistChanged -= OnWatchlistChanged;
        }
        if (_feedCoordinator is not null)
        {
            _feedCoordinator.BarCompleted -= OnCompletedBar;
            _feedCoordinator.LiveTickObserved -= OnLiveTick;
            _feedCoordinator.Sample -= OnSample;
            _feedCoordinator.RegistrationsChanged -= OnRegistrationsChanged;
        }
        if (_accountService is not null)
        {
            _accountService.StockBrokerEventObserved -= OnStockBrokerEvent;
            _accountService.StockBrokerEventMissed -= OnStockBrokerEventMissed;
        }
        _stop.Cancel();
        _controls.Sync(-1,[],false);
        StopAnalysis();
        _executionSignal.Dispose();
    }
}
