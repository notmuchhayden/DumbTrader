using System.Collections.Concurrent;
using DumbTrader.Models;

namespace DumbTrader.Services;

internal interface ISupervisorAnalyst
{
    Task<SupervisorPlan[]> PlanAsync(SupervisorAccountState account, SupervisorUniverse universe, CancellationToken token);
}

internal sealed partial class MarketSupervisor : IDisposable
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
    private readonly ConcurrentDictionary<string, (DateTimeOffset At, double Price)> _tradeBaselines = new();

    private Settings _settings = new([], null, false, null);
    private SupervisorUniverse? _universe;
    private SupervisorRiskSettings _riskSettings;
    private int _runAnalysis;
    private int _started;

    private long _lastTickWakeTicks;
    private string _message = "운용할 계좌를 선택하세요.";

    public event Action? StateChanged;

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
        StrategyCandidateRepository? costOptions = null, ResearchStore? research = null, SupervisorLab? lab = null)
    {
        _broker = broker;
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
    }

    internal IReadOnlyCollection<SupervisorStrategy> Strategies => _catalog.Strategies.Values.ToArray();
    internal SupervisorAccount[] Accounts => Volatile.Read(ref _settings).Accounts;
    internal bool AnalysisEnabled => Volatile.Read(ref _settings) is { Analysis: not null } options && IsCurrent(options);
    internal MonitoringDecisionJournal Monitoring { get; }
    internal SupervisorUniverse? LatestScan => Volatile.Read(ref _universe);

    internal bool IsMonitoringCurrent(MonitoringDecision decision)
    {
        var config = Volatile.Read(ref _settings);
        return config.Analysis is { } analysis && analysis.StartedAt <= decision.StartedAtUtc && IsAnalysisCurrent(config)
            && config.Accounts.Any(a => a.Market == decision.Market && MonitoringDecisionJournal.Key(a) == decision.AccountKey)
            && Monitoring.IsActive(decision);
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
        return _rows.Where(row => keys.Contains(row.Key.Account) && (instrumentId is null || row.Key.Instrument == instrumentId))
            .Select(row => row.Value).OrderBy(row => row.AccountLabel).ThenBy(row => row.InstrumentId).ToArray();
    }

    internal SupervisorInstrument[] PendingFutureItems() =>
        AnalysisEnabled ? _feedCoordinator?.AnalysisTargets("OFuture") ?? [] : [];

    internal (SupervisorInstrument Instrument, SupervisorStatus Status)[] GetActiveMarketItems(string market)
    {
        var keys = Accounts.Where(a => a.Market == market).Select(a => a.Key).ToHashSet(StringComparer.Ordinal);
        if (keys.Count == 0) return [];

        var list = new List<(SupervisorInstrument, SupervisorStatus)>();
        foreach (var (key, status) in _rows)
        {
            if (!keys.Contains(key.Account)) continue;
            if (!_activeInstruments.TryGetValue(key, out var inst) || inst.Market != market) continue;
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
            if (!_activeInstruments.TryGetValue((accountKey, instId), out var inst) ||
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
            if (!_activeInstruments.TryGetValue((accountKey, instId), out var inst) ||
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
                .Select(a => _analyzed.TryGetValue(a.Key, out var last) ? last.AddMinutes(5) : _clock.GetUtcNow())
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
            var analysis = analyze && accounts.Length > 0
                ? previous.Epoch == epoch && previous.Accounts.SequenceEqual(accounts) && previous.Analysis is { } running
                    ? running : new AnalysisRun(_clock.GetUtcNow())
                : null;
            Volatile.Write(ref _settings, new(accounts.ToArray(), epoch, auto && analysis is not null, analysis));
            if (accounts.Length > 0)
            {
                _store.SaveSelectedAccounts(accounts.Select(a => new SupervisorSavedAccountSelection(a.Market, a.Number)));
            }
            if (!ReferenceEquals(previous.Analysis, analysis))
            {
                if (previous.Analysis != null) Monitoring.Interrupted(previous.Accounts);
                Monitoring.Reset();
                previous.Analysis?.Cancellation.Cancel();
                previous.Analysis?.Cancellation.Dispose();
                _conditions.Clear();
                _reviewQueue.Clear();
                _reviewTimes.Clear();
                _requestedBars.Clear();
                _feedCoordinator?.ClearResearch();
                if (analysis is not null) RequestAnalysis();
            }
            SetMessage(analysis is not null
                ? (auto ? "AI 자동매매 중" : "AI 분석 중 · 주문 전송 안 함")
                : accounts.Length == 0 ? "운용할 계좌를 선택하세요." : "AI 분석 중지");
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
            _conditions.Clear();
            _reviewQueue.Clear();
            _reviewTimes.Clear();
            _requestedBars.Clear();
        }
        _feedCoordinator?.ClearResearch();
        _feedCoordinator?.SyncActiveInstruments([]);
        NotifyStateChanged();
    }

    internal void TriggerImmediateAnalysis()
    {
        var config = Volatile.Read(ref _settings);
        if (config.Analysis is null || !IsAnalysisCurrent(config)) return;
        RequestAnalysis();
    }

    private void RequestAnalysis() => Interlocked.Exchange(ref _runAnalysis, 1);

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
        if (_market is not null) _market.TradeObserved += OnTrade;
        if (_feedCoordinator is not null)
        {
            _feedCoordinator.BarCompleted += OnCompletedBar;
            _feedCoordinator.LiveTickObserved += OnLiveTick;
        }
        if (_accountService is not null)
        {
            _accountService.StockBrokerEventObserved += OnStockBrokerEvent;
            _accountService.StockBalanceRefreshRequested += OnBalanceRefresh;
        }
        if (_lab is not null) _ = Task.Run(() => LabLoopAsync(_stop.Token));
        _ = Task.Run(() => AnalysisLoopAsync(_stop.Token));
        _ = Task.Run(() => ReviewLoopAsync(_stop.Token));
        _ = Task.Run(() => ExecutionLoopAsync(_stop.Token));
    }

    private void OnCompletedBar(string market, string symbol, int intervalMinutes, SupervisorBar completed)
    {
        var options = Volatile.Read(ref _settings);
        if (!IsCurrent(options) || !options.Accounts.Any(a => a.Market == market)) return;
        ObserveRechecks(options, market, symbol, intervalMinutes, completed);
        WakeExecution();
    }

    private void OnLiveTick(string market, string symbol, decimal price, DateTimeOffset observedAt)
    {
        var options = Volatile.Read(ref _settings);
        if (!options.Auto || !IsCurrent(options)) return;

        foreach (var ((accountKey, instId), snapshot) in _positionSnapshots)
        {
            if (!_activeInstruments.TryGetValue((accountKey, instId), out var inst) ||
                inst.Market != market || !string.Equals(inst.Symbol, symbol, StringComparison.OrdinalIgnoreCase))
                continue;
            if (snapshot.Position.LongQuantity <= 0 && snapshot.Position.ShortQuantity <= 0)
                continue;

            var updatedProt = _orderManager.UpdateAndGetProtection(accountKey, instId, snapshot.Position, price, observedAt);
            _positionSnapshots[(accountKey, instId)] = (snapshot.Position, updatedProt);
            var tickSize = market == "Stock" ? SupervisorOrderRules.StockTick(price, inst.IsEtf) : 0.01m;
            if (_orderManager.CheckProtectiveStop(snapshot.Position, updatedProt, price, tickSize) is not null)
            {
                var prev = Volatile.Read(ref _lastTickWakeTicks);
                if (observedAt.UtcTicks - prev >= TimeSpan.FromSeconds(2).Ticks &&
                    Interlocked.CompareExchange(ref _lastTickWakeTicks, observedAt.UtcTicks, prev) == prev)
                {
                    WakeExecution();
                }
            }
        }
    }

    private void OnBalanceRefresh(object? sender, AccountInfo info)
    {
        foreach (var account in Volatile.Read(ref _settings).Accounts)
            if (account.Number.Replace("-", "") == info.AccountNumber.Replace("-", ""))
            {
                _accounts.Invalidate(account.Key);
                WakeExecution();
            }
    }

    private void OnStockBrokerEvent(object? sender, StockBrokerOrderEvent update)
    {
        var options = Volatile.Read(ref _settings);
        if (!IsCurrent(options)) return;
        var matchedAccount = options.Accounts.FirstOrDefault(a =>
            a.Market == "Stock" &&
            string.Equals(a.Number.Replace("-", ""), update.Account.Replace("-", ""), StringComparison.Ordinal));
        if (matchedAccount is null) return;
        _accounts.Invalidate(matchedAccount.Key);

        var symbol = update.Symbol.Length == 7 && update.Symbol[0] == 'A' ? update.Symbol[1..] : update.Symbol;
        foreach (var (key, inst) in _activeInstruments)
        {
            if (key.Account != matchedAccount.Key || !string.Equals(inst.Symbol, symbol, StringComparison.OrdinalIgnoreCase))
                continue;
            var stored = _store.LastOrder(key.Account, key.Instrument);
            if (stored is null) continue;
            var ordNo = update.OrderNumber.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var orgNo = update.OriginalOrderNumber.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (stored.BrokerNumber == ordNo || stored.BrokerNumber == orgNo)
            {
                var nextState = update.Code switch
                {
                    "SC1" => "reconciled",
                    "SC3" => "cancelled",
                    "SC4" => "rejected",
                    _ => stored.State
                };
                if (nextState != stored.State)
                    _store.RecordOrder(stored with { State = nextState, BrokerNumber = ordNo });
                if (update.Code == "SC1" && update.Price > 0 && update.Quantity > 0)
                {
                    Monitoring.Record(matchedAccount, inst.Id, "체결", update.Side == "2" ? "매수 체결" : "매도 체결");
                    RecordChartEvent("Stock", symbol, update.Price, update.Quantity,
                        update.Side == "2" ? "BUY" : "SELL",
                        OFutureChartEventKind.Entry, stored.StrategyId ?? "AI", $"실체결 #{update.ExecutionNumber}");
                }
            }
        }

        WakeExecution();
    }

    private void OnTrade(OperationTrade trade)
    {
        var options = Volatile.Read(ref _settings);
        if (options.Analysis is null || !IsCurrent(options) || !options.Accounts.Any(row => row.Market == trade.Market) || trade.Price <= 0) return;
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

    private async Task AnalysisLoopAsync(CancellationToken token)
    {
        var running = new Dictionary<string, Task>();
        var pending = new Dictionary<string, DateTimeOffset>();
        async Task RunAccountAsync(Settings settings, SupervisorAccount account, SupervisorUniverse scan)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, settings.Analysis!.Token);
            try { await AnalyzeAsync(settings, account, scan, linked.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
            catch (Exception ex) { Report($"{account.Market} 정기 분석", ex); }
        }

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
                    var due = config.Accounts.Where(account =>
                        running.GetValueOrDefault(account.Key)?.IsCompleted != false &&
                        (pending.ContainsKey(account.Key) || now - _analyzed.GetValueOrDefault(account.Key) >= TimeSpan.FromMinutes(5))).ToArray();
                    if (due.Length > 0)
                    {
                        using var run = CancellationTokenSource.CreateLinkedTokenSource(token, analysis.Token);
                        try
                        {
                            foreach (var account in due) Monitoring.UpdateStage(account.Market, "시장 탐색 중");
                            var universe = await _broker.ReadUniverseAsync(run.Token).ConfigureAwait(false);
                            if (!IsAnalysisCurrent(config)) continue;
                            Volatile.Write(ref _universe, universe);
                            foreach (var account in due)
                            {
                                if (!IsAnalysisCurrent(config)) break;
                                var queuedAt = pending.Remove(account.Key, out var at) ? at :
                                    _analyzed.TryGetValue(account.Key, out var previous) ? previous.AddMinutes(5) : now;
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

    private async Task AnalyzeAsync(Settings config, SupervisorAccount account, SupervisorUniverse universe, CancellationToken token)
    {
        var started = _clock.GetUtcNow();
        _analyzed[account.Key] = started;
        _analyzingAccounts[account.Key] = 1;
        var applied = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            var state = await _accounts.ReadAsync(account, token).ConfigureAwait(false);
            _lastAccountStates[account.Key] = state;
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
                    var now = _clock.GetUtcNow();
                    var existing = _store.Plans(account.Key).ToDictionary(p => p.Selection.InstrumentId);
                    // A newer event review wins only for its own instrument.
                    var fresh = values.Where(p => !applied.Contains(p.Selection.InstrumentId) &&
                        (!existing.TryGetValue(p.Selection.InstrumentId, out var prior) || prior.IssuedAt <= p.IssuedAt)).ToArray();
                    if (fresh.Any(p => p.AccountKey != account.Key || p.ExpiresAt <= now ||
                        p.IssuedAt < config.Analysis!.StartedAt ||
                        !universe.Instruments.TryGetValue(p.Selection.InstrumentId, out var item) || item.Market != account.Market))
                        throw new InvalidOperationException("만료되거나 현재 계좌·종목 상태와 맞지 않는 분석 응답 제외");

                    var publications = Monitoring.Prepare(state, universe, fresh);
                    var planned = fresh.ToDictionary(p => p.Selection.InstrumentId, StringComparer.Ordinal);
                    if (final)
                    {
                        // Keep the latest stored version of streamed decisions, including subsequent reviews.
                        foreach (var (id, prior) in existing)
                            if (applied.Contains(id) || prior.IssuedAt >= started ||
                                HasRecheck(config, account, prior) && universe.Instruments.ContainsKey(id))
                                planned.TryAdd(id, prior);
                    }
                    if (token.IsCancellationRequested || !IsAnalysisCurrent(config)) return;
                    _store.SavePlans(account.Key, planned.Values, replaceAll: final);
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
                    Monitoring.UpdateStage(account.Market, final ? "분석 완료" : $"분석 중 · {applied.Count}건 반영");
                    SetMessage(final
                        ? $"{universe.Status} · {account.Market} 선정 {values.Count(v => v.Selection.Direction != "watch")}건 (전체 검토 {values.Length}건)"
                        : $"{universe.Status} · {account.Market} 분석 중 · {applied.Count}건 반영");
                }
                WakeExecution();
                NotifyStateChanged();
            }

            var input = universe with
            {
                CompareResearch = !config.Auto, ReadMonitoring = Monitoring.Context,
                OnPlansReady = batch => Apply(batch, final: false)
            };
            var values = await _analyst.PlanAsync(state, input, token).ConfigureAwait(false);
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
                    foreach (var account in config.Accounts.OrderByDescending(a =>
                        !_lastAccountStates.TryGetValue(a.Key, out var prior) || prior.Positions.Count != 0 ||
                        prior.Orders.Any(o => o.Remaining > 0) || _store.HasUnresolvedOrder(a.Key)))
                    {
                        if (!IsCurrent(config)) break;
                        var active = await ProcessAccountAsync(config, universe, account, token).ConfigureAwait(false);
                        feedTargets.AddRange(active);
                    }
                    _feedCoordinator?.SyncActiveInstruments(feedTargets);
                    NotifyStateChanged();
                }
                else if (config.Accounts.Length > 0 && !IsCurrent(config))
                {
                    lock (_settingsGate)
                    {
                        if (!ReferenceEquals(config,_settings)) continue;
                        if (config.Analysis is not null) StopAnalysis();
                        _feedCoordinator?.ClearResearch();
                        _feedCoordinator?.SyncActiveInstruments([]);
                        SetMessage("Xing 연결이 변경되었습니다. 계좌를 다시 선택하세요.");
                    }
                    NotifyStateChanged();
                }

                await WaitExecutionCycleAsync(TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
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

    private async Task<SupervisorInstrument[]> ProcessAccountAsync(Settings config, SupervisorUniverse universe, SupervisorAccount account,
        CancellationToken token)
    {
        var activeForFeed = new List<SupervisorInstrument>();
        try
        {
            var state = await _accounts.ReadAsync(account, token, execution: true,
                unresolved: _store.HasUnresolvedOrder(account.Key)).ConfigureAwait(false);
            _lastAccountStates[account.Key] = state;
            var risk = RiskSettings;
            var killSwitch = _orderManager.IsKillSwitchActive(state, risk);

            var plans = _store.Plans(account.Key).ToDictionary(row => row.Selection.InstrumentId);
            foreach (var p in plans.Values) UpdateRecheck(config,account,p,universe);
            var assignments = _store.Assignments(account.Key).ToDictionary(row => row.InstrumentId);
            var positions = universe.Instruments.Values.Where(row => row.Market == account.Market &&
                state.Positions.ContainsKey(row.Symbol)).Select(row => row.Id);
            var observing = !config.Auto && config.Analysis is not null;
            var shadow = observing ? _store.OpenShadowPairs(account.Key).ToDictionary(p => p.Instrument) : [];
            var ids = shadow.Keys.Concat(plans.Keys).Concat(assignments.Keys).Concat(positions).Distinct().ToArray();

            foreach (var old in _rows.Keys.Where(row => row.Account == account.Key && !ids.Contains(row.Instrument)).ToArray())
            {
                _rows.TryRemove(old, out _);
                _activeInstruments.TryRemove(old, out _);
                _positionSnapshots.TryRemove(old, out _);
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
                _activeInstruments[(account.Key, id)] = item;

                var plan = plans.GetValueOrDefault(id);
                var assignment = assignments.GetValueOrDefault(id);
                if (pendingPair is not null || plan is not null && HasRecheck(config,account,plan) || observing && plan?.RuleStrategyId is not null ||
                    state.Positions.ContainsKey(item.Symbol) || assignment is not null ||
                    plan?.Selection.Direction is "buy" or "short" or "sell" or "hold")
                {
                    activeForFeed.Add(item);
                }

                try
                {
                    await ProcessInstrumentAsync(config, state, item, plan, assignment, risk, killSwitch, token).ConfigureAwait(false);
                    if (observing && IsCurrent(config))
                        await ObserveShadowAsync(config, state, item, plan, pendingPair, token).ConfigureAwait(false);
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    var position = state.Positions.GetValueOrDefault(item.Symbol);
                    _rows[(account.Key, id)] = Status(state, item, plan, assignment,
                        position, null, null, $"실행 대기 · {ex.Message}", _store.LastOrder(account.Key, id));
                }
            }
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            Report($"{account.Market} 계좌 조회", ex);
        }
        return activeForFeed.ToArray();
    }

    private async Task ProcessInstrumentAsync(Settings config, SupervisorAccountState account, SupervisorInstrument instrument,
        SupervisorPlan? plan, SupervisorAssignment? assignment, SupervisorRiskSettings risk, bool killSwitch, CancellationToken token)
    {
        var key = (account.Account.Key, instrument.Id);
        var now = _clock.GetUtcNow();
        var position = account.Positions.GetValueOrDefault(instrument.Symbol) ?? new(instrument.Symbol, 0, 0, 0, 0);
        var hasPosition = position.LongQuantity > 0 || position.ShortQuantity > 0;
        var orders = account.Orders.Where(row => row.Symbol == instrument.Symbol).ToArray();
        var pendingBuy = orders.Where(row => row.Side == SupervisorOrderSide.Buy).Sum(row => row.Remaining);
        var pendingSell = orders.Where(row => row.Side == SupervisorOrderSide.Sell).Sum(row => row.Remaining);
        var storedOrder = _store.LastOrder(key.Key, key.Id);

        if (SupervisorOrderRules.InFlight(storedOrder))
        {
            if (SupervisorOrderRules.Match(storedOrder!, orders, instrument.Symbol) is { } confirmed)
            {
                storedOrder = storedOrder! with
                {
                    State = confirmed.Remaining == 0 ? "reconciled" : "accepted",
                    BrokerNumber = confirmed.Number
                };
                _store.RecordOrder(storedOrder);
            }
            else if (now - storedOrder!.At > TimeSpan.FromSeconds(45) && orders.All(o => o.Remaining == 0))
            {
                // 당일 미체결 목록에 더 이상 남아있지 않고 충분한 대사 시간이 지난 주문은 정리 완료 처리
                storedOrder = storedOrder with { State = "reconciled" };
                _store.RecordOrder(storedOrder);
            }
        }

        // 미체결 자동 취소(신규 진입 타임아웃) 및 호가 정정(청산 타임아웃)
        if (config.Auto && (pendingBuy > 0 || pendingSell > 0))
        {
            _accounts.Invalidate(key.Key);
            var (managedOrder, actionStatus) = await _orderManager.ManageUnfilledOrderAsync(
                _broker, account, instrument, position, orders, storedOrder, risk, now,
                () => IsCurrent(config) && config.Auto, token).ConfigureAwait(false);
            storedOrder = managedOrder;
            if (actionStatus is not null)
            {
                _accountService?.NotifyAccountTraded(account.Account.Number);
                var livePrice = _feedCoordinator?.LatestPrice(instrument.Market, instrument.Symbol);
                _rows[key] = Status(account, instrument, plan, assignment, position,
                    _store.LoadProtection(key.Key, key.Id), livePrice, actionStatus, storedOrder);
                return;
            }
        }

        var grace = _analyzingAccounts.ContainsKey(account.Account.Key) ? TimeSpan.FromMinutes(5) : TimeSpan.Zero;
        var valid = config.Analysis is { } analysis && plan is not null &&
            plan.IssuedAt >= analysis.StartedAt && plan.ExpiresAt + grace > now;

        var requested = valid && plan!.Selection.StrategyId is { } id && _catalog.Strategies.TryGetValue(id, out var selected) &&
            SupervisorCatalog.Supports(selected, instrument.Market, plan.Selection.Direction) ? selected : null;

        // 재시작 후 보유분은 있으나 전략이 미배정된 경우 하락 방어 전략으로 자동 보호 연결
        if (hasPosition && assignment is null && requested is null &&
            _catalog.Strategies.TryGetValue("defensive", out var fallbackDef) &&
            SupervisorCatalog.CanManage(fallbackDef, position))
        {
            requested = fallbackDef;
        }

        var switching = requested is not null && (requested.Id != assignment?.StrategyId ||
            !hasPosition && assignment!.SourceHash != _catalog.SourceHashes[requested.Id]);
        var blocked = pendingBuy > 0 || pendingSell > 0 || SupervisorOrderRules.InFlight(storedOrder);
        var currentLivePrice = _feedCoordinator?.LatestPrice(instrument.Market, instrument.Symbol);
        var protection = _orderManager.UpdateAndGetProtection(key.Key, key.Id, position, currentLivePrice ?? position.AveragePrice, now);
        _positionSnapshots[key] = (position, protection);

        void Publish(string status, decimal? observedPrice = null) =>
            _rows[key] = Status(account, instrument, plan, assignment, position, protection, observedPrice ?? currentLivePrice, status, storedOrder);

        if (switching && !blocked && SupervisorCatalog.CanManage(requested!, position))
        {
            assignment = await _catalog.AssignAsync(key.Key, key.Id, requested!, now, token).ConfigureAwait(false);
            if (!IsCurrent(config)) return;
            _store.Assign(assignment);
            switching = false;
        }

        if (!config.Auto || assignment is null || !_catalog.Strategies.TryGetValue(assignment.StrategyId, out var strategy))
        {
            Publish(blocked ? "미체결 또는 접수 대사 대기" : config.Auto ? "전략 선택 대기" :
                config.Analysis is null ? "AI 분석 중지" : "분석 전용");
            return;
        }
        if (blocked)
        {
            Publish(switching ? "교체 대기 · 미체결 또는 접수 대사" : "미체결 또는 접수 대사 대기");
            return;
        }

        var canEnter = !killSwitch && valid && !switching && requested?.Id == assignment.StrategyId;
        if (!hasPosition && !canEnter)
        {
            Publish(killSwitch ? "일일 손실 한도 도달 · 신규 진입 차단" : "신규 진입 보류");
            return;
        }

        var quote = await ReadSupervisorQuoteAsync(instrument, strategy.IntervalMinutes, token).ConfigureAwait(false);
        now = _clock.GetUtcNow();
        protection = _orderManager.UpdateAndGetProtection(key.Key, key.Id, position, quote.LastPrice, now);
        _positionSnapshots[key] = (position, protection);

        // 1순위: 보유 포지션 실시간 하드 손절 / 트레일링 스탑 즉시 반응
        SupervisorScriptOrder? order = null;
        var isProtectiveStop = false;
        if (hasPosition)
        {
            var tickSize = instrument.Market == "Stock" ? SupervisorOrderRules.StockTick(quote.LastPrice, quote.IsFund) : quote.TickSize;
            order = _orderManager.CheckProtectiveStop(position, protection, quote.LastPrice, tickSize);
            isProtectiveStop = order is not null;
        }

        Func<bool>? accountCurrent = null;
        SupervisorBar? decisionBar = quote.Bars.LastOrDefault();
        if (!isProtectiveStop)
        {
            if (decisionBar is not { } bar || now - bar.ClosedAt > TimeSpan.FromMinutes(strategy.IntervalMinutes + 2))
            {
                Publish("최신 완성봉 대기", quote.LastPrice);
                return;
            }
            if (storedOrder?.Bar >= bar.ClosedAt.UtcTicks)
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
            order = await _catalog.EvaluateAsync(assignment, input, token).ConfigureAwait(false);
            if (input.RecordedTraces.Count > 0)
            {
                RecordChartTrace(instrument, assignment.StrategyId, decisionBar.ClosedAt, input.RecordedTraces.ToArray());
            }
            if (order is null)
            {
                Publish(switching ? "교체 대기 · 기존 전략이 보유분 관리" : $"전략 실행 중 ({strategy.Label}) · 조건 대기", quote.LastPrice);
                return;
            }

            if (!hasPosition)
            {
                // Never size or send an entry from a cached flat snapshot.
                var (fresh, current) = await _accounts.PreflightAsync(account.Account, token).ConfigureAwait(false);
                accountCurrent = current;
                if (!current() || fresh.Epoch != config.Epoch || fresh.Account.Key != key.Key || fresh.TradeDay != account.TradeDay ||
                    fresh.Positions.GetValueOrDefault(instrument.Symbol) is { LongQuantity: not 0 } or { ShortQuantity: not 0 } ||
                    fresh.Orders.Any(o => o.Symbol == instrument.Symbol && o.Remaining > 0) ||
                    risk != RiskSettings || _orderManager.IsKillSwitchActive(fresh, risk))
                {
                    _accounts.Invalidate(key.Key);
                    Publish("주문 전 계좌·위험 상태 변경 · 진입 보류", quote.LastPrice);
                    return;
                }
                _lastAccountStates[key.Key] = account = fresh;
            }
            var (sizedOrder, sizingRejection) = PositionSizer.SizeOrder(account, quote, input, order, risk);
            if (sizedOrder is null)
            {
                Publish(sizingRejection ?? "자금 배분 기준 미충족", quote.LastPrice);
                return;
            }
            order = sizedOrder;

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

        var opening = position.LongQuantity == 0 && position.ShortQuantity == 0;
        var barStamp = isProtectiveStop
            ? Math.Max((storedOrder?.Bar ?? 0) + 1, _clock.GetUtcNow().UtcTicks)
            : decisionBar!.ClosedAt.UtcTicks;

        bool Current() => IsCurrent(config) && config.Auto && _clock.GetUtcNow() - account.ObservedAt < TimeSpan.FromMinutes(2) &&
            _clock.GetUtcNow() - quote.ObservedAt < TimeSpan.FromMinutes(2) &&
            (!opening || accountCurrent?.Invoke() == true && SupervisorOrderRules.FutureBookAllowsEntry(_feedCoordinator?.WithLatestBook(quote) ?? quote, _clock.GetUtcNow()) &&
             risk == RiskSettings && !killSwitch && plan is not null && plan.ExpiresAt + grace > _clock.GetUtcNow() &&
             _store.Plans(key.Key).Any(row => row.Selection.InstrumentId == key.Id && row.IssuedAt == plan.IssuedAt));

        if (!Current()) return;

        storedOrder = new(key.Key, key.Id, barStamp, _clock.GetUtcNow(), order!, null, "pending")
        { StrategyId = assignment.StrategyId, SourceHash = assignment.SourceHash, PlanIssuedAt = plan?.IssuedAt };
        if (!_store.Reserve(storedOrder)) return;
        try
        {
            var response = await _broker.SubmitAsync(account, quote, order!, Current, token).ConfigureAwait(false);
            storedOrder = storedOrder with
            {
                BrokerNumber = response.BrokerNumber,
                State = response.BrokerNumber is not null ? "accepted" : response.Attempted ? "unknown" : "unsent"
            };

            if (storedOrder.State == "accepted")
            {
                Monitoring.Record(account.Account, instrument.Id, "주문 접수",
                    order!.Side == SupervisorOrderSide.Buy ? "매수 접수" : "매도 접수");
                if (opening)
                    _orderManager.RecordEntryProtection(key.Key, key.Id, order!.LimitPrice, order, _clock.GetUtcNow());
                else
                    _store.RemoveProtection(key.Key, key.Id);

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
            }
        }
        catch
        {
            storedOrder = storedOrder with { State = "unknown" };
            throw;
        }
        finally { _accounts.Invalidate(key.Key); _store.RecordOrder(storedOrder); }
        Publish(storedOrder.State == "accepted"
            ? (isProtectiveStop ? "손절·방어 주문 접수 · 대사 대기" : $"주문 접수({order!.Quantity}단위) · 대사 대기")
            : "주문 전송 상태 확인", quote.LastPrice);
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
        new(instrument.Id, instrument.Name, account.Account.Label, plan?.Selection.Direction ?? "watch", plan?.Selection.Reason ?? "운용안 대기",
            plan?.ExpiresAt, assignment?.StrategyId, state, order is null ? null :
            $"{order.Order.Side} {order.Order.Quantity} @ {order.Order.LimitPrice} · {order.BrokerNumber ?? order.State}",
            position is null || (position.LongQuantity == 0 && position.ShortQuantity == 0)
                ? "보유 없음"
                : $"매수 {position.LongQuantity} · 매도 {position.ShortQuantity} (평단 {position.AveragePrice:G8})",
            plan?.Evidence ?? [])
        {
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

    public void Dispose()
    {
        if (_market is not null) _market.TradeObserved -= OnTrade;
        if (_feedCoordinator is not null)
        {
            _feedCoordinator.BarCompleted -= OnCompletedBar;
            _feedCoordinator.LiveTickObserved -= OnLiveTick;
        }
        if (_accountService is not null)
        {
            _accountService.StockBrokerEventObserved -= OnStockBrokerEvent;
            _accountService.StockBalanceRefreshRequested -= OnBalanceRefresh;
        }
        _stop.Cancel();
        StopAnalysis();
        _executionSignal.Dispose();
    }
}
