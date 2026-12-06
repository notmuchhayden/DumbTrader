using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using DumbTrader.Models;
using DumbTrader.Services;

internal static class SupervisorChecks
{
    internal static async Task RunAsync(string folder)
    {
        var catalog = new SupervisorCatalog(Path.Combine(AppContext.BaseDirectory, "strategy", "supervisor"));
        var storePath = Path.Combine(folder, "supervisor.db");
        var store = new SupervisorStore(storePath);
        var broker = new Broker();
        var analyst = new Analyst();
        using var supervisor = new MarketSupervisor(broker, analyst, store, catalog, TimeProvider.System, new LoggingService());
        var now = DateTimeOffset.UtcNow;
        var rising = Series(now, true);
        foreach (var strategy in catalog.Strategies.Values)
        {
            var assignment = await catalog.AssignAsync("compile", "compile", strategy, now, CancellationToken.None);
            await catalog.EvaluateAsync(assignment, new(rising, 125, 1, 0, 0, 0, 0, 0, 0, true, false), CancellationToken.None);
        }
        store.Assign(await catalog.AssignAsync(Broker.Future.Key, Broker.Contract.Id, catalog.Strategies["trend-short"], now,
            CancellationToken.None));

        supervisor.Configure([Broker.Stock, Broker.Future], true);
        supervisor.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(48));
        while (!supervisor.GetStatus(Broker.Contract.Id).Any(row => row.Strategy == "trend-short" && row.State.StartsWith("교체 대기")))
            await Task.Delay(100, deadline.Token);
        Check(!broker.Submissions.Any(row => row.Instrument == Broker.Contract.Id), "outstanding orders delay the strategy swap");
        broker.ClearFuturePending();
        while (broker.Submissions.Count < 2 || !supervisor.GetStatus(Broker.Contract.Id).Any(row => row.Strategy == "defensive"))
            await Task.Delay(100, deadline.Token);

        Check(analyst.SawHeldContract && analyst.SawOutsideCandidate, "account holdings and outside-universe candidates reach analysis");
        Check(broker.Submissions.Any(row => row == (Broker.Equity.Id, SupervisorOrderSide.Buy, 1L)), "stock script sends a buy");
        Check(broker.Submissions.Any(row => row == (Broker.Contract.Id, SupervisorOrderSide.Buy, 2L)), "futures defensive script closes the short holding");
        Check(supervisor.GetStatus(Broker.Contract.Id).Any(row => row.Strategy == "defensive"), "details contain the applied strategy");
        var reopened = new SupervisorStore(storePath);
        var saved = reopened.LastOrder(Broker.Stock.Key, Broker.Equity.Id) ?? throw new InvalidOperationException("Order was not persisted.");
        Check(saved.StrategyId == "trend-long" && saved.SourceHash?.Length == 64, "order records identify the executed script");
        Check(!reopened.Reserve(saved with { Bar = saved.Bar + 1 }), "an unreconciled order blocks another order after reopening");
        Check(!reopened.Reserve(saved with { Bar = saved.Bar - 1 }), "an earlier bar cannot be replayed");
        var match = SupervisorOrderRules.Match(saved,
            [new(Broker.Equity.Symbol, saved.BrokerNumber ?? "100", saved.Order.Side, saved.Order.Quantity,
                saved.Order.LimitPrice, 1, saved.At)], Broker.Equity.Symbol);
        Check(match is not null, "order can reconcile against brokerage history");
        reopened.RecordOrder(saved with { State = "reconciled", BrokerNumber = match!.Number });
        Check(!reopened.Reserve(saved), "a reconciled bar cannot send twice");
        Check(reopened.Plans(Broker.Future.Key).Single().Selection.StrategyId == "defensive", "selected plan survives reopening");

        var rejected = SupervisorOrderRules.Reject(new(Broker.Stock, 1, now, new Dictionary<string, SupervisorPosition>(), []),
            new(Broker.Equity, now, 125, 1, "KRW", 1, 500, rising) { Tradable = true },
            new(rising, 125, 1, 0, 0, 0, 0, 0, 0, false, false),
            new(SupervisorOrderSide.Buy, 1, 125), now);
        Check(rejected?.Contains("신규 진입", StringComparison.Ordinal) == true, "a disabled entry policy blocks an opening order");
        await VerifyManualControlAsync(folder, catalog);
        Console.WriteLine("Supervisor strategy catalog, stock/futures execution and restart deduplication passed.");
    }

    private static async Task VerifyManualControlAsync(string folder, SupervisorCatalog catalog)
    {
        var analyst = new WaitingAnalyst();
        var store = new SupervisorStore(Path.Combine(folder, "manual-supervisor.db"));
        var broker = new Broker();
        using var runtime = new MarketSupervisor(broker, analyst, store, catalog, TimeProvider.System, new LoggingService());
        runtime.Configure([Broker.Stock], auto: false, analyze: false);
        runtime.Start();
        Check(!runtime.AnalysisEnabled && !analyst.Started.Task.IsCompleted, "applying an account leaves AI stopped");
        runtime.Configure([Broker.Stock], auto: false);
        await analyst.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        runtime.Configure([Broker.Stock], auto: true);
        Check(runtime.AnalysisEnabled && runtime.Automatic, "enabling orders preserves the current AI run");
        runtime.StopAnalysis();
        await analyst.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Check(!runtime.AnalysisEnabled && !runtime.Automatic && runtime.Accounts.Single() == Broker.Stock &&
            store.Plans(Broker.Stock.Key).Length == 0 && broker.Submissions.IsEmpty, "stop cancels analysis and disarms orders");
        runtime.Configure(runtime.Accounts, auto: false);
        await analyst.Restarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Check(runtime.AnalysisEnabled && !runtime.Automatic, "manual restart starts analysis only");
    }

    private sealed class WaitingAnalyst : ISupervisorAnalyst
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Restarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<SupervisorPlan[]> PlanAsync(SupervisorAccountState account, SupervisorUniverse universe, CancellationToken token)
        {
            if (!Started.TrySetResult()) Restarted.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            finally { Cancelled.TrySetResult(); }
            return [];
        }
    }

    internal static async Task CheckAnalystAsync(XingQueryExecutor executor, CancellationToken token)
    {
        var root = Directory.CreateTempSubdirectory("supervisor-analyst-").FullName;
        try
        {
            var options = new StrategyCandidateRepository(root);
            options.SaveOptions(new() { Model = "legacy-fixture", WorkRoot = Path.Combine(root, "jobs"),
                CliPath = Path.Combine(AppContext.BaseDirectory, "MarketRead.Tests.exe"), TimeoutSeconds = 15 });
            var clock = TimeProvider.System;
            var catalog = new SupervisorCatalog(Path.Combine(AppContext.BaseDirectory, "strategy", "supervisor"));
            var storePath = Path.Combine(root, "supervisor.db");
            var store = new SupervisorStore(storePath);
            Check(store.LoadCodexSettings() is null, "an existing database starts with inherited model settings");
            var saved = SupervisorCodexSettings.FromInput(" supervisor-fixture ", "high");
            store.SaveCodexSettings(saved);
            var reopened = new SupervisorStore(storePath);
            Check(reopened.LoadCodexSettings() == saved, "model and effort survive reopening");
            var planner = new CodexSupervisorAnalyst(new(options), options, new(executor, clock), catalog, new NewsFixture(), clock, reopened);
            var position = new SupervisorPosition("111111", 3, 0, 3, 90);
            var held = new SupervisorInstrument("Stock/KOSPI/111111", "Stock", position.Symbol, "기존 보유", "KOSPI", null);
            var at = clock.GetUtcNow();
            var account = new SupervisorAccount("FIXTURE_PRIVATE_NUMBER", "fixture", "Stock") { Key = "fixture" };
            var snapshot = new SupervisorAccountState(account, executor.SessionEpoch ?? throw new InvalidOperationException("Fixture offline."),
                at, new Dictionary<string, SupervisorPosition> { [position.Symbol] = position }, []);
            var universe = new SupervisorUniverse(new Dictionary<string, SupervisorInstrument>
            {
                [held.Id] = held,
                [Broker.Equity.Id] = Broker.Equity
            }, [new(Broker.Equity, 125, 5, 1000)], "가상 시장");
            var result = await planner.PlanAsync(snapshot, universe, token);
            Check(result.Any(row => row.Selection is { StrategyId: "defensive", Direction: "sell" }), "model sees held quantity");
            var entry = result.Single(row => row.Selection.InstrumentId == Broker.Equity.Id);
            Check(entry.Selection.StrategyId == "trend-long" && entry.Evidence.Any(row => row.Data == "opened article"),
                "Codex response uses catalog selection and fetched evidence");
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); Directory.Delete(root, recursive: true); }
    }

    internal static async Task RespondAsync(string[] args, string input)
    {
        Check(args.Contains("model_reasoning_effort=\"high\""), "selected reasoning effort reaches the Codex CLI");
        Check(!input.Contains("FIXTURE_PRIVATE_NUMBER", StringComparison.Ordinal), "account number stays out of the model prompt");
        var body = input.Split('\n', StringSplitOptions.RemoveEmptyEntries).Last(line => line.StartsWith('{'));
        using var json = JsonDocument.Parse(body);
        var payload = json.RootElement;
        var held = payload.GetProperty("candidates").EnumerateArray().Single(item =>
            item.GetProperty("id").GetString() == "Stock/KOSPI/111111");
        Check(held.GetProperty("position").GetProperty("longQuantity").GetInt64() == 3, "model prompt contains current holding");
        var opened = payload.GetProperty("sources").EnumerateArray().Any(item =>
            item.GetProperty("data").GetString() == "opened article");
        var tools = payload.GetProperty("toolResults").GetArrayLength();
        var action = !opened ? "open_source" : tools == 0 ? "search_tr" : tools == 1 ? "describe_tr" : "finish";
        var entry = Broker.Equity.Id;
        var result = new
        {
            Action = action, Query = tools == 0 ? "ETF NAV" : null, EvidenceId = opened ? null : "source/fixture",
            QueryId = tools == 1 ? "stock.etf_nav" : null, Version = (string?)null, InstrumentId = (string?)null,
            StartDate = (string?)null, EndDate = (string?)null, Category = (string?)null,
            Selections = action == "finish" ? new SupervisorSelection[]
            {
                new(entry, "buy", "trend-long", "가상 상승", [$"market/{entry}", "source/fixture"]),
                new("Stock/KOSPI/111111", "sell", "defensive", "가상 약세", [])
            } : null
        };
        await File.WriteAllTextAsync(args[Array.IndexOf(args, "--output-last-message") + 1], JsonSerializer.Serialize(result));
    }

    private sealed class NewsFixture : ISupervisorNews
    {
        public Task<SupervisorEvidence[]> SearchAsync(string query, CancellationToken token) => Task.FromResult<SupervisorEvidence[]>(
            [new("source/fixture", "새 후보 뉴스", "https://example.org/article", null, DateTimeOffset.UtcNow, "fixture")]);
        public Task<SupervisorEvidence[]> DisclosuresAsync(CancellationToken token) => Task.FromResult<SupervisorEvidence[]>([]);
        public Task<SupervisorEvidence> OpenAsync(SupervisorEvidence item, CancellationToken token) =>
            Task.FromResult(item with { Data = "opened article" });
    }

    private sealed class Analyst : ISupervisorAnalyst
    {
        internal bool SawHeldContract { get; private set; }
        internal bool SawOutsideCandidate { get; private set; }

        public Task<SupervisorPlan[]> PlanAsync(SupervisorAccountState account, SupervisorUniverse universe, CancellationToken token)
        {
            var instrument = account.Account.Market == "Stock" ? Broker.Equity : Broker.Contract;
            SawHeldContract |= account.Positions.ContainsKey(Broker.Contract.Symbol);
            SawOutsideCandidate |= universe.Candidates.Any(row => row.Instrument.Id == Broker.Equity.Id);
            var holding = account.Positions.ContainsKey(instrument.Symbol);
            var at = DateTimeOffset.UtcNow;
            return Task.FromResult<SupervisorPlan[]>([new(account.Account.Key,
                new(instrument.Id, holding ? "sell" : "buy", holding ? "defensive" : "trend-long", "가상 운용안", []),
                at, at.AddMinutes(15), [])]);
        }
    }

    private sealed class Broker : ISupervisorBroker
    {
        internal static readonly SupervisorAccount Stock = new("fixture-stock", "주식", "Stock") { Key = "stock" };
        internal static readonly SupervisorAccount Future = new("fixture-future", "선물", "OFuture") { Key = "future" };
        internal static readonly SupervisorInstrument Equity = new("Stock/KOSPI/999999", "Stock", "999999", "새 후보", "KOSPI", null);
        internal static readonly SupervisorInstrument Contract = new("OFuture/CME/TESTZ26@2026-12", "OFuture", "TESTZ26", "보유 계약", "CME", "2026-12");
        internal readonly ConcurrentQueue<(string Instrument, SupervisorOrderSide Side, long Quantity)> Submissions = new();
        private int _pendingFuture = 1;
        internal void ClearFuturePending() => Interlocked.Exchange(ref _pendingFuture, 0);
        public long? Epoch => 1;

        public Task<SupervisorAccount[]> ListAccountsAsync(CancellationToken token) => Task.FromResult<SupervisorAccount[]>([Stock, Future]);

        public Task<SupervisorAccountState> ReadAccountAsync(SupervisorAccount account, CancellationToken token)
        {
            var positions = new Dictionary<string, SupervisorPosition>();
            if (account == Future) positions[Contract.Symbol] = new(Contract.Symbol, 0, 2, 0, 100);
            SupervisorBrokerOrder[] pending = account == Future && Volatile.Read(ref _pendingFuture) != 0
                ? [new(Contract.Symbol, "42", SupervisorOrderSide.Buy, 1, 125, 1, DateTimeOffset.UtcNow)] : [];
            return Task.FromResult(new SupervisorAccountState(account, 1, DateTimeOffset.UtcNow, positions, pending)
            { Funds = new Dictionary<string, decimal> { ["KRW"] = 1000, ["USD"] = 1000 } });
        }

        public Task<SupervisorUniverse> ReadUniverseAsync(CancellationToken token) =>
            Task.FromResult(new SupervisorUniverse(new Dictionary<string, SupervisorInstrument>
            { [Equity.Id] = Equity, [Contract.Id] = Contract }, [new(Equity, 125, 5, 1000)], "가상 시장"));

        public Task<SupervisorQuote> ReadQuoteAsync(SupervisorInstrument instrument, int intervalMinutes, CancellationToken token)
        {
            var now = DateTimeOffset.UtcNow;
            return Task.FromResult(new SupervisorQuote(instrument, now, 125, 1,
                instrument.Market == "Stock" ? "KRW" : "USD", 0, 0, Series(now, true))
            { Tradable = true, EntryMargin = 1 });
        }

        public Task<SupervisorDispatch> SubmitAsync(SupervisorAccountState account, SupervisorQuote quote,
            SupervisorScriptOrder order, Func<bool> stillCurrent, CancellationToken token)
        {
            if (!stillCurrent()) return Task.FromResult(new SupervisorDispatch(false, null));
            Submissions.Enqueue((quote.Instrument.Id, order.Side, order.Quantity));
            return Task.FromResult(new SupervisorDispatch(true, "100"));
        }
    }

    private static SupervisorBar[] Series(DateTimeOffset now, bool rising) =>
        Enumerable.Range(0, 25).Select(i =>
        {
            var price = 100 + (rising ? i : -i);
            return new SupervisorBar(now.AddMinutes((i - 24) * 10), price, price + 1, price - 1, price, 100);
        }).ToArray();

    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }
}
