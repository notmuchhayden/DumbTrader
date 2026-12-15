using System.IO;
using System.Text.Json;

namespace DumbTrader.Services;

internal sealed record AiReasoningStepLog(
    int Round,
    DateTimeOffset TimestampUtc,
    string Action,
    string Summary,
    string? Detail,
    long ElapsedMs);

internal sealed record AiReasoningSessionLog(
    Guid SessionId,
    string Market,
    string AccountLabel,
    string? Model,
    string? Effort,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset? CompletedAtUtc,
    string Status,
    int CandidateCount,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<AiReasoningStepLog> Steps,
    string? FinalSummary)
{
    public string AnalysisKind { get; init; } = "정기 분석";
    public long WaitMs { get; init; }
    public string InvestmentHorizon { get; init; } = "기존 방식";
    public string TradingStyle { get; init; } = SupervisorCodexSettings.Balanced;
}

internal interface ISupervisorReasoningSink
{
    void BeginSession(AiReasoningSessionLog session);
    void AppendStep(Guid sessionId, AiReasoningStepLog step);
    void CompleteSession(Guid sessionId, DateTimeOffset completedAtUtc, string status,
        IReadOnlyList<string> warnings, string? finalSummary);
}

internal sealed class SupervisorReasoningLogBuffer : ISupervisorReasoningSink
{
    private const int MaxSessions = 100;
    private readonly object _gate = new();
    private readonly List<AiReasoningSessionLog> _sessions = [];
    private readonly string? _logDirectory;
    private readonly object _fileGate = new();
    private long _version;

    public SupervisorReasoningLogBuffer(string? logDirectory = null)
    {
        _logDirectory = logDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DumbTrader", "supervisor");
    }

    internal long Version => Volatile.Read(ref _version);

    public void BeginSession(AiReasoningSessionLog session)
    {
        lock (_gate)
        {
            _sessions.Insert(0, session);
            _sessions.Sort((a, b) => b.StartedAtUtc.CompareTo(a.StartedAtUtc));
            if (_sessions.Count > MaxSessions)
                _sessions.RemoveRange(MaxSessions, _sessions.Count - MaxSessions);
            Interlocked.Increment(ref _version);
        }
    }

    public void AppendStep(Guid sessionId, AiReasoningStepLog step)
    {
        lock (_gate)
        {
            var index = _sessions.FindIndex(s => s.SessionId == sessionId);
            if (index < 0) return;
            var current = _sessions[index];
            var steps = current.Steps.Concat([step]).ToArray();
            _sessions[index] = current with { Steps = steps };
            Interlocked.Increment(ref _version);
        }
    }

    public void CompleteSession(Guid sessionId, DateTimeOffset completedAtUtc, string status,
        IReadOnlyList<string> warnings, string? finalSummary)
    {
        AiReasoningSessionLog? completed = null;
        lock (_gate)
        {
            var index = _sessions.FindIndex(s => s.SessionId == sessionId);
            if (index < 0) return;
            completed = _sessions[index] with
            {
                CompletedAtUtc = completedAtUtc,
                Status = status,
                Warnings = warnings.ToArray(),
                FinalSummary = finalSummary
            };
            _sessions[index] = completed;
            Interlocked.Increment(ref _version);
        }

        if (completed is not null)
            TryAppendFile(completed);
    }

    internal (long Version, AiReasoningSessionLog[] Sessions) Snapshot()
    {
        lock (_gate)
        {
            return (_version, _sessions.ToArray());
        }
    }

    internal void Clear()
    {
        lock (_gate)
        {
            _sessions.Clear();
            Interlocked.Increment(ref _version);
        }
    }

    private void TryAppendFile(AiReasoningSessionLog session)
    {
        if (string.IsNullOrWhiteSpace(_logDirectory)) return;
        try
        {
            Directory.CreateDirectory(_logDirectory);
            var localDate = TimeZoneInfo.ConvertTime(session.StartedAtUtc, MarketTime.Seoul);
            var file = Path.Combine(_logDirectory, $"reasoning-{localDate:yyyyMMdd}.jsonl");
            var line = JsonSerializer.Serialize(session, JsonSerializerOptions.Web);
            lock (_fileGate) File.AppendAllText(file, line + Environment.NewLine);
        }
        catch
        {
            // 추론 로그 파일 기록 실패가 매매/분석 파이프라인을 중단시키지 않도록 무시
        }
    }
}
