using System.Collections.Concurrent;
using System.Threading.Channels;
using DumbTrader.Models;

namespace DumbTrader.Services;

internal sealed record RecordedTick(string Instrument, string Venue, string? Month, string? Session,
    long Epoch, Guid Generation, long Sequence, FeedSample Sample, decimal Tick, string PolicyHash,
    SignalFrame? Decision, DateTimeOffset Evaluated, bool Gap)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public ScalpSignal? Entry { get; init; }
    public bool Aggressive { get; init; }
    public RealtimeHolding? Holding { get; init; }
    public string? Strategy { get; init; }
    public string? RuleHash { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? RuleSource { get; init; }
    public long QueueDelayTicks { get; init; }
    public DateTimeOffset PlanAt { get; init; }
    public DateTimeOffset? EntryUntil { get; init; }
    public DateTimeOffset? Flatten { get; init; }
    public string? Currency { get; init; }
    public decimal TickValue { get; init; }
    public string? Direction { get; init; }
    public string? Outcome { get; init; }
    public string? Quality { get; init; }

    private sealed class ReplayTime : TimeProvider
    {
        public DateTimeOffset Now;
        public long Stamp;
        public override DateTimeOffset GetUtcNow() => Now;
        public override long GetTimestamp() => Stamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    }

    internal static IEnumerable<SignalFrame> Replay(IEnumerable<RecordedTick> rows, ScalpingPolicy policy)
    {
        var clock = new ReplayTime();
        RealtimeScalpingEngine? engine = null;
        RecordedTick? prior = null;
        foreach (var row in rows)
        {
            clock.Now = row.Evaluated;
            clock.Stamp = row.QueueDelayTicks;
            if (engine == null || prior == null || prior.Generation != row.Generation || prior.Epoch != row.Epoch ||
                prior.Instrument != row.Instrument || prior.PolicyHash != row.PolicyHash ||
                prior.Session != row.Session || prior.RuleHash != row.RuleHash)
            {
                var rule = RealtimeRule.Compile(row.RuleSource ?? throw new System.IO.InvalidDataException("재생 스크립트 누락"));
                if (rule.Hash != row.RuleHash) throw new System.IO.InvalidDataException("재생 스크립트 해시 불일치");
                engine = new(row.Aggressive ? ScalpingPolicy.For(new("공격적","Scalp",Guid.Empty),row.Strategy) : policy,clock,rule);
            }
            else if (row.Sequence != prior.Sequence+1)
                engine.Reset("기록 누락");
            yield return row.Gap ? engine.Reset(row.Decision?.Status ?? "기록 누락") :
                engine.Observe(row.Sample with { Stamp = 0 },row.Tick,row.Holding,row.Direction);
            prior = row;
        }
    }
}

internal sealed partial class MarketSupervisor
{
    private sealed class Watch(SupervisorInstrument item, SupervisorPlan plan, long epoch, TimeProvider clock)
    {
        internal readonly Guid Generation = Guid.NewGuid();
        internal readonly RealtimeScalpingEngine Engine = new(ScalpingPolicy.For(plan.Profile,plan.Selection.StrategyId), clock, RealtimeRule.Compile(plan.RealtimeSource!));
        internal readonly SupervisorInstrument Item = item;
        internal readonly SupervisorPlan Plan = plan;
        internal readonly long Epoch = epoch;
        internal volatile SignalFrame? Frame;
        internal TaskCompletionSource? FrameChanged;
        internal volatile TradingWindow? Session;
        internal volatile SupervisorQuote? Basis;
        internal DateTimeOffset SpecRetryAt;
        internal volatile string? Invalid;
        internal long Sequence;
        internal int Busy;
        internal volatile RealtimeHolding? Holding;
        internal volatile bool Protecting, PendingEntry;
    }

    private sealed record Trigger(Watch Watch, SignalFrame Frame, ScalpSignal Entry)
    {
        internal string SignalId => Entry.Id;
        internal DateTimeOffset? Preflight, Dispatch;
        internal double? AccountCheckMs, BookWaitMs;
        internal bool? ReusedBalance;
        internal string? Outcome;
    }
    private readonly ConcurrentDictionary<(string Market, string Symbol),Watch> _watches = new();
    private readonly ConcurrentDictionary<string,SemaphoreSlim> _accountLocks = new();
    private readonly ConcurrentDictionary<string,long> _reconcile = new();
    private readonly ConcurrentDictionary<string,DateTimeOffset> _urgentProtection = new();
    private readonly Channel<(Settings Config, string Market, string Symbol, decimal Price, DateTimeOffset ObservedAt)>
        _protectionTicks = Channel.CreateBounded<(Settings,string,string,decimal,DateTimeOffset)>(2048);
    private readonly Channel<(Watch Watch, FeedSample Sample, long Sequence)> _samples =
        Channel.CreateBounded<(Watch,FeedSample,long)>(4096);
    private readonly Channel<(long? Epoch, ExecutionNotice Update)> _notices =
        Channel.CreateBounded<(long?,ExecutionNotice)>(512);
    private readonly Channel<RecordedTick> _tape = Channel.CreateBounded<RecordedTick>(4096);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _limitCandidates = new();
    private readonly ConcurrentDictionary<string, long> _received = new();
    private readonly RealtimeControls _controls;
    private readonly MarketDataService? _calendar;
    private long _lost, _missingTape, _delayMs;
    private readonly ConcurrentDictionary<string,ConcurrentQueue<TimeSpan>> _protectionWait = new();
    private void RecordProtectionWait(string market,DateTimeOffset requested)
    {
        var samples = _protectionWait.GetOrAdd(market,_=>new());
        samples.Enqueue(_clock.GetUtcNow()-requested);
        while (samples.Count > 256 && samples.TryDequeue(out _)) { }
    }
    private long _events, _lastRateSample;
    private double _rate;
    private long _priorCount;

    private double EventsPerSecond()
    {
        var now = _clock.GetTimestamp();
        var elapsed = _clock.GetElapsedTime(_lastRateSample,now).TotalSeconds;
        if (elapsed >= 1)
        {
            var total = Interlocked.Read(ref _events);
            _rate = (total - _priorCount) / elapsed;
            _priorCount = total;
            _lastRateSample = now;
        }
        return _rate;
    }
    internal string ScalpMode
    {
        get
        {
            if (_broker is not XingSupervisorBroker { DemoConnected: true })
                return "단타는 관찰 전용입니다. 실서버에서는 단타 주문을 전송하지 않습니다.";
            if (!Automatic) return "Xing 모의투자 연결 · AI 자동매매를 시작하면 단타 모의주문이 가능합니다.";
            return "Xing 모의투자 · 단타로 설정한 시장에서 전략 배정과 실시간 조건 충족 시 모의주문을 전송합니다.";
        }
    }

    private bool CanSubmitScalp(Watch watch) => Accounts.Any(a => a.Key == watch.Plan.AccountKey &&
        a.Market == watch.Item.Market && _broker.CanSubmitScalp(a,watch.Epoch));

    private static readonly ScalpingPolicy Policy = ScalpingPolicy.Observation;
    private SemaphoreSlim AccountLock(string account) => _accountLocks.GetOrAdd(account, _ => new(1,1));

    internal string RealtimeDiagnostics => $"단타 관찰 {_watches.Count}종목 · 초당 {EventsPerSecond():F1}건 · 큐 {_samples.Reader.Count} · 대기 {_delayMs}ms · 누락 {_lost} · 기록 누락 {_missingTape}\n" +
        string.Join(" ",_received.Select(p => $"{p.Key} {p.Value}건")) + "\n" + _controls.Diagnostics +
        string.Concat(_protectionWait.Select(p=>$"\n{p.Key} 보호 요청 → 계좌 대사 시작 p50/p95/p99 {ScalpingDiagnostics.Percentiles(p.Value.ToArray())}")) +
        "\n" + _feedCoordinator?.ExplorationStatus + "\n" + string.Join("\n",_watches.Values.Select(w => $"{w.Item.DisplayLabel} · {Describe(w)}"));

    internal string PeriodStatus(SupervisorInstrument item)
    {
        var account = Accounts.FirstOrDefault(a=>a.Market==item.Market);
        if (account == null) return "";
        var status = _rows.GetValueOrDefault((account.Key,item.Id));
        var order = status?.LastOrder == null ? "" : $" · {status.LastOrder}";
        if (_watches.TryGetValue((item.Market,item.Symbol),out var watch) && !watch.Protecting)
            return Describe(watch) + order;
        var until = _deadlines.GetValueOrDefault((account.Key,item.Id));
        var timer = until == default ? "" : until <= _clock.GetUtcNow() ? "청산 기한 경과" :
            $"보유 종료까지 {(until-_clock.GetUtcNow()).TotalMinutes:F1}분";
        return (timer + order).Trim(' ','·');
    }

    private string Describe(Watch w)
    {
        var f = w.Frame;
        var now = _clock.GetUtcNow();
        var reason = w.Invalid ?? _controls.Block(w.Item) ??
            (f == null ? "체결·호가 대기" : now - f.At > Policy.MaxTradeAge ? "수신 지연" : f.Status);
        var gate = w.PendingEntry ? "진입 대사 대기" : w.Protecting ? "보유 보호" :
            !Automatic || !CanSubmitScalp(w) ? "관찰 전용" : w.Session == null ? "세션 미확인" :
            now >= w.Session.EntryUntil ? "진입 마감" : "모의주문 대기";
        if (_broker is XingSupervisorBroker && !_controls.Confirmed(w.Item)) gate += " · 장·VI 통보 미확인";
        return $"{RealtimeStrategies.Find(w.Plan.Selection.StrategyId)?.Label} · {reason} · {gate} · 체결 {f?.TradeAt:HH:mm:ss} / 호가 {f?.BookAt:HH:mm:ss} UTC";
    }

    private void Invalidate(string symbol, string reason)
    {
        foreach (var w in _watches.Values)
            if (w.Item.Market == "Stock" && (symbol == "" || w.Item.Symbol == symbol)) w.Invalid = reason;
    }

    private void MarkLost(string market)
    {
        Interlocked.Increment(ref _lost);
        foreach (var a in Accounts.Where(a => a.Market == market))
        {
            _reconcile[a.Key] = Interlocked.Read(ref _lost);
            _accounts.Invalidate(a.Key);
        }
        WakeExecution();
    }

    internal void OnSample(FeedSample sample)
    {
        if (!_watches.TryGetValue((sample.Market,sample.Symbol), out var w) || IsManual(w.Item)) return;
        Interlocked.Increment(ref _events);
        _received.AddOrUpdate(sample.Code,1,(_,v) => v+1);
        if (_samples.Writer.TryWrite((w,sample,Interlocked.Increment(ref w.Sequence)))) return;
        w.Invalid = "체결 큐 누락";
        Interlocked.Increment(ref _lost);
    }

    private bool Attached(Watch w) => !IsManual(w.Item) && _watches.GetValueOrDefault((w.Item.Market,w.Item.Symbol)) == w &&
        w.Epoch == _broker.Epoch && (w.Protecting || (w.PendingEntry || IsFeedTarget(w.Item)) &&
            CurrentProfile(w.Plan,w.Item.Market) && w.Plan.ExpiresAt > _clock.GetUtcNow());

    private async Task ConsumeSamplesAsync(CancellationToken token)
    {
        var consumed = new Dictionary<Guid,long>();
        await foreach (var (w,s,seq) in _samples.Reader.ReadAllAsync(token))
        {
            try
            {
                if (!Attached(w)) continue;
                if (consumed.Count > 256) foreach (var id in consumed.Keys.Except(_watches.Values.Select(t=>t.Generation)).ToArray()) consumed.Remove(id);
                var gap = seq != consumed.GetValueOrDefault(w.Generation)+1;
                consumed[w.Generation] = seq;
                var item = w.Item;
                var price = s.Trade ? s.Price : s.Bid;
                var tick = item.Market == "Stock" ? SupervisorOrderRules.StockTick(price,item.IsEtf) : item.MasterTick;
                var blocked = _controls.Block(item);
                var wrongSource = item.Market == "Stock" &&
                    (item.Exchange == "KOSDAQ" ? s.Code is not ("K3_" or "HA_") : s.Code is not ("S3_" or "H1_"));
                var reason = blocked ?? w.Invalid ?? (wrongSource ? "거래소 불일치" : gap ? "관측 누락" : null);
                if (w.Protecting && w.Invalid != null) w.Invalid = null;
                _delayMs = (long)_clock.GetElapsedTime(s.Stamp).TotalMilliseconds;
                var holding = w.Holding;
                var frame = reason == null ? w.Engine.Observe(s,tick,holding,w.Plan.Selection.Direction) : w.Engine.Reset(reason);
                w.Frame = frame;
                Interlocked.Exchange(ref w.FrameChanged, null)?.TrySetResult();
                var config = Volatile.Read(ref _settings);
                var observation = !config.Auto || !frame.Triggered || !CanSubmitScalp(w);
                var direction = w.Plan.Selection.Direction;
                var outcome = !frame.Triggered ? null : w.PendingEntry ? "진입 대사 대기" : w.Protecting ? "보호" :
                    direction != (frame.Direction > 0 ? "buy" : "short") ? "방향 불일치" :
                    w.Session == null || frame.At < w.Session.Start || frame.At >= w.Session.EntryUntil ? "세션 미확인·마감" :
                    observation ? "관찰" : "모의 검사";
                ScalpSignal? entry = null;
                if (frame.Triggered && !w.Protecting)
                {
                    var id = $"{w.Plan.AccountKey}/{item.Id}/{w.Plan.IssuedAt.UtcTicks}/{w.Session?.Session}/{w.Generation}/{frame.Transition}";
                    var reasonText = outcome switch
                    {
                        _ when !config.Auto => "자동매매 꺼짐 · 관찰 전용",
                        _ when observation => "모의투자 서버·계좌 미확인 · 실서버 주문 차단",
                        "방향 불일치" => "AI 배정 방향과 신호 불일치",
                        "세션 미확인·마감" => w.Session == null ? "거래 세션 미확인" :
                            frame.At < w.Session.Start ? "거래 시작 전" : "신규 진입 마감",
                        "모의 검사" => "주문 검사 결과 대기",
                        _ => outcome ?? "신호 확인 대기"
                    };
                    if (outcome == "모의 검사" && Volatile.Read(ref w.Busy) != 0)
                        reasonText = "앞선 신호 검사 중";
                    var basis = w.Basis;
                    entry = new(id,w.Plan.AccountKey,item.Market,item.Id,item.DisplayLabel,w.Plan.Selection.StrategyId!,
                        frame.At,frame.Direction,frame.Price,frame.Bid,frame.Ask,
                        item.Market == "Stock" ? "KRW" : basis?.Currency ?? item.Currency,tick,
                        item.Market == "Stock" ? tick : basis is { TickValue: > 0 } ? basis.TickValue : item.TickValue,reasonText);
                }
                if (!_tape.Writer.TryWrite(new(item.Id,item.Exchange,item.ContractMonth,w.Session?.Session,
                    w.Epoch,w.Generation,seq,s,tick,w.Plan.PolicyHash!,frame.Triggered || reason != null ? frame : null,
                    frame.At,reason != null) { Entry = entry, Aggressive = w.Plan.Profile?.Style == "공격적", QueueDelayTicks = _clock.GetElapsedTime(s.Stamp).Ticks, PlanAt = w.Plan.IssuedAt,
                        Holding = holding, Strategy = w.Plan.Selection.StrategyId,
                        RuleHash = w.Engine.Rule.Hash, RuleSource = w.Engine.Rule.Source,
                        EntryUntil = w.Session?.EntryUntil, Flatten = w.Session?.Flatten, Direction = direction,
                        Currency = item.Market == "Stock" ? "KRW" : item.Currency,
                        TickValue = item.Market == "Stock" ? tick : item.TickValue, Outcome = outcome,
                        Quality = frame.Windows.Length == 0 ? frame.Status : null })) Interlocked.Increment(ref _missingTape);
                // A stop can be reached by the executable book before another trade prints.
                if (!s.Trade && w.Protecting && config.Auto && reason == null && frame.Bid > 0 && frame.Ask > frame.Bid &&
                    frame.BookAt <= frame.At && frame.At-frame.BookAt <= Policy.MaxBookAge &&
                    _positionSnapshots.TryGetValue((w.Plan.AccountKey,item.Id),out var snapshot) &&
                    _orderManager.CheckProtectiveStop(snapshot.Position,snapshot.Protection,
                        snapshot.Position.LongQuantity > 0 ? frame.Bid : frame.Ask,tick) != null &&
                    _urgentProtection.TryAdd(w.Plan.AccountKey,frame.At))
                    WakeExecution();
                if (!frame.Triggered || !Attached(w)) continue;
                var account = Accounts.FirstOrDefault(a => a.Key == w.Plan.AccountKey);
                if (account == null) continue;
                Monitoring.Record(account,item.Id,"단타 관찰",frame.Status);
                if (w.Protecting)
                {
                    _urgentProtection[account.Key] = frame.At;
                    if (_positionSnapshots.TryGetValue((account.Key,item.Id),out var held) &&
                        frame.Direction == (held.Position.LongQuantity > 0 ? -1 : 1)) WakeExecution();
                    continue;
                }
                if (entry == null || outcome != "모의 검사" ||
                    Interlocked.CompareExchange(ref w.Busy,1,0) != 0) continue;
                var job = Task.Run(() => ExecuteSignalAsync(config,account,new(w,frame,entry),token));
                _signalJobs.TryAdd(job,0);
                _ = job.ContinueWith(done => _signalJobs.TryRemove(done,out _),TaskScheduler.Default);
            }
            catch (Exception ex) { w.Invalid = "실시간 평가 오류"; Report("단타 평가",ex); }
        }
    }

    private async Task SaveTapeAsync(CancellationToken token)
    {
        while (await _tape.Reader.WaitToReadAsync(token))
        {
            await Task.Delay(250,token);
            var batch = new List<RecordedTick>();
            while (batch.Count < 1024 && _tape.Reader.TryRead(out var row)) batch.Add(row);
            try { _store.SaveSamples(batch); }
            catch (Exception ex) { Interlocked.Add(ref _missingTape,batch.Count); Report("단타 기록",ex); }
        }
    }

    internal static bool EntryPriceCurrent(SignalFrame original, SignalFrame latest, bool aggressive, decimal tick)
    {
        if (!aggressive || tick <= 0) return latest.Price == original.Price &&
            latest.Bid == original.Bid && latest.Ask == original.Ask;
        // No chasing. A one-tick change is only allowed while the executable limit stays unchanged.
        return Math.Abs(latest.Price-original.Price) <= tick &&
            (original.Direction > 0 ? latest.Ask == original.Ask : latest.Bid == original.Bid);
    }

    // Only the signal worker waits. The synchronous broker callback must reject
    // immediately if a book becomes unstable again in the dispatch queue.
    private async ValueTask<SignalFrame?> ConfirmSignalAsync(Trigger signal, CancellationToken token)
    {
        var watch = signal.Watch;
        var frame = watch.Frame;
        while (frame?.RecheckUntil is { } until && frame.Transition == signal.Frame.Transition &&
            Attached(watch) && !watch.Protecting && !watch.PendingEntry && watch.Invalid == null &&
            !_urgentProtection.ContainsKey(watch.Plan.AccountKey))
        {
            var remaining = until - _clock.GetUtcNow();
            if (remaining <= TimeSpan.Zero) break;
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Interlocked.Exchange(ref watch.FrameChanged, changed);
            try
            {
                // A tick can arrive between reading the frame and registering this waiter.
                if (ReferenceEquals(watch.Frame, frame))
                    await changed.Task.WaitAsync(remaining, _clock, token).ConfigureAwait(false);
            }
            catch (TimeoutException) { break; }
            finally
            {
                Interlocked.CompareExchange(ref watch.FrameChanged, null, changed);
                signal.BookWaitMs = (signal.BookWaitMs ?? 0) + System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            }
            frame = watch.Frame;
        }
        return SignalCurrent(signal, frame) ? frame : null;
    }

    private bool SignalCurrent(Trigger t, SignalFrame? f)
    {
        var w = t.Watch;
        var now = _clock.GetUtcNow();
        string? reason = w.Protecting ? "보유 포지션 보호 중" : w.PendingEntry ? "진입 주문 대사 대기" :
            !Attached(w) ? "전략 배정 변경 또는 만료" : !CanSubmitScalp(w) ? "모의투자 연결·계좌 변경" :
            w.Invalid ?? (_reconcile.ContainsKey(w.Plan.AccountKey) ? "체결 누락 대사 대기" :
            _urgentProtection.ContainsKey(w.Plan.AccountKey) ? "보유 포지션 보호 우선" :
            w.Session is not { } window || now < window.Start || now >= window.EntryUntil ? "진입 가능 시간 경과" :
            !(t.Frame.ValidUntil > now) ? "신호 만료" :
            f?.RecheckUntil != null ? "진입 호가 재확인 미완료" :
            f == null || f.Transition != t.Frame.Transition || f.Direction != t.Frame.Direction || !(f.ValidUntil > now)
                ? "신호 조건 해제 또는 변경" :
            !EntryPriceCurrent(t.Frame,f,w.Plan.Profile?.Style == "공격적",t.Entry.Tick) ? "신호 이후 체결가·호가 변경" :
            !(now - f.TradeAt <= Policy.MaxTradeAge && now - f.BookAt <= Policy.MaxBookAge) ? "체결·호가 유효시간 경과" :
            _controls.Block(w.Item));
        if (reason != null) t.Outcome ??= reason;
        return reason == null;
    }

    private async Task ExecuteSignalAsync(Settings config, SupervisorAccount account, Trigger signal, CancellationToken token)
    {
        var w = signal.Watch;
        var gate = AccountLock(account.Key);
        try
        {
            // A periodic snapshot may still own the account when the edge arrives.
            // Wait only within the original lifetime, then recheck both price and time.
            var remaining = signal.Frame.ValidUntil!.Value - _clock.GetUtcNow();
            if (remaining <= TimeSpan.Zero || !await gate.WaitAsync(remaining,token))
            {
                signal.Outcome = "계좌 검사 대기 중 신호 만료";
                Monitoring.Record(account,w.Item.Id,"단타 보류",signal.Outcome);
                return;
            }
            try
            {
                if (!IsCurrent(config) || !config.Auto) { signal.Outcome = "자동매매 설정 또는 로그인 변경"; return; }
                if (await ConfirmSignalAsync(signal, token).ConfigureAwait(false) is null) return;
                if (!_lastAccountStates.TryGetValue(account.Key,out var state)) { signal.Outcome = "계좌 조회 결과 대기"; return; }
                var assignment = _store.Assignments(account.Key).FirstOrDefault(a => a.InstrumentId == w.Item.Id);
                await ProcessInstrumentAsync(config,state,w.Item,w.Plan,assignment,RiskSettings,
                    _orderManager.IsKillSwitchActive(state,RiskSettings),token,signal);
            }
            finally { gate.Release(); }
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            signal.Outcome ??= ex is XingQueryException { Code: "connection_paused" } ? "Xing 연결 복구 대기" :
                ex is XingQueryException queryError
                ? $"Xing 계좌 조회 실패 ({queryError.Code})" : signal.Preflight == null ? "단타 주문 검사 오류" : "주문 전 계좌·위험 검사 오류";
            Report("단타 주문 검사",ex);
        }
        finally
        {
            Interlocked.Exchange(ref w.Busy,0);
            var now = _clock.GetUtcNow();
            var result = signal.Outcome ?? (now >= signal.Frame.ValidUntil ? "신호 만료" :
                !Attached(w) ? "배정 변경" : "가격·계좌·검사 조건 이탈");
            try
            {
                _store.SaveSignalCheck(new(w.Generation,signal.Frame.Transition,signal.Preflight,signal.Dispatch,now,result),
                    signal.Entry with
                    {
                        Outcome = result, AccountCheckMs = signal.AccountCheckMs,
                        ReusedBalance = signal.ReusedBalance, BookWaitMs = signal.BookWaitMs
                    });
                Monitoring.Record(account,w.Item.Id,"단타 모의 검사",result);
            }
            catch (Exception ex) { Interlocked.Increment(ref _missingTape); Report("단타 검사 기록",ex); }
        }
    }

    private static SupervisorQuote ApplyFrame(SupervisorQuote basis,SignalFrame frame) => basis with
    {
        LastPrice = frame.Price, BestBid = frame.Bid, BestAsk = frame.Ask,
        BookObservedAt = frame.BookAt, ObservedAt = frame.TradeAt!.Value,
        TickSize = basis.Instrument.Market == "Stock"
            ? SupervisorOrderRules.StockTick(frame.Price,basis.IsFund) : basis.TickSize
    };

    private async Task<SupervisorQuote> ScalpQuoteAsync(SupervisorInstrument item,long epoch,Trigger? signal,CancellationToken token)
    {
        if (signal?.Watch.Basis is { } basis) return basis;
        var watch = _watches.GetValueOrDefault((item.Market,item.Symbol));
        if (watch?.Epoch != epoch || watch.Item.Id != item.Id) watch = null;
        var now = _clock.GetUtcNow();
        var quote = watch?.Basis;
        if (quote == null || !quote.Tradable || quote.SessionClose <= now || watch?.Invalid != null ||
            watch?.Frame is not { TradeAt: { } tradeAt, BookAt: { } bookAt } ||
            now-tradeAt > Policy.MaxTradeAge || now-bookAt > Policy.MaxBookAge)
        {
            quote = await _broker.ReadScalpQuoteAsync(item,epoch,token).ConfigureAwait(false);
            if (watch != null) watch.Basis = quote;
            now = _clock.GetUtcNow();
        }
        // Held positions can use a recent book even before the warmup completes after restart.
        if (watch is { Invalid: null, Frame: { TradeAt: not null, BookAt: not null, Price: > 0 } frame } &&
            now-frame.TradeAt <= Policy.MaxTradeAge &&
            now-frame.BookAt <= Policy.MaxBookAge) return ApplyFrame(quote,frame);
        return quote;
    }

    // A demo allocation loads only instrument limits and trading hours. Reuse these
    // while the plan is valid so no historical bar request competes with a signal.
    private async Task<(TradingWindow? Window, SupervisorQuote? Basis, DateTimeOffset RetryAt)> PrepareScalpAsync(
        Settings config, SupervisorAccountState account, SupervisorInstrument item, SupervisorPlan plan,
        DateTimeOffset now, CancellationToken token)
    {
        if (_broker is IRealtimeSimulation simulation) return (simulation.WindowFor(item,now),null,default);
        if (!config.Auto || !_broker.CanSubmitScalp(account.Account,account.Epoch))
            return (await WindowAsync(item,plan.Profile!,now,token),null,default);

        _watches.TryGetValue((item.Market,item.Symbol),out var old);
        if (old != null && (old.Epoch != account.Epoch || old.Plan.AccountKey != account.Account.Key ||
            old.Plan.IssuedAt != plan.IssuedAt || old.Item != item)) old = null;
        if (old != null && now < old.SpecRetryAt) return (null,null,old.SpecRetryAt);
        var basis = old is { Basis: { Tradable: true } cached } &&
            cached.SessionOpen <= now && now < cached.SessionClose
            ? cached : await _broker.ReadScalpQuoteAsync(item,account.Epoch,token).ConfigureAwait(false);
        now = _clock.GetUtcNow();
        if (basis.Instrument.Id != item.Id || !basis.Tradable || basis.TickSize <= 0 ||
            basis.SessionOpen is not { } open || basis.SessionClose is not { } close ||
            now < open || now >= close || close-open > TimeSpan.FromDays(1) ||
            item.Market == "OFuture" && (basis.TickSize != item.MasterTick || basis.EntryMargin <= 0 ||
                basis.Currency != item.Currency || basis.FinalTradeDay == null))
            return (null,null,item.Market == "OFuture" ? now.AddSeconds(30) : default);

        var sessions = _calendar == null ? Array.Empty<TradingSession>() :
            await _calendar.SessionsAsync(item,now,token).ConfigureAwait(false);
        var calendar = item.Market == "Stock" && _calendar != null
            ? _calendar.StockCalendar(now) : sessions.Where(s=>s.Source.StartsWith("calendar/")).ToArray();
        if (item.Market == "Stock" && _calendar != null && calendar.Length == 0) return (null,null,default);
        if (calendar.Length > 0 || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DUMBTRADER_MARKET_CALENDAR")))
        {
            // Never override a configured closure, break or short session with the default hours.
            var active = calendar.Where(s=>s.Source.StartsWith("calendar/open/") &&
                s.StartUtc<=now && now<s.EndUtc).ToArray();
            if (active.Length != 1) return (null,null,item.Market == "OFuture" ? now.AddSeconds(30) : default);
            if (active[0].StartUtc > open) open = active[0].StartUtc;
            if (active[0].EndUtc < close) close = active[0].EndUtc;
        }
        var day = account.TradeDay == default ? MarketTime.KoreaDay(now) : account.TradeDay;
        var segment = new TradingSession(item.Id,day.ToString("yyyyMMdd"),open,close,"xing-demo",now);
        if (calendar.Length==0 && (MarketCalendar.IsCus(item) || MarketCalendar.IsHongKongIndex(item)))
        {
            var hours=MarketCalendar.IsCus(item) ? MarketCalendar.CusSegments(segment) : MarketCalendar.IndexSegments(segment);
            var active=hours.SingleOrDefault(s=>s.StartUtc<=now && now<s.EndUtc);
            if (active==null) return (null,null,now.AddSeconds(30));
            segment=active;
        }
        return (TradingWindow.Resolve(item,plan.Profile!,[segment],now,Policy),basis,default);
    }

    private async Task<TradingWindow?> WindowAsync(SupervisorInstrument item, TradingProfile profile,
        DateTimeOffset now, CancellationToken token)
    {
        if (_broker is IRealtimeSimulation simulation) return simulation.WindowFor(item, now);
        if (_calendar == null) return null;
        var sessions = item.Market == "Stock" ? _calendar.StockCalendar(now) : await _calendar.SessionsAsync(item,now,token);
        var allowBrokerDay=profile is { Horizon:"Day",HoldingSessions:1 } && item.Market=="OFuture" &&
            !sessions.Any(s=>s.Source.StartsWith("calendar/")) &&
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DUMBTRADER_MARKET_CALENDAR"));
        return TradingWindow.Resolve(item,profile,sessions.Where(s => s.Source.StartsWith("calendar/open/") ||
            allowBrokerDay && s.Source=="o3105"),now,Policy);
    }

    private void SyncWatches(Settings config, List<SupervisorInstrument> active)
    {
        foreach (var (key,w) in _watches)
            if (!w.Protecting && !IsAnalysisCurrent(config) || !Attached(w) || !active.Any(i => i.Id == w.Item.Id))
                _watches.TryRemove(new KeyValuePair<(string,string),Watch>(key,w));
        var stocks = _watches.Values.Where(w => w.Item.Market == "Stock").Select(w => w.Item)
            .Concat(active.Where(i=>i.Market=="Stock" && Profile("Stock").Horizon=="Scalp")).DistinctBy(i=>i.Id)
            .Where(i => _feedCoordinator?.IsSelected(i) != false).ToArray();
        var futures = _watches.Values.Any(w => w.Item.Market == "OFuture");
        if (_broker is XingSupervisorBroker)
            _controls.Sync(config.Epoch ?? -1,stocks,futures || active.Any(i => i.Market == "OFuture" &&
                (Profile("OFuture").Horizon != "Auto" || _deadlines.Keys.Any(k => k.Instrument == i.Id))),
                optional: _samples.Reader.Count < 1024 && stocks.Length <= 24);
    }

    internal void EnqueueNotice(ExecutionNotice update)
    {
        var config = Volatile.Read(ref _settings);
        if (!IsCurrent(config)) return;
        foreach (var account in config.Accounts.Where(a => a.Market == update.Market &&
            a.Number.Replace("-","") == update.Account.Replace("-",""))) _accounts.Invalidate(account.Key);
        if (!_notices.Writer.TryWrite((config.Epoch,update))) MarkLost(update.Market);
    }

    private async Task ConsumeNoticesAsync(CancellationToken token)
    {
        var pending = 0;
        await foreach (var (epoch,n) in _notices.Reader.ReadAllAsync(token))
        {
            try
            {
                var config = Volatile.Read(ref _settings);
                if (config.Epoch != epoch || !IsCurrent(config)) continue;
                var account = config.Accounts.FirstOrDefault(a => a.Market == n.Market &&
                    a.Number.Replace("-","") == n.Account.Replace("-",""));
                if (account == null) continue;
                var gate = AccountLock(account.Key);
                await gate.WaitAsync(token);
                try
                {
                    if (!IsCurrent(config)) continue;
                    // EnqueueNotice already invalidated the account before taking this lock.
                    pending++;
                    foreach (var (key,item) in _activeInstruments)
                    {
                        if (key.Account != account.Key || item.Symbol != n.Symbol) continue;
                        var stored = _store.NoticeOrder(key.Account,key.Instrument,n);
                        if (stored == null || !_store.ApplyNotice(stored,n)) continue;
                        if (n.Code is "SC1" or "TC3")
                        {
                            Monitoring.Record(account,item.Id,"체결", n.Side == "2" ? "매수 체결" : "매도 체결");
                            RecordChartEvent(item.Market,item.Symbol,(double)n.Price,n.Quantity,n.Side == "2" ? "BUY" : "SELL",
                                stored.Opening ? OFutureChartEventKind.Entry : OFutureChartEventKind.Exit, stored.StrategyId ?? "AI","실체결");
                        }
                    }
                }
                finally { gate.Release(); }
            }
            catch (Exception ex) when (!token.IsCancellationRequested) { MarkLost(n.Market); Report("체결 통보",ex); }
            finally
            {
                // Drain bursts without delaying the first isolated fill or starving continuous traffic.
                if (pending > 0 && (pending >= 32 || !_notices.Reader.TryPeek(out _)))
                {
                    pending = 0;
                    WakeExecution();
                }
            }
        }
    }
}
