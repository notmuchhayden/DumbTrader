using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

namespace DumbTrader.Services;

// Input includes cached tokens. Reasoning tokens are already part of output.
internal readonly record struct CodexTokens(long Input, long Output, long Cached, long CacheEligibleInput,
    long Reasoning, int Turns)
{
    public static CodexTokens operator +(CodexTokens a, CodexTokens b) => new(
        a.Input + b.Input, a.Output + b.Output, a.Cached + b.Cached,
        a.CacheEligibleInput + b.CacheEligibleInput, a.Reasoning + b.Reasoning, a.Turns + b.Turns);
}

// Consume JSONL before the diagnostic tail is truncated. Never retain message bodies.
internal sealed class CodexUsageReader
{
    private readonly StringBuilder _line = new();
    private bool _oversized;
    internal CodexTokens Tokens { get; private set; }

    internal void Append(ReadOnlySpan<char> chunk)
    {
        while (!chunk.IsEmpty)
        {
            var end = chunk.IndexOf('\n');
            var segment = end < 0 ? chunk : chunk[..end];
            if (_line.Length + segment.Length > 32768) _oversized = true;
            if (!_oversized) _line.Append(segment);
            if (end < 0) break;
            CompleteLine();
            chunk = chunk[(end + 1)..];
        }
    }

    internal void CompleteLine()
    {
        var line = _oversized ? "" : _line.ToString();
        _line.Clear();
        _oversized = false;
        if (!line.Contains("turn.completed", StringComparison.Ordinal)) return;
        try
        {
            using var json = JsonDocument.Parse(line);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var type) ||
                type.ValueKind != JsonValueKind.String || !type.ValueEquals("turn.completed") ||
                !root.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object) return;
            int? Count(string key) => usage.TryGetProperty(key, out var value) &&
                value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) && n >= 0 ? n : null;
            if (Count("input_tokens") is not int input || Count("output_tokens") is not int output) return;
            var cached = Count("cached_input_tokens");
            if (cached > input) cached = null;
            Tokens += new CodexTokens(input, output, cached ?? 0, cached.HasValue ? input : 0,
                Count("reasoning_output_tokens") ?? 0, 1);
        }
        catch (JsonException) { } // CLI diagnostics can be mixed with JSON.
    }
}

internal sealed record CodexUsageDay(int Calls, int Missing, CodexTokens Tokens, long DurationMs)
{
    public string CacheInput => Tokens.CacheEligibleInput > 0 ? $"{Tokens.Cached:N0}" : "—";
    public string AverageTime => Calls == 0 ? "—" : $"{DurationMs / 1000d / Calls:F1}초";
    public string HitRate => Tokens.CacheEligibleInput > 0
        ? $"{100d * Tokens.Cached / Tokens.CacheEligibleInput:F1}%" : "—";
    public string Details => $"한국 시간 기준 · 앱 전체 Codex CLI 호출 {Calls:N0}회 · 사용량 미보고 {Missing:N0}회\n" +
        $"캐시 적중률 = 캐시 입력 {Tokens.Cached:N0} / 캐시 통계가 있는 입력 {Tokens.CacheEligibleInput:N0}\n" +
        $"미캐시 입력 {Tokens.CacheEligibleInput - Tokens.Cached:N0} · 캐시 여부 미상 {Tokens.Input - Tokens.CacheEligibleInput:N0}\n" +
        $"입력과 출력 합계 {Tokens.Input + Tokens.Output:N0} · 평균 실행 시간 {AverageTime}";
}

// Shared by parallel CLI clients through the application repository.
internal sealed class CodexUsageStore(string root)
{
    private readonly object _gate = new();
    private sealed record Entry(DateTimeOffset At, Guid Run, string? Model, long DurationMs, CodexTokens Tokens);
    private static string Day(DateTimeOffset at) =>
        TimeZoneInfo.ConvertTime(at, MarketTime.Seoul).ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture);
    private string FileFor(DateTimeOffset at) => Path.Combine(root, "usage", $"codex-{Day(at)}.jsonl");
    private string? _loaded;
    private CodexUsageDay _total = new(0, 0, default, 0);

    private void Add(Entry row) => _total = new(_total.Calls + 1,
        _total.Missing + (row.Tokens.Turns == 0 ? 1 : 0), _total.Tokens + row.Tokens,
        _total.DurationMs + row.DurationMs);

    internal void Record(DateTimeOffset at, Guid run, string? model, long durationMs, CodexTokens tokens)
    {
        try
        {
            var entry = new Entry(at, run, model, durationMs, tokens);
            var file = FileFor(at);
            lock (_gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.AppendAllText(file, JsonSerializer.Serialize(entry) + Environment.NewLine);
                if (_loaded == file) Add(entry);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Codex 사용량 기록 실패 · {0}", ex.GetType().Name);
        }
    }

    internal CodexUsageDay Read(DateTimeOffset at)
    {
        var file = FileFor(at);
        lock (_gate)
        {
            if (_loaded == file) return _total;
            _loaded = null;
            _total = new(0, 0, default, 0);
            if (File.Exists(file))
                foreach (var line in File.ReadLines(file))
                {
                    try { if (JsonSerializer.Deserialize<Entry>(line) is { } row) Add(row); }
                    catch (JsonException) { } // Skip an interrupted write.
                }
            _loaded = file;
            return _total;
        }
    }
}
