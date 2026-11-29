using System.Globalization;
using System.IO;
using System.Text.Json;
using DumbTrader.Mcp;
using DumbTrader.Services;
using DumbTrader.StrategyWorker;

internal static partial class StrategyResearchChecks
{
    internal static async Task VerifyAutomationAsync(string folder, CancellationToken token)
    {
        var root = Path.Combine(folder, "automation");
        Directory.CreateDirectory(root);
        var clock = new FixtureClock(new DateTimeOffset(2028, 1, 3, 7, 0, 0, TimeSpan.Zero));
        const string instrument = "Stock/KOSPI/000001";
        var writer = new FixtureFactory(Path.Combine(root, "market.db"));
        await using (var db = writer.CreateDbContext())
        {
            db.EnsureCreatedAndExtended();
            db.Stocks.Add(new() { shcode = "000001", hname = "Automation fixture", gubun = "1" });
            await db.SaveChangesAsync(token);
        }
        var store = new ResearchStore(Path.Combine(root, "research.db"));
        var repo = new StrategyCandidateRepository(Path.Combine(root, "artifacts"));
        repo.SaveOptions(new() { CliPath = Path.Combine(AppContext.BaseDirectory, "MarketRead.Tests.exe"),
            TimeoutSeconds = 10, MaxQuantity = 3, StockCosts = new(.25, 1), MinTradesPerWindow = 1 });
        var settings = new ResearchOptionsStore(Path.Combine(root, "settings.dpapi"));
        var options = new ResearchOptions(Analyze: true, Model: "lab-fixture", AutomatePaper: true);
        settings.Save(options);
        var market = new MarketReadService(new MarketReadContextFactory(Path.Combine(root, "market.db")),
            new MarketReadState(clock), new ReadSnapshots(clock), clock);
        var workers = new ReplayFixtureFactory();
        var compiler = new StrategyCompiler();
        var lab = new StrategyLabService(store, settings, repo, market, new CodexStrategyGenerator(repo),
            workers, new ResearchDatasetCapture(market, repo), compiler, clock, Path.Combine(root, "drafts"));
        var operations = new StrategyOperationsService(store, lab, clock);
        var planner = new AutomatedStrategyPlanner(store, lab, operations, clock, new LoggingService());
        var source = Decide("select", clock.Now.AddHours(5));

        await planner.StepAsync(options with { AutomatePaper = false }, token);
        Check(store.StrategyPlans().Length == 0, "automatic advancement is opt-in");
        await Step();
        var id = store.StrategyPlans().Single().Id;
        Check(store.StrategyPlan(id)?.DecisionId == source, "automation persists the originating decision");
        await Step();
        Check(Lease(2, false) is null, "manual queue lease cannot run auto research while disabled");
        var generate = Lease(2)!;
        Check(generate.Job.Request.Kind == "auto_draft", "automatic draft enters the existing budgeted queue");
        await planner.RunModelJobAsync(generate, false, token);
        Check(store.Draft(id)?.Draft.DecisionId == source, "generated draft is saved under the durable workflow ID");
        await Step();
        await Step();
        Check(Lease(1) is null, "draft consumes one shared daily Codex call");
        var review = Lease(2)!;
        Check(review.Job.Request.Kind == "auto_review", "automatic review is kept in the shared model budget");
        await planner.RunModelJobAsync(review, false, token);
        await Step();
        await Step();
        Check(store.StrategyPlan(id) is { State: "samples" } && Lease(2, backtest: true) is null,
            "automatic replay waits for the full post-generation sample");

        var day = DailyResearchMemory.KoreaDay(clock.Now);
        await using (var db = writer.CreateDbContext())
        {
            for (var index = 0; index < 92; index++)
            {
                day = NextTradingDay(day);
                var close = index % 2 == 0 ? 90 : 125;
                var open = index % 2 == 0 ? 115 : 100;
                db.StockChartDatas.Add(new() { shcode = "000001", date = day.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
                    open = open, high = 125, low = 90, close = close, jdiff_vol = 100,
                    ReceivedAtUtc = DailyResearchMemory.Start(day).AddHours(15.6).UtcDateTime });
            }
            await db.SaveChangesAsync(token);
        }
        clock.Now = DailyResearchMemory.Start(day).AddHours(16);
        await Step();
        var replay = Lease(0, backtest: true)!;
        Check(replay.Job.Request.Kind == "auto_backtest", "automation fixes its dataset before entering the replay queue");
        var job = ResearchJson.Read<BacktestJobInput>(replay.Job.Request.InputJson);
        var report = await lab.BacktestAsync(job.DraftId, job.DatasetId, token, replay.Job.Request.AsOfUtc);
        Check(report.Passed && store.CompleteBacktest(replay, report, clock.Now), "automatic replay passes and persists a job result");
        await Step();
        await Step();
        var shadow = store.StrategyPlan(id)!.ShadowId!.Value;

        using var engine = new StrategyOperationEngine(store, workers, repo, compiler, clock, researchSettings: settings);
        var observed = new List<OperationCandle>();
        for (var index = 0; index < 10; index++)
        {
            day = NextTradingDay(day);
            await Publish(shadow, day, 90);
        }
        await Step();
        Check(store.StrategyPlan(id) is { State: "shadow", PaperId: null } &&
            store.RunReport(shadow)!.ShadowQualified, "qualified shadow cannot promote using the original expired market assessment");
        var refreshed = Decide("maintain", clock.Now.AddDays(2));
        await Step();
        var paper = store.StrategyPlan(id)!.PaperId!.Value;
        var run = store.Run(paper)!;
        Check(run.Checkpoint.Authorization?.DecisionId == refreshed && store.StrategyPlans().Length == 1 &&
            run.Definition.ValidationId == report.Id, "fresh judgment admits the validated version without repeating generation");
        day = NextTradingDay(day);
        await Publish(paper, day, 90);
        var order = store.Run(paper)?.Checkpoint.Order;
        Check(order?.Authorization?.DecisionId == refreshed, "new simulated order pins the current market judgment");
        clock.Now = DailyResearchMemory.Start(NextTradingDay(day.AddDays(2))).AddHours(10);
        var eventAt = clock.Now;
        Check(engine.ProcessTrade(store.Run(paper)!, new("Stock", "000001", eventAt, eventAt, 100, 3, "expired-approval"))
            && store.RunReport(paper)!.Fills == 0 && store.Run(paper)!.Checkpoint.Order is null,
            "approved generation and pending order cannot fill after the judgment expires");
        Decide("exclude", clock.Now.AddHours(10));
        await Step();
        Check(store.Run(paper)?.Checkpoint.State == "stopped" && store.StrategyPlan(id)?.State == "closed",
            "new exclusion stops the automatic run");
        Console.WriteLine("Automatic research, shared budget, shadow proof and expiry checks passed.");
        return;

        ResearchLease? Lease(int budget, bool automate = true, bool backtest = false)
            => store.LeaseNext(clock.Now, TimeSpan.FromMinutes(3), DailyResearchMemory.Start(DailyResearchMemory.KoreaDay(clock.Now)),
                budget, backtest, automate);

        async Task Step()
        {
            clock.Now = clock.Now.AddSeconds(31);
            await planner.StepAsync(options, token);
        }

        async Task Publish(Guid runId, DateOnly date, double close)
        {
            var open = DailyResearchMemory.Start(date).AddHours(9);
            clock.Now = open.AddHours(6.5).AddSeconds(5);
            observed.Add(new(new WorkerBar(open, open.AddHours(6.5), 100, 125, 85, close, 100), clock.Now));
            await engine.EvaluateAsync(store.Run(runId)!, observed, token);
        }

        Guid Decide(string action, DateTimeOffset validUntil)
        {
            var id = Guid.NewGuid();
            var data = new ResearchCandidate(instrument, id.ToString("N"), "1d", "ready", 100, 2, 1, 5, clock.Now.AddHours(-1),
                JsonSerializer.SerializeToElement(new { close = 100 }, BridgeProtocol.Json));
            var queued = store.Enqueue(new($"automation/fixture/{id:N}", "briefing", "watchlist", clock.Now, clock.Now.AddMinutes(6),
                ResearchJson.Write(new ResearchAnalysisInput([data], [], null, null, 1)), 200), clock.Now)!;
            var lease = Lease(20)!;
            Check(lease.Job.Id == queued.Id, "fixture briefing got the expected lease");
            var judgment = new ResearchJudgment(instrument, action, [data.EvidenceId], [], "기준 관측", "보류 조건", [], validUntil, "다음 완성봉");
            Check(store.Complete(lease, new(id, queued.Id, clock.Now,
                ResearchJson.Write(new ResearchAnalysisResult("정규장 판단", "관측값 요약", [judgment], [])))), "fixture decision stored");
            return id;
        }
    }
}
