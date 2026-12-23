using System.IO;
using System.Text.Json;
using System.Threading.Channels;

namespace DumbTrader.Services;

// Only scheduling and reuse metadata. Never include broker parameters or account identifiers.
internal sealed class XingTrafficLog : IDisposable
{
    private readonly Guid _runId = Guid.NewGuid();
    private readonly Channel<(DateTimeOffset At, object Data, string? ChartMessage)> _events =
        Channel.CreateUnbounded<(DateTimeOffset, object, string?)>(new() { SingleReader = true });
    private readonly Task _writer;
    private readonly Dictionary<(string Code,string Action,int? Minutes,string? Coverage),
        (DateTimeOffset At,int Skipped)> _displayed = [];

    // Only collapse the UI stream. Keep every per-request record in chart JSONL.
    internal string DisplayChart(string code,string action,int? minutes,string? coverage,
        DateTimeOffset at,string message)
    {
        if (coverage is not ("Partial" or "MissingRange" or "InsufficientSamples" or "Unavailable" or "NotCollected"))
            return message;
        var key=(code,action,minutes,coverage);
        lock (_displayed)
        {
            var prior=_displayed.GetValueOrDefault(key);
            if (at>=prior.At && at-prior.At<TimeSpan.FromMinutes(1))
            {
                _displayed[key]=(prior.At,prior.Skipped+1);
                return "";
            }
            _displayed[key]=(at,0);
            return prior.Skipped==0 ? message : $"{message} · 같은 유형 {prior.Skipped}건 생략";
        }
    }

    internal XingTrafficLog(string? directory = null, LoggingService? display = null)
    {
        directory ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DumbTrader", "supervisor");
        _writer = Task.Run(async () =>
        {
            await foreach (var (at, data, message) in _events.Reader.ReadAllAsync())
            {
                try
                {
                    Directory.CreateDirectory(directory);
                    if (!string.IsNullOrEmpty(message)) display?.Log(message);
                    var prefix = message == null ? "tr" : "chart";
                    var file = Path.Combine(directory, $"{prefix}-{at:yyyyMMdd}.jsonl");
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
        long generation, string mode, int? rejectionCode, string[] waitReasons, Guid? requestId)
    {
        var at = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, MarketTime.Seoul);
        _events.Writer.TryWrite((at, new { at, id, code, priority = priority.ToString(), outcome,
            waitMs = Math.Round(waitMs), responseMs = responseMs.HasValue ? Math.Round(responseMs.Value) : (double?)null,
            queue, lastStatus, waitReasons, counters, fastPath, runId = _runId, generation, mode, rejectionCode, requestId }, null));
    }

    internal void Chart(string code, string action, Guid? groupId = null, int? minutes = null,
        int? aggregated = null, int? rows = null, string? coverage = null, MarketRange[]? gaps = null,
        string? preparation = null, int? consecutive = null)
    {
        var trace = MarketRequestTrace.Current;
        var at = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, MarketTime.Seoul);
        var label = action switch
        {
            "analysis_window" => $"분석 후보 · {minutes}분봉 {rows}개 · {coverage}",
            "analysis_result" => $"분석 {minutes}분봉 최종 {rows}개 · {coverage}",
            "preload" => $"1분봉 선조회 결과 {rows}개",
            "local_5m" => $"5분봉 로컬 충족 · 집계 {aggregated}/{rows}개 · 5분봉 전송 없음",
            "partial_5m" => $"5분봉 로컬 부족 · 집계 {aggregated}/{rows}개 · {coverage}",
            "backfill_join" => "과거 차트 구간 병합",
            "catalog_join" => "진행 중인 차트 조회 병합",
            "screen_join" => "화면 차트 요청 병합",
            "cache_hit" => "차트 응답 캐시 재사용",
            _ => action
        };
        _events.Writer.TryWrite((at, new { at, runId = _runId, code, action, groupId, minutes, aggregated, rows, preparation, consecutive,
            coverage, gapCount = gaps?.Length, missingRanges = gaps?.Take(5).ToArray(), requestId = trace?.Id, purpose = trace?.Purpose.ToString() },
            DisplayChart(code,action,minutes,coverage,at,$"Xing 차트 {code} · {label} · {groupId ?? trace?.Id:N}")));
    }

    public void Dispose()
    {
        _events.Writer.TryComplete();
        _writer.Wait(TimeSpan.FromSeconds(2));
    }
}
