using System.IO;
using System.Text.Json;
using DumbTrader.Mcp;
using DumbTrader.Services;
using DumbTrader.StrategyWorker;
using Microsoft.Data.Sqlite;

internal static partial class StrategyResearchChecks
{
    private static async Task VerifyOperationsAsync(string folder, ResearchStore store, StrategyCandidateRepository repository,
        MarketReadService market, StrategyLabService lab, ResearchStrategyDraft draft, ResearchDataset data,
        ResearchValidation validation, FixtureClock clock, CancellationToken token)
    {
        using var engine = new StrategyOperationEngine(store, new ReplayFixtureFactory(), repository, new StrategyCompiler(), clock);
        var operations = new StrategyOperationsService(store, lab, clock);
        Failure("SHADOW_REQUIRED", () => operations.Start(validation.Id, "ledger", "paper"));
        var shadow = operations.Start(validation.Id, "ledger", "shadow");
        var observed = new List<OperationCandle>();
        var day = DailyResearchMemory.KoreaDay(clock.Now);
        for (var index = 0; index < 10; index++)
        {
            day = NextTradingDay(day);
            await Observe(engine, shadow.Definition.Id, day, index % 2 == 0 ? 90 : 100);
        }
        var shadowReport = store.RunReport(shadow.Definition.Id)!;
        var chart = DumbTrader.ViewModels.ResearchChartDataAdapter.Operation(shadowReport);
        Check(chart.Bars.Count == 10 && chart.Traces.Count == 10 && chart.Markers.Count == 5 &&
            chart.Traces.All(point => chart.Bars.Any(b => b.Key == point.Key && b.Close == point.Value)),
            "shadow chart persists every evaluated candle including HOLD, and plots only action markers");
        Check(shadowReport.ShadowQualified && shadowReport.Run.Checkpoint.Bars == 10 &&
            shadowReport.Run.Checkpoint.Signals == 5 && shadowReport.Fills == 0, "ten closed bars qualify from one observation per timestamp");
        await VerifyPairedOperationsAsync(folder, lab, repository, validation, shadow, clock.Now, token);
        var paper = operations.Start(validation.Id, "ledger", "paper", draft.InstrumentId);
        var id = paper.Definition.Id;
        day = NextTradingDay(day);
        await Observe(engine, id, day, 90);
        var signalAt = clock.Now;
        var pending = store.Run(id)!;
        Check(pending.Checkpoint.Order is { Remaining: 3, ExitOnly: false }, "stock closed candle creates a durable order for next session");
        Tick(engine, store, id, signalAt.AddSeconds(1), "same session", 100, 3);
        var next = NextTradingDay(day);
        var open = DailyResearchMemory.Start(next).AddHours(9);
        var openingBook = new PerformanceBook("Stock", "000001", open, [99,98], [100,102], [2,3], [1,3]);
        store.SaveMarketObservations([new("Stock", "000001", null, openingBook)]);
        Tick(engine, store, id, open.AddSeconds(-1), "pre-open", 100, 3);
        Tick(engine, store, id, open, "wrong symbol", 100, 3, "000005");
        Check(store.RunReport(id)!.Fills == 0, "paper blocks same-day, preopen and other-symbol quotes");
        Tick(engine, store, id, open, "first lot", 100, 1);
        var reloaded = new ResearchStore(Path.Combine(folder, "research.db"));
        using var afterRestart = new StrategyOperationEngine(reloaded, new ReplayFixtureFactory(), repository, new StrategyCompiler(), clock);
        var beforeFinal = reloaded.Run(id)!;
        Check(beforeFinal.Checkpoint.Position is { Quantity: 1 } &&
            beforeFinal.Checkpoint.Order is { Remaining: 2 }, "partial fill and reservation survive restart");
        Tick(afterRestart, reloaded, id, open, "first lot", 100, 1);
        Check(reloaded.RunReport(id)!.Fills == 1, "duplicate tick is idempotent across restart");
        Tick(afterRestart, reloaded, id, open.AddSeconds(1), "final lots", 103, 2);
        Check(reloaded.Run(id)!.Checkpoint.Position is { Quantity: 3, AveragePrice: 102 } &&
            reloaded.Run(id)!.Checkpoint.Order is null, "second partial fill closes the order at weighted average");

        var changedPolicy = data.Policy with { MaximumDrawdown = .11 };
        var secondDataset = store.SaveDataset(data with
        {
            Id = Guid.NewGuid(), Policy = changedPolicy,
            Hash = ResearchDatasetCapture.Hash(draft, data.Bars, changedPolicy, null, null)
        });
        // A prequalified record lets this test focus on replacement, separately from walk-forward testing.
        var alternate = validation with { Id = Guid.NewGuid(), DatasetId = secondDataset.Id, DatasetHash = secondDataset.Hash };
        store.SaveValidation(alternate);
        var previousProof = store.CreateRun(shadow.Definition with { Id = Guid.NewGuid(), ValidationId = alternate.Id, Account = "PRIOR" });
        Check(store.CommitRun(previousProof, shadowReport.Run.Checkpoint with { State = "stopped" }, []), "qualified proof fixture");
        var stopping = operations.ScheduleReplacement(id, alternate.Id);
        Check(stopping.Checkpoint.State == "stopping" && stopping.Checkpoint.Position?.Quantity == 3 &&
              stopping.Checkpoint.Next?.ValidationId == alternate.Id, "replacement holds the original position owner");
        await Observe(afterRestart, id, next, 125);
        Check(reloaded.Run(id)!.Checkpoint.Order is { ExitOnly: true, Remaining: 3 }, "old version may still close the position");
        var finalOpen = DailyResearchMemory.Start(NextTradingDay(next)).AddHours(9);
        Tick(afterRestart, reloaded, id, finalOpen, "exit partial", 124, 2);
        Check(reloaded.Run(id)!.Checkpoint.State == "stopping" &&
              reloaded.Runs(activeOnly: true).All(run => run.Definition.ValidationId != alternate.Id),
              "replacement waits for the last lot");
        Tick(afterRestart, reloaded, id, finalOpen.AddSeconds(1), "exit final", 127, 1);
        var closed = reloaded.RunReport(id)!;
        var position = closed.Run.Checkpoint.Position!;
        var expectedCosts = 6 * 1.25;
        var entries = reloaded.ExecutionReports(reloaded.ExecutionChoices().Single(c => c.Id == id)).Single();
        var first = entries.Orders[0];
        Check(entries.Orders.Length == 4 && first is { Filled: 1, Remaining: 2, Volume: 1 } &&
              first.SignalId == entries.Orders[1].SignalId && first.Eligible == open && first.BookAt == open &&
              Math.Abs(first.Expected!.Value - 304d/3) < 1e-8 && first.Observed == 100 &&
              entries.Orders[1] is { Filled: 2, Remaining: 0, Volume: 2 } &&
              Math.Abs(entries.Orders.Sum(x => x.Costs ?? 0) - expectedCosts) < 1e-8 &&
              Math.Abs(entries.Orders.Sum(x => x.ClosedProfit ?? 0) - position.RealizedNet) < 1e-8,
              "observed ledger joins actual trade size, partials, contemporaneous book depth, costs and closed P&L after restart");
        var depth = reloaded.DepthSessions(draft.Instrument).Single();
        Check(depth.Samples == 1 && depth.AverageSpread == 1 && depth.One == $"{1:N2} (1)" && depth.Five == "잔량 부족",
            "session summaries distinguish measured cost and insufficient displayed depth");
        Check(closed.Run.Checkpoint.State == "stopped" && position.Quantity == 0 && position.ClosedLots == 3 &&
            closed.Fills == 4 && Math.Abs(position.PaidCosts - expectedCosts) < .00001 &&
            Math.Abs(position.RealizedNet - (69 - expectedCosts)) < .00001 &&
            reloaded.Runs(activeOnly: true).Single(run => run.Definition.Mode == "paper").Definition.ValidationId == alternate.Id,
            "last fill releases ownership and commits the successor with net P&L and all costs");
        Check(reloaded.OperationPaperPositions(open).Single().Fill.PositionAfter == 1 &&
            reloaded.OperationPaperPositions(finalOpen.AddSeconds(1)).Length == 0, "daily memory reads only positions known at cutoff");
        VerifyLedgerUpgrade(folder, id, position.RealizedNet);
        var memory = new DailyResearchMemory(reloaded, Path.Combine(folder, "operation-memory"));
        Check(memory.Synchronize(clock.Now).Body.Contains(closed.Events.First(row => row.Kind == "fill").Id.ToString("D")),
            "simulated fills feed the KST daily memory");

        await VerifyPortfolioRiskAsync(folder, paper.Definition);
        VerifyFutureOperations(reloaded, afterRestart, paper.Definition, clock);
        await VerifyAccountReservationsAsync(reloaded, afterRestart, paper.Definition, clock);
        await VerifyOperationPipeAsync(folder, market, store, operations, validation, draft, token);
        Console.WriteLine("Shadow qualification, paper fills, restart, rollover, replacement and permission checks passed.");

        async Task Observe(StrategyOperationEngine evaluator, Guid runId, DateOnly date, double close)
        {
            var at = DailyResearchMemory.Start(date).AddHours(9);
            var end = at.AddHours(6.5);
            clock.Now = end.AddSeconds(5);
            observed.Add(new(new WorkerBar(at, end, 100, 130, 85, close, 10), clock.Now));
            var run = store.Run(runId)!;
            await evaluator.EvaluateAsync(run, observed, token);
            await evaluator.EvaluateAsync(run, observed, token);
        }

        void Tick(StrategyOperationEngine evaluator, ResearchStore targetStore, Guid runId, DateTimeOffset at,
            string key, double price, long size, string symbol = "000001")
        {
            clock.Now = at;
            Check(evaluator.ProcessTrade(targetStore.Run(runId)!, new("Stock", symbol, at, at, price, size, key)), "stock tick conflict");
        }
    }

    private static void VerifyFutureOperations(ResearchStore store, StrategyOperationEngine engine, StrategyRunDefinition source,
        FixtureClock clock)
    {
        const string symbol = "ESM27";
        var start = new DateTimeOffset(2027, 6, 1, 14, 0, 0, TimeSpan.Zero);
        var instrument = source.Target.Instrument with { Market = "OFuture", Symbol = symbol, TickSize = .25, TickValue = 12.5,
            Margin = 1000, Currency = "USD" };
        var run = store.CreateRun(source with
        {
            Id = Guid.NewGuid(), Account = "future", StartedAtUtc = start,
            Target = new($"OFuture/CME/{symbol}@2027-06", instrument, "10m")
        });
        var order = new PaperOrder(Guid.NewGuid(), "SELL", 3, false, start.AddSeconds(1), start, start.AddMinutes(10), 100);
        Check(store.CommitRun(run, run.Checkpoint with { Order = order }, []), "future order fixture");
        clock.Now = start.AddSeconds(2);
        var tick = new OperationTrade("OFuture", symbol, clock.Now, clock.Now, 100, 2, "future 1", "20270601", "090002");
        Check(engine.ProcessTrade(store.Run(run.Definition.Id)!, tick with { Symbol = "ESU27" }) &&
            engine.ProcessTrade(store.Run(run.Definition.Id)!, tick with { ExchangeTime = "100002" }) &&
            store.RunReport(run.Definition.Id)!.Fills == 0, "another maturity or DST mismatch cannot consume a future order");
        Check(engine.ProcessTrade(store.Run(run.Definition.Id)!, tick) &&
            store.Run(run.Definition.Id)!.Checkpoint.Position?.Quantity == -2, "canonical future clock permits a short partial fill");
        clock.Now = order.DeadlineUtc.AddSeconds(1);
        Check(engine.Expire(store.Run(run.Definition.Id)!, clock.Now) && store.Run(run.Definition.Id)!.Checkpoint.Order is null &&
            store.Run(run.Definition.Id)!.Checkpoint.Position?.Quantity == -2, "expired remainder preserves a future position");
    }

    private static async Task VerifyOperationPipeAsync(string folder, MarketReadService market, ResearchStore store,
        StrategyOperationsService service, ResearchValidation validation, ResearchStrategyDraft draft, CancellationToken token)
    {
        var grants = new ClientGrants(Path.Combine(folder, "paper-commands.dpapi"));
        var owner = grants.Issue("paper operator", ReadScope.Paper);
        var other = grants.Issue("other paper operator", ReadScope.Paper);
        var reader = grants.Issue("read client", ReadScope.Status);
        grants.SetEnabled(true);
        var pipe = $"DumbTrader.OperationFixture.{Guid.NewGuid():N}";
        using var bridge = new MarketPipeBridge(grants, market, new LoggingService(), operations: new(store, service));
        bridge.Start(pipe);
        var input = new { validationId = validation.Id.ToString("D"), instrumentId = draft.InstrumentId, mode = "shadow",
            requestKey = "paper.1", accountAlias = "mcp-paper" };
        Check((await Call(reader, "start_paper_run", input)).Error?.Code == "FORBIDDEN", "market read scope excludes simulated mutations");
        var runId = (await Call(owner, "start_paper_run", input)).Data!.Value.GetProperty("runId").GetGuid().ToString("D");
        Check((await Call(other, "get_paper_report", new { runId })).Error?.Code == "NOT_FOUND" &&
            (await Call(other, "stop_paper_run", new { runId })).Error?.Code == "NOT_FOUND", "scope cannot inspect or stop another client's simulated run");
        Check((await Call(owner, "stop_paper_run", new { runId })).Data!.Value.GetProperty("state").GetString() == "stopped" &&
            (await Call(owner, "start_paper_run", input)).Data!.Value.GetProperty("runId").GetGuid().ToString("D") == runId,
            "request retry after stop returns the original run without recreating it");
        Check((await Call(owner, "start_paper_run", input with { accountAlias = "different" })).Error?.Code == "REQUEST_CONFLICT" &&
            (await Call(owner, "get_paper_report", new { runId })).Data!.Value.GetProperty("fillCount").GetInt32() == 0,
            "report and request body conflict use the same persisted run");

        Task<BridgeReply> Call(ClientGrant grant, string name, object args) => BridgeProtocol.SendAsync(
            new(Guid.NewGuid().ToString("N"), grant.Id, grant.Credential, name,
                JsonSerializer.SerializeToElement(args, BridgeProtocol.Json)), token, pipe);
    }

    private static async Task VerifyAccountReservationsAsync(ResearchStore store, StrategyOperationEngine engine,
        StrategyRunDefinition template, FixtureClock clock)
    {
        var signal = new DateTimeOffset(2027, 6, 1, 6, 30, 0, TimeSpan.Zero);
        clock.Now = signal.AddSeconds(1);
        var first = NewRun("001001", "POOLED");
        var second = NewRun("001002", "POOLED");
        await Task.WhenAll(Task.Run(() => Reserve(first, 60)), Task.Run(() => Reserve(second, 60)));
        var reports = new[] { store.RunReport(first.Definition.Id)!, store.RunReport(second.Definition.Id)! };
        Check(reports.Count(report => report.Run.Checkpoint.Order is not null) == 1 &&
            reports.Count(report => report.Events.Any(row => row.Status == "account_limit")) == 1 &&
            reports.All(report => Math.Abs(report.Account!.Reserved - 61.25) < .00001),
            "competing instruments cannot reserve the same cash");

        var gap = NewRun("001003", "GAP");
        var neighboring = NewRun("001004", "GAP");
        Reserve(gap, 45);
        Reserve(neighboring, 45);
        Check(store.RunReport(gap.Definition.Id)?.Account?.Available == 7.5, "both reference-price commitments fit");
        clock.Now = new DateTimeOffset(2027, 6, 2, 0, 0, 1, TimeSpan.Zero);
        Check(engine.ProcessTrade(store.Run(gap.Definition.Id)!, new("Stock", "001003", clock.Now, clock.Now, 55, 1, "gap-price")),
            "price-gap test commits a ledger result");
        var denied = store.RunReport(gap.Definition.Id)!;
        Check(denied.Fills == 0 && denied.Run.Checkpoint.Order is null && denied.Account?.Reserved == 46.25 &&
            denied.Events.Any(row => row.Status == "account_limit"), "fresh price is checked against other reservations before a fill");

        StrategyRun NewRun(string symbol, string account)
        {
            var instrument = template.Target.Instrument with { Symbol = symbol };
            return store.CreateRun(template with { Id = Guid.NewGuid(), Account = account, StartedAtUtc = signal.AddDays(-1),
                Target = new($"Stock/KOSPI/{symbol}", instrument, "1d"), Policy = template.Policy with { Capital = 100 } });
        }

        void Reserve(StrategyRun run, double reference)
        {
            var order = new PaperOrder(Guid.NewGuid(), "BUY", 1, false, signal.AddSeconds(1), signal, signal.AddDays(7), reference);
            Check(store.CommitRun(run, run.Checkpoint with { Order = order },
                [new(Guid.NewGuid(), $"test/{order.Id:N}", "order", signal, signal, order.Action, "queued", 1, OrderId: order.Id)]),
                "account reservation commit succeeds");
        }
    }

    private static void VerifyLedgerUpgrade(string folder, Guid runId, double realized)
    {
        var copy = Path.Combine(folder, "upgrade-from-7.db");
        using (var original = new SqliteConnection(new SqliteConnectionStringBuilder
               { DataSource = Path.Combine(folder, "research.db"), Mode = SqliteOpenMode.ReadOnly }.ToString()))
        using (var replica = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = copy }.ToString()))
        {
            original.Open();
            replica.Open();
            original.BackupDatabase(replica);
            using var downgradeFixture = replica.CreateCommand();
            downgradeFixture.CommandText = "DROP TABLE PaperAccounts; DROP TABLE ReviewedOrderEvents; DROP TABLE ReviewedOrders; PRAGMA user_version=7;";
            downgradeFixture.ExecuteNonQuery();
        }
        var upgraded = new ResearchStore(copy);
        var restored = upgraded.RunReport(runId)!;
        Check(restored.Run.Checkpoint.State == "stopped" && restored.Fills == 4 && restored.Account is not null &&
            Math.Abs(restored.Account.Realized - realized) < .00001, "WAL-consistent version 7 copy retains fills and derives account capital");
        var reopened = new ResearchStore(copy);
        Check(reopened.RunReport(runId)!.Fills == restored.Fills && reopened.ReviewedOrders().Length == 0,
            "reopening the upgraded version neither duplicates events nor requires accounts");
    }

    private static DateOnly NextTradingDay(DateOnly current)
    {
        do { current = current.AddDays(1); } while (current.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday);
        return current;
    }

    private static void Failure(string expected, Action action)
    {
        try { action(); }
        catch (MarketReadException error) when (error.Code == expected) { return; }
        throw new InvalidOperationException($"Expected {expected}.");
    }
}
