using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using XA_DATASETLib;

namespace DumbTrader.Services;

public sealed class XingQueryExecutor : IDisposable
{
    private readonly XingTrQuerySchedulerService _scheduler;
    private readonly IXASessionService _session;
    private readonly LoggingService _log;
    private readonly Dispatcher _owner;
    private readonly Func<IXAQueryService> _createQuery;
    private readonly object _sessionLock = new();
    private CancellationTokenSource _sessionLifetime = new();
    private readonly Dictionary<(long Session, string Code, string Input), SharedRead> _shared = [];
    private long _epoch;
    private bool _connected;
    private bool _disposed;

    internal long ConnectionGeneration => _scheduler.Guard?.Generation ?? 0;
    internal XingTrafficLog? TrafficLog => _scheduler.TrafficLog;
    internal bool HasSession { get { lock (_sessionLock) return _connected && !_disposed; } }
    internal long? SessionEpoch { get { lock (_sessionLock) return _connected && !_disposed ? _epoch : null; } }

    public XingQueryExecutor(XingTrQuerySchedulerService scheduler, IXASessionService session, LoggingService log)
        : this(scheduler, session, log, Application.Current.Dispatcher, () => XingBridge.Query()) { }

    internal XingQueryExecutor(XingTrQuerySchedulerService scheduler, IXASessionService session, LoggingService log,
        Dispatcher owner, Func<IXAQueryService> createQuery)
    {
        _scheduler = scheduler;
        _session = session;
        _log = log;
        _owner = owner;
        _createQuery = createQuery;
        _connected = session.IsConnected;
        _scheduler.Guard?.Session(_connected);
        session.AddLoginEventHandler(OnLogin);
        session.AddLogoutEventHandler(OnDisconnected);
        session.AddDisconnectEventHandler(OnDisconnected);
        ConfigureRates(_connected);
    }

    private void OnLogin(string code, string _) => ChangeSession(code == "0000");
    private void OnDisconnected() => ChangeSession(false);

    private sealed class SharedRead(CancellationTokenSource cancellation, Task completion, Func<XingTrResponse?> result)
    {
        internal CancellationTokenSource Cancellation { get; } = cancellation;
        internal Task Completion { get; } = completion;
        internal Func<XingTrResponse?> Result { get; } = result;
        internal int Consumers { get; set; }
        internal Guid GroupId { get; } = Guid.NewGuid();
    }

    internal bool TryReadResource(string code, Action<IXAQueryService> prepare, Action<XingTrResponse> consume,
        CancellationToken token = default, Action<string>? onError = null, Action<string>? onStatus = null,
        XingRequestPriority priority = XingRequestPriority.Interactive, string? decompress = null, string? sharedInput = null)
    {
        if (sharedInput is null)
            return TryRead(code, (query, _) => prepare(query), query => new XingTrResponse(code, query, decompress),
                result => { consume(result); return false; }, token, onError, onStatus, priority);
        if (token.IsCancellationRequested) return false;

        SharedRead read;
        (long Session, string Code, string Input) key;
        lock (_sessionLock)
        {
            key = (_epoch, code, sharedInput);
            if (!_connected || _disposed) return false;
            if (!_shared.TryGetValue(key, out var previous) || previous.Completion.IsCompleted)
            {
                var stop = new CancellationTokenSource();
                XingTrResponse? answer = null;
                if (!TryStart(code, (query, _) => prepare(query), query => new XingTrResponse(code, query, decompress),
                        result => { answer = result; return false; }, stop.Token, onStatus, priority, false,
                        TimeSpan.FromMinutes(1), consumeOnOwner: false, out var completion))
                {
                    stop.Dispose();
                    return false;
                }
                _shared[key] = read = new(stop, completion, () => answer);
            }
            else
            {
                read = previous;
                if (code is "t8410" or "o3108") TrafficLog?.Chart(code, "screen_join", read.GroupId);
            }
            read.Consumers++;
        }
        _ = ObserveAsync(DeliverSharedAsync(key, read, consume, token), token, onError);
        return true;
    }

    private async Task DeliverSharedAsync((long Session, string Code, string Input) key, SharedRead read,
        Action<XingTrResponse> consume, CancellationToken token)
    {
        try
        {
            await read.Completion.WaitAsync(token).ConfigureAwait(false);
            await OnOwnerAsync(() =>
            {
                token.ThrowIfCancellationRequested();
                lock (_sessionLock)
                    if (_epoch != key.Session || _disposed) throw new XingQueryException("broker_offline", "조회 중 Xing 세션이 변경되었습니다.");
                consume(read.Result()!);
                return true;
            }).ConfigureAwait(false);
        }
        finally
        {
            bool empty;
            lock (_sessionLock)
            {
                empty = --read.Consumers == 0;
                if (empty && _shared.TryGetValue(key, out var current) && ReferenceEquals(current, read)) _shared.Remove(key);
            }
            if (empty)
            {
                if (!read.Completion.IsCompleted) read.Cancellation.Cancel();
                read.Cancellation.Dispose();
            }
        }
    }

    private void ChangeSession(bool connected)
    {
        CancellationTokenSource previous;
        lock (_sessionLock)
        {
            if (_disposed) return;
            previous = _sessionLifetime;
            _sessionLifetime = new();
            _connected = connected;
            _scheduler.Guard?.Session(connected);
            _epoch++;
            ConfigureRates(connected);
        }
        previous.Cancel();
        previous.Dispose();
    }

    private void ConfigureRates(bool connected)
    {
        if (_scheduler.Guard == null) return;
        var host = connected ? XingBridge.Host(_session) : null;
        _scheduler.BeginSession(XingTrQuerySchedulerService.SelectMode(host,
            Environment.GetEnvironmentVariable("DUMBTRADER_TR_MODE") ??
            Environment.GetEnvironmentVariable("DUMBTRADER_DEMO_TR_MODE")));
        if (host != null) _ = PrimeRatesAsync(ConnectionGeneration, _sessionLifetime.Token);
    }

    private async Task PrimeRatesAsync(long generation, CancellationToken token)
    {
        try
        {
            var codes = await Task.Run(() =>
            {
                using var file = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Res", XingTrInventory.FileName));
                using var doc = System.Text.Json.JsonDocument.Parse(file);
                return doc.RootElement.EnumerateArray().Where(r => r.GetProperty("Kind").GetString() == "Func")
                    .Select(r => r.GetProperty("Code").GetString()!).ToArray();
            }, token).ConfigureAwait(false);
            await _owner.InvokeAsync(async () =>
            {
                token.ThrowIfCancellationRequested();
                var query = _createQuery();
                using var lease = query as IDisposable;
                var valid = 0;
                foreach (var code in codes)
                {
                    // Yield to normal order, response and UI work between worker IPC calls.
                    await Dispatcher.Yield(DispatcherPriority.Background);
                    token.ThrowIfCancellationRequested();
                    if (ConnectionGeneration != generation) return;
                    try
                    {
                        var rate = XingTrQuerySchedulerService.ReadCounters(query, code);
                        _scheduler.PrimeRate(code, rate, generation);
                        if (rate is { HasPolicy: true }) valid++;
                    }
                    catch (System.Runtime.InteropServices.COMException) { }
                }
                _log.Log($"Xing TR 한도 확인 {valid}/{codes.Length}종 · {_scheduler.CapacityText}");
            }, DispatcherPriority.Background, token).Task.Unwrap().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { System.Diagnostics.Trace.TraceWarning($"Xing TR 한도 사전 조회 중단 {ex.GetType().Name}"); }
    }

    internal bool TryRead<T>(string code, Action<IXAQueryService, int> prepare,
        Func<IXAQueryService, T> copy, Func<T, bool> consume, CancellationToken token = default,
        Action<string>? onError = null, Action<string>? onStatus = null,
        XingRequestPriority priority = XingRequestPriority.Interactive, bool paged = false, TimeSpan? lifetime = null)
    {
        if (!TryStart(code, prepare, copy, consume, token, onStatus, priority, paged,
                lifetime ?? TimeSpan.FromMinutes(paged ? 5 : 1), consumeOnOwner: true, out var completion)) return false;
        _ = ObserveAsync(completion, token, onError);
        return true;
    }

    internal Task ReadAsync<T>(string code, Action<IXAQueryService, int> prepare,
        Func<IXAQueryService, T> copy, Func<T, bool> consume, CancellationToken token,
        XingRequestPriority priority, bool paged, TimeSpan lifetime, Action<string>? onStatus = null,
        Func<CancellationToken, Task<bool>>? beforeNextPage = null)
    {
        if (token.IsCancellationRequested) return Task.FromCanceled(token);
        if (TryStart(code, prepare, copy, consume, token, onStatus, priority, paged, lifetime,
                consumeOnOwner: false, out var completion, beforeNextPage))
            return completion;
        if (_scheduler.Guard is { } guard && !guard.Allow(guard.Generation, false))
            return Task.FromException(new XingQueryException("connection_paused", guard.Status));
        lock (_sessionLock)
            return Task.FromException(_connected
                ? new XingQueryException("busy", $"{code} 조회를 등록할 수 없습니다.")
                : new XingQueryException("broker_offline", "Xing에 로그인한 뒤 조회하세요."));
    }

    private bool TryStart<T>(string code, Action<IXAQueryService, int> prepare, Func<IXAQueryService, T> copy,
        Func<T, bool> consume, CancellationToken token, Action<string>? onStatus, XingRequestPriority priority,
        bool paged, TimeSpan lifetime, bool consumeOnOwner, out Task completion,
        Func<CancellationToken, Task<bool>>? beforeNextPage = null)
    {
        completion = Task.CompletedTask;
        if (token.IsCancellationRequested || code.Length == 0 || !code.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            return false;

        CancellationTokenSource deadline;
        CancellationToken sessionToken;
        lock (_sessionLock)
        {
            if (_disposed || !_connected) return false;
            sessionToken = _sessionLifetime.Token;
            deadline = CancellationTokenSource.CreateLinkedTokenSource(token, sessionToken);
        }
        deadline.CancelAfter(lifetime);

        var operation = new ReadOperation<T>(this, code, prepare, copy, priority, onStatus, paged, deadline.Token);
        if (!operation.TryQueue(0, out var first))
        {
            deadline.Dispose();
            return false;
        }
        completion = RunAsync(operation, first, consume, deadline, token, sessionToken, consumeOnOwner, beforeNextPage);
        return true;
    }

    private async Task RunAsync<T>(ReadOperation<T> operation, Task<T> page, Func<T, bool> consume,
        CancellationTokenSource deadline, CancellationToken caller, CancellationToken session, bool consumeOnOwner,
        Func<CancellationToken, Task<bool>>? beforeNextPage)
    {
        using (deadline)
        {
            try
            {
                for (var index = 0; ; index++)
                {
                    var result = await page.WaitAsync(deadline.Token).ConfigureAwait(false);
                    bool Consume()
                    {
                        deadline.Token.ThrowIfCancellationRequested();
                        return consume(result);
                    }
                    var next = consumeOnOwner ? await OnOwnerAsync(Consume).ConfigureAwait(false) : Consume();
                    if (next && beforeNextPage is not null)
                        next = await beforeNextPage(deadline.Token).ConfigureAwait(false);
                    deadline.Token.ThrowIfCancellationRequested();
                    if (!next) return;
                    if (!operation.Paged || !operation.TryQueue(index + 1, out page))
                        throw new XingQueryException("busy", $"{operation.Code} 다음 페이지를 등록할 수 없습니다.");
                }
            }
            catch (OperationCanceledException ex)
            {
                var offline = session.IsCancellationRequested;
                var timing = operation.Interruption();
                if (caller.IsCancellationRequested)
                    throw new OperationCanceledException($"Xing 조회 중단 · {timing}", ex, caller);
                throw new XingQueryException(offline ? "broker_offline" : "timeout",
                    (offline ? "조회 중 Xing 세션이 변경되었습니다." : "Xing 조회 기한이 만료되었습니다.") + " · " + timing);
            }
            finally
            {
                await OnOwnerAsync(() => { operation.Close(); return true; }).ConfigureAwait(false);
            }
        }
    }

    private async Task ObserveAsync(Task completion, CancellationToken token, Action<string>? onError)
    {
        try { await completion.ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            await OnOwnerAsync(() =>
            {
                if (onError is null) _log.Log($"Xing 조회 실패 ({error.GetType().Name})");
                else onError(error is XingQueryException ? error.Message : "Xing 조회 결과를 처리하지 못했습니다.");
                return true;
            }).ConfigureAwait(false);
        }
    }

    private Task<T> OnOwnerAsync<T>(Func<T> action) => _owner.InvokeAsync(action, DispatcherPriority.Normal).Task;

    public void Dispose()
    {
        lock (_sessionLock)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _session.RemoveLoginEventHandler(OnLogin);
        _session.RemoveLogoutEventHandler(OnDisconnected);
        _session.RemoveDisconnectEventHandler(OnDisconnected);
        _sessionLifetime.Cancel();
        _sessionLifetime.Dispose();
    }

    private sealed class ReadOperation<T>(XingQueryExecutor owner, string code,
        Action<IXAQueryService, int> prepare, Func<IXAQueryService, T> copy, XingRequestPriority priority,
        Action<string>? status, bool paged, CancellationToken token)
    {
        private readonly Guid _id = MarketRequestTrace.Current?.Id ?? Guid.NewGuid();
        private IXAQueryService? _query;
        private Page? _active;

        private sealed class Page(int index)
        {
            public int Index { get; } = index;
            public TaskCompletionSource<T> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public long Queued { get; } = Stopwatch.GetTimestamp();
            public long Sent;
            public long Received;
            public volatile string Status = "등록 중";
            public volatile string? WaitReason;
            public bool Armed { get; set; }
            public _IXAQueryEvents_ReceiveDataEventHandler? Data { get; set; }
            public _IXAQueryEvents_ReceiveMessageEventHandler? Message { get; set; }
        }

        internal string Code { get; } = code;
        internal bool Paged { get; } = paged;
        private volatile Page? _latest;

        internal string Interruption()
        {
            var page = _latest!;
            var detail = Timing(page);
            owner._log.Log($"Xing TR 중단 · {detail}");
            return detail;
        }

        private string Timing(Page page)
        {
            var sent = Interlocked.Read(ref page.Sent);
            var received = Interlocked.Read(ref page.Received);
            var now = Stopwatch.GetTimestamp();
            var wait = Stopwatch.GetElapsedTime(page.Queued, sent == 0 ? now : sent).TotalMilliseconds;
            var phase = sent == 0 ? "미전송" : received == 0 ? "전송 후 응답 대기" : "응답 수신 후 처리";
            var response = sent == 0 ? "해당 없음" :
                $"{Stopwatch.GetElapsedTime(sent, received == 0 ? now : received).TotalMilliseconds:F0}ms";
            return $"{Code} {_id:N} {priority} page={page.Index + 1} · {phase} · 대기 {wait:F0}ms · 응답 {response} · 마지막 상태 {page.Status} · {owner._scheduler.ResearchCapacity(Code)}";
        }

        internal bool TryQueue(int index, out Task<T> result)
        {
            var page = new Page(index);
            _latest = page;
            result = page.Result.Task;
            return owner._scheduler.Enqueue(Code, page, send: null,
                onRejected: reason =>
                {
                    var category = reason.Contains("시간 초과", StringComparison.Ordinal) ? "timeout"
                        : reason.Contains("쿼터 초과", StringComparison.Ordinal) ? "rate_limited" : "broker_error";
                    if (page.Result.TrySetException(new XingQueryException(category, $"{Code} 조회 실패 ({category}) · {Timing(page)}")))
                        Log(page, category);
                }, cancellationToken: token, onStatusChanged: text =>
                {
                    if (text.EndsWith("대기", StringComparison.Ordinal) || text.EndsWith("확보", StringComparison.Ordinal))
                        page.WaitReason = text;
                    page.Status = text;
                    status?.Invoke(text);
                }, priority: priority,
                rateQuery: GetQuery, sequence: Paged ? this : null, prepareAndSend: markSent => Send(page, markSent));
        }

        private IXAQueryService? GetQuery()
        {
            if (token.IsCancellationRequested) return null;
            if (_query is not null) return _query;
            var query = owner._createQuery();
            try
            {
                if (!query.LoadFromResFile(XingTrResource.ResourcePath(Code)))
                    throw new XingQueryException("resource_error", $"{Code} 조회 리소스를 로드하지 못했습니다.");
                return _query = query;
            }
            catch
            {
                (query as IDisposable)?.Dispose();
                throw;
            }
        }

        private int Send(Page page, Action markSent)
        {
            token.ThrowIfCancellationRequested();
            // Keep all XAQuery access, including detaching a previous page, on the COM owner.
            DetachActive();
            _active = page;
            try
            {
                var query = GetQuery()!;
                if (!owner._session.IsConnected) throw new XingQueryException("broker_offline", "Xing 연결이 끊어졌습니다.");
                prepare(query, page.Index);
                page.Data = trCode => OnData(page, trCode, query);
                page.Message = (systemError, messageCode, _) =>
                {
                    if (page.Armed && ReferenceEquals(_active, page)
                        && (systemError || messageCode.StartsWith("-", StringComparison.Ordinal)))
                    {
                        page.Armed = false;
                        owner._scheduler.Fail(Code, page, "서버가 조회를 거부했습니다.");
                    }
                };
                query.AddReceiveDataEventHandler(page.Data);
                query.AddReceiveMessageEventHandler(page.Message);
                token.ThrowIfCancellationRequested();
                markSent();
                page.Armed = true;
                Interlocked.Exchange(ref page.Sent, Stopwatch.GetTimestamp());
                return query.Request(page.Index != 0);
            }
            catch (Exception error)
            {
                page.Armed = false;
                if (page.Result.TrySetException(AsQueryError(error, "prepare_error")))
                    Log(page, error is XingQueryException { Code: "budget_exhausted" } ? "budget_exhausted" : "prepare_error", error);
                // Leave completion of the occupied scheduler slot to the scheduler's send-failure path.
                return -1;
            }
        }

        private void OnData(Page page, string trCode, IXAQueryService query)
        {
            if (!page.Armed || !ReferenceEquals(_active, page) || token.IsCancellationRequested
                || !string.Equals(Code, trCode, StringComparison.OrdinalIgnoreCase)) return;
            Interlocked.Exchange(ref page.Received, Stopwatch.GetTimestamp());
            page.Armed = false;
            try
            {
                var data = copy(query);
                if (page.Result.TrySetResult(data)) Log(page, "received");
            }
            catch (Exception error)
            {
                if (page.Result.TrySetException(AsQueryError(error, "response_error"))) Log(page, "response_error", error);
            }
            finally { owner._scheduler.Complete(Code, page, page.Result.Task.IsFaulted ? "response_error" : "completed"); }
        }

        private Exception AsQueryError(Exception error, string category) =>
            error is XingQueryException or MarketReadException or OperationCanceledException ? error
            : new XingQueryException(category, $"{Code} 조회를 처리하지 못했습니다.", error);

        private void Log(Page page, string result, Exception? error = null)
        {
            var now = Stopwatch.GetTimestamp();
            var wait = Stopwatch.GetElapsedTime(page.Queued, page.Sent == 0 ? now : page.Sent).TotalMilliseconds;
            var elapsed = page.Sent == 0 ? 0 : Stopwatch.GetElapsedTime(page.Sent, now).TotalMilliseconds;
            var detail = error is null ? "" : $" ({error.GetType().Name}: {error.Message})";
            var cause = page.WaitReason is { } reason ? $" · 대기 사유 {reason}" : "";
            owner._log.Log($"Xing TR {Code} {_id:N} {priority} page={page.Index + 1} wait={wait:0}ms response={elapsed:0}ms {result}{detail}{cause}");
        }

        private void DetachActive()
        {
            if (_active is not { } page) return;
            _active = null;
            page.Armed = false;
            if (page.Data is not null) _query?.RemoveReceiveDataEventHandler(page.Data);
            if (page.Message is not null) _query?.RemoveReceiveMessageEventHandler(page.Message);
        }

        internal void Close()
        {
            var page = _active;
            try { DetachActive(); }
            finally
            {
                if (page is not null) owner._scheduler.Complete(Code, page);
                if (Paged) owner._scheduler.ReleaseSequence(Code, this);
                (_query as IDisposable)?.Dispose();
                _query = null;
            }
        }
    }
}

internal sealed class XingQueryException(string code, string message, Exception? inner = null) : Exception(message, inner)
{
    internal string Code { get; } = code;
}
