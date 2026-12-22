using System.Runtime.CompilerServices;
using System.Windows.Threading;

namespace DumbTrader.Services
{
    public enum XingRequestPriority { Order, Account, AnalysisQuote, Interactive, Background, Research }

    public sealed partial class XingTrQuerySchedulerService
    {
        internal XingConnectionGuard? Guard { get; init; }

        public sealed class ServerRateCountersEventArgs(
            string trCode, int perSec, int baseSec, int requests, int limit) : EventArgs
        {
            public string TrCode { get; } = trCode;
            public int PerSec { get; } = perSec;
            public int BaseSec { get; } = baseSec;
            public int Requests { get; } = requests;
            public int Limit { get; } = limit;
        }

        internal sealed record ServerRateCounters(int PerSec, int BaseSec, int Requests, int Limit)
        {
            // Zero is a normal ten-minute limit response for some TRs (e.g. t0425).
            // A negative count cannot establish availability under a positive ceiling.
            internal bool HasPolicy => PerSec > 0 && BaseSec > 0 && Limit >= 0;
            internal bool Usable => HasPolicy && (Limit == 0 || Requests >= 0);
            // Xing may report -1 before the first request. Keep it unknown
            // in diagnostics and enforce both local windows even without a usage sample.
            internal bool CanSchedule(RateMode mode) => Usable ||
                (mode == RateMode.Independent && HasPolicy && Limit > 0 && Requests == -1);
        }

        private sealed record ScheduledRequest(
            string TrCode,
            object QueryIdentity,
            Func<int>? Send,
            Action? ResetQuery,
            Action<string>? OnRejected,
            CancellationToken CancellationToken,
            TimeSpan ResponseTimeout,
            Action<string>? OnStatusChanged,
            XingRequestPriority Priority,
            Func<IXAQueryService?>? RateQuery,
            object? Sequence,
            Func<Action, int>? PrepareAndSend)
        {
            public Guid Id { get; } = Guid.NewGuid();
            public long Generation { get; init; }
            public bool IsOrder => TrCode is "CSPAT00600" or "CSPAT00700" or "CSPAT00800"
                or "CIDBT00100" or "CIDBT00900" or "CIDBT01000";
            public long? SentAt { get; set; }
            public ServerRateCounters? Counters { get; set; }
            public bool FastPath { get; set; }
            public int? RejectionCode { get; set; }
            public MarketRequestTrace? Owner { get; } = MarketRequestTrace.Current;
            public long EnqueuedAt { get; init; }
            public int Rank => Priority switch
            {
                XingRequestPriority.Order when IsOrder => -1,
                XingRequestPriority.Interactive => Owner?.Rank ?? 1,
                XingRequestPriority.Research => Owner?.Rank ?? 4,
                _ => 0
            };
            public CancellationTokenRegistration WakeOnCancel { get; set; }
            public string? LastStatus { get; set; }
            public string[] WaitReasons = [];
        }

        // Local pacing for ordinary reads and for incomplete broker metadata.
        // The shared 10-minute budget and protected slots apply even on the order path.
        private static readonly TimeSpan MinimumInterval = TimeSpan.FromMilliseconds(1100);
        private static readonly TimeSpan Window = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan DefaultResponseTimeout = TimeSpan.FromSeconds(30);
        private const int WindowLimit = 200;

        private const int PendingLimit = 256;
        private const int ResearchPendingLimit = 16;
        private const int OrderReserve = 16;
        // Reserve actual transmission capacity too. Queue slots alone cannot protect
        // an order arriving after background readers have consumed the full window.
        // Keep the last 16 slots for order submission and account/risk checks, including
        // when the foreground dashboard is rolling through many symbols.
        internal const int ProtectedTransmissions = 16;
        // Preserve the final slots for order dispatch and mandatory risk reconciliation.
        internal const int DispatchReserve = 6;
        internal const int OrderOnlyReserve = 2;
        internal XingTrafficLog? TrafficLog { get; init; }
        private void Record(ScheduledRequest request, string outcome)
        {
            if (TrafficLog is not { } log) return;
            var now = _clock.GetTimestamp();
            log.Write(request.Id, request.TrCode, request.Priority, outcome,
                _clock.GetElapsedTime(request.EnqueuedAt, request.SentAt ?? now).TotalMilliseconds,
                request.SentAt is { } sent ? _clock.GetElapsedTime(sent, now).TotalMilliseconds : null,
                PendingCount, request.LastStatus, request.Counters, request.FastPath,
                request.Generation, Mode.ToString(), request.RejectionCode, request.WaitReasons, request.Owner?.Id);
        }

        // Isolate a stalled AI chart queue without delaying order, account or interactive traffic.
        private const int ChartQueueLimit = 4;
        private static readonly TimeSpan ChartQueueAge = TimeSpan.FromSeconds(6);
        private long? _chartStall;
        private long _chartGeneration;
        private static bool Chart(ScheduledRequest request) => request.TrCode is "t8412" or "o3103" &&
            request.Priority == XingRequestPriority.Research;
        internal bool ChartPaused
        {
            get
            {
                lock (_stateLock) return _chartStall is long at && _chartGeneration == (Guard?.Generation ?? 0)
                    && _clock.GetElapsedTime(at) < TimeSpan.FromSeconds(20);
            }
        }

        private void ObserveChartDelay(ScheduledRequest request, bool timedOut = false)
        {
            if (!Chart(request) || !timedOut && _clock.GetElapsedTime(request.EnqueuedAt) < ChartQueueAge) return;
            lock (_stateLock)
            {
                if (ChartPaused || request.Generation != (Guard?.Generation ?? 0)) return;
                _chartStall = _clock.GetTimestamp();
                _chartGeneration = request.Generation;
            }
            XingDiagnostics.Write($"chart_paused code={request.TrCode} seconds=20 request={request.Id:N} cause={(timedOut ? "timeout" : "queue")}");
            Wake();
        }

        private long _transmissions;
        private readonly Dictionary<string,long> _marketReads = new();
        private readonly Dictionary<string,(long Total,Queue<double> Delays)> _traffic = new();
        private long _refused;
        internal string TransmissionReport
        {
            get
            {
                lock (_stateLock)
                {
                    var lines = new List<string> { $"\n전송 대기열 거절 {Interlocked.Read(ref _refused)} · 최근 256건 대기 시간" };
                    if (Guard != null) lines.Add(Guard.Status);
                    if (ChartPaused) lines.Add("국내주식 분석 분봉 지연 · 추가 수집 일시 정지");
                    lines.Add(PolicySummary());
                    if (_marketReads.Count > 0)
                        lines.Add("시세·순위 실제 전송  " + string.Join(" · ",_marketReads.OrderBy(p=>p.Key).Select(p=>$"{p.Key} {p.Value}회")));
                    foreach (var (name,traffic) in _traffic)
                    {
                        var sorted = traffic.Delays.Order().ToArray();
                        if (sorted.Length==0) continue;
                        lines.Add($"{name} {traffic.Total}회 · P95 {sorted[(int)Math.Ceiling(sorted.Length*.95)-1]:F0}ms · 최대 {sorted[^1]:F0}ms");
                    }
                    return string.Join("\n",lines);
                }
            }
        }
        internal long Transmissions => Interlocked.Read(ref _transmissions);
        internal int PendingCount { get { lock (_stateLock) return _queue.Count; } }
        internal readonly record struct Capacity(int Waiting, int Remaining, TimeSpan Earliest)
        {
            public override string ToString() =>
                $"대기열 {Waiting}건 · 조회 잔여 {(Remaining == int.MaxValue ? "10분 제한 없음" : Remaining + "회")} · 예상 대기 {Earliest.TotalSeconds:F1}초";
        }
        private readonly List<ScheduledRequest> _queue = [];
        private readonly Dictionary<string, ScheduledRequest> _inFlight = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, object> _sequences = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConditionalWeakTable<object, RetiredMarker> _retiredQueries = new();
        private readonly object _stateLock = new();
        private readonly SemaphoreSlim _queueChanged = new(0, 1);
        private readonly Queue<long> _sentAt = new();
        private readonly Dictionary<string, Queue<long>> _sentAtByTr = new(StringComparer.OrdinalIgnoreCase);
        private long _queueRevision;
        private readonly Dispatcher? _ownerDispatcher = Dispatcher.FromThread(Thread.CurrentThread);
        private readonly SynchronizationContext? _ownerContext = SynchronizationContext.Current;
        private readonly TimeProvider _clock;
        private long? _lastSentTimestamp;
        private long? _quotaRejectedAt;
        private volatile bool _lastRateVerified;
        private readonly Dictionary<string, ServerRateCounters> _knownRates = new(StringComparer.OrdinalIgnoreCase);
        private sealed class RetiredMarker { }

        public event EventHandler<string>? RequestRejected;
        public event EventHandler<ServerRateCountersEventArgs>? ServerRateCountersRead;

        public XingTrQuerySchedulerService() : this(TimeProvider.System) { }

        internal XingTrQuerySchedulerService(TimeProvider clock)
        {
            _clock = clock;
            _ = ProcessQueueAsync();
        }

        public bool Enqueue(
            string trCode,
            object queryIdentity,
            Func<int>? send,
            Action? resetQuery = null,
            Action<string>? onRejected = null,
            CancellationToken cancellationToken = default,
            TimeSpan? responseTimeout = null,
            Action<string>? onStatusChanged = null,
            XingRequestPriority priority = XingRequestPriority.Interactive,
            Func<IXAQueryService?>? rateQuery = null,
            object? sequence = null,
            Func<Action, int>? prepareAndSend = null)
        {
            if (string.IsNullOrWhiteSpace(trCode) || queryIdentity is null || send is null && prepareAndSend is null
                || cancellationToken.IsCancellationRequested)
                return false;

            var request = new ScheduledRequest(trCode, queryIdentity, send, resetQuery, onRejected,
                cancellationToken, responseTimeout ?? DefaultResponseTimeout, onStatusChanged, priority, rateQuery, sequence,
                prepareAndSend) { EnqueuedAt = _clock.GetTimestamp(), Generation = Guard?.Generation ?? 0 };
            if (Guard?.Allow(request.Generation, request.IsOrder) == false)
            {
                Record(request, "connection_paused");
                return false;
            }
            lock (_stateLock)
            {
                if (Chart(request) && (ChartPaused || _queue.Count(row => Chart(row) &&
                    !row.CancellationToken.IsCancellationRequested) >= ChartQueueLimit))
                {
                    Interlocked.Increment(ref _refused);
                    Record(request, ChartPaused ? "chart_paused" : "chart_queue_full");
                    return false;
                }
                var capacity = priority != XingRequestPriority.Order ? PendingLimit - OrderReserve :
                    request.IsOrder ? PendingLimit : PendingLimit - OrderOnlyReserve;
                if (_queue.Count >= capacity
                    || priority == XingRequestPriority.Research && _queue.Count(row => row.Priority == priority) >= ResearchPendingLimit)
                {
                    Interlocked.Increment(ref _refused);
                    Record(request, "refused");
                    return false;
                }
                request.WakeOnCancel = cancellationToken.Register(() =>
                {
                    ObserveChartDelay(request);
                    Record(request, "cancelled_before_send");
                    Wake();
                });
                _queue.Add(request);
                _queueRevision++;
            }
            NotifyStatus(request, "대기열 등록");
            Wake();
            return true;
        }

        /// <summary>해당 Query 인스턴스의 응답 처리가 끝났을 때 호출한다.</summary>
        public void Complete(string trCode, object queryIdentity, string outcome = "completed")
        {
            lock (_stateLock)
            {
                if (_inFlight.TryGetValue(trCode, out var active) && ReferenceEquals(active.QueryIdentity, queryIdentity))
                {
                    _inFlight.Remove(trCode);
                    var cancelled = active.CancellationToken.IsCancellationRequested;
                    Guard?.Finish(active.Generation, active.Id,
                        cancelled && active.SentAt is long sent && _clock.GetElapsedTime(sent) >= TimeSpan.FromSeconds(5),
                        !cancelled && active.SentAt != null && outcome == "completed");
                    if (outcome != "rejected")
                        Record(active, active.CancellationToken.IsCancellationRequested ? "cancelled" :
                            active.SentAt is null ? "not_sent" : outcome);
                }
            }
            Wake();
        }

        internal void ReleaseSequence(string trCode, object sequence)
        {
            lock (_stateLock)
            {
                if (_sequences.TryGetValue(trCode, out var owner) && ReferenceEquals(owner, sequence))
                    _sequences.Remove(trCode);
            }
            Wake();
        }

        private void Wake()
        {
            if (_queueChanged.CurrentCount == 0)
            {
                try { _queueChanged.Release(); }
                catch (SemaphoreFullException) { }
            }
        }

        /// <summary>서버 오류 메시지로 요청 실패를 확정하고 Query 인스턴스를 격리한다.</summary>
        public void Fail(string trCode, object queryIdentity, string reason)
            => RetireAndRelease(trCode, queryIdentity, reason, resetQuery: true);

        private async Task ProcessQueueAsync()
        {
            while (true)
            {
                var (request, serverCounters, delay) = SelectNext();
                if (request is null)
                {
                    await _queueChanged.WaitAsync(delay).ConfigureAwait(false);
                    continue;
                }
                request.WakeOnCancel.Dispose();
                if (request.CancellationToken.IsCancellationRequested || IsRetired(request.QueryIdentity))
                    continue;

                lock (_stateLock)
                {
                    if (request.CancellationToken.IsCancellationRequested) continue;
                    _inFlight[request.TrCode] = request;
                    if (request.Sequence is not null) _sequences[request.TrCode] = request.Sequence;
                }

                if (request.CancellationToken.IsCancellationRequested)
                {
                    Complete(request.TrCode, request.QueryIdentity);
                    continue;
                }

                if (Guard?.Allow(request.Generation, request.IsOrder, request.Id) == false)
                {
                    Complete(request.TrCode, request.QueryIdentity, "connection_paused");
                    Reject(request, "Xing 연결 복구 중이거나 이전 세션의 요청입니다.");
                    continue;
                }
                int result;
                var sendAttempted = false;
                try
                {
                    result = InvokeOnOwnerContext(() =>
                    {
                        if (request.CancellationToken.IsCancellationRequested) return -1;
                        ObserveChartDelay(request);
                        if (Chart(request) && ChartPaused)
                            throw new InvalidOperationException("분봉 조회 대기 기한 초과");
                        if (Guard != null && Guard.Generation != request.Generation)
                            throw new InvalidOperationException("Xing 연결 상태가 변경되었습니다.");
                        void RecordAttempt()
                        {
                            if (sendAttempted) throw new InvalidOperationException("TR send already started");
                            sendAttempted = true;
                            NotifyStatus(request, serverCounters is null ? "전송 중" :
                                $"전송 중 · 서버 TR 카운터 {serverCounters.PerSec}/{serverCounters.BaseSec}s, {serverCounters.Requests}/{serverCounters.Limit}");
                            if (serverCounters is not null) NotifyServerRateCounters(request.TrCode, serverCounters);
                            RecordSent(request, _clock.GetTimestamp());
                        }
                        if (request.PrepareAndSend is { } prepared) return prepared(RecordAttempt);
                        RecordAttempt();
                        return request.Send!();
                    });
                }
                catch (Exception ex)
                {
                    RetireAndRelease(request.TrCode, request.QueryIdentity,
                        $"Request 호출 예외: {ex.Message}", resetQuery: true);
                    continue;
                }

                if (!sendAttempted)
                {
                    Complete(request.TrCode, request.QueryIdentity);
                    continue;
                }

                if (result < 0)
                {
                    request.RejectionCode = result;
                    // Never replay a refused order. Pace subsequent traffic conservatively.
                    if (result == -21)
                    {
                        _quotaRejectedAt = _clock.GetTimestamp();
                        _quotaFallback = true;
                    }
                    Complete(request.TrCode, request.QueryIdentity, "rejected");
                    var apiMessage = InvokeOnOwnerContext(() => GetRequestErrorMessage(request.QueryIdentity, result));
                    var description = result == -21 ? "TR 쿼터 초과" : "요청 거부";
                    Reject(request, $"{request.TrCode} Request 반환값 {result} ({description}){apiMessage}");
                    continue;
                }

                _ = WatchResponseTimeoutAsync(request);
            }
        }

        private (ScheduledRequest? Request, ServerRateCounters? Counters, TimeSpan Delay) SelectNext()
        {
            ScheduledRequest[] pending;
            long revision;
            lock (_stateLock)
            {
                pending = _queue.OrderBy(row => row.Priority).ThenBy(row => row.Rank).ToArray();
                revision = _queueRevision;
            }
            var wait = Timeout.InfiniteTimeSpan;
            var now = _clock.GetTimestamp();
            var globalDelay = GetGlobalDelay(now, pace: false);
            var orderOnlyDelay = GetGlobalDelay(now, WindowLimit - OrderOnlyReserve, pace: false);
            var accountDelay = GetGlobalDelay(now, WindowLimit - DispatchReserve, pace: false);
            var regularDelay = GetGlobalDelay(now, WindowLimit - ProtectedTransmissions, pace: false);
            var pacedDelay = GetGlobalDelay(now);
            var allowFastPath = _lastRateVerified &&
                (_quotaRejectedAt is not long rejected || _clock.GetElapsedTime(rejected, now) >= Window);
            var limitedCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var request in pending)
            {
                if (request.CancellationToken.IsCancellationRequested || IsRetired(request.QueryIdentity))
                {
                    RemovePending(request);
                    request.WakeOnCancel.Dispose();
                    if (!request.CancellationToken.IsCancellationRequested)
                        Reject(request, "대기 중 Query가 시간 초과 또는 서버 오류로 교체되었습니다.");
                    continue;
                }
                if (Guard?.Allow(request.Generation, request.IsOrder) == false)
                {
                    RemovePending(request);
                    request.WakeOnCancel.Dispose();
                    Record(request, "connection_paused");
                    Reject(request, "Xing 연결 복구 중이거나 이전 세션의 요청입니다.");
                    continue;
                }
                if (Chart(request))
                {
                    ObserveChartDelay(request);
                    if (ChartPaused)
                    {
                        RemovePending(request);
                        request.WakeOnCancel.Dispose();
                        Record(request, "chart_paused");
                        Reject(request, "분봉 지연으로 추가 조회 보류");
                        continue;
                    }
                    var remaining = ChartQueueAge - _clock.GetElapsedTime(request.EnqueuedAt);
                    if (remaining < TimeSpan.Zero) remaining = TimeSpan.Zero;
                    if (wait == Timeout.InfiniteTimeSpan || remaining < wait) wait = remaining;
                }
                if (ActiveWait(request) is { } activeWait)
                {
                    NotifyWaiting(request, activeWait);
                    continue;
                }
                var urgent = request.Priority <= XingRequestPriority.Account && allowFastPath;
                var mode = Mode;
                var (windowDelay, protection) = request.Priority switch
                {
                    XingRequestPriority.Order when request.IsOrder => (globalDelay, "호출 한도 대기"),
                    XingRequestPriority.Order => (orderOnlyDelay, "실제 주문 전송 전용 여력 확보"),
                    XingRequestPriority.Account => (accountDelay, "주문 전송·긴급 대사용 여력 확보"),
                    _ => (regularDelay, "주문·위험 관리용 전송 여력 확보")
                };
                var reason = globalDelay > TimeSpan.Zero ? "전역 10분 한도 대기" :
                    windowDelay > TimeSpan.Zero ? protection : "전역 전송 간격 대기";
                var conservativeDelay = pacedDelay > windowDelay ? pacedDelay : windowDelay;
                var sharedDelay = mode == RateMode.Legacy && !urgent ? conservativeDelay : windowDelay;
                if (mode != RateMode.Independent && sharedDelay > TimeSpan.Zero)
                {
                    if (wait == Timeout.InfiniteTimeSpan || sharedDelay < wait) wait = sharedDelay;
                    NotifyWaiting(request, reason);
                    continue;
                }
                if (limitedCodes.Contains(request.TrCode))
                {
                    NotifyWaiting(request, "동일 TR 선행 요청 대기");
                    continue;
                }

                // A locally enforced interval cannot be shortened by polling COM.
                // Still read fresh broker counters when the request becomes eligible.
                if (Chart(request))
                {
                    (TimeSpan Delay,string Reason) local;
                    lock (_stateLock) local = CalculateDelay(request.TrCode,null,now);
                    if (local.Delay>TimeSpan.Zero)
                    {
                        if (wait==Timeout.InfiniteTimeSpan || local.Delay<wait) wait=local.Delay;
                        limitedCodes.Add(request.TrCode);
                        NotifyWaiting(request,local.Reason);
                        continue;
                    }
                }
                var counters = InvokeOnOwnerContext(() => request.CancellationToken.IsCancellationRequested ||
                    Chart(request) && (ChartPaused || _clock.GetElapsedTime(request.EnqueuedAt) >= ChartQueueAge)
                    ? null : ReadServerRateCounters(request));
                if (request.CancellationToken.IsCancellationRequested) return (null, null, TimeSpan.Zero);
                ObserveChartDelay(request);
                if (Chart(request) && ChartPaused) return (null, null, TimeSpan.Zero);
                request.Counters = counters;
                var eligible = counters?.CanSchedule(mode) == true;
                var common = !eligible ? conservativeDelay :
                    mode == RateMode.Independent ? TimeSpan.Zero : sharedDelay;
                request.FastPath = eligible && (urgent || mode != RateMode.Legacy) && pacedDelay > TimeSpan.Zero;
                TimeSpan delay;
                string trReason;
                lock (_stateLock)
                {
                    if (revision != _queueRevision) return (null, null, TimeSpan.Zero);
                    if (counters is { HasPolicy: true }) _knownRates[request.TrCode] = counters;
                    (delay, trReason) = CalculateDelay(request.TrCode, counters, now);
                }
                if (common > delay)
                {
                    if (wait == Timeout.InfiniteTimeSpan || common < wait) wait = common;
                    limitedCodes.Add(request.TrCode);
                    NotifyWaiting(request, reason);
                    continue;
                }
                if (delay <= TimeSpan.Zero)
                {
                    lock (_stateLock)
                    {
                        // An order or a screen request may have arrived during the COM counter read.
                        if (revision != _queueRevision) return (null, null, TimeSpan.Zero);
                        _queue.Remove(request);
                    }
                    return (request, counters, TimeSpan.Zero);
                }
                if (wait == Timeout.InfiniteTimeSpan || delay < wait) wait = delay;
                limitedCodes.Add(request.TrCode);
                NotifyWaiting(request, trReason);
            }
            return (null, null, wait);
        }

        private void RemovePending(ScheduledRequest request)
        {
            lock (_stateLock) _queue.Remove(request);
        }

        private static void NotifyWaiting(ScheduledRequest request, string status)
        {
            if (request.LastStatus == status) return;
            if (!request.WaitReasons.Contains(status)) request.WaitReasons = [.. request.WaitReasons, status];
            request.LastStatus = status;
            NotifyStatus(request, status);
        }

        private async Task WatchResponseTimeoutAsync(ScheduledRequest request)
        {
            if (request.ResponseTimeout == Timeout.InfiniteTimeSpan) return;
            await Task.Delay(request.ResponseTimeout).ConfigureAwait(false);
            RetireAndRelease(request.TrCode, request.QueryIdentity,
                $"응답 시간 초과 ({request.ResponseTimeout.TotalSeconds:0}초)", resetQuery: true,
                expectedRequest: request);
        }

        private bool RetireAndRelease(string trCode, object queryIdentity, string reason, bool resetQuery,
            ScheduledRequest? expectedRequest = null)
        {
            ScheduledRequest? active;
            lock (_stateLock)
            {
                if (!_inFlight.TryGetValue(trCode, out active) || !ReferenceEquals(active.QueryIdentity, queryIdentity))
                    return false;
                // A Query instance may be reused after a successful response. An old timeout
                // must only retire the exact send that created its timer.
                if (expectedRequest is not null && !ReferenceEquals(active, expectedRequest))
                    return false;
                _inFlight.Remove(trCode);
                if (expectedRequest != null) ObserveChartDelay(active,true);
                Guard?.Finish(active.Generation, active.Id, expectedRequest != null, false);
                if (resetQuery && !_retiredQueries.TryGetValue(queryIdentity, out _))
                    _retiredQueries.Add(queryIdentity, new RetiredMarker());
            }

            if (resetQuery)
            {
                try { if (active!.ResetQuery is not null) InvokeOnOwnerContext(active.ResetQuery); }
                catch (Exception ex) { Console.WriteLine($"[{trCode} query reset] {ex}"); }
            }
            Wake();
            Reject(active!, reason);
            return true;
        }

        private T InvokeOnOwnerContext<T>(Func<T> callback)
        {
            if (_ownerDispatcher is not null)
                return _ownerDispatcher.CheckAccess() ? callback() : _ownerDispatcher.Invoke(callback);
            if (_ownerContext is null || SynchronizationContext.Current == _ownerContext) return callback();
            T result = default!;
            _ownerContext.Send(_ => result = callback(), null);
            return result;
        }

        private void InvokeOnOwnerContext(Action callback)
        {
            if (_ownerDispatcher is not null)
            {
                if (_ownerDispatcher.CheckAccess()) callback();
                else _ownerDispatcher.Invoke(callback);
                return;
            }
            if (_ownerContext is null || SynchronizationContext.Current == _ownerContext) callback();
            else _ownerContext.Send(_ => callback(), null);
        }

        private string? ActiveWait(ScheduledRequest request)
        {
            lock (_stateLock)
            {
                if (_inFlight.ContainsKey(request.TrCode)) return "같은 TR 응답 대기";
                return _sequences.TryGetValue(request.TrCode, out var owner) && !ReferenceEquals(owner, request.Sequence)
                    ? "동일 TR 연속 조회 대기" : null;
            }
        }

        private bool IsRetired(object queryIdentity)
        {
            lock (_stateLock) return _retiredQueries.TryGetValue(queryIdentity, out _);
        }

        private TimeSpan GetGlobalDelay(long now, int ceiling = WindowLimit, bool pace = true)
        {
            lock (_sentAt)
            {
                while (_sentAt.Count > 0 && _clock.GetElapsedTime(_sentAt.Peek(), now) >= Window)
                    _sentAt.Dequeue();
                var intervalDelay = pace && _lastSentTimestamp is { } latest
                    ? MinimumInterval - _clock.GetElapsedTime(latest, now) : TimeSpan.Zero;
                var windowDelay = _sentAt.Count < ceiling
                    ? TimeSpan.Zero : Window - _clock.GetElapsedTime(_sentAt.ElementAt(_sentAt.Count - ceiling), now);
                return intervalDelay > windowDelay ? intervalDelay : windowDelay;
            }
        }

        private ServerRateCounters? ReadServerRateCounters(ScheduledRequest request)
        {
            try
            {
                var query = request.RateQuery?.Invoke() ?? request.QueryIdentity as IXAQueryService;
                return ReadCounters(query, request.TrCode);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[{request.TrCode} TR limit counters] {ex.Message}");
                return null;
            }
        }

        internal static ServerRateCounters? ReadCounters(IXAQueryService? query, string code)
        {
            if (query is null) return null;
            return query is XingProxy proxy && proxy.RateCounters(code) is [var per, var seconds, var used, var limit]
                ? new(per, seconds, used, limit)
                : new(query.GetTRCountPerSec(code), query.GetTRCountBaseSec(code),
                    query.GetTRCountRequest(code), query.GetTRCountLimit(code));
        }

        private (TimeSpan Delay, string Reason) CalculateDelay(string trCode, ServerRateCounters? counters, long now)
        {
            var known = _knownRates.GetValueOrDefault(trCode);
            var delay = counters is { Limit: > 0 } && counters.Requests >= counters.Limit
                ? TimeSpan.FromSeconds(1) : TimeSpan.Zero;
            var serverFull = delay > TimeSpan.Zero;
            var reason = serverFull ? "서버 TR 10분 한도 대기" : "";
            if (!_sentAtByTr.TryGetValue(trCode, out var requests)) return (delay, reason);

            var keep = Window;
            void CheckWindow(int count, TimeSpan duration, string cause)
            {
                if (duration > keep) keep = duration;
                if (count <= 0 || requests.Count < count) return;
                var elapsed = _clock.GetElapsedTime(requests.ElementAt(requests.Count - count), now);
                if (duration - elapsed <= delay) return;
                delay = duration - elapsed;
                if (!serverFull) reason = cause;
            }
            void Apply(ServerRateCounters? rate)
            {
                if (rate is { PerSec: > 0, BaseSec: > 0 })
                    CheckWindow(rate.PerSec, TimeSpan.FromSeconds(rate.BaseSec) + TimeSpan.FromMilliseconds(20), "TR 단기 전송 간격 대기");
                if (rate is { Limit: > 0 }) CheckWindow(rate.Limit, Window, "로컬 TR 10분 한도 대기");
            }
            Apply(counters);
            if (known != counters) Apply(known);
            while (requests.Count > 0 && _clock.GetElapsedTime(requests.Peek(), now) >= keep)
                requests.Dequeue();
            return (delay, reason);
        }

        private void RecordSent(ScheduledRequest request, long sentTimestamp)
        {
            request.SentAt = sentTimestamp;
            Record(request, "sent");
            string trCode=request.TrCode;
            var name=request.Owner?.Purpose.ToString() ?? request.Priority.ToString();
            lock (_stateLock)
            {
                if (trCode is "t1463" or "t1441" or "t1452" or "t1466" or "t8407" or "o3107" or
                    "t1101" or "o3105" or "t8412" or "o3103")
                    _marketReads[trCode] = _marketReads.GetValueOrDefault(trCode) + 1;
                if (!_traffic.TryGetValue(name,out var traffic)) traffic=(0,new());
                if (traffic.Delays.Count>=256) traffic.Delays.Dequeue();
                traffic.Delays.Enqueue(_clock.GetElapsedTime(request.EnqueuedAt,sentTimestamp).TotalMilliseconds);
                _traffic[name]=(traffic.Total+1,traffic.Delays);
            }
            Interlocked.Increment(ref _transmissions);
            lock (_sentAt)
            {
                _lastRateVerified = request.Counters is { Usable: true };
                _lastSentTimestamp = sentTimestamp;
                _sentAt.Enqueue(sentTimestamp);
            }
            lock (_stateLock)
            {
                if (!_sentAtByTr.TryGetValue(trCode, out var requests))
                    _sentAtByTr[trCode] = requests = new Queue<long>();
                requests.Enqueue(sentTimestamp);
            }
        }

        private void NotifyServerRateCounters(string trCode, ServerRateCounters counters)
        {
            try
            {
                ServerRateCountersRead?.Invoke(this, new ServerRateCountersEventArgs(
                    trCode, counters.PerSec, counters.BaseSec, counters.Requests, counters.Limit));
            }
            catch (Exception ex) { Console.WriteLine($"[{trCode} TR limit notification] {ex}"); }
        }

        private static string GetRequestErrorMessage(object queryIdentity, int errorCode)
        {
            if (queryIdentity is not IXAQueryService query) return string.Empty;
            try
            {
                var message = query.GetErrorMessage(errorCode);
                return string.IsNullOrWhiteSpace(message) ? string.Empty : $" · {message}";
            }
            catch { return string.Empty; }
        }

        private void Reject(ScheduledRequest request, string reason)
        {
            Record(request, reason.Contains("시간 초과") ? "timeout" : "rejected");
            try { request.OnRejected?.Invoke(reason); }
            catch (Exception ex) { Console.WriteLine($"[{request.TrCode} request rejected] {ex}"); }
            try { RequestRejected?.Invoke(this, $"{request.TrCode}: {reason}"); }
            catch (Exception ex) { Console.WriteLine($"[{request.TrCode} scheduler notification] {ex}"); }
        }

        private static void NotifyStatus(ScheduledRequest request, string status)
        {
            try { request.OnStatusChanged?.Invoke(status); }
            catch (Exception ex) { Console.WriteLine($"[{request.TrCode} request status] {ex}"); }
        }
    }
}
