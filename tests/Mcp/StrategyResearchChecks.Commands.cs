using System.IO;
using System.Net.Http;
using System.Text.Json;
using DumbTrader.Mcp;
using DumbTrader.Services;

internal static partial class StrategyResearchChecks
{
    private static async Task VerifyCommandsAsync(string folder, ResearchStore store, ResearchOptionsStore options,
        StrategyCandidateRepository repository, MarketReadService market, StrategyLabService lab,
        ResearchStrategyDraft draft, ResearchDataset data, ResearchValidation report, FixtureClock clock, CancellationToken token)
    {
        using var http = new HttpClient();
        using var paper = new PaperTradingService(repository, new StrategyCompiler(), new RiskGate(), clock);
        var log = new LoggingService();
        var state = new MarketReadState(clock);
        var memory = new DailyResearchMemory(store, Path.Combine(folder, "memory"));
        using var runtime = new ResearchRuntime(options, store, memory, new MarketSourceCollector(store,
            new OfficialMarketSources(http), state, clock), new ResearchPlanner(store, memory, market, new ReadSnapshots(clock), clock),
            new ResearchAnalysis(store, repository, new CodexStrategyGenerator(repository), clock),
            state, paper, lab, log, clock);
        var grants = new ClientGrants(Path.Combine(folder, "commands.dpapi"));
        var full = grants.Issue("fixture strategy writer", ReadScope.Draft | ReadScope.Backtest);
        var reader = grants.Issue("fixture market reader", ReadScope.Status);
        var another = grants.Issue("fixture other replay client", ReadScope.Backtest);
        grants.SetEnabled(true);
        var pipeName = $"DumbTrader.ResearchCommandTest.{Guid.NewGuid():N}";
        using var bridge = new MarketPipeBridge(grants, market, log, new ResearchReadService(store),
            new StrategyResearchCommands(store, lab, runtime, clock));
        bridge.Start(pipeName);

        var request = new
        {
            requestKey = "sub.1", instrumentId = draft.InstrumentId, interval = draft.Interval, source = StrategyFixtureSource,
            spec = new { entry = "entry", exit = "exit", warmupBars = 0, positionRule = "fixed", stopCondition = "invalid" },
            summary = "fixture stream submission"
        };
        Check((await Call(reader, "submit_strategy_draft", request)).Error?.Code == "FORBIDDEN", "status readers cannot submit drafts");
        var first = (await Call(full, "submit_strategy_draft", request)).Data!.Value.GetProperty("draftId").GetGuid();
        var same = (await Call(full, "submit_strategy_draft", request)).Data!.Value.GetProperty("draftId").GetGuid();
        Check(first == same && store.DraftReview(first) is null, "draft submission preserves the chosen ID under retry");
        Check((await Call(full, "submit_strategy_draft", request with { summary = "different payload" })).Error?.Code == "REQUEST_CONFLICT",
            "a reused submission key with a different body is rejected");

        object Backtest(string key, Guid id, string hash, Guid? dataset = null) => dataset is { } datasetId
            ? new { requestKey = key, draftId = id.ToString("D"), sourceHash = hash, datasetId = datasetId.ToString("D") }
            : new { requestKey = key, draftId = id.ToString("D"), sourceHash = hash };
        var unreviewed = store.Draft(first)!.Value.Draft;
        Check((await Call(full, "start_backtest", Backtest("unreviewed", first, unreviewed.SourceHash))).Error?.Code == "REVIEW_REQUIRED",
            "submitted source requires review before enqueueing");
        var queued = (await Call(full, "start_backtest", Backtest("test.1", draft.Id, draft.SourceHash, data.Id))).Data!.Value;
        var job = queued.GetProperty("jobId").GetGuid();
        Check((await Call(full, "start_backtest", Backtest("test.1", draft.Id, draft.SourceHash, data.Id))).Data!.Value
            .GetProperty("jobId").GetGuid() == job, "backtest enqueue persists the idempotency key");
        Check((await Call(full, "start_backtest", Backtest("test.1", draft.Id, draft.SourceHash))).Error?.Code == "REQUEST_CONFLICT",
            "backtest key compares the frozen request");
        Check((await Call(another, "get_job", new { jobId = job.ToString() })).Error?.Code == "NOT_FOUND",
            "clients cannot query or cancel each other's jobs");
        var cancelled = (await Call(full, "start_backtest", Backtest("test.cancel", draft.Id, draft.SourceHash, data.Id)))
            .Data!.Value.GetProperty("jobId").GetGuid();
        Check((await Call(full, "cancel_job", new { jobId = cancelled.ToString() })).Data!.Value.GetProperty("state").GetString() == "cancelled",
            "queued cancellation is durable");
        runtime.Start();
        for (var i = 0; i < 30 && store.FindJob(job)?.State is "queued" or "running"; i++)
            await Task.Delay(100, token);
        var result = (await Call(full, "get_job", new { jobId = job.ToString() })).Data!.Value;
        Check(result.GetProperty("state").GetString() == "completed" && result.GetProperty("validationId").GetGuid() == report.Id
            && result.GetProperty("windows").GetArrayLength() == 3, "background worker attaches the validation to the originating job");

        Task<BridgeReply> Call(ClientGrant grant, string name, object arguments) => BridgeProtocol.SendAsync(
            new(Guid.NewGuid().ToString("N"), grant.Id, grant.Credential, name,
                JsonSerializer.SerializeToElement(arguments, BridgeProtocol.Json)), token, pipeName);
    }
}
