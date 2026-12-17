using System.IO;
using System.Text.Json;
using System.Threading.Channels;

namespace DumbTrader.Services;

// Only scheduler metadata is written. Never include broker parameters or account identifiers.
internal sealed class XingTrafficLog : IDisposable
{
    private readonly Guid _runId = Guid.NewGuid();
    private readonly Channel<(DateTimeOffset At, object Data)> _events =
        Channel.CreateUnbounded<(DateTimeOffset, object)>(new() { SingleReader = true });
    private readonly Task _writer;

    internal XingTrafficLog(string? directory = null)
    {
        directory ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DumbTrader", "supervisor");
        _writer = Task.Run(async () =>
        {
            await foreach (var (at, data) in _events.Reader.ReadAllAsync())
            {
                try
                {
                    Directory.CreateDirectory(directory);
                    var file = Path.Combine(directory, $"tr-{at:yyyyMMdd}.jsonl");
                    await File.AppendAllTextAsync(file, JsonSerializer.Serialize(data) + Environment.NewLine);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    System.Diagnostics.Trace.TraceWarning("TR 통계 저장 실패 {0}", e.Message);
                }
            }
        });
    }

    internal void Write(Guid id, string code, XingRequestPriority priority, string outcome,
        double waitMs, double? responseMs, int queue, string? lastStatus,
        XingTrQuerySchedulerService.ServerRateCounters? counters, bool fastPath,
        long generation, string mode, int? rejectionCode)
    {
        var at = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, MarketTime.Seoul);
        _events.Writer.TryWrite((at, new { at, id, code, priority = priority.ToString(), outcome,
            waitMs = Math.Round(waitMs), responseMs = responseMs.HasValue ? Math.Round(responseMs.Value) : (double?)null,
            queue, lastStatus, counters, fastPath, runId = _runId, generation, mode, rejectionCode }));
    }

    public void Dispose()
    {
        _events.Writer.TryComplete();
        _writer.Wait(TimeSpan.FromSeconds(2));
    }
}
