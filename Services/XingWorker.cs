using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;

namespace DumbTrader.Services;

// One inherited pipe pair per desktop instance. No network listener or secrets in process arguments.
internal sealed record XingCall(int Id, string Method, JsonElement[] Args);
internal sealed record XingPacket(int Id, string Kind, object? Value = null, string[]? Fields = null);

internal sealed class XingWorker(Dispatcher owner, StreamWriter output)
{
    private sealed class Handle(object target, Type contract)
    {
        internal readonly object Target = target;
        internal readonly Type Contract = contract;
        internal string[] Fields = [];
        internal Action? Detach;
        internal bool Pending, Retired, Subscribed;
    }

    private readonly Dictionary<int, Handle> _handles = [];
    private int _retained;
    private bool _loggedIn;

    internal static void Start(Dispatcher dispatcher)
    {
        var encoding = new UTF8Encoding(false);
        var input = new StreamReader(Console.OpenStandardInput(), encoding);
        var output = new StreamWriter(Console.OpenStandardOutput(), encoding) { AutoFlush = true };
        Console.SetOut(TextWriter.Null);
        var worker = new XingWorker(dispatcher, output);
        var reader = new Thread(() =>
        {
            try
            {
                while (input.ReadLine() is { } line)
                {
                    var command = JsonSerializer.Deserialize<XingCall>(line)!;
                    var queued = Stopwatch.GetTimestamp();
                    dispatcher.Invoke(() => worker.Execute(command,queued),DispatcherPriority.Normal);
                }
            }
            catch (Exception ex) { XingDiagnostics.Write($"worker_pipe_closed {ex.GetType().Name}"); }
            finally { Environment.Exit(0); } // Parent closed the pipe. Do not release pending COM calls in-process.
        }) { IsBackground=true, Name="Xing IPC commands" };
        reader.Start();
    }

    private void Emit(XingPacket packet) => output.WriteLine(JsonSerializer.Serialize(packet));

    private void Execute(XingCall call,long queued)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            var result = Invoke(call);
            Emit(new(call.Id, "reply", result));
        }
        catch (Exception error)
        {
            Emit(new(call.Id, "error", error.GetBaseException().GetType().Name));
        }
        finally
        {
            if (Stopwatch.GetElapsedTime(queued).TotalSeconds>=1)
                XingDiagnostics.Write($"worker_slow id={call.Id} method={call.Method} queue_ms={Stopwatch.GetElapsedTime(queued,started).TotalMilliseconds:F0} execution_reply_ms={Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0}");
        }
    }

    private object? Invoke(XingCall call)
    {
        var id = call.Id;
        switch (call.Method)
        {
            case "ping": return Environment.ProcessId;
            case "session":
                var session = new XASessionService();
                session.AddLoginEventHandler((code, message) =>
                {
                    _loggedIn = code == "0000";
                    Emit(new(id, "Login", new[] { code, message }));
                });
                session.AddLogoutEventHandler(() => { _loggedIn = false; Emit(new(id, "Logout")); });
                session.AddDisconnectEventHandler(() => { _loggedIn = false; Emit(new(id, "Disconnect")); });
                _handles.Add(id, new(session, typeof(IXASessionService)));
                return null;
            case "real":
                var feed = new XARealService();
                var real = new Handle(feed, typeof(IXARealService));
                XA_DATASETLib._IXARealEvents_ReceiveRealDataEventHandler receive = code =>
                {
                    if (real.Retired) return;
                    // Copy while still inside the native callback. Another tick can replace OutBlock.
                    var data = Array.ConvertAll(real.Fields, name => feed.GetFieldData("OutBlock", name));
                    Emit(new(id, "ReceiveRealData", code, data));
                };
                feed.AddReceiveRealDataEventHandler(receive);
                real.Detach = () => feed.RemoveReceiveRealDataEventHandler(receive);
                _handles.Add(id, real);
                return null;
            case "query":
                var query = new XAQueryService();
                var state = new Handle(query, typeof(IXAQueryService));
                XA_DATASETLib._IXAQueryEvents_ReceiveMessageEventHandler onMessage = (error, code, message) =>
                {
                    if (!state.Retired) Emit(new(id, "ReceiveMessage", new object[] { error, code, message }));
                };
                XA_DATASETLib._IXAQueryEvents_ReceiveDataEventHandler onData = code =>
                {
                    state.Pending = false;
                    if (!state.Retired) Emit(new(id, "ReceiveData", code));
                    else owner.BeginInvoke(() =>
                    {
                        XingDiagnostics.Write($"late_response id={id}");
                        _retained--;
                        Release(id, state);
                    });
                };
                query.AddReceiveMessageEventHandler(onMessage);
                query.AddReceiveDataEventHandler(onData);
                state.Detach = () =>
                {
                    query.RemoveReceiveMessageEventHandler(onMessage);
                    query.RemoveReceiveDataEventHandler(onData);
                };
                _handles.Add(id, state);
                return null;
        }

        var handle = _handles[id];
        if (call.Method == "release")
        {
            if (handle.Retired) return null;
            handle.Retired = true;
            if (!handle.Pending) Release(id, handle);
            else
            {
                // Cancellation ends the consumer, not the native request. Never FinalRelease a pending query.
                XingDiagnostics.Write($"query_retained id={id}");
                if (++_retained >= 32) Environment.Exit(12);
            }
            return null;
        }
        if (handle.Retired) throw new ObjectDisposedException("Xing");
        if (call.Method == "rate" && handle.Target is IXAQueryService rate)
        {
            var code = call.Args[0].GetString()!;
            return new[] { rate.GetTRCountPerSec(code), rate.GetTRCountBaseSec(code),
                rate.GetTRCountRequest(code), rate.GetTRCountLimit(code) };
        }
        if (call.Method == "column" && handle.Target is IXAQueryService rows)
        {
            var block = call.Args[0].GetString()!;
            var field = call.Args[1].GetString()!;
            var start = call.Args[2].GetInt32();
            var n = Math.Clamp(rows.GetBlockCount(block) - start, 1, 512);
            var values = new string[n];
            for (var i = 0; i < n; i++) values[i] = rows.GetFieldData(block, field, start + i);
            return values;
        }

        // Only the existing Xing interfaces and primitive arguments cross the pipe.
        var method = handle.Contract.GetMethod(call.Method) ?? throw new MissingMethodException();
        var parameters = method.GetParameters();
        var args = new object?[parameters.Length];
        for (var i = 0; i < args.Length; i++)
        {
            var type = parameters[i].ParameterType;
            if (type != typeof(string) && type != typeof(int) && type != typeof(bool)) throw new NotSupportedException();
            args[i] = call.Args[i].Deserialize(type);
        }
        if (call.Method == "Request")
        {
            if (handle.Pending) throw new InvalidOperationException();
            handle.Pending = true;
        }
        var value = method.Invoke(handle.Target, args);
        if (call.Method == "AdviseRealData") handle.Subscribed = true;
        if (call.Method == "UnadviseRealData") handle.Subscribed = false;
        if (call.Method == "get_IsConnected" && value is false && _loggedIn)
        {
            _loggedIn = false;
            Emit(new(id, "Disconnect"));
        }
        if (call.Method == "Request" && value is int result && result < 0) handle.Pending = false;
        if (call.Method == "LoadFromResFile" && handle.Target is IXARealService && value is true)
            handle.Fields = RealFields((string)args[0]!);
        return value;
    }

    internal static string[] RealFields(string path) => XingTrResource.ReadFile(path).Blocks
        .Where(b => !b.Input && b.Name.Equals("OutBlock", StringComparison.OrdinalIgnoreCase))
        .SelectMany(b => b.Fields.Select(field => field.Name)).Distinct(StringComparer.Ordinal).ToArray();

    private void Release(int id, Handle handle)
    {
        owner.VerifyAccess();
        if (!_handles.ContainsKey(id) || handle.Pending) return;
        if (handle.Subscribed && handle.Target is IXARealService feed) feed.UnadviseRealData();
        handle.Detach?.Invoke();
        (handle.Target as IDisposable)?.Dispose();
        _handles.Remove(id);
    }
}
