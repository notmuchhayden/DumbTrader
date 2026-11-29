using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using DumbTrader.Mcp;
using DumbTrader.Services;

internal static class ResearchChecks
{
    internal static async Task RunAsync(string root, CancellationToken token)
    {
        var now = At("2026-11-26T23:00:00Z"); // Nov 27, 08:00 Korea.
        var day = DailyResearchMemory.KoreaDay(now);
        var clockDep = new FixtureClock(now);
        var storePath = Path.Combine(root, "research-phase2", "research.db");
        var store = new ResearchStore(storePath);
        var optionsPath = Path.Combine(root, "research-phase2", "options.dpapi");
        var config = new ResearchOptionsStore(optionsPath);
        var options = new ResearchOptions(Collect: true, Analyze: true, EcosKey: new('A', 32),
            DartKey: new('D', 40), FredKey: new('F', 32), IncludeExternalEvidence: true, Model: "research-fixture");
        config.Save(options);
        Check(new ResearchOptionsStore(optionsPath).Load() == options
            && File.ReadAllBytes(optionsPath).AsSpan().IndexOf(System.Text.Encoding.UTF8.GetBytes(options.EcosKey)) < 0,
            "research provider keys survive restart in DPAPI storage");

        using var handler = new ProviderFixture();
        using var http = new HttpClient(handler);
        var sources = new OfficialMarketSources(http);
        var feed = new MarketReadState(clockDep);
        feed.SetStockWatchlist(["000001"]);
        await new MarketSourceCollector(store, sources, feed, clockDep).PollAsync(options, token);
        Check(handler.CallCount == 4, "one ECOS call, one FRED call and two DART pages");
        var data = store.EvidenceAsOf(now, now.AddHours(-1), requireExactPublication: false);
        Check(data.Count == 4 && data.Count(item => item.SourceId == "DART") == 2
            && data.All(item => item.PublishedAtUtc is null) && data.Any(item => item.Subject == "Stock/000001"),
            "official adapter selection and publication precision");
        Check(store.EvidenceAsOf(now, now.AddHours(-1), requireExactPublication: true).Count == 0,
            "day-only and unknown observations excluded from intraday");
        Check(store.EvidenceAsOf(now.AddTicks(-1), now.AddHours(-1), false).Count == 0,
            "later observation not available at an earlier cutoff");
        await new MarketSourceCollector(store, sources, feed, clockDep).PollAsync(options, token);
        Check(handler.CallCount == 4, "poll intervals are enforced after restart");
        var revisedAt = now.AddHours(6);
        clockDep.Now = revisedAt;
        handler.EcosValue = "2.75";
        await new MarketSourceCollector(new ResearchStore(storePath), sources, feed, clockDep).PollAsync(options, token);
        var oldRate = store.EvidenceAsOf(now, now.AddHours(-1), false).Single(item => item.SourceId == "ECOS");
        var newRate = store.EvidenceAsOf(revisedAt, now.AddHours(-1), false).Single(item => item.SourceId == "ECOS");
        Check(oldRate.Value == "2.50" && oldRate.Revision == 1 && newRate.Value == "2.75" && newRate.Revision == 2
            && store.FindEvidence(oldRate.EvidenceId)?.Revision == 1,
            "revision history preserves what was known at both cutoffs");
        Check(store.EvidenceAsOf(revisedAt, now.AddHours(-1), false).Count == 4,
            "identical DART and FRED responses are deduplicated");

        var oldMemory = new DailyResearchMemory(store, Path.Combine(root, "research-memory"));
        var baseline = oldMemory.Synchronize(revisedAt);
        var frozen = new ResearchAnalysisInput([], [newRate], null, null, 0);
        var request = new ResearchJobRequest("brief/test", "briefing", "Watchlist", revisedAt,
            revisedAt.AddHours(3), ResearchJson.Write(frozen), 20);
        var first = store.Enqueue(request, revisedAt)!;
        var duplicate = new ResearchStore(storePath).Enqueue(request with { Subject = "Changed" }, revisedAt)!;
        Check(first.Id == duplicate.Id && duplicate.Request.Subject == "Watchlist", "one durable job per cause");
        var budgetStart = DailyResearchMemory.Start(day);
        var previousLease = store.LeaseNext(revisedAt, TimeSpan.FromMinutes(1), budgetStart, 3)!;
        Check(store.StartAttempt(previousLease, revisedAt, "fixture", null, "first", "hash"), "queued attempt is durable");
        Check(new ResearchStore(storePath).LeaseNext(revisedAt, TimeSpan.FromMinutes(1), budgetStart, 3) is null,
            "a second worker cannot lease while the first lease is live");

        var recoveredAt = revisedAt.AddMinutes(2);
        clockDep.Now = recoveredAt;
        var reopened = new ResearchStore(storePath);
        var recovered = reopened.LeaseNext(recoveredAt, TimeSpan.FromMinutes(2), budgetStart, 3)!;
        Check(recovered.Job.Id == first.Id && recovered.Job.Attempts == 2 && recovered.Token != previousLease.Token,
            "expired worker lease is recovered without duplicating the job");
        Check(!reopened.Complete(previousLease, new(Guid.NewGuid(), first.Id, recoveredAt,
            ResearchJson.Write(new ResearchAnalysisResult("Old", "Old", [], [])))), "expired worker cannot commit a decision");

        var repository = new StrategyCandidateRepository(Path.Combine(root, "research-cli"));
        repository.SaveOptions(new() { CliPath = Path.Combine(AppContext.BaseDirectory, "MarketRead.Tests.exe"),
            Model = "research-fixture", TimeoutSeconds = 10 });
        await new ResearchAnalysis(reopened, repository, new CodexStrategyGenerator(repository), clockDep)
            .RunAsync(recovered, options, token);
        var decision = reopened.DecisionForJob(first.Id)!;
        Check(decision is not null && ResearchJson.Read<ResearchAnalysisResult>(decision.Body).Title == "Fixture briefing",
            "durable planner job can run the actual Codex process adapter");
        var next = reopened.Enqueue(new("brief/cancel", "briefing", "Watchlist", recoveredAt, recoveredAt.AddHours(1),
            ResearchJson.Write(frozen)), recoveredAt)!;
        Check(reopened.Cancel(next.Id) && !reopened.Cancel(next.Id), "job cancellation is idempotent");
        var queued = reopened.Enqueue(new("brief/budget", "briefing", "Watchlist", recoveredAt, recoveredAt.AddHours(1),
            ResearchJson.Write(frozen)), recoveredAt)!;
        Check(reopened.LeaseNext(recoveredAt, TimeSpan.FromMinutes(2), budgetStart, 2) is null
            && reopened.Jobs().Single(row => row.Id == queued.Id).State == "queued",
            "durable Codex call allowance survives restart");

        var projected = oldMemory.Synchronize(recoveredAt);
        Check(projected.Revision > baseline.Revision && projected.Body.Contains(decision!.DecisionId.ToString()),
            "memory is refreshed after a decision commits");
        var later = DailyResearchMemory.Start(day.AddDays(3)).AddHours(1);
        var memory = new DailyResearchMemory(reopened, Path.Combine(root, "research-memory"));
        var latest = memory.Synchronize(later);
        Check(reopened.Memory(day)?.Status == "확정" && latest.Day == day.AddDays(3)
            && reopened.Memory(day.AddDays(1))?.Status == "분석 미실행"
            && reopened.Memory(day.AddDays(2))?.Status == "분석 미실행"
            && latest.PreviousHash == reopened.Memory(day.AddDays(2))?.Hash,
            "KST rollover restores missed days and preserves the handoff chain");
        var prior = reopened.Memory(day.AddDays(2))!;
        var fileName = "MEMORY_" + prior.Day.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".md";
        await File.WriteAllTextAsync(Path.Combine(root, "research-memory", fileName), "invalid", token);
        var afterRestart = new DailyResearchMemory(reopened, Path.Combine(root, "research-memory"));
        var repaired = afterRestart.Synchronize(later.AddMinutes(10));
        Check(afterRestart.LastRestored == prior.Day && repaired.Hash == latest.Hash && repaired.Revision == latest.Revision
            && afterRestart.Handoff(latest.Day)?.Hash == prior.Hash, "repair restores the exact earlier memory without another revision");
        var service = new ResearchReadService(reopened);
        var response = service.Read(MarketTools.All.Single(tool => tool.Name == "get_decision"),
            JsonSerializer.SerializeToElement(new { decisionId = decision!.DecisionId.ToString() }));
        Check(JsonSerializer.SerializeToElement(response, BridgeProtocol.Json).GetProperty("decisionId").GetGuid() == decision.DecisionId,
            "research decision is visible through the read model");
        await VerifyPlannerAsync(root, token);
        VerifyHypothesisHandoff(root);
        VerifyPaperDateBoundary(root);
        Console.WriteLine("Research collection, queue, and daily memory checks passed.");
    }

    private static async Task VerifyPlannerAsync(string root, CancellationToken token)
    {
        var now = At("2026-11-24T08:05:00Z");
        var clock = new FixtureClock(now);
        var store = new ResearchStore(Path.Combine(root, "scheduled", "research.db"));
        var state = new MarketReadState(clock);
        state.SetStockWatchlist(["000001"]);
        var snapshots = new ReadSnapshots(clock);
        var market = new MarketReadService(new MarketReadContextFactory(Path.Combine(root, "fixture.db")), state, snapshots, clock);
        var memory = new DailyResearchMemory(store, Path.Combine(root, "scheduled", "memory"));
        var planner = new ResearchPlanner(store, memory, market, snapshots, clock);
        var options = new ResearchOptions(Analyze: true);
        var day = DailyResearchMemory.KoreaDay(now);
        var sourceLease = store.ClaimSource("fixture", day, now.AddMinutes(-1), TimeSpan.FromMinutes(2), 3)!.Value;
        store.FinishSource("fixture", sourceLease, now.AddSeconds(-10), now.AddHours(1), "ok",
        [
            new("exact1", "Macro/FIX", "2026-11-24", day, now.AddMinutes(-1), "1", "%", "Exact",
                "https://example.test/fixture", "timestamp"),
            new("day1", "Stock/000001", "2026-11-24", day, null, "1", "corp_code", "Daily",
                "https://example.test/fixture", "date_precision")
        ]);
        memory.Synchronize(now);
        await planner.ScheduleBriefingAsync(options, now, token);
        await planner.ScheduleBriefingAsync(options, now, token);
        var briefing = store.Jobs().Single();
        var plan = ResearchJson.Read<ResearchAnalysisInput>(briefing.Request.InputJson);
        Check(plan.Instruments.Length == 3 && plan.Observations.Length == 0
            && plan.Instruments.Any(row => row.InstrumentId == "Stock/KOSPI/000001"),
            "real scheduler freezes both markets and respects the provider-sharing setting");
        var signal = new ObservedSignal(Guid.NewGuid(), "Stock", "000001", now, "live", "BUY", 1, "fixture-source");
        await planner.ScheduleSignalAsync(signal, options with { IncludeExternalEvidence = true }, token);
        await planner.ScheduleSignalAsync(signal with { Id = Guid.NewGuid() }, options with { IncludeExternalEvidence = true }, token);
        var triggered = store.Jobs().Single(row => row.Request.Kind == "signal");
        var input = ResearchJson.Read<ResearchAnalysisInput>(triggered.Request.InputJson);
        Check(input.Signal?.Id == signal.Id && input.Instruments.Length == 1 && input.Observations.Single().ExternalId == "exact1"
            && store.FindSnapshotEvidence(input.Instruments[0].EvidenceId)?.InstrumentId == input.Instruments[0].InstrumentId,
            "signal triggers deduplicate and attach only eligible, durable evidence");
        clock.Now = now.AddMinutes(5);
        var lease = store.LeaseNext(clock.Now, TimeSpan.FromMinutes(1), DailyResearchMemory.Start(day), 5);
        Check(lease?.Job.Id == briefing.Id && store.Jobs().Single(row => row.Id == triggered.Id).State == "expired",
            "expired signal never reaches Codex");

        var grants = new ClientGrants(Path.Combine(root, "scheduled", "clients.dpapi"));
        var research = grants.Issue("Research", ReadScope.Research);
        var status = grants.Issue("Status", ReadScope.Status);
        grants.SetEnabled(true);
        var pipe = $"DumbTrader.ResearchTests.{Guid.NewGuid():N}";
        using var bridge = new MarketPipeBridge(grants, market, new LoggingService(), new ResearchReadService(store));
        bridge.Start(pipe);
        var tools = await Read(research, BridgeProtocol.ListTool, new { });
        Check(tools.Data is { } restricted && restricted.GetArrayLength() == 3, "research grant exposes only the three research tools");
        var denied = await Read(status, "get_daily_memory", new { date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) });
        Check(denied.Error?.Code == "FORBIDDEN", "status grant cannot read research memory");
        var memoryResult = await Read(research, "get_daily_memory", new { date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) });
        Check(memoryResult.Data is { } data && data.GetProperty("memory").GetProperty("hash").GetString() == memory.Read(day)?.Hash,
            "research grant reads the projected memory version");
        async Task<BridgeReply> Read(ClientGrant grant, string name, object arguments) =>
            await BridgeProtocol.SendAsync(new(Guid.NewGuid().ToString("N"), grant.Id, grant.Credential, name,
                JsonSerializer.SerializeToElement(arguments)), token, pipe);
    }

    private static void VerifyHypothesisHandoff(string root)
    {
        var now = At("2026-11-23T23:00:00Z");
        var day = DailyResearchMemory.KoreaDay(now);
        var store = new ResearchStore(Path.Combine(root, "handoff", "research.db"));
        var memory = new DailyResearchMemory(store, Path.Combine(root, "handoff", "memory"));
        var decisionId = Guid.NewGuid();
        var item = new ResearchJudgment("OFuture/CME/FIX", "select", ["fixture"], [], "Volume hypothesis",
            "Invalid if volume falls", [], now.AddDays(3), "Check at next close");
        var payload = ResearchJson.Write(new ResearchAnalysisResult("Fixture", "Open hypothesis", [item], []));
        var job = store.Enqueue(new("handoff", "briefing", "Watchlist", now, now.AddMinutes(10), "{}"), now)!;
        var lease = store.LeaseNext(now, TimeSpan.FromMinutes(1), DailyResearchMemory.Start(day), 3)!;
        Check(store.Complete(lease, new(decisionId, job.Id, now.AddSeconds(20), payload)), "initial hypothesis stored");
        memory.Synchronize(now.AddMinutes(1));
        var dayThree = day.AddDays(2);
        memory.Synchronize(DailyResearchMemory.Start(dayThree).AddHours(6));
        var handoff = memory.Handoff(dayThree);
        Check(handoff?.OpenHypotheses.Single().DecisionId == decisionId &&
              handoff.OpenHypotheses.Single().Invalidation == item.Invalidation &&
              memory.Read(day.AddDays(1))?.Status == "분석 미실행",
            "open hypothesis keeps the original decision ID across a missed date");
    }

    private static void VerifyPaperDateBoundary(string root)
    {
        var path = Path.Combine(root, "paper-boundary", "research.db");
        var startup = new ResearchStore(path);
        _ = startup.Sources();
        using (var db = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
               { DataSource = path }.ToString()))
        {
            db.Open();
            using var old = db.CreateCommand();
            old.CommandText = "DROP TABLE PaperFills; PRAGMA user_version=1;";
            old.ExecuteNonQuery();
        }
        var store = new ResearchStore(path);
        var memory = new DailyResearchMemory(store, Path.Combine(root, "paper-boundary", "memory"));
        var midnight = At("2026-11-24T15:00:00Z");
        var yesterday = DailyResearchMemory.KoreaDay(midnight.AddTicks(-1));
        var first = new ResearchPaperFill(Guid.NewGuid(), Guid.NewGuid(), "OFuture", "NIGHT", "version-a",
            midnight.AddSeconds(-10), new DateTime(2026, 11, 24, 23, 15, 0), 0, 2, 100);
        var second = first with { EventId = Guid.NewGuid(), ObservedAtUtc = midnight.AddSeconds(2), Before = 2, After = 1, Price = 102 };
        store.RecordPaperFill(first);
        store.RecordPaperFill(first);
        memory.Synchronize(midnight.AddSeconds(-1));
        store.RecordPaperFill(second);
        var today = memory.Synchronize(midnight.AddMinutes(1));
        var prior = memory.Read(yesterday)!;
        Check(prior.Body.Contains(first.EventId.ToString()) && !prior.Body.Contains(second.EventId.ToString())
            && today.Body.Contains(second.EventId.ToString()) && today.Body.Contains("2 → 1")
            && store.PaperPositions(midnight.AddTicks(-1)).Single().After == 2
            && store.PaperPositions(midnight.AddMinutes(1)).Single().After == 1,
            "paper fill migration and Korea midnight position separation");
    }

    private static DateTimeOffset At(string input) => DateTimeOffset.Parse(input, CultureInfo.InvariantCulture);
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class ProviderFixture : HttpMessageHandler
    {
        private int _calls;
        internal int CallCount => _calls;
        internal string EcosValue { get; set; } = "2.50";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            var url = request.RequestUri ?? throw new InvalidOperationException("Missing fixture URI.");
            var body = url.Host switch
            {
                "ecos.bok.or.kr" => "{\"StatisticSearch\":{\"row\":[{\"TIME\":\"202611\",\"DATA_VALUE\":\"" + EcosValue + "\",\"UNIT_NAME\":\"%\"}]}}",
                "api.stlouisfed.org" => """{"observations":[{"date":"2026-10-01","value":"4.10"},{"date":"2026-11-01","value":"."}]}""",
                "opendart.fss.or.kr" when url.Query.Contains("page_no=2", StringComparison.Ordinal) => """
                    {"status":"000","total_page":2,"list":[{"stock_code":"000001","corp_code":"00000001",
                       "rcept_no":"20261126000002","report_nm":"정정 보고","rcept_dt":"20261126"}]}
                    """,
                "opendart.fss.or.kr" => """
                    {"status":"000","total_page":2,"list":[{"stock_code":"000001","corp_code":"00000001",
                       "rcept_no":"20261125000001","report_nm":"최초 보고","rcept_dt":"20261125"}]}
                    """,
                _ => throw new InvalidOperationException("Unexpected source.")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }
}
