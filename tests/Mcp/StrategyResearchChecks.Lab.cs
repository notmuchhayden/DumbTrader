using System.IO;
using System.Text.Json;
using DumbTrader.Mcp;
using DumbTrader.Models;
using DumbTrader.Services;
using DumbTrader.StrategyWorker;
using DumbTrader.ViewModels;
using WorkerSignal = DumbTrader.StrategyWorker.ScriptResult;

internal static partial class StrategyResearchChecks
{
    internal const string StrategyFixtureSource = """
        if (Position == 0 && Bar.Close < 95) return new ScriptResult(true, "BUY", 3);
        if (Position > 0 && Bar.Close > 120) return new ScriptResult(true, "SELL", 1);
        return new ScriptResult(true, "HOLD", 0);
        """;

    internal static async Task VerifyLabAsync(string folder, CancellationToken token)
    {
        var start = new DateTimeOffset(2026, 11, 24, 0, 0, 0, TimeSpan.Zero);
        var clock = new FixtureClock(start);
        var researchFolder = Path.Combine(folder, "lab");
        var store = new ResearchStore(Path.Combine(researchFolder, "research.db"));
        var snapshotId = Guid.NewGuid().ToString("N");
        const string id = "Stock/KOSPI/000001";
        var known = new ResearchCandidate(id, snapshotId, "1d", "ready", 100, 10, 1, 100, start.AddDays(-1),
            JsonSerializer.SerializeToElement(new { bars = new[] { new { close = 100 } } }, BridgeProtocol.Json));
        var input = ResearchJson.Write(new ResearchAnalysisInput([known], [], null, null, 1));
        var job = store.Enqueue(new("fixture/lab", "briefing", id, start, start.AddHours(1), input), start)!;
        var lease = store.LeaseNext(start, TimeSpan.FromMinutes(3), start.AddHours(-1), 12)!;
        var judgment = new ResearchJudgment(id, "select", [snapshotId], [], "외부 검증용 가설", "무효 조건",
            [], start.AddDays(1), "종료 후");
        var decision = new ResearchDecision(Guid.NewGuid(), job.Id, start.AddSeconds(10),
            ResearchJson.Write(new ResearchAnalysisResult("fixture", "fixture", [judgment], [])));
        Check(store.Complete(lease, decision), "decision fixture stored");
        clock.Now = start.AddSeconds(15);
        var settings = new ResearchOptionsStore(Path.Combine(researchFolder, "options.dpapi"));
        settings.Save(new(Model: "lab-fixture"));
        var repository = new StrategyCandidateRepository(Path.Combine(researchFolder, "artifacts"));
        repository.SaveOptions(new() { CliPath = Path.Combine(AppContext.BaseDirectory, "MarketRead.Tests.exe"), TimeoutSeconds = 10 });
        var market = new MarketReadService(new MarketReadContextFactory(Path.Combine(folder, "fixture.db")),
            new MarketReadState(clock), new ReadSnapshots(clock), clock);
        var workers = new ReplayFixtureFactory();
        var draftFiles = Path.Combine(researchFolder, "drafts");
        var service = new StrategyLabService(store, settings, repository, market, new CodexStrategyGenerator(repository),
            workers, new ResearchDatasetCapture(market, repository), new StrategyCompiler(), clock, draftFiles);
        var draft = await service.GenerateAsync(decision.DecisionId, id, token);
        Check(draft.DecisionId == decision.DecisionId && draft.InformationCutoffUtc == clock.Now &&
            !Path.IsPathRooted(draft.FileName) && service.SourceMatches(draft) &&
            repository.ReadArtifact(draft.Id, "research-draft-prompt.txt").Contains(snapshotId),
            "draft is linked to a decision and its frozen evidence");
        var review = await service.ReviewAsync(draft.Id, token);
        Check(review.Passed && review.SourceHash == draft.SourceHash, "source-bound review");

        var bars = Enumerable.Range(0, 92).Select(index =>
        {
            var at = start.AddDays(index - 2);
            var open = index % 2 == 0 ? 115 : 100;
            var close = index % 2 == 0 ? 90 : 125;
            return new WorkerBar(at, at.AddHours(6), open, 125, 90, close, 100);
        }).ToArray();
        // The day that contains the generation instant is warm-up only if its candle had already closed.
        bars = bars.Where(bar => bar.OpensAtUtc >= draft.InformationCutoffUtc || bar.ClosesAtUtc <= draft.InformationCutoffUtc).ToArray();
        var extraAt = start.AddDays(92);
        bars = [.. bars, new(extraAt, extraAt.AddHours(6), 100, 125, 90, 125, 100)];
        var policy = new ResearchReplayPolicy(10000, new(0.25, 1), 3, 1, .10);
        var hash = ResearchDatasetCapture.Hash(draft, bars, policy, null, null);
        var data = store.SaveDataset(new(Guid.NewGuid(), hash, draft.Id, bars[^1].ClosesAtUtc, bars, policy, null, null));
        clock.Now = data.AsOfUtc.AddMinutes(1);
        var report = await service.BacktestAsync(draft.Id, data.Id, token);
        Check(report.Passed && report.Windows.Length == 3 && report.Windows.All(window =>
                    window.FromUtc >= draft.InformationCutoffUtc && window.Candidate.Metrics.Trades > 0 &&
                    window.Candidate.Events.Any(item => item.State == "filled" && item.FillUtc > item.SignalUtc)),
            "walk-forward and holdout use only future samples and fill on the next open");
        var repeated = await service.BacktestAsync(draft.Id, data.Id, token);
        Check(repeated.Id == report.Id && repeated.DatasetHash == data.Hash, "replays reuse the fixed validation");
        var final = report.Windows[^1];
        var chart = ResearchChartDataAdapter.Validation(draft, data, repeated.Windows[^1]);
        Check(chart.Traces.Count == final.Candidate.ExaminedBars && chart.Traces.All(point =>
            point.Value == chart.Bars.Single(b => b.Key == point.Key).Close) &&
            chart.Markers.Any(m => m.Kind == DumbTrader.Charts.ChartMarkerKind.Entry) &&
            chart.Markers.All(m => chart.Traces.Any(t => t.Strategy == m.Strategy)),
            "stored candidate chart joins actual evaluated values and trade markers to the recorded bars");
        var altered = policy with { MaxQuantity = 2 };
        var alteredData = store.SaveDataset(new(Guid.NewGuid(),
            ResearchDatasetCapture.Hash(draft, bars, altered, null, null), draft.Id, data.AsOfUtc, bars, altered, null, null));
        Check(!store.ClaimFinalWindow(draft, alteredData, final.FromUtc, final.ThroughUtc),
            "changing policy cannot reuse the sealed range");
        await VerifyCommandsAsync(researchFolder, store, settings, repository, market, service, draft, data, report, clock, token);
        await VerifyOperationsAsync(researchFolder, store, repository, market, service, draft, data, report, clock, token);

        var file = Path.Combine(draftFiles, draft.Id.ToString("N"), draft.FileName);
        await File.AppendAllTextAsync(file, "\n// changed on disk", token);
        Check(!service.SourceMatches(draft), "on-disk changes invalidate a prior verified draft");
        try
        {
            await service.BacktestAsync(draft.Id, data.Id, token);
            throw new Exception("Expected source hash rejection.");
        }
        catch (InvalidOperationException error) { Check(error.Message.Contains("소스가 변경"), "source change blocks stored report reuse"); }
        var edited = service.SaveEditedVersion(draft.Id, service.ReadSource(draft));
        Check(edited.Id != draft.Id && edited.ParentId == draft.Id && edited.InformationCutoffUtc > draft.InformationCutoffUtc
            && store.DraftReview(edited.Id) is null, "new version requires a fresh review and new holdout");
        Console.WriteLine("Decision-to-draft and chronological strategy validation checks passed.");
    }

    private sealed class ReplayFixtureFactory : IStrategyWorkerFactory
    {
        public Task<IStrategyWorkerSession> OpenAsync(CancellationToken token) =>
            Task.FromResult<IStrategyWorkerSession>(new ReplayFixtureSession());
    }

    private sealed class ReplayFixtureSession : IStrategyWorkerSession
    {
        public Task<WorkerReply> CompileAsync(string source, CancellationToken token) => Task.FromResult(new WorkerReply(true, []));
        public Task<WorkerSignal> StepAsync(WorkerInput input, CancellationToken token)
        {
            Check(input.History.All(bar => bar.ClosesAtUtc <= input.Bar.OpensAtUtc), "candidate cannot see a later bar");
            var signal = input.Position == 0 && input.Bar.Close < 95 ? new WorkerSignal(true, "BUY", 3) :
                input.Position > 0 && input.Bar.Close > 120 ? new WorkerSignal(true, "SELL", 1) : new WorkerSignal(true, "HOLD", 0);
            return Task.FromResult(signal with { Traces = [new("평가 가격", WorkerTraceKind.Line, input.Bar.Close)] });
        }
        public void Dispose() { }
    }
}
