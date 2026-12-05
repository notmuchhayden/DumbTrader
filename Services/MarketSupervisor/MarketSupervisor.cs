using System.Collections.Concurrent;
using DumbTrader.Models;

namespace DumbTrader.Services;

internal interface ISupervisorAnalyst
{
    Task<SupervisorPlan[]> PlanAsync(SupervisorAccountState account, SupervisorUniverse universe, CancellationToken token);
}

internal sealed class MarketSupervisor(ISupervisorBroker broker, ISupervisorAnalyst analyst, SupervisorStore store,
    SupervisorCatalog catalog, TimeProvider clock, LoggingService log, MarketReadState? market = null) : IDisposable
{
    private sealed record Settings(SupervisorAccount[] Accounts, long? Epoch, bool Auto);
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<(string Account, string Instrument), SupervisorStatus> _rows = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _analyzed = new();
    private readonly ConcurrentDictionary<string, (DateTimeOffset At, double Price)> _tradeBaselines = new();
    private Settings _settings = new([], null, false);
    private SupervisorUniverse? _universe;
    private int _runAnalysis;
    private int _started;
    private long _lastTradeTrigger;
    private string _message = "운용할 계좌를 선택하세요.";

    internal IReadOnlyCollection<SupervisorStrategy> Strategies => catalog.Strategies.Values.ToArray();
    internal SupervisorAccount[] Accounts => Volatile.Read(ref _settings).Accounts;
    internal bool Automatic => Volatile.Read(ref _settings) is { Auto: true } options && broker.Epoch == options.Epoch;
    internal string Message => Volatile.Read(ref _message);
    internal Task<SupervisorAccount[]> ListAccountsAsync(CancellationToken token) => broker.ListAccountsAsync(token);

    internal SupervisorStatus[] GetStatus(string? instrumentId = null)
    {
        var keys = Accounts.Select(row => row.Key).ToHashSet(StringComparer.Ordinal);
        return _rows.Where(row => keys.Contains(row.Key.Account) && (instrumentId is null || row.Key.Instrument == instrumentId))
            .Select(row => row.Value).OrderBy(row => row.AccountLabel).ThenBy(row => row.InstrumentId).ToArray();
    }

    internal void Configure(SupervisorAccount[] accounts, bool auto)
    {
        var epoch = broker.Epoch;
        if (epoch is null && accounts.Length > 0) throw new InvalidOperationException("Xing 로그인 상태를 확인하세요.");
        if (accounts.GroupBy(row => row.Market).Any(group => group.Count() > 1))
            throw new InvalidOperationException("시장별 계좌를 하나씩 선택하세요.");
        Volatile.Write(ref _settings, new(accounts.ToArray(), epoch, auto && accounts.Length > 0));
        SetMessage(accounts.Length == 0 ? "운용할 계좌를 선택하세요." : auto ? "자동 운용 중" : "시장과 계좌 분석 중");
        RequestAnalysis();
    }

    internal void RequestAnalysis() => Interlocked.Exchange(ref _runAnalysis, 1);

    internal void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return;
        if (market is not null) market.TradeObserved += OnTrade;
        _ = Task.Run(() => AnalysisLoopAsync(_stop.Token));
        _ = Task.Run(() => ExecutionLoopAsync(_stop.Token));
    }

    private void OnTrade(OperationTrade trade)
    {
        var options = Volatile.Read(ref _settings);
        if (!IsCurrent(options) || !options.Accounts.Any(row => row.Market == trade.Market) || trade.Price <= 0) return;
        var key = trade.Market + "/" + trade.Symbol;
        var sample = (trade.ReceivedAtUtc, trade.Price);
        var baseline = _tradeBaselines.GetOrAdd(key, sample);
        if (sample.ReceivedAtUtc - baseline.At >= TimeSpan.FromMinutes(5))
        {
            _tradeBaselines[key] = sample;
            return;
        }
        if (Math.Abs(sample.Price / baseline.Price - 1) < 0.015) return;
        var previous = Volatile.Read(ref _lastTradeTrigger);
        if (sample.ReceivedAtUtc.UtcTicks - previous < TimeSpan.FromMinutes(2).Ticks ||
            Interlocked.CompareExchange(ref _lastTradeTrigger, sample.ReceivedAtUtc.UtcTicks, previous) != previous) return;
        _tradeBaselines[key] = sample;
        RequestAnalysis();
    }

    private async Task AnalysisLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                var config = Volatile.Read(ref _settings);
                if (IsCurrent(config) && config.Accounts.Length > 0)
                {
                    var now = clock.GetUtcNow();
                    var requested = Interlocked.Exchange(ref _runAnalysis, 0) != 0;
                    var due = config.Accounts.Where(account => requested ||
                        now - _analyzed.GetValueOrDefault(account.Key) >= TimeSpan.FromMinutes(5)).ToArray();
                    if (due.Length > 0)
                    {
                        var universe = await broker.ReadUniverseAsync(token).ConfigureAwait(false);
                        Volatile.Write(ref _universe, universe);
                        foreach (var account in due)
                        {
                            if (!IsCurrent(config)) break;
                            await AnalyzeAsync(config, account, universe, token).ConfigureAwait(false);
                        }
                    }
                }
                await Task.Delay(TimeSpan.FromSeconds(5), clock, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                Report("시장 탐색", ex);
                try { await Task.Delay(TimeSpan.FromSeconds(30), clock, token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            }
        }
    }

    private async Task AnalyzeAsync(Settings config, SupervisorAccount account, SupervisorUniverse universe, CancellationToken token)
    {
        _analyzed[account.Key] = clock.GetUtcNow();
        try
        {
            var state = await broker.ReadAccountAsync(account, token).ConfigureAwait(false);
            SetMessage($"{universe.Status} · {account.Market} 운용안 분석 중");
            var values = await analyst.PlanAsync(state, universe, token).ConfigureAwait(false);
            if (!IsCurrent(config)) return;
            store.SavePlans(account.Key, values);
            SetMessage($"{universe.Status} · {account.Market} 운용안 {values.Length}건");
        }
        catch (Exception ex) when (!token.IsCancellationRequested) { Report($"{account.Market} 운용안 분석", ex); }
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
                    foreach (var account in config.Accounts)
                    {
                        if (!IsCurrent(config)) break;
                        await ProcessAccountAsync(config, universe, account, token).ConfigureAwait(false);
                    }
                }
                else if (config.Accounts.Length > 0 && !IsCurrent(config))
                    SetMessage("Xing 연결이 변경되었습니다. 계좌를 다시 선택하세요.");
                await Task.Delay(TimeSpan.FromSeconds(15), clock, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception ex) { Report("전략 실행", ex); }
        }
    }

    private async Task ProcessAccountAsync(Settings config, SupervisorUniverse universe, SupervisorAccount account,
        CancellationToken token)
    {
        try
        {
            var state = await broker.ReadAccountAsync(account, token).ConfigureAwait(false);
            var plans = store.Plans(account.Key).ToDictionary(row => row.Selection.InstrumentId);
            var assignments = store.Assignments(account.Key).ToDictionary(row => row.InstrumentId);
            var positions = universe.Instruments.Values.Where(row => row.Market == account.Market &&
                state.Positions.ContainsKey(row.Symbol)).Select(row => row.Id);
            var ids = plans.Keys.Concat(assignments.Keys).Concat(positions).Distinct().ToArray();
            foreach (var old in _rows.Keys.Where(row => row.Account == account.Key && !ids.Contains(row.Instrument)))
                _rows.TryRemove(old, out _);
            foreach (var id in ids)
            {
                if (!IsCurrent(config)) break;
                if (!universe.Instruments.TryGetValue(id, out var item)) continue;
                try
                {
                    await ProcessInstrumentAsync(config, state, item, plans.GetValueOrDefault(id),
                        assignments.GetValueOrDefault(id), token).ConfigureAwait(false);
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    var position = state.Positions.GetValueOrDefault(item.Symbol);
                    _rows[(account.Key, id)] = Status(state, item, plans.GetValueOrDefault(id), assignments.GetValueOrDefault(id),
                        position, $"실행 대기 · {ex.Message}", store.LastOrder(account.Key, id));
                }
            }
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            Report($"{account.Market} 계좌 조회", ex);
        }
    }

    private async Task ProcessInstrumentAsync(Settings config, SupervisorAccountState account, SupervisorInstrument instrument,
        SupervisorPlan? plan, SupervisorAssignment? assignment, CancellationToken token)
    {
        var key = (account.Account.Key, instrument.Id);
        var position = account.Positions.GetValueOrDefault(instrument.Symbol) ?? new(instrument.Symbol, 0, 0, 0, 0);
        var hasPosition = position.LongQuantity > 0 || position.ShortQuantity > 0;
        var orders = account.Orders.Where(row => row.Symbol == instrument.Symbol).ToArray();
        var pendingBuy = orders.Where(row => row.Side == SupervisorOrderSide.Buy).Sum(row => row.Remaining);
        var pendingSell = orders.Where(row => row.Side == SupervisorOrderSide.Sell).Sum(row => row.Remaining);
        var storedOrder = store.LastOrder(key.Key, key.Id);
        if (SupervisorOrderRules.InFlight(storedOrder) &&
            SupervisorOrderRules.Match(storedOrder!, orders, instrument.Symbol) is { } confirmed)
        {
            storedOrder = storedOrder! with { State = "reconciled", BrokerNumber = confirmed.Number };
            store.RecordOrder(storedOrder);
        }

        var valid = plan is not null && plan.ExpiresAt > clock.GetUtcNow();
        var requested = valid && plan!.Selection.StrategyId is { } id && catalog.Strategies.TryGetValue(id, out var selected) &&
            SupervisorCatalog.Supports(selected, instrument.Market, plan.Selection.Direction) ? selected : null;
        var switching = requested is not null && requested.Id != assignment?.StrategyId;
        var blocked = pendingBuy > 0 || pendingSell > 0 || SupervisorOrderRules.InFlight(storedOrder);
        void Publish(string status) => _rows[key] = Status(account, instrument, plan, assignment, position, status, storedOrder);

        if (switching && !blocked && SupervisorCatalog.CanManage(requested!, position))
        {
            assignment = await catalog.AssignAsync(key.Key, key.Id, requested!, clock.GetUtcNow(), token).ConfigureAwait(false);
            if (!IsCurrent(config)) return;
            store.Assign(assignment);
            switching = false;
        }

        if (!config.Auto || assignment is null || !catalog.Strategies.TryGetValue(assignment.StrategyId, out var strategy))
        {
            Publish(blocked ? "미체결 또는 접수 대사 대기" : config.Auto ? "전략 선택 대기" : "분석 전용");
            return;
        }
        if (blocked)
        {
            Publish(switching ? "교체 대기 · 미체결 또는 접수 대사" : "미체결 또는 접수 대사 대기");
            return;
        }
        var canEnter = valid && !switching && requested?.Id == assignment.StrategyId;
        if (!hasPosition && !canEnter)
        {
            Publish("신규 진입 보류");
            return;
        }

        var quote = await broker.ReadQuoteAsync(instrument, strategy.IntervalMinutes, token).ConfigureAwait(false);
        var now = clock.GetUtcNow();
        if (quote.Bars.LastOrDefault() is not { } bar || now - bar.ClosedAt > TimeSpan.FromMinutes(strategy.IntervalMinutes + 2))
        {
            Publish("최신 완성봉 대기");
            return;
        }
        if (storedOrder?.Bar >= bar.ClosedAt.UtcTicks)
        {
            Publish("완성봉 처리 완료");
            return;
        }

        var input = new SupervisorScriptInput(quote.Bars, quote.LastPrice, quote.TickSize,
            position.LongQuantity, position.ShortQuantity, position.SellableQuantity, pendingBuy, pendingSell, position.AveragePrice,
            canEnter && plan?.Selection.Direction == "buy", canEnter && plan?.Selection.Direction == "short");
        var order = await catalog.EvaluateAsync(assignment, input, token).ConfigureAwait(false);
        if (order is null)
        {
            Publish(switching ? "교체 대기 · 기존 전략이 보유분 관리" : "전략 실행 중 · 주문 조건 대기");
            return;
        }

        var opening = SupervisorOrderRules.IsEntry(input, order);
        bool Current() => IsCurrent(config) && config.Auto && clock.GetUtcNow() - account.ObservedAt < TimeSpan.FromMinutes(2) &&
            clock.GetUtcNow() - quote.ObservedAt < TimeSpan.FromMinutes(2) &&
            (!opening || plan!.ExpiresAt > clock.GetUtcNow() && store.Plans(key.Key).Any(row =>
                row.Selection.InstrumentId == key.Id && row.IssuedAt == plan.IssuedAt));
        if (SupervisorOrderRules.Reject(account, quote, input, order, clock.GetUtcNow()) is { } rejection)
        {
            Publish(rejection);
            return;
        }
        if (!Current()) return;

        storedOrder = new(key.Key, key.Id, bar.ClosedAt.UtcTicks, clock.GetUtcNow(), order, null, "pending")
        { StrategyId = assignment.StrategyId, SourceHash = assignment.SourceHash, PlanIssuedAt = plan?.IssuedAt };
        if (!store.Reserve(storedOrder)) return;
        try
        {
            var response = await broker.SubmitAsync(account, quote, order, Current, token).ConfigureAwait(false);
            storedOrder = storedOrder with
            {
                BrokerNumber = response.BrokerNumber,
                State = response.BrokerNumber is not null ? "accepted" : response.Attempted ? "unknown" : "unsent"
            };
        }
        catch
        {
            storedOrder = storedOrder with { State = "unknown" };
            throw;
        }
        finally { store.RecordOrder(storedOrder); }
        Publish(storedOrder.State == "accepted" ? "주문 접수 · 대사 대기" : "주문 전송 상태 확인");
    }

    private static SupervisorStatus Status(SupervisorAccountState account, SupervisorInstrument instrument, SupervisorPlan? plan,
        SupervisorAssignment? assignment, SupervisorPosition? position, string state, SupervisorSubmission? order) =>
        new(instrument.Id, account.Account.Label, plan?.Selection.Direction ?? "watch", plan?.Selection.Reason ?? "운용안 대기",
            plan?.ExpiresAt, assignment?.StrategyId, state, order is null ? null :
            $"{order.Order.Side} {order.Order.Quantity} @ {order.Order.LimitPrice} · {order.BrokerNumber ?? order.State}",
            position is null ? "보유 없음" : $"매수 {position.LongQuantity} · 매도 {position.ShortQuantity}", plan?.Evidence ?? []);

    private bool IsCurrent(Settings config) => ReferenceEquals(config, Volatile.Read(ref _settings)) &&
        config.Epoch is not null && broker.Epoch == config.Epoch && !_stop.IsCancellationRequested;

    private void SetMessage(string message) => Volatile.Write(ref _message, message);
    private void Report(string operation, Exception ex)
    {
        SetMessage($"{operation} · {ex.Message}");
        log.Log($"AI 운용 {operation} · {ex.GetType().Name}");
    }

    public void Dispose()
    {
        if (market is not null) market.TradeObserved -= OnTrade;
        _stop.Cancel();
    }
}
