using System.Runtime.CompilerServices;
using System.Windows.Threading;

namespace DumbTrader.Services
{
    public enum XingRequestPriority { Order, AnalysisQuote, Interactive, Background, Research }

    /// <summary>주식·해외선물의 일반 TR 전송을 앱 전체 예산으로 제한한다.</summary>
    public sealed class XingTrQuerySchedulerService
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

        private sealed record ServerRateCounters(int PerSec, int BaseSec, int Requests, int Limit);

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
            public bool IsOrder => TrCode.StartsWith("CSPAT", StringComparison.OrdinalIgnoreCase)
                || TrCode.StartsWith("CIDBT", StringComparison.OrdinalIgnoreCase);
            public long? SentAt { get; set; }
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
        }

        // Leave a small margin over the server's one-request-per-second boundary to avoid edge timing rejections.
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
        internal XingTrafficLog? TrafficLog { get; init; }
        private void Record(ScheduledRequest request, string outcome)
        {
            if (TrafficLog is not { } log) return;
            var now = _clock.GetTimestamp();
            log.Write(request.Id, request.TrCode, request.Priority, outcome,
                _clock.GetElapsedTime(request.EnqueuedAt, request.SentAt ?? now).TotalMilliseconds,
                request.SentAt is { } sent ? _clock.GetElapsedTime(sent, now).TotalMilliseconds : null,
                PendingCount, request.LastStatus);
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
                $"대기열 {Waiting}건 · 조사 가능 잔여 {Remaining}회 · 전역 제한 대기 {Earliest.TotalSeconds:F1}초";
        }

        internal string CapacityText
        {
            get
            {
                var waiting = PendingCount;
                lock (_sentAt)
                {
                    var delay = GetGlobalDelay(_clock.GetTimestamp());
                    var remaining = WindowLimit - _sentAt.Count;
                    var regular = Math.Max(0,remaining - ProtectedTransmissions);
                    return $"최근 10분 TR {_sentAt.Count}/{WindowLimit}회 · 전체 잔여 {remaining}회 · 일반 조회 가능 {regular}회 · 대기 {waiting}건" +
                        (delay > TimeSpan.Zero ? $" · 다음 전송까지 {delay.TotalSeconds:F1}초" : "");
                }
            }
        }

        internal Capacity ResearchCapacity()
        {
            var waiting = PendingCount;
            lock (_sentAt)
            {
                var now = _clock.GetTimestamp();
                var limit = WindowLimit - ProtectedTransmissions;
                var delay = GetGlobalDelay(now, limit);
                return new(waiting, Math.Max(0, limit - _sentAt.Count), delay > TimeSpan.Zero ? delay : TimeSpan.Zero);
            }
        }

        internal TimeSpan QuoteBudget()
        {
            var capacity = ResearchCapacity();
            int ahead;
            lock (_stateLock) ahead = _queue.Count(r => r.Priority is XingRequestPriority.Order or XingRequestPriority.AnalysisQuote);
            return EstimateQuoteBudget(capacity.Earliest, ahead);
        }

        internal static TimeSpan EstimateQuoteBudget(TimeSpan delay, int ahead) =>
            TimeSpan.FromSeconds(Math.Clamp(Math.Ceiling((delay + MinimumInterval * ahead).TotalSeconds + 2), 3, 7));

        internal bool CanQueueResearch(TimeSpan budget, out string reason, bool quote = false)
        {
            var capacity = ResearchCapacity();
            // Estimate only. The actual scheduler still enforces every per-TR and order reserve limit.
            var ahead = capacity.Waiting;
            if (quote)
                lock (_stateLock) ahead = _queue.Count(r => r.Priority is XingRequestPriority.Order or XingRequestPriority.AnalysisQuote);
            var allowed = capacity.Remaining > ahead && capacity.Earliest + MinimumInterval * ahead < budget;
            reason = allowed ? "" : $"혼잡으로 추가 TR 보류 · {capacity} · 조회 기한 {budget.TotalSeconds:F0}초";
            return allowed;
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
                if (_queue.Count >= (priority == XingRequestPriority.Order ? PendingLimit : PendingLimit - OrderReserve)
                    || priority == XingRequestPriority.Research && _queue.Count(row => row.Priority == priority) >= ResearchPendingLimit)
                {
                    Interlocked.Increment(ref _refused);
                    Record(request, "refused");
                    return false;
                }
                request.WakeOnCancel = cancellationToken.Register(() => { Record(request, "cancelled_before_send"); Wake(); });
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
            var globalDelay = GetGlobalDelay(now);
            var researchDelay = GetGlobalDelay(now, WindowLimit - ProtectedTransmissions);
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
                if (IsInFlight(request))
                {
                    NotifyWaiting(request, "같은 TR 응답 대기");
                    continue;
                }
                if (globalDelay > TimeSpan.Zero)
                {
                    wait = globalDelay;
                    NotifyWaiting(request, "호출 한도 대기");
                    continue;
                }
                if (request.Priority != XingRequestPriority.Order && researchDelay > TimeSpan.Zero)
                {
                    if (wait == Timeout.InfiniteTimeSpan || researchDelay < wait) wait = researchDelay;
                    NotifyWaiting(request, "주문·위험 관리용 전송 여력 확보");
                    continue;
                }
                if (limitedCodes.Contains(request.TrCode))
                {
                    NotifyWaiting(request, "서버 TR 한도 대기");
                    continue;
                }

                var counters = InvokeOnOwnerContext(() => ReadServerRateCounters(request));
                var delay = GetTrRateDelay(request.TrCode, counters, now);
                if (counters is { Limit: > 0 } limit && limit.Requests >= limit.Limit && delay < TimeSpan.FromSeconds(1))
                    delay = TimeSpan.FromSeconds(1);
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
                NotifyWaiting(request, "서버 TR 한도 대기");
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

        private bool IsInFlight(ScheduledRequest request)
        {
            lock (_stateLock)
                return _inFlight.ContainsKey(request.TrCode)
                    || _sequences.TryGetValue(request.TrCode, out var owner) && !ReferenceEquals(owner, request.Sequence);
        }

        private bool IsRetired(object queryIdentity)
        {
            lock (_stateLock) return _retiredQueries.TryGetValue(queryIdentity, out _);
        }

        private TimeSpan GetGlobalDelay(long now, int ceiling = WindowLimit)
        {
            lock (_sentAt)
            {
                while (_sentAt.Count > 0 && _clock.GetElapsedTime(_sentAt.Peek(), now) >= Window)
                    _sentAt.Dequeue();
                var intervalDelay = _lastSentTimestamp is { } latest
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
                if (query is null) return null;
                var counters = new ServerRateCounters(
                    query.GetTRCountPerSec(request.TrCode),
                    query.GetTRCountBaseSec(request.TrCode),
                    query.GetTRCountRequest(request.TrCode),
                    query.GetTRCountLimit(request.TrCode));
                return counters.PerSec >= 0 || counters.BaseSec >= 0
                    || counters.Requests >= 0 || counters.Limit >= 0 ? counters : null;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[{request.TrCode} TR limit counters] {ex.Message}");
                return null;
            }
        }

        private TimeSpan GetTrRateDelay(string trCode, ServerRateCounters? counters, long now)
        {
            if (counters is not { PerSec: > 0, BaseSec: > 0 }) return TimeSpan.Zero;
            lock (_stateLock)
            {
                if (!_sentAtByTr.TryGetValue(trCode, out var requests)) return TimeSpan.Zero;
                var interval = TimeSpan.FromSeconds(counters.BaseSec);
                while (requests.Count > 0 && _clock.GetElapsedTime(requests.Peek(), now) >= interval)
                    requests.Dequeue();
                return requests.Count < counters.PerSec
                    ? TimeSpan.Zero
                    : interval - _clock.GetElapsedTime(requests.Peek(), now);
            }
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
