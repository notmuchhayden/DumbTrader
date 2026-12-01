using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using DumbTrader.StrategyWorker;
using Microsoft.Win32.SafeHandles;

namespace DumbTrader.Services;

internal interface IStrategyWorkerSession : IDisposable
{
    Task<WorkerReply> CompileAsync(string source, CancellationToken token);
    Task<ScriptResult> StepAsync(WorkerInput input, CancellationToken token);
}

internal interface IStrategyWorkerFactory
{
    Task<IStrategyWorkerSession> OpenAsync(CancellationToken token);
}

internal sealed class IsolatedStrategyWorkerFactory(string? installed = null) : IStrategyWorkerFactory
{
    private readonly string _installed = installed ?? Path.Combine(AppContext.BaseDirectory, "StrategyWorker");
    private static readonly string[] Assets =
    [
        "DumbTrader.StrategyWorker.exe", "DumbTrader.StrategyWorker.dll", "DumbTrader.StrategyWorker.deps.json",
        "DumbTrader.StrategyWorker.runtimeconfig.json", "Microsoft.CodeAnalysis.dll", "Microsoft.CodeAnalysis.CSharp.dll"
    ];

    public async Task<IStrategyWorkerSession> OpenAsync(CancellationToken token)
    {
        // Keep installation binaries read-only and stage only the worker's known files.
        if (Assets.Any(name => !File.Exists(Path.Combine(_installed, name))))
            throw new InvalidOperationException("설치 폴더에 격리 전략 워커 파일이 없습니다.");
        token.ThrowIfCancellationRequested();
        WorkerNative.Profile? profile = null;
        string? root = null;
        WorkerSession? session = null;
        try
        {
            profile = new();
            root = Directory.CreateTempSubdirectory("DumbTrader.Worker.").FullName;
            var work = Directory.CreateDirectory(Path.Combine(root, "worker"));
            var outside = Directory.CreateDirectory(Path.Combine(root, "outside"));
            using var identity = WindowsIdentity.GetCurrent();
            var user = identity.User ?? throw new InvalidOperationException("Windows 사용자 SID를 확인할 수 없습니다.");
            var package = new SecurityIdentifier(profile.Sid);
            Protect(new DirectoryInfo(root), user, package, FileSystemRights.Traverse, inheritPackage: false);
            Protect(work, user, package, FileSystemRights.ReadAndExecute, inheritPackage: true);
            Protect(outside, user, null, 0, inheritPackage: false);
            var sentinel = Path.Combine(outside.FullName, "probe.txt");
            File.WriteAllText(sentinel, "DumbTrader isolation probe");
            foreach (var name in Assets)
                File.Copy(Path.Combine(_installed, name), Path.Combine(work.FullName, name));

            var (childRead, parentWrite) = WorkerNative.Pipe(inheritedRead: true);
            using (childRead)
            {
                try
                {
                    var (parentRead, childWrite) = WorkerNative.Pipe(inheritedRead: false);
                    using (childWrite)
                    {
                        try
                        {
                            var job = WorkerNative.Launch(Path.Combine(work.FullName, Assets[0]), work.FullName,
                                profile.Sid, childRead, childWrite);
                            session = new(job, parentRead, parentWrite, profile, root);
                        }
                        catch { parentRead.Dispose(); throw; }
                    }
                }
                catch { parentWrite.Dispose(); throw; }
            }

            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using (var control = new TcpClient())
            {
                await control.ConnectAsync(IPAddress.Loopback, port, token).ConfigureAwait(false);
                using var accepted = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
            }
            var probe = await session.AskAsync(new("probe", ProbePath: sentinel, ProbePort: port), token).ConfigureAwait(false);
            if (!probe.Ok || listener.Pending())
                throw new InvalidOperationException("전략 워커 격리 검증 실패" + Environment.NewLine + string.Join(Environment.NewLine, probe.Diagnostics));
            return session;
        }
        catch
        {
            if (session is not null) session.Dispose();
            else
            {
                if (root is not null) TryCleanup(root);
                profile?.Dispose();
            }
            throw;
        }
    }

    private static void Protect(DirectoryInfo path, SecurityIdentifier user, SecurityIdentifier? package,
        FileSystemRights rights, bool inheritPackage)
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        var children = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        security.AddAccessRule(new(user, FileSystemRights.FullControl, children, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            FileSystemRights.FullControl, children, PropagationFlags.None, AccessControlType.Allow));
        if (package is not null)
            security.AddAccessRule(new(package, rights, inheritPackage ? children : InheritanceFlags.None,
                PropagationFlags.None, AccessControlType.Allow));
        path.SetAccessControl(security);
    }

    private static void TryCleanup(string root)
    {
        var directory = Path.GetFullPath(root);
        var expectedParent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        if (!string.Equals(Path.GetDirectoryName(directory), expectedParent, StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(directory).StartsWith("DumbTrader.Worker.", StringComparison.Ordinal)) return;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            try { Directory.Delete(directory, recursive: true); return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt < 3) Thread.Sleep(20 << attempt);
            }
        }
    }

    private sealed class WorkerSession : IStrategyWorkerSession
    {
        private readonly SafeFileHandle _job;
        private readonly WorkerNative.Profile _profile;
        private readonly string _root;
        private readonly StreamReader _read;
        private readonly StreamWriter _write;
        private readonly SemaphoreSlim _gate = new(1, 1);
        private int _disposed;

        internal WorkerSession(SafeFileHandle job, SafeFileHandle input, SafeFileHandle output,
            WorkerNative.Profile profile, string root)
        {
            _job = job;
            _profile = profile;
            _root = root;
            try
            {
                _read = new(new FileStream(input, FileAccess.Read), WorkerProtocol.Utf8, detectEncodingFromByteOrderMarks: false);
                _write = new(new FileStream(output, FileAccess.Write), WorkerProtocol.Utf8);
            }
            catch { job.Dispose(); throw; }
        }

        public Task<WorkerReply> CompileAsync(string source, CancellationToken token) =>
            AskAsync(new("compile", Source: source), token);

        public async Task<ScriptResult> StepAsync(WorkerInput input, CancellationToken token)
        {
            var reply = await AskAsync(new("step", Input: input), token).ConfigureAwait(false);
            if (!reply.Ok || reply.Signal is null)
                throw new InvalidOperationException(string.Join(Environment.NewLine, reply.Diagnostics));
            if (!WorkerProtocol.ValidTraces(reply.Signal.Traces))
                throw new InvalidDataException("전략 워커가 유효하지 않은 차트 값을 반환했습니다.");
            return reply.Signal;
        }

        internal async Task<WorkerReply> AskAsync(WorkerRequest request, CancellationToken token)
        {
            await _gate.WaitAsync(token).ConfigureAwait(false);
            Task<WorkerReply>? io = null;
            try
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(token);
                shutdown.CancelAfter(request.Operation == "step" ? TimeSpan.FromSeconds(3) : TimeSpan.FromSeconds(18));
                io = Task.Run(() =>
                {
                    WorkerProtocol.Write(_write, request);
                    return WorkerProtocol.Read<WorkerReply>(_read) ?? throw new IOException("전략 워커가 응답 전에 종료됐습니다.");
                });
                return await io.WaitAsync(shutdown.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                _job.Dispose();
                if (io is not null) await ((Task)io).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                token.ThrowIfCancellationRequested();
                throw new TimeoutException("격리 전략 워커 실행 시간이 초과되었습니다.");
            }
            catch (JsonException ex) { throw new InvalidOperationException("격리 워커의 IPC 응답을 읽을 수 없습니다.", ex); }
            finally { _gate.Release(); }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _job.Dispose();
            try { _write.Dispose(); }
            catch (IOException) { }
            finally
            {
                _read.Dispose();
                TryCleanup(_root);
                _profile.Dispose();
            }
        }
    }
}
