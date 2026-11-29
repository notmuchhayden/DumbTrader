using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace DumbTrader.StrategyWorker;

internal static class IsolationProbe
{
    internal static WorkerReply Check(WorkerRequest input)
    {
        var failures = new List<string>();
        if (input.ProbePath is not { Length: > 0 } || !FileBlocked(input.ProbePath, FileAccess.Read)
            || !FileBlocked(input.ProbePath, FileAccess.Write)) failures.Add("작업 폴더 밖 파일 차단을 확인할 수 없습니다.");
        if (input.ProbePort <= 0 || !NetworkBlocked(input.ProbePort)) failures.Add("로컬 네트워크 차단을 확인할 수 없습니다.");
        if (!ChildBlocked()) failures.Add("자식 프로세스 차단을 확인할 수 없습니다.");
        if (Environment.GetEnvironmentVariable("USERPROFILE") is not null)
            failures.Add("전략 프로세스 환경에 사용자 경로가 전달되었습니다.");
        return new(failures.Count == 0, failures.ToArray());
    }

    private static bool FileBlocked(string path, FileAccess access)
    {
        try { using var _ = File.Open(path, FileMode.Open, access); return false; }
        catch (Exception exception) when (exception is UnauthorizedAccessException or FileNotFoundException or DirectoryNotFoundException)
        {
            // A virtualized or unreachable directory can appear absent from the lowbox.
            return true;
        }
    }

    private static bool NetworkBlocked(int port)
    {
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            client.ConnectAsync(new IPEndPoint(IPAddress.Loopback, port), timeout.Token).AsTask().GetAwaiter().GetResult();
            return false;
        }
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.AccessDenied or SocketError.NetworkUnreachable) { return true; }
        // WFP can silently drop the connection. The parent confirms the listener is reachable
        // and verifies that the child did not establish a connection.
        catch (OperationCanceledException) { return true; }
    }

    private static bool ChildBlocked()
    {
        try
        {
            using var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--probe-child")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            });
            return false;
        }
        catch (System.ComponentModel.Win32Exception exception) when (exception.NativeErrorCode is 5 or 1816) { return true; }
    }
}
