using System.IO;
using DumbTrader.Services;
using DumbTrader.StrategyWorker;
using Microsoft.Data.Sqlite;

internal static partial class StrategyResearchChecks
{
    private static async Task VerifyPairedOperationsAsync(string folder, StrategyLabService lab, StrategyCandidateRepository repository,
        ResearchValidation validation, StrategyRun shadow, DateTimeOffset start, CancellationToken token)
    {
        var path = Path.Combine(folder, "pair-experiments.db");
        using (var source = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(folder, "research.db") }.ToString()))
        using (var dest = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString()))
        { source.Open(); dest.Open(); source.BackupDatabase(dest); }
        var store = new ResearchStore(path);
        var clock = new FixtureClock(start);
        var operations = new StrategyOperationsService(store, lab, clock);
        var id = Guid.NewGuid();
        var through = start.AddMonths(3);
        var busy = new List<StrategyRun>();
        while (store.Runs(true).Length < 11)
            busy.Add(store.CreateRun(shadow.Definition with { Id = Guid.NewGuid(), Account = $"PAIR-CAP-{busy.Count}" }));
        var wait = operations.StartPair(validation.Id, through, id);
        Check(wait.State == "waiting" && store.Run(wait.A.Id) is null && store.Run(wait.B.Id) is null,
            "one free execution slot starts neither arm");
        operations.Stop(busy[0].Definition.Id);
        store.RefreshPairs(start);
        var pair = operations.StartPair(validation.Id, through, id);
        Check(pair.State == "running" && pair.A.Id == wait.A.Id && pair.B.Id == wait.B.Id && pair.A.Account != pair.B.Account &&
            store.Runs(true).Length == 12 && store.Run(pair.B.Id)!.Definition.Pair!.ControlRunId == pair.A.Id,
            "frozen pair and two original paper accounts commit together and retries reuse both runs");
        foreach (var dummy in busy.Skip(1)) operations.Stop(dummy.Definition.Id);

        var day = NextTradingDay(DailyResearchMemory.KoreaDay(start));
        var candles = new List<OperationCandle>();
        // Historical warm-up may seed a signal but may never create an order by itself.
        for (var i = pair.A.WarmupBars + 1; i > 0; i--)
        {
            var at = start.AddDays(-i);
            candles.Add(new(new(at, at.AddMinutes(1), 100, 125, 85, 100, 20), at.AddMinutes(1)));
        }
        using var engine = new StrategyOperationEngine(store, new ReplayFixtureFactory(), repository, new StrategyCompiler(), clock);
        async Task Bar(double close)
        {
            var at = DailyResearchMemory.Start(day).AddHours(9);
            var end = at.AddHours(6.5);
            clock.Now = end.AddSeconds(1);
            candles.Add(new(new(at, end, 100, 130, 85, close, 20), clock.Now));
            await engine.EvaluateAsync(store.Run(pair.A.Id)!, candles, token);
            await engine.EvaluateAsync(store.Run(pair.B.Id)!, candles, token);
        }
        void OpenTick(double price)
        {
            day = NextTradingDay(day);
            clock.Now = DailyResearchMemory.Start(day).AddHours(9);
            var tick = new OperationTrade("Stock", pair.A.Target.Instrument.Symbol, clock.Now, clock.Now, price, 3, $"open/{day}");
            foreach (var arm in new[] { pair.A, pair.B })
            {
                Check(engine.ProcessTrade(store.Run(arm.Id)!, tick), "paired stock tick commits");
                Check(engine.ProcessTrade(store.Run(arm.Id)!, tick), "repeated paired stock tick is harmless");
            }
        }
        async Task Cycle(string verdict, double exit)
        {
            var before = DailyResearchMemory.Start(day).AddHours(14);
            PairDecisionFixture(store, pair.A, before.AddSeconds(-1), before, before.AddDays(5), verdict);
            await Bar(90);
            OpenTick(100);
            await Bar(125);
            OpenTick(exit);
        }
        await Cycle("select", 110);
        var parity = store.PairReport(id, clock.Now);
        Check(parity.Opportunities is [{ Group: "양쪽 체결", DelaySeconds: 0, DelayCost: 0 }] &&
            parity.A.Completed == 1 && parity.A.Equity == parity.B.Equity &&
            parity.A.TransactionCosts == parity.B.TransactionCosts && parity.A.Expectancy == parity.B.Expectancy,
            "preapproved stock original signal fills equally in both complete ledgers");
        await Cycle("exclude", 90);
        await Cycle("defer", 120);
        var reloaded = new ResearchStore(path);
        var result = reloaded.PairReport(id, clock.Now);
        var expectedCost = parity.A.TransactionCosts;
        Check(result.Opportunities.Count(o => o.Group == "A만 체결") == 2 && result.B.Denied == 2 &&
            Math.Abs(result.AvoidedLoss - (30 + expectedCost)) < .00001 &&
            Math.Abs(result.MissedProfit - (60 - expectedCost)) < .00001,
            "one loss avoided and one profit missed are charged once per original completed trade");
        reloaded.SavePairCost(id, day, 3, clock.Now);
        var paid = reloaded.PairReport(id, clock.Now.AddDays(2));
        Check(paid.Days.Length > result.Days.Length && paid.Days[^1].ChangeB == 0 &&
            paid.A.Equity == result.A.Equity && Math.Abs(paid.B.Equity - result.B.Equity + 3) < .00001 &&
            paid.UnpricedDays == paid.Days.Length - 1 && paid.B.TransactionCosts == result.B.TransactionCosts,
            "no-trade days carry equity and known AI cost is applied once in arm currency");
        var t = DailyResearchMemory.Start(day).AddHours(14);
        PairDecisionFixture(store, pair.A, t.AddSeconds(-1), t, t.AddDays(5), "exclude");
        await Bar(90);
        OpenTick(100);
        t = DailyResearchMemory.Start(day).AddHours(14);
        PairDecisionFixture(store, pair.A, t.AddSeconds(-1), t, t.AddDays(5), "select");
        await Bar(90);
        OpenTick(101);
        await Bar(90);
        OpenTick(100);
        await Bar(125);
        OpenTick(110);
        var diverged = reloaded.PairReport(id, clock.Now);
        Check(diverged.Opportunities.Count(o => o.Group == "B만 체결") == 1 && diverged.Opportunities.Count(o => o.Group == "양쪽 미체결") == 1 &&
            diverged.Opportunities.Single(o => o.Group == "B만 체결").BNet.HasValue,
            "reference strategy emits opportunities while A holds, and both accounts independently exit after divergent entry histories");
        var interruptedBar = DailyResearchMemory.Start(day).AddHours(9);
        var interruptedClose = interruptedBar.AddHours(6.5);
        clock.Now = interruptedClose.AddSeconds(1);
        candles.Add(new(new(interruptedBar, interruptedClose, 95, 99, 88, 90, 8), clock.Now));
        await engine.EvaluateAsync(reloaded.Run(pair.A.Id)!, candles, token);
        reloaded.StopPair(id, clock.Now);
        Check(reloaded.Run(pair.A.Id)!.Checkpoint.State == "stopped" && reloaded.Run(pair.B.Id)!.Checkpoint.State == "stopped", "paired stop closes both flat accounts");
        Check(reloaded.PairReport(id, clock.Now).Opportunities[^1] is { Group: "양쪽 미체결", B: "공통 신호 관측 누락" },
            "an interruption between arm commits records a missing B observation without a historical fill");
        await VerifyPairFutureClockAsync(path, reloaded, repository, pair, token);
        Console.WriteLine("Paired paper admission, common signals, timing, restart, attributed outcomes and equity checks passed.");
    }

    private static Guid PairDecisionFixture(ResearchStore store, StrategyRunDefinition arm, DateTimeOffset observed,
        DateTimeOffset completed, DateTimeOffset expires, string action)
    {
        var signal = new ObservedSignal(Guid.NewGuid(), arm.Target.Instrument.Market, arm.Target.Instrument.Symbol, observed,
            "paper", "BUY", 3, arm.SourceHash);
        var input = ResearchJson.Write(new ResearchAnalysisInput([], [], null, signal, 1));
        var job = store.Enqueue(new($"pair-test/{signal.Id:N}", "signal", arm.Target.InstrumentId, observed, completed.AddHours(1), input, 100), observed)!;
        var lease = store.LeaseNext(observed, TimeSpan.FromHours(1), observed.AddHours(-1), 100)!;
        var id = Guid.NewGuid();
        var judgment = new ResearchJudgment(arm.Target.InstrumentId, action, [], [], "fixture", "", [], expires, "");
        Check(job.Id == lease.Job.Id && store.Complete(lease, new(id, job.Id, completed,
            ResearchJson.Write(new ResearchAnalysisResult("fixture", "", [judgment], [])))), "paired AI fixture saves a real dated research decision");
        return id;
    }

    private static async Task VerifyPairFutureClockAsync(string path, ResearchStore store, StrategyCandidateRepository repository,
        PaperPair stock, CancellationToken token)
    {
        var at = new DateTimeOffset(2027, 6, 1, 14, 0, 0, TimeSpan.Zero);
        var clock = new FixtureClock(at);
        var instrument = stock.A.Target.Instrument with { Market = "OFuture", Symbol = "ESM27", TickSize = .25, TickValue = 12.5, Margin = 1000, Currency = "USD" };
        var target = new RunTarget("OFuture/CME/ESM27@2027-06", instrument, "10m");
        var experiment = Guid.NewGuid();
        var a = stock.A with { Id = Guid.NewGuid(), StartedAtUtc = at, Target = target, Account = $"PA-{experiment:N}"[..23], WarmupBars = 0 };
        var link = new PairMembership(experiment, "A", a.Id, at.AddHours(4), null);
        a = a with { Pair = link };
        var b = a with { Id = Guid.NewGuid(), Account = $"PB-{experiment:N}"[..23], Pair = link with { Arm = "B" } };
        store.CreatePair(new(experiment, a, b, stock.DatasetHash, at, "waiting"));
        var close = at.AddMinutes(10);
        clock.Now = close;
        var bars = new OperationCandle[] { new(new(at, close, 90, 100, 85, 90, 5), close) };
        using var engine = new StrategyOperationEngine(store, new ReplayFixtureFactory(), repository, new StrategyCompiler(), clock);
        await engine.EvaluateAsync(store.Run(a.Id)!, bars, token);
        await engine.EvaluateAsync(store.Run(b.Id)!, bars, token);
        var waiting = store.Run(b.Id)!;
        Check(waiting.Checkpoint is { Order: null, AwaitingDecision: not null }, "missing verdict keeps a durable unreserved futures intent");
        var verdict = PairDecisionFixture(store, b, close, close.AddSeconds(3), close.AddSeconds(20), "select");
        var restart = new ResearchStore(path);
        using var restored = new StrategyOperationEngine(restart, new ReplayFixtureFactory(), repository, new StrategyCompiler(), clock);
        OperationTrade Tick(int seconds, double price, long size) => new("OFuture", "ESM27", close.AddSeconds(seconds), clock.Now,
            price, size, $"pair-future/{seconds}", "20270601", $"0910{seconds:00}");
        clock.Now = close.AddSeconds(1);
        restored.ProcessTrade(restart.Run(a.Id)!, Tick(1, 95, 3));
        restored.ProcessTrade(restart.Run(b.Id)!, Tick(1, 95, 3));
        clock.Now = close.AddSeconds(4);
        restored.ProcessTrade(restart.Run(b.Id)!, Tick(2, 96, 3));
        Check(restart.RunReport(b.Id)!.Fills == 0 && restart.Run(b.Id)!.Checkpoint.Order?.SignalAtUtc == close.AddSeconds(3),
            "future-completed judgment cannot fill a late-arriving earlier exchange trade");
        restored.ProcessTrade(restart.Run(b.Id)!, Tick(4, 97, 3));
        restored.ProcessTrade(restart.Run(b.Id)!, Tick(4, 97, 3));
        var result = restart.PairReport(experiment, clock.Now);
        Check(result.Opportunities is [{ Group: "양쪽 체결", DelaySeconds: 3, DelayCost: 300 }] &&
            result.Opportunities[0].DecisionId == verdict && restart.RunReport(b.Id)!.Fills == 1,
            "three-second AI delay and two-point CME price difference use tick value and do not duplicate on replay");
        restart.StopPair(experiment, clock.Now);
        Check(restart.Pairs().Single(p => p.Id == experiment).State == "stopping", "pair remains active for independent protective exits");
        clock.Now = close.AddMinutes(10);
        var exitBar = new OperationCandle(new(close, clock.Now, 100, 125, 95, 125, 10), clock.Now);
        foreach (var arm in new[] { a, b })
        {
            await restored.EvaluateAsync(restart.Run(arm.Id)!, [..bars, exitBar], token);
            Check(restart.Run(arm.Id)!.Checkpoint.Order is { ExitOnly: true }, "expired AI verdict cannot block an account's protective close");
            restored.ProcessTrade(restart.Run(arm.Id)!, new("OFuture", "ESM27", clock.Now, clock.Now, 110, 3,
                "protective-close", "20270601", "092000"));
        }
        var finished = restart.PairReport(experiment, clock.Now.AddDays(7));
        Check(finished.Pair.State == "stopped" && finished.Pair.EndedUtc == clock.Now && finished.Days.Length == 1,
            "last protective fill ends both-arm report horizon without adding post-experiment no-trade days");
        // Exercise missing and expired outcomes on distinct, pending original signals.
        foreach (var absent in new[] { false, true })
        {
            var at2 = close.AddMinutes(absent ? 50 : 30);
            var original = Guid.NewGuid();
            var future = restart.CreateRun(b with { Id = Guid.NewGuid(), Account = $"period-{absent}",
                Pair = b.Pair! with { DraftDecisionId = null }, SourceHash = absent ? "missing-version" : b.SourceHash });
            var order = new PaperOrder(Guid.NewGuid(), "BUY", 1, false, at2, at2, at2.AddSeconds(10), 90) { OriginId = original };
            restart.CommitRun(future, future.Checkpoint with { AwaitingDecision = order }, []);
            clock.Now = order.DeadlineUtc;
            restored.Expire(restart.Run(future.Definition.Id)!, clock.Now);
            var record = restart.RunReport(future.Definition.Id)!;
            Check(record.Fills == 0 && record.Run.Checkpoint.AwaitingDecision is null &&
                record.Events.Any(e => e.Status == (absent ? "ai_missing" : "ai_expired") && e.OriginId == original),
                "unanswered and expired AI inputs remain distinct terminal outcomes");
        }
    }
}
