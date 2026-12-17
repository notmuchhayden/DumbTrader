using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using DumbTrader.Services;
using XA_DATASETLib;
using XA_SESSIONLib;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        var mode = args.Length == 0 ? "--demo" : args[0];
        if (args.Length > 2 || mode is not ("--demo" or "--live" or "--offline"))
        {
            Console.WriteLine("DumbTrader.TrLimits.exe [--demo | --live | --offline] [결과.csv]");
            return mode is "--help" or "-h" ? 0 : 1;
        }

        try
        {
            var server = mode[2..];
            var file = Path.GetFullPath(args.Length == 2 ? args[1] : $"XingTrLimits-{server}-{DateTime.Now:yyyyMMdd-HHmmss}.csv");
            if (File.Exists(file)) throw new IOException($"이미 존재하는 파일입니다. {file}");
            var entries = XingTrInventory.Scan(Path.Combine(AppContext.BaseDirectory, "Res"))
                .Where(e => e.Kind == "Func").ToArray();
            if (entries.Length == 0) throw new InvalidDataException("조회 TR 리소스가 없습니다.");
            Console.WriteLine($"{server} · {entries.Length}개 TR · {file}");
            if (mode == "--offline") return Export(entries, file, server, null, null);

            var session = new XASession();
            try
            {
                Login(session, mode == "--live");
                return Export(entries, file, server, session, new XAQuery());
            }
            finally
            {
                try { session.Logout(); }
                finally { session.DisconnectServer(); }
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static void Login(XASession session, bool live)
    {
        Console.Write("Xing ID > ");
        var id = Console.ReadLine()?.Trim();
        if (string.IsNullOrEmpty(id)) throw new InvalidOperationException("ID가 필요합니다.");
        var password = ReadSecret("로그인 비밀번호");
        var cert = live ? ReadSecret("인증서 비밀번호") : "";
        var host = live ? "hts.ebestsec.co.kr" : "demo.ebestsec.co.kr";
        string? result = null;
        void OnLogin(string code, string message) => result = code;
        _IXASessionEvents_Event events = session;
        events.Login += OnLogin;
        try
        {
            if (!session.ConnectServer(host, 20001)) throw new IOException($"{host} 연결 실패");
            if (!session.Login(id, password, cert, 0, false)) throw new IOException("로그인 요청 실패");
            var timer = Stopwatch.StartNew();
            // Xing delivers login callbacks through the STA message queue.
            while (result is null)
            {
                if (timer.Elapsed >= TimeSpan.FromSeconds(30)) throw new TimeoutException("로그인 응답 시간 초과");
                Application.DoEvents();
                Thread.Sleep(10);
            }
            if (result != "0000") throw new IOException($"로그인 실패 ({result})");
        }
        finally { events.Login -= OnLogin; }
    }

    private static string ReadSecret(string label)
    {
        Console.Write($"{label} (화면에 표시되지 않음) > ");
        var value = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(true);
            if (key.Key == ConsoleKey.Enter) break;
            if (key.Key == ConsoleKey.Backspace && value.Length > 0) value.Length--;
            else if (!char.IsControl(key.KeyChar)) value.Append(key.KeyChar);
        }
        Console.WriteLine();
        if (value.Length == 0) throw new InvalidOperationException($"{label}가 필요합니다.");
        return value.ToString();
    }

    private static int Export(XingTrInventoryEntry[] entries, string file, string server,
        XASession? session, IXAQuery? query)
    {
        using var csv = new StreamWriter(new FileStream(file, FileMode.CreateNew, FileAccess.Write), new UTF8Encoding(true));
        csv.WriteLine("Server,CheckedAt,TR,Title,PerSec,BaseSec,Limit,Requests,Status,Error");
        int limited = 0, unlimited = 0, unknown = 0;
        foreach (var entry in entries)
        {
            var code = entry.Code;
            var title = entry.Variants[0].Schema.Title.Replace("\"", "\"\"");
            int? per = null, seconds = null, limit = null, used = null;
            var status = "미검사";
            var error = "";
            if (query != null && session != null)
            {
                Application.DoEvents();
                try
                {
                    if (!session.IsConnected()) error = "연결 종료";
                    else
                    {
                        per = query.GetTRCountPerSec(code);
                        seconds = query.GetTRCountBaseSec(code);
                        limit = query.GetTRCountLimit(code);
                        used = query.GetTRCountRequest(code);
                    }
                }
                catch (COMException ex) { error = $"0x{ex.HResult:X8}"; }
                if (error != "" || per is not > 0 || seconds is not > 0 || limit is not >= 0)
                {
                    status = "미확인";
                    unknown++;
                }
                else if (limit == 0)
                {
                    status = "10분 제한 없음";
                    unlimited++;
                }
                else
                {
                    status = used < 0 ? "10분 제한 있음 (사용량 미확인)" : "10분 제한 있음";
                    limited++;
                }
            }
            csv.WriteLine($"{server},{DateTimeOffset.Now:O},{code},\"{title}\",{per},{seconds},{limit},{used},{status},{error}");
        }
        csv.Flush();
        Console.WriteLine($"CSV 저장 완료 · {entries.Length}건");
        if (query != null) Console.WriteLine($"10분 제한 있음 {limited} · 없음 {unlimited} · 미확인 {unknown}");
        return unknown > 0 ? 2 : 0;
    }
}
