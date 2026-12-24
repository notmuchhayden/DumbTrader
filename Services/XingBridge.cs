using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;

namespace DumbTrader.Services;

internal sealed class XingTransportException(string message, Exception? cause = null) : IOException(message, cause);

internal sealed class XingBridge : IDisposable
{
    private readonly Process _worker;
    private readonly Dispatcher _owner;
    private readonly Action _lost;
    private readonly object _send = new();
    private readonly ConcurrentDictionary<int, XingProxy> _objects = [];
    // The caller holds _send until its single reply arrives. A second command
    // must never pass an outstanding request (including an order).
    private sealed class Pending(string line)
    {
        internal readonly string Line = line;
        internal readonly TaskCompletionSource<XingPacket> Reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal long Writing, Written, Received;
    }
    private readonly BlockingCollection<Pending> _outgoing = new(1);
    private volatile Pending? _waiting;
    private readonly ConcurrentQueue<XingPacket> _events = new();
    private int _draining;
    private int _lastId, _closed, _queued;
    internal bool Closed => Volatile.Read(ref _closed) != 0;
    internal static XingBridge? Current { get; private set; }

    internal static XingBridge Start(Dispatcher dispatcher, Action lost) =>
        Current = new(Environment.ProcessPath!, dispatcher, lost);

    internal static IXAQueryService Query() => Current is { } bridge
        ? bridge.Create<IXAQueryService>("query") : new XAQueryService();
    internal static IXARealService Real() => Current is { } bridge
        ? bridge.Create<IXARealService>("real") : new XARealService();
    internal static string? Host(IXASessionService session) => session switch
    {
        XingProxy proxy => proxy.Host,
        XASessionService local => local.ConnectedServer,
        _ => null
    };

    internal XingBridge(string executable, Dispatcher owner, Action lost)
    {
        _owner = owner;
        _lost = lost;
        _worker = Process.Start(new ProcessStartInfo(executable, "--xing-worker")
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true, RedirectStandardOutput = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = new UTF8Encoding(false)
        }) ?? throw new IOException("Xing 프로세스를 시작할 수 없습니다.");
        // A synchronous COM caller can occupy the dispatcher or a pool thread.
        // Neither pipe direction nor reply completion may depend on the pool.
        new Thread(WriteLoop) { IsBackground=true, Name="Xing IPC commands" }.Start();
        new Thread(ReadLoop) { IsBackground=true, Name="Xing IPC replies" }.Start();
        if (Call(0, "ping").GetInt32() != _worker.Id) throw new IOException("Xing 프로세스 확인 실패");
        XingDiagnostics.Write($"worker_ready pid={_worker.Id}");
    }

    internal T Create<T>(string kind) where T : class
    {
        var instance = DispatchProxy.Create<T, XingProxy>();
        var proxy = (XingProxy)(object)instance;
        proxy.Bridge = this;
        proxy.Id = Interlocked.Increment(ref _lastId);
        Call(proxy.Id, kind);
        _objects[proxy.Id] = proxy;
        return instance;
    }

    internal void Release(int id)
    {
        if (!_objects.TryRemove(id, out _) || Closed) return;
        try { Call(id, "release"); }
        catch (Exception) { Fail("release"); }
    }

    internal JsonElement Call(int id, string method, params object?[] args)
    {
        lock (_send)
        {
            if (Closed) throw new XingTransportException("Xing 통신 프로세스의 연결이 끊겼습니다.");
            var started = Stopwatch.GetTimestamp();
            var waiting = new Pending(JsonSerializer.Serialize(new { Id = id, Method = method, Args = args }));
            _waiting = waiting;
            XingPacket response;
            try
            {
                if (Closed || !_outgoing.TryAdd(waiting)) throw new IOException("Xing 명령 전송 불가");
                // A synchronous timed wait is signalled directly by ReadLoop.
                // WaitAsync(token) would add a continuation on the shared pool.
                if (!waiting.Reply.Task.Wait(TimeSpan.FromSeconds(method == "Login" ? 60 : 10)))
                    throw new TimeoutException();
                response = waiting.Reply.Task.GetAwaiter().GetResult();
                if (response.Id != id) throw new InvalidDataException();
            }
            catch (Exception error)
            {
                XingDiagnostics.Write($"ipc_failure id={id} method={method} {Timing(waiting,started)} error={error.GetBaseException().GetType().Name}");
                Fail(error is TimeoutException ? "ipc_timeout" : "ipc_error");
                throw new XingTransportException("Xing 응답이 중단되었습니다. 주문 결과를 확인하세요.", error);
            }
            finally { _waiting = null; }
            var elapsed = Stopwatch.GetElapsedTime(started);
            if (elapsed >= TimeSpan.FromSeconds(2))
                XingDiagnostics.Write($"ipc_slow id={id} method={method} {Timing(waiting,started)}");
            if (response.Kind == "error") throw new InvalidOperationException($"Xing {method} 처리 실패 ({response.Value})");
            return response.Value is JsonElement value ? value : default;
        }
    }

    private string Timing(Pending call, long started)
    {
        var received = Volatile.Read(ref call.Received);
        var written = Volatile.Read(ref call.Written);
        var writing = Volatile.Read(ref call.Writing);
        var phase = received!=0 ? "received" : written!=0 ? "reply" : writing!=0 ? "write" : "queue";
        double At(long stamp) => stamp==0 ? -1 : Stopwatch.GetElapsedTime(started,stamp).TotalMilliseconds;
        return $"phase={phase} elapsed_ms={At(Stopwatch.GetTimestamp()):F0} write_start_ms={At(writing):F0} " +
            $"write_end_ms={At(written):F0} received_ms={At(received):F0} queued={Volatile.Read(ref _queued)}";
    }

    private void WriteLoop()
    {
        try
        {
            foreach (var call in _outgoing.GetConsumingEnumerable())
            {
                if (Closed) break;
                Volatile.Write(ref call.Writing,Stopwatch.GetTimestamp());
                _worker.StandardInput.WriteLine(call.Line);
                Volatile.Write(ref call.Written,Stopwatch.GetTimestamp());
            }
        }
        catch (Exception ex) { Fail("write_" + ex.GetType().Name); }
        finally { try { CloseInput(); } catch { } }
    }

    private void ReadLoop()
    {
        var reason = "eof";
        try
        {
            while (_worker.StandardOutput.ReadLine() is { } line)
            {
                var packet = JsonSerializer.Deserialize<XingPacket>(line)!;
                if (packet.Kind is "reply" or "error")
                {
                    var waiting = _waiting;
                    if (waiting==null) { reason = "unexpected_reply"; break; }
                    Volatile.Write(ref waiting.Received,Stopwatch.GetTimestamp());
                    if (!waiting.Reply.TrySetResult(packet)) { reason = "unexpected_reply"; break; }
                    continue;
                }
                // Losing a trade/fill silently would leave the strategy with inconsistent state.
                if (Interlocked.Increment(ref _queued) > 8192) { reason = "event_overflow"; break; }
                _events.Enqueue(packet);
                ScheduleDrain();
            }
        }
        catch (Exception ex) { reason = "pipe_" + ex.GetType().Name; }
        finally { Fail(reason); }
    }

    // Keep at most one dispatcher operation outstanding during a burst. All
    // events, including fills and disconnects, retain their original FIFO order.
    private void ScheduleDrain()
    {
        if (Interlocked.CompareExchange(ref _draining,1,0)==0)
            _owner.BeginInvoke(DispatcherPriority.Normal,new Action(Drain));
    }

    private void Drain()
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            for (var i=0; i<32 && _events.TryDequeue(out var packet); i++)
            {
                Interlocked.Decrement(ref _queued);
                if (!Closed && _objects.TryGetValue(packet.Id,out var proxy)) proxy.Notify(packet);
                if (Stopwatch.GetElapsedTime(started).TotalMilliseconds>=4) break;
            }
        }
        finally
        {
            Volatile.Write(ref _draining,0);
            if (!_events.IsEmpty) ScheduleDrain();
        }
    }

    private void Fail(string reason)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        _waiting?.Reply.TrySetException(new IOException("Xing worker disconnected"));
        try
        {
            var exit = _worker.HasExited ? $"0x{_worker.ExitCode:X8}" : "pipe_closed";
            XingDiagnostics.Write($"worker_lost pid={_worker.Id} exit={exit} reason={reason} queued={Volatile.Read(ref _queued)}");
        }
        catch (Exception) { XingDiagnostics.Write("worker_lost"); }
        StopWorker();
        _owner.BeginInvoke(DispatcherPriority.Send, new Action(() =>
        {
            try
            {
                foreach (var proxy in _objects.Values.Where(p => p is IXASessionService))
                    proxy.Notify(new(proxy.Id, "Disconnect"));
            }
            finally { _lost(); }
        }));
    }

    internal void CloseInput() => _worker.StandardInput.Close();

    private void StopWorker()
    {
        // Only the writer closes stdin. Closing a synchronously blocked write
        // here could prevent the timeout path from terminating a stuck worker.
        _outgoing.CompleteAdding();
        try { if (!_worker.WaitForExit(1000)) _worker.Kill(); } catch { }
        _worker.Dispose();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0)
        {
            _waiting?.Reply.TrySetException(new ObjectDisposedException(nameof(XingBridge)));
            StopWorker();
        }
        _objects.Clear();
    }
}

// Event registration stays on the client. Native objects and their callbacks stay on one worker STA.
internal class XingProxy : DispatchProxy, IDisposable
{
    internal XingBridge Bridge = null!;
    internal int Id;
    private volatile string? _connectingHost;
    internal volatile string? Host;
    private readonly Dictionary<string, Delegate?> _events = [];
    private readonly Dictionary<string, int> _indices = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string, string), (int First, string[] Data)> _columns = [];
    private string[] _tick = [];
    private bool _disposed;

    internal int[] RateCounters(string code)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Bridge.Call(Id, "rate", code).Deserialize<int[]>()!;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        var name = targetMethod!.Name;
        args ??= [];
        if (args is [Delegate handler] && name.EndsWith("EventHandler", StringComparison.Ordinal))
        {
            var add = name.StartsWith("Add", StringComparison.Ordinal);
            var key = name[(add ? 3 : 6)..^12];
            lock (_events)
            {
                _events.TryGetValue(key, out var old);
                _events[key] = add ? Delegate.Combine(old, handler) : Delegate.Remove(old, handler);
            }
            return null;
        }
        if (Bridge.Closed)
        {
            if (name is "get_IsConnected" or "Connect" or "Login" or "Logout") return false;
            if (name == "GetLastError") return -1;
            if (name == "GetErrorMessage") return "Xing 연결 종료";
            if (targetMethod.ReturnType == typeof(void)) return null;
        }
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (name == "GetFieldData" && args is [string block, string field])
            return _indices.TryGetValue(field, out var index) && index < _tick.Length ? _tick[index] : "";
        if (name == "GetFieldData" && args is [string source, string column, int row])
        {
            var key = (source, column);
            if (!_columns.TryGetValue(key, out var cached) || row < cached.First || row >= cached.First + cached.Data.Length)
                _columns[key] = cached = (row, Bridge.Call(Id, "column", source, column, row).Deserialize<string[]>()!);
            return cached.Data[row - cached.First];
        }
        if (name is "Request" or "Decompress" or "ClearBlockdata") _columns.Clear();
        if (name is "Connect" or "Disconnect" or "Logout") Host = null;
        var response = Bridge.Call(Id, name, args);
        if (targetMethod.ReturnType == typeof(void)) return null;
        var value = response.ValueKind == JsonValueKind.Undefined ? null : response.Deserialize(targetMethod.ReturnType);
        if (name == "Connect") _connectingHost = value is true ? (string)args[0]! : null;
        if (name == "LoadFromResFile" && value is true && this is IXARealService)
        {
            _indices.Clear();
            var fields = XingWorker.RealFields((string)args[0]!);
            for (var i = 0; i < fields.Length; i++) _indices[fields[i]] = i;
        }
        return value;
    }

    internal void Notify(XingPacket packet)
    {
        if (_disposed) return;
        if (packet.Kind is "Disconnect" or "Logout") Host = null;
        if (packet.Kind == "Login" && packet.Value is JsonElement result)
            Host = result[0].GetString() == "0000" ? _connectingHost : null;
        Delegate? handlers;
        lock (_events) _events.TryGetValue(packet.Kind, out handlers);
        if (handlers == null) return;
        var value = packet.Value is JsonElement json ? json : default;
        object?[] args = packet.Kind switch
        {
            "Login" => [value[0].GetString(), value[1].GetString()],
            "ReceiveMessage" => [value[0].GetBoolean(), value[1].GetString(), value[2].GetString()],
            "ReceiveRealData" or "ReceiveData" => [value.GetString()],
            _ => []
        };
        _tick = packet.Fields ?? [];
        foreach (var callback in handlers.GetInvocationList())
        {
            try { callback.DynamicInvoke(args); }
            catch (Exception e) { XingDiagnostics.Write($"callback_error {packet.Kind} {e.GetBaseException().GetType().Name}"); }
        }
    }

    public void Dispose()
    {
        _disposed = true;
        Bridge.Release(Id);
    }
}
