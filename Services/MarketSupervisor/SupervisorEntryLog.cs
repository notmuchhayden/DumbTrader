using System.IO;
using System.Text.Json;
using System.Threading.Channels;
using DumbTrader.Models;

namespace DumbTrader.Services;

// One record per change in the entry decision, or per new closed bar.
// Account keys are used only for in-memory deduplication.
internal sealed class SupervisorEntryLog : IDisposable
{
    private readonly Channel<Entry> _queue = Channel.CreateBounded<Entry>(2048);
    private readonly Dictionary<(string Account, string Instrument), Entry> _last = [];
    private readonly Task _writer;
    private sealed record Entry(DateTimeOffset At, string Instrument, string Strategy, DateTimeOffset Plan,
        string Stage, string Reason, int? BarCount, DateTimeOffset? ClosedAt, decimal? SpreadPercent,
        StrategyTraceValue[]? Indicators, StockDepth? Book, StockSlice? Slice, decimal? FilledPercent);

    public SupervisorEntryLog(string? directory = null)
    {
        directory ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DumbTrader", "supervisor");
        _writer = Task.Run(async () =>
        {
            await foreach (var entry in _queue.Reader.ReadAllAsync())
            {
                try
                {
                    Directory.CreateDirectory(directory);
                    var file = Path.Combine(directory, $"entry-{entry.At:yyyyMMdd}.jsonl");
                    await File.AppendAllTextAsync(file, JsonSerializer.Serialize(entry, JsonSerializerOptions.Web) + Environment.NewLine);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
                {
                    System.Diagnostics.Trace.TraceWarning("진입 로그 저장 실패 {0}", e.GetType().Name);
                }
            }
        });
    }

    internal void Write(DateTimeOffset now, string account, string instrument, string strategy,
        DateTimeOffset plan, string stage, string reason, SupervisorBar[]? bars, SupervisorScriptInput? input, StockDepth? book = null, StockSlice? slice = null, decimal? filledPercent = null)
    {
        var key = (account, instrument);
        var closed = bars?.LastOrDefault()?.ClosedAt;
        lock (_last)
        {
            if (_last.TryGetValue(key, out var last) && last.Strategy == strategy && last.Plan == plan &&
                last.Stage == stage && last.Reason == reason && last.FilledPercent == filledPercent && last.ClosedAt == closed && last.BarCount == bars?.Length)
                return;
            var entry = new Entry(TimeZoneInfo.ConvertTime(now, MarketTime.Seoul), instrument, strategy,
                plan, stage, reason, bars?.Length, closed, input?.SpreadPercent, input?.RecordedTraces.Take(16).ToArray(), book, slice, filledPercent);
            if (_last.Count >= 2048) _last.Clear();
            if (_queue.Writer.TryWrite(entry)) _last[key] = entry;
            else System.Diagnostics.Trace.TraceWarning("진입 로그 큐 포화");
        }
    }

    public void Dispose()
    {
        _queue.Writer.TryComplete();
        _writer.Wait(TimeSpan.FromSeconds(2));
    }
}
