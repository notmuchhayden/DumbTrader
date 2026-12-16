using System.IO;

namespace DumbTrader.Services;

// A generation change invalidates both queued work and any partially-read account.
internal sealed class XingConnectionGuard(TimeProvider clock)
{
    private readonly object _gate = new();
    private bool _connected;
    private int _timeouts;
    private long _generation;
    private long _pausedAt;
    private TimeSpan _delay;
    private Guid? _probe;
    internal long Generation { get { lock (_gate) return _generation; } }

    internal string Status
    {
        get
        {
            lock (_gate)
            {
                if (!_connected) return "Xing 연결 끊김 · 재로그인 필요";
                if (_timeouts < 2) return _timeouts == 0 ? "Xing 연결 정상" : "Xing 응답 지연 1회";
                if (_probe != null) return "Xing 연결 확인 중 · 주문 차단";
                var wait = Math.Max(0, Math.Ceiling((_delay - clock.GetElapsedTime(_pausedAt)).TotalSeconds));
                return wait > 0 ? $"Xing 응답 지연 · {wait}초 후 조회 재시도 가능 · 주문 차단" :
                    "Xing 연결 확인용 조회 대기 · 주문 차단";
            }
        }
    }

    internal void Session(bool connected)
    {
        lock (_gate)
        {
            _generation++;
            _connected = connected;
            _timeouts = 0;
            _probe = null;
            XingDiagnostics.Write(connected ? "session_ready" : "session_offline");
        }
    }

    internal bool Allow(long generation, bool order, Guid? reserve = null)
    {
        lock (_gate)
        {
            if (!_connected || generation != _generation) return false;
            if (_timeouts < 2) return true;
            if (order || _probe != null || clock.GetElapsedTime(_pausedAt) < _delay) return false;
            _probe = reserve;
            return true;
        }
    }

    internal void Finish(long generation, Guid id, bool timeout, bool received)
    {
        lock (_gate)
        {
            if (!_connected || generation != _generation || (_probe != null && _probe != id)) return;
            if (received)
            {
                if (_probe != null) XingDiagnostics.Write("read_recovered");
                _probe = null;
                _timeouts = 0;
                return;
            }
            if (!timeout && _probe != id) return;
            _probe = null;
            if (++_timeouts < 2) return;
            _generation++;
            _pausedAt = clock.GetTimestamp();
            _delay = TimeSpan.FromSeconds(Math.Min(60, 5 << Math.Min(4, _timeouts - 2)));
            XingDiagnostics.Write($"paused_seconds={(int)_delay.TotalSeconds}");
        }
    }
}

internal static class XingDiagnostics
{
    // Fixed event names, process/query ids and timings only. Never log IPC payloads.
    internal static void Write(string status)
    {
        try
        {
            var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DumbTrader", "supervisor");
            Directory.CreateDirectory(directory);
            var now = DateTimeOffset.Now;
            File.AppendAllText(Path.Combine(directory, $"xing-{now:yyyyMMdd}-{Environment.ProcessId}.log"),
                $"{now:O} {status}{Environment.NewLine}");
        }
        catch (Exception) { /* Diagnostics must never prevent disconnection. */ }
    }
}
