using System.Text.Json;
using DumbTrader.Mcp;

namespace DumbTrader.Services;

internal sealed record BacktestJobInput(Guid DraftId, string SourceHash, Guid? DatasetId);

internal sealed class StrategyResearchCommands(ResearchStore store, StrategyLabService lab, ResearchRuntime runtime, TimeProvider clock)
{
    internal async Task<object> ExecuteAsync(Guid client, MarketTool tool, JsonElement arguments, CancellationToken token)
    {
        switch (tool.Name)
        {
            case "submit_strategy_draft":
                return await SubmitAsync(client, arguments, token).ConfigureAwait(false);
            case "start_backtest":
            {
                var args = new MarketReadArguments(tool, arguments);
                args.Validate();
                return Start(client, args);
            }
            case "get_job":
            case "cancel_job":
            {
                var args = new MarketReadArguments(tool, arguments);
                args.Validate();
                return ReadJob(client, Id(args.Required("jobId")), tool.Name == "cancel_job");
            }
            default:
                throw MarketReadArguments.Invalid("Unknown research job command.");
        }
    }

    private async Task<object> SubmitAsync(Guid client, JsonElement input, CancellationToken token)
    {
        Names(input, "requestKey", "instrumentId", "interval", "source", "spec", "summary");
        var spec = Field(input, "spec");
        Names(spec, "entry", "exit", "positionRule", "stopCondition", "warmupBars");
        var warmupField = Field(spec, "warmupBars");
        if (warmupField.ValueKind != JsonValueKind.Number || !warmupField.TryGetInt32(out var warmup))
            throw MarketReadArguments.Invalid("Expected integer warmupBars.");
        var plan = new ResearchDraftPlan(new(String(spec, "entry", 1200), String(spec, "exit", 1200),
            warmup, String(spec, "positionRule", 600), String(spec, "stopCondition", 600)),
            String(input, "source", 16000), String(input, "summary", 2000));
        var draft = await lab.SubmitExternalAsync(client, Key(String(input, "requestKey", 64)), String(input, "instrumentId", 100),
            String(input, "interval", 4), plan, token).ConfigureAwait(false);
        return new { schemaVersion = 1, draftId = draft.Id, draft.SourceHash, draft.InstrumentId, draft.Interval, status = "review_pending" };
    }

    private object Start(Guid client, MarketReadArguments args)
    {
        var key = Key(args.Required("requestKey"));
        var draftId = Id(args.Required("draftId"));
        var sourceHash = args.Required("sourceHash").ToUpperInvariant();
        if (sourceHash.Length != 64 || !sourceHash.All(Uri.IsHexDigit)) throw MarketReadArguments.Invalid("Expected SHA-256 sourceHash.");
        var dataset = args.Text("datasetId") is { } id ? Id(id) : (Guid?)null;
        var json = ResearchJson.Write(new BacktestJobInput(draftId, sourceHash, dataset));
        var cause = $"backtest/{client:N}/{key}";
        if (store.FindJobByCause(cause) is { } existing) return StartResponse(existing, json);
        var draft = store.Draft(draftId)?.Draft ?? throw new MarketReadException("NOT_FOUND", "해당 초안이 없습니다.");
        if (draft.SourceHash != sourceHash || !lab.SourceMatches(draft))
            throw new MarketReadException("SOURCE_CHANGED", "초안 파일과 요청한 소스 해시가 일치하지 않습니다.");
        if (store.DraftReview(draftId) is not { Passed: true } review || review.SourceHash != sourceHash)
            throw new MarketReadException("REVIEW_REQUIRED", "코드 검토를 통과한 판본만 재생할 수 있습니다.");
        if (dataset is { } frozen && store.Dataset(frozen)?.DraftId != draftId)
            throw new MarketReadException("NOT_FOUND", "해당 초안에 연결된 고정 데이터셋이 없습니다.");
        var now = clock.GetUtcNow();
        var job = store.Enqueue(new(cause, "backtest", draft.InstrumentId, now, now.AddMinutes(30), json), now)
            ?? throw new MarketReadException("BUSY", "재생 작업 큐가 가득 찼습니다.");
        return StartResponse(job, json);
    }

    private static object StartResponse(ResearchJob job, string json)
    {
        if (job.Request.InputJson != json) throw new MarketReadException("REQUEST_CONFLICT", "요청 키를 다른 본문에 사용할 수 없습니다.");
        return new { schemaVersion = 1, jobId = job.Id, state = job.State };
    }

    private object ReadJob(Guid client, Guid id, bool cancel)
    {
        var job = store.FindJob(id);
        if (job is null || job.Request.Kind != "backtest" ||
            !job.Request.Cause.StartsWith($"backtest/{client:N}/", StringComparison.Ordinal))
            throw new MarketReadException("NOT_FOUND", "이 클라이언트의 재생 작업을 찾을 수 없습니다.");
        var cancelled = cancel && runtime.Cancel(id);
        if (cancel) job = store.FindJob(id) ?? job;
        var result = store.BacktestResult(id);
        return new { schemaVersion = 1, jobId = job.Id, cancelled, job.State, job.Attempts, job.Error,
            validationId = result?.Id, datasetId = result?.DatasetId, passed = result?.Passed,
            failures = result?.Failures, windows = result?.Windows.Select(window => new
            {
                window.Name, window.FromUtc, window.ThroughUtc, window.Candidate.ExaminedBars, window.Candidate.Signals,
                window.Candidate.BlockedSignals, window.Candidate.Metrics, window.Currency
            }) };
    }

    private static void Names(JsonElement json, params string[] expected)
    {
        if (json.ValueKind != JsonValueKind.Object) throw MarketReadArguments.Invalid("Expected an object.");
        var allowed = expected.ToHashSet(StringComparer.Ordinal);
        foreach (var property in json.EnumerateObject())
            if (!allowed.Remove(property.Name)) throw MarketReadArguments.Invalid("Unexpected or duplicate field.");
        if (allowed.Count > 0) throw MarketReadArguments.Invalid("Missing draft field.");
    }

    private static JsonElement Field(JsonElement json, string key) => json.GetProperty(key);

    private static string String(JsonElement json, string key, int limit) =>
        Field(json, key) is { ValueKind: JsonValueKind.String } value &&
        value.GetString() is { Length: > 0 } text && text.Length <= limit
        ? text : throw MarketReadArguments.Invalid($"Invalid {key}.");

    private static string Key(string value) =>
        value.Length is > 0 and <= 64 && value.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-' or '.')
        ? value : throw MarketReadArguments.Invalid("Invalid requestKey.");

    private static Guid Id(string value) => Guid.TryParse(value, out var id) && id != Guid.Empty
        ? id : throw MarketReadArguments.Invalid("Expected an ID.");
}
