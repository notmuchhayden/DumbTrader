using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using DumbTrader.Models;
using DumbTrader.Services;

internal static class SupervisorChecks
{
    internal static async Task RunAsync(string folder)
    {
        StockAnalysisChecks.Run();
        CheckStockEntryDepth();
        CheckStopPolicies(folder);
        VerifyTokenUsage(folder);
        var catalog = new SupervisorCatalog(Path.Combine(AppContext.BaseDirectory, "strategy", "supervisor"));
        var storePath = Path.Combine(folder, "supervisor.db");
        var store = new SupervisorStore(storePath);
        await CheckDayRecoveryAsync(catalog, folder);
        await CheckAutoHorizonAsync(catalog,Path.Combine(folder,"auto-horizon.db"));
        await CheckAccountReadsAsync();
        await CheckFutureRecoveryAsync(Path.Combine(folder, "recovery.db"));
        await CheckSignalQualityAsync(catalog, store);
        var clock = new TradingHoursClock();
        var broker = new Broker { AccountClock = clock };
        var analyst = new Analyst(clock);
        using var entryLog = new SupervisorEntryLog(folder);
        await using var supervisor = new MarketSupervisor(broker, analyst, store, catalog, clock, new LoggingService(),
            entryLog: entryLog);
        var now = clock.GetUtcNow();
        var rising = Series(now, true);
        // Some strategies require more than the broker fixture's 25 bars to initialize.
        var warm = Enumerable.Range(0, 100).Select(i =>
            new SupervisorBar(now.AddMinutes((i - 99) * 10), 25 + i, 26 + i, 24 + i, 25 + i, 100)).ToArray();
        foreach (var strategy in catalog.Strategies.Values)
        {
            if (string.IsNullOrWhiteSpace(strategy.EntryRule) || string.IsNullOrWhiteSpace(strategy.ExitRule) ||
                string.IsNullOrWhiteSpace(strategy.BestFor) || string.IsNullOrWhiteSpace(strategy.AvoidWhen))
                throw new InvalidOperationException($"카탈로그 전략 {strategy.Id}에 Playbook 메타데이터가 누락되었습니다.");
            var assignment = await catalog.AssignAsync("compile", "compile", strategy, now, CancellationToken.None);
            Check(assignment.Source.TrimStart().StartsWith("/*", StringComparison.Ordinal),
                $"카탈로그 전략 {strategy.Id}에 파일 첫머리 상세 주석이 누락되었습니다.");
            var evalInput = new SupervisorScriptInput(warm, 124, 1, 0, 0, 0, 0, 0, 0, true, false)
            {
                Market = strategy.Markets[0],
                Symbol = "TEST"
            };
            await catalog.EvaluateAsync(assignment, evalInput, CancellationToken.None);
            Check(evalInput.RecordedTraces.Count > 0, $"카탈로그 전략 {strategy.Id}가 차트 트레이스를 기록하지 않았습니다.");
        }
        var minute = await catalog.AssignAsync("fixture","fixture",catalog.Strategies["minute-breakout"],now,default);
        var bars1 = Enumerable.Range(0,11).Select(i=>new SupervisorBar(
            new DateTimeOffset(2026,12,22,9,1,0,TimeSpan.FromHours(9)).AddMinutes(i),
            998,1000,997,999,100)).ToArray();
        bars1[^1]=bars1[^1] with { Close=1003, High=1004, Volume=160 };
        var one = new SupervisorScriptInput(bars1,1003,1,0,0,0,0,0,0,true,false)
            { Market="Stock",Symbol="TEST",BestBid=1002,BestAsk=1003 };
        Task<SupervisorScriptOrder?> Signal(SupervisorScriptInput input) => catalog.EvaluateAsync(minute,input,default);
        Check(await Signal(one) is { Side:SupervisorOrderSide.Buy,StopLossPrice:997 } &&
            await Signal(one with { BestAsk=1010 })==null && await Signal(one with { BestBid=0 })==null &&
            await Signal(one with { PendingBuy=1 })==null,"minute breakout and book guard");
        var paper = new MinutePaper();
        var paperSymbol = new SupervisorInstrument("Stock/KOSPI/111111","Stock","111111","fixture","KOSPI",null);
        Task<MinutePaper.Result?> Step(SupervisorBar[] bars) => paper.StepAsync(catalog,minute,paperSymbol,bars,
            new(1002,1003,bars[^1].ClosedAt,bars[^1].ClosedAt,"fixture","ok"),bars[^1].ClosedAt,default);
        var fill = bars1[^1] with { ClosedAt=bars1[^1].ClosedAt.AddMinutes(1),Close=1002 };
        Check((await Step(bars1))?.Event=="signal" && await Step(bars1)==null &&
            (await Step([..bars1,fill]))?.Event=="fill","simulation is deduplicated and waits for a later close");
        var stopBar=fill with { ClosedAt=fill.ClosedAt.AddMinutes(1),Open=1001,Low=990,Close=991 };
        Check(await Step([..bars1,fill,stopBar]) is { Event:"exit",Price:997,NetPercent:<-0.79m } && !paper.Active,
            "minute simulation includes round-trip costs and stop");
        Check((await Step([..bars1.Select(b=>b with { ClosedAt=b.ClosedAt.AddMinutes(20) })]))?.Event=="signal" &&
            (await Step([fill with { ClosedAt=fill.ClosedAt.AddMinutes(22) }]))?.Event=="incomplete" && !paper.Active,
            "paper gaps cannot fabricate fills");
        bars1[1]=bars1[0];
        Check(await Signal(one)==null,"minute breakout rejects gaps");
        bars1[^1]=bars1[^1] with { Close=995,Low=994 };
        Check(await Signal(one with { LongQuantity=1,SellableQuantity=1 }) is { Side:SupervisorOrderSide.Sell },
            "minute breakout protects positions during gaps");
        await VerifyNewCatalogStrategiesAsync(catalog, now);
        await ExistingSupervisorChecks.RunAsync(catalog);
        await SupervisorEntryChecks.RunAsync(catalog);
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
        Check(supervisor.GetChartTraces("Stock", Broker.Equity.Symbol).Count > 0, "supervisor records chart traces for evaluated AI strategies");
        var reopened = new SupervisorStore(storePath);
        var saved = reopened.LastOrder(Broker.Stock.Key, Broker.Equity.Id) ?? throw new InvalidOperationException("Order was not persisted.");
        Check(saved.Slice is { Number:1, Before:0, Quantity:1, VolumeLimit:1 }, "restart preserves entry slice");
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
        var examples = new SupervisorScriptInput(rising, 125, 1, 0, 0, 0, 0, 0, 0, true, false);
        examples.Trace("거래량", StrategyTraceKind.Line, 0.8m);
        for (var i = 0; i < 2; i++)
            entryLog.Write(now, "private-account", "TEST", "vwap-reclaim", now, "strategy", "거래량 부족", rising, examples);
        entryLog.Write(now, "private-account", "TEST", "vwap-reclaim", now, "risk", "한도 초과", rising, examples);
        entryLog.Dispose();
        var lines = Directory.GetFiles(folder, "entry-*.jsonl").SelectMany(File.ReadAllLines).ToArray();
        var records = lines.Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
        Check(records.Any(e => e.GetProperty("strategy").GetString()=="trend-long" &&
            e.GetProperty("reason").GetString()=="accepted" && e.GetProperty("barCount").GetInt32()>0 &&
            e.GetProperty("book").GetProperty("askSize").GetInt64()==100 &&
            e.GetProperty("book").GetProperty("receivedAt").GetDateTimeOffset() >=
                e.GetProperty("book").GetProperty("observedAt").GetDateTimeOffset() &&
            e.GetProperty("slice").GetProperty("quantity").GetInt64()==1),
            "engine writes entry result");
        Check(records.Count(e => e.GetProperty("instrument").GetString()=="TEST")==2 &&
            records.Any(e => e.GetProperty("reason").GetString()=="거래량 부족" &&
                e.GetProperty("indicators").GetArrayLength()==1) &&
            lines.All(line => !line.Contains("private-account")), "entry log deduplication and account privacy");
        await VerifyManualControlAsync(folder, catalog);
        await VerifyWatchlistExclusionAsync(folder, catalog);
        await VerifyConcurrentReviewsAsync(folder, catalog);
        await VerifyShadowWatchAsync(folder, catalog);
        Console.WriteLine("Supervisor strategy catalog, stock/futures execution and restart deduplication passed.");
    }

    private static async Task VerifyNewCatalogStrategiesAsync(SupervisorCatalog catalog, DateTimeOffset now)
    {
        // 1. squeeze-breakout: 좁은 횡보 후 거래량 동반 볼린저 상단 돌파
        var squeezeBars = Enumerable.Range(0, 20)
            .Select(i => new SupervisorBar(now.AddMinutes((i - 20) * 5), 100m, 100.5m, 99.5m, 100m + (i % 2 == 0 ? 0.2m : -0.2m), 100))
            .Append(new SupervisorBar(now, 100.2m, 102.5m, 100.1m, 102.2m, 250))
            .ToArray();
        var squeezeOrder = await catalog.EvaluateAsync(
            await catalog.AssignAsync("t", "t", catalog.Strategies["squeeze-breakout"], now, CancellationToken.None),
            new(squeezeBars, 102.2m, 0.1m, 0, 0, 0, 0, 0, 0, true, false), CancellationToken.None);
        Check(squeezeOrder is { Side: SupervisorOrderSide.Buy, Tag: "squeeze-breakout-entry" }, "squeeze-breakout enters on tight-band volume breakout");

        // 2. vwap-reclaim: VWAP 부근 눌림 후 양봉 거래량 회복
        var vwapBars = Enumerable.Range(0, 10)
            .Select(i => new SupervisorBar(now.AddMinutes((i - 11) * 5), 100m, 101m, 99m, 100m, 100))
            .Append(new SupervisorBar(now.AddMinutes(-5), 100m, 100.2m, 99.2m, 99.6m, 90))
            .Append(new SupervisorBar(now, 99.7m, 101.2m, 99.6m, 101.0m, 150))
            .ToArray();
        var vwapOrder = await catalog.EvaluateAsync(
            await catalog.AssignAsync("t", "t", catalog.Strategies["vwap-reclaim"], now, CancellationToken.None),
            new(vwapBars, 101.0m, 0.1m, 0, 0, 0, 0, 0, 0, true, false), CancellationToken.None);
        Check(vwapOrder is { Side: SupervisorOrderSide.Buy, Tag: "vwap-reclaim-entry" }, "vwap-reclaim enters on VWAP reclaim candle");

        // 3. mean-reversion-long: 연속 하락 과매도 후 양봉 반등
        var oversoldBars = Enumerable.Range(0, 20)
            .Select(i =>
            {
                var p = 120m - i * 1.0m;
                return new SupervisorBar(now.AddMinutes((i - 20) * 5), p + 0.3m, p + 0.5m, p - 0.5m, p, 100);
            })
            .Append(new SupervisorBar(now, 101.0m, 103.5m, 100.8m, 103.0m, 180))
            .ToArray();
        var mrOrder = await catalog.EvaluateAsync(
            await catalog.AssignAsync("t", "t", catalog.Strategies["mean-reversion-long"], now, CancellationToken.None),
            new(oversoldBars, 103.0m, 0.1m, 0, 0, 0, 0, 0, 0, true, false), CancellationToken.None);
        Check(mrOrder is { Side: SupervisorOrderSide.Buy, Tag: "mean-reversion-entry" }, "mean-reversion-long enters on oversold bullish bounce");

        // 4. pullback-short: 하락 추세 중 반등 후 직전봉 저가 이탈 매도
        var pbShortBars = Enumerable.Range(0, 19)
            .Select(i =>
            {
                var p = 120.8m - i * 0.8m;
                return new SupervisorBar(now.AddMinutes((i - 20) * 5), p + 0.2m, p + 0.4m, p - 0.4m, p, 100);
            })
            .Append(new SupervisorBar(now.AddMinutes(-5), 106.0m, 108.5m, 105.8m, 107.8m, 100))
            .Append(new SupervisorBar(now, 107.5m, 107.6m, 104.5m, 105.0m, 130))
            .ToArray();
        var pbShortOrder = await catalog.EvaluateAsync(
            await catalog.AssignAsync("t", "t", catalog.Strategies["pullback-short"], now, CancellationToken.None),
            new(pbShortBars, 105.0m, 0.1m, 0, 0, 0, 0, 0, 0, false, true), CancellationToken.None);
        Check(pbShortOrder is { Side: SupervisorOrderSide.Sell, Tag: "pullback-short-entry" }, "pullback-short enters on bearish pullback breakdown");

        // 5. range-short: 20봉 박스 상단 20% 구간에서 매도 진입
        var rangeShortBars = Enumerable.Range(0, 19)
            .Select(i => new SupervisorBar(now.AddMinutes((i - 20) * 10), 100m, 110m, 90m, 100m, 100))
            .Append(new SupervisorBar(now.AddMinutes(-10), 108m, 110m, 107.5m, 109.5m, 100))
            .Append(new SupervisorBar(now, 109.5m, 109.8m, 108.5m, 109.0m, 100))
            .ToArray();
        var rangeShortOrder = await catalog.EvaluateAsync(
            await catalog.AssignAsync("t", "t", catalog.Strategies["range-short"], now, CancellationToken.None),
            new(rangeShortBars, 109.0m, 0.1m, 0, 0, 0, 0, 0, 0, false, true), CancellationToken.None);
        Check(rangeShortOrder is { Side: SupervisorOrderSide.Sell, Tag: "range-short-sell" }, "range-short enters near top of box");

        // 6. profit-lock: 수익권 보유 중 고점 대비 1.2% 초과 하락 시 익절
        var lockBars = Enumerable.Range(0, 9)
            .Select(i => new SupervisorBar(now.AddMinutes((i - 9) * 5), 108m, 110m, 107.5m, 109.5m, 100))
            .Append(new SupervisorBar(now, 109.0m, 109.2m, 107.0m, 107.2m, 150))
            .ToArray();
        var lockOrder = await catalog.EvaluateAsync(
            await catalog.AssignAsync("t", "t", catalog.Strategies["profit-lock"], now, CancellationToken.None),
            new(lockBars, 107.2m, 0.1m, 5, 0, 5, 0, 0, 100m, false, false), CancellationToken.None);
        Check(lockOrder is { Side: SupervisorOrderSide.Sell, Quantity: 5, Tag: "profit-lock-long" }, "profit-lock protects profit on pullback from peak");

        // 7. 스프레드 과다 가드 검증 (1% 스프레드 시 신규 진입 차단)
        var wideSpreadInput = new SupervisorScriptInput(squeezeBars, 102.2m, 0.1m, 0, 0, 0, 0, 0, 0, true, false)
        {
            Market = "Stock",
            Symbol = "TEST",
            BestBid = 100m,
            BestAsk = 101m
        };
        var blockedBySpread = await catalog.EvaluateAsync(
            await catalog.AssignAsync("t", "t", catalog.Strategies["squeeze-breakout"], now, CancellationToken.None),
            wideSpreadInput, CancellationToken.None);
        Check(blockedBySpread is null && wideSpreadInput.RecordedTraces.Count > 0, "wide spread blocks new entry while still emitting traces");
    }

    private static async Task CheckSignalQualityAsync(SupervisorCatalog catalog, SupervisorStore store)
    {
        var now = DateTimeOffset.UtcNow;
        var start = new DateTimeOffset(now.UtcTicks / TimeSpan.TicksPerMinute * TimeSpan.TicksPerMinute, TimeSpan.Zero).AddMinutes(-8);
        using var feed = new MarketFeedCoordinator();
        var stock = new SupervisorQuote(Broker.Equity, now, 100m, 1m, "KRW", 0, 0, [])
            { Tradable = true, BookObservedAt = now, BestBid = 99m, BestAsk = 100m };
        feed.SeedQuote(stock, 1);
        void Tick(int seconds, decimal p, long n) => feed.ObserveTrade("Stock", Broker.Equity.Symbol, p, n, start.AddSeconds(seconds));
        Tick(15, 1, 1); // subscribed during this minute
        Tick(60, 100, 2);
        Tick(72, 112, 3);
        Tick(83, 91, 4);
        Tick(113, 105, 6);
        Tick(120, 500, 1000);
        Check(feed.TryBuildLiveQuote(Broker.Equity, 1, now, out var live) &&
            live.Bars.SequenceEqual([new SupervisorBar(start.AddMinutes(2),100,112,91,105,15)]),
            "completed OHLCV excludes partial subscription and next bucket");
        feed.SeedQuote(stock with { Bars = [live.Bars[0] with { Volume = 16 }] }, 1);
        Check(feed.BarChecks == (1,1) && feed.TryBuildLiveQuote(Broker.Equity, 1, now, out live) &&
            live.Bars.Single().Volume == 16, "server reconciliation supersedes provisional bars without gap fills");

        var future = new SupervisorQuote(Broker.Contract, now, 100m, 0.25m, "USD", 0, 0, [])
            { Tradable = true, EntryMargin = 50m, TickValue = 12.5m, BestBid = 100m, BestAsk = 100.5m, BookObservedAt = now };
        Check(SupervisorOrderRules.FutureBookAllowsEntry(future, now) &&
            !SupervisorOrderRules.FutureBookAllowsEntry(future with { BestAsk = 101m }, now) &&
            !SupervisorOrderRules.FutureBookAllowsEntry(future with { BestBid = 0m }, now) &&
            !SupervisorOrderRules.FutureBookAllowsEntry(future with { BookObservedAt = now.AddSeconds(-6) }, now),
            "fresh two-sided futures book in ticks");
        var account = new SupervisorAccountState(Broker.Future, 1, now, new Dictionary<string, SupervisorPosition>(), [])
            { Funds = new Dictionary<string, decimal> { ["USD"] = 1000m } };
        var input = new SupervisorScriptInput([], 100m, 0.25m, 0,0,0,0,0,0,true,false);
        Check(PositionSizer.SizeOrder(account,future,input,input.EnterLong(99m)).Order is null &&
            PositionSizer.SizeOrder(account,future,input,input.EnterLong(99.75m)).Order?.Quantity == 1,
            "per-contract loss rejects zero affordable risk and caps at one");

        var pair = new SupervisorShadowPair("paper",Broker.Contract.Id,1,"OFuture","USD",now,now.AddMinutes(20),
            0.25m,12.5m,10000m,0.015m,new StrategyCosts(1,0), new("breakout","hash",1,now),new(null,null,0,null));
        store.SaveShadow(pair);
        Check(pair.Advance(future,now).State == "signal","book before decision cannot fill");
        var at = now.AddSeconds(2);
        var opened = pair.Advance(future with { BookObservedAt = at },at);
        Check(opened.Rule.Entry == 100.5m && opened.State == "open","shadow buys on a subsequent ask");
        store.SaveShadow(opened,"signal");
        Check(store.OpenShadowPairs("paper").Single().Opened == at,"open comparison survives database round trip");
        var end = at.AddMinutes(30);
        var done = opened.Advance(future with { BestBid = 101m, BestAsk = 101.25m, BookObservedAt=end },end);
        Check(done.Rule.Net == 23m && done.Ai.Net == 0m && done.State == "closed","shadow P&L includes spread, multiplier and costs");
        store.SaveShadow(done,"open");
        Check(!store.OpenShadowPairs("paper").Any() && store.ShadowSummary("paper").Single().Contains("놓친 이익 1건"),"paired outcomes and watch attribution");
        Check(opened.Advance(null,end.AddMinutes(3)).State == "missing","missing exit never marked as flat P&L");

        var opening = await catalog.AssignAsync("t","t",catalog.Strategies["opening-breakout"],now,CancellationToken.None);
        async Task<SupervisorScriptOrder?> AtHour(int hour)
        {
            var close = new DateTimeOffset(2026,12,10,hour,55,0,TimeSpan.FromHours(9));
            var bars = Enumerable.Range(0,9).Select(i=>new SupervisorBar(close.AddMinutes((i-9)*5),100,101,99,100,100))
                .Append(new(close,101,103,100,102,180)).ToArray();
            return await catalog.EvaluateAsync(opening,new(bars,102,1,0,0,0,0,0,0,true,false) { Market="Stock" },CancellationToken.None);
        }
        Check(await AtHour(9) is not null && await AtHour(13) is null,"opening breakout stock entry window");
    }

    // TrendLong explicitly rejects 15:10–15:35 KST. Anchor the positive fixture in the regular session.
    private sealed class TradingHoursClock : TimeProvider
    {
        private readonly long _start = TimeProvider.System.GetTimestamp();
        public override DateTimeOffset GetUtcNow() =>
            new DateTimeOffset(2026,12,15,4,0,0,TimeSpan.Zero) + TimeProvider.System.GetElapsedTime(_start);
    }

    private sealed class WatchAnalyst(TimeProvider clock) : ISupervisorAnalyst
    {
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<SupervisorPlan[]> PlanAsync(SupervisorAccountState account, SupervisorUniverse universe, CancellationToken token)
        {
            var now = clock.GetUtcNow();
            SupervisorPlan[] plans = [new(account.Account.Key, new(Broker.Equity.Id, "watch", null, "관망", []),
                now, now.AddMinutes(30), []) { RuleStrategyId = "trend-long", AnalysisSessionId = Guid.NewGuid() }];
            universe.OnPlansReady!(plans);
            await Release.Task.WaitAsync(token);
            return plans;
        }
    }

    private static async Task VerifyShadowWatchAsync(string folder, SupervisorCatalog catalog)
    {
        var store = new SupervisorStore(Path.Combine(folder, "shadow-watch.db"));
        var clock = new TradingHoursClock();
        var broker = new Broker { AccountClock = clock };
        var analyst = new WatchAnalyst(clock);
        await using var supervisor = new MarketSupervisor(broker, analyst, store, catalog, clock, new LoggingService());
        var at = clock.GetUtcNow();
        store.SavePlans(Broker.Stock.Key, [new(Broker.Stock.Key, new("Stock/KOSPI/000001", "watch", null, "기존", []), at, at.AddMinutes(10), [])]);
        supervisor.Configure([Broker.Stock], auto: false);
        supervisor.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        while (store.OpenShadowPairs(Broker.Stock.Key).FirstOrDefault() is not { State: "open", Rule.Direction: 1, Ai.Direction: 0 })
            await Task.Delay(100, timeout.Token);
        Check(store.Plans(Broker.Stock.Key).Length == 2, "streaming preserves pending plans while execution is active");
        analyst.Release.TrySetResult();
        while (store.Plans(Broker.Stock.Key).Length != 1) await Task.Delay(50, timeout.Token);
        Check(supervisor.Monitoring.History("Stock").Length == 1, "final commit does not publish twice");
        Check(broker.Submissions.IsEmpty && store.LastOrder(Broker.Stock.Key, Broker.Equity.Id) is null,
            "analysis-only evaluates a watch against the independent rule without touching the order ledger");
    }

    private static async Task VerifyManualControlAsync(string folder, SupervisorCatalog catalog)
    {
        var analyst = new WaitingAnalyst();
        var store = new SupervisorStore(Path.Combine(folder, "manual-supervisor.db"));
        var broker = new Broker();
        using var runtime = new MarketSupervisor(broker, analyst, store, catalog, TimeProvider.System, new LoggingService());
        var choices = new[] { Broker.Stock, Broker.Future };
        SupervisorAccount? Restore(SupervisorAccount account) =>
            DumbTrader.Views.MarketSupervisorView.RestoreAccount(choices,account.Market,
                new SupervisorStore(Path.Combine(folder,"manual-supervisor.db")).LoadSelectedAccounts(),
                null,account.Number);
        Check(Restore(Broker.Future)==Broker.Future,"first use still offers the only matching account");
        runtime.Configure([Broker.Future], auto:false, analyze:false);
        Check(Restore(Broker.Future)==Broker.Future && Restore(Broker.Stock)==null,
            "futures only survives a restart and overrides the current stock account");
        runtime.Configure([], auto:false, analyze:false);
        Check(Restore(Broker.Future)==null && Restore(Broker.Stock)==null && runtime.Accounts.Length==0,
            "persist both markets off even when each has only one account");
        runtime.Configure([Broker.Stock], auto: false, analyze: false);
        Check(Restore(Broker.Stock)==Broker.Stock && Restore(Broker.Future)==null,
            "stock only survives a restart and overrides the current futures account");
        Check(DumbTrader.Views.MarketSupervisorView.RestoreAccount(choices,"OFuture",
            [new("Stock",Broker.Stock.Number)],null,Broker.Future.Number)==null,"legacy stock-only selection");
        Check(DumbTrader.Views.MarketSupervisorView.RestoreAccount(choices,"Stock",
            [new("Stock","missing")],null,Broker.Stock.Number)==null,"never substitute a different saved account");
        runtime.Start();
        Check(!runtime.AnalysisEnabled && !analyst.Started.Task.IsCompleted, "applying an account leaves AI stopped");
        runtime.Configure([Broker.Stock], auto: false);
        await analyst.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        runtime.Configure([Broker.Stock], auto: true);
        Check(runtime.AnalysisEnabled && runtime.Automatic, "enabling orders preserves the current AI run");
        Check(broker.ScannedMarkets?.SetEquals(["Stock"]) == true &&
            runtime.LatestScan!.Instruments.Values.All(i=>i.Market=="Stock"),"only the enabled market is scanned");
        runtime.StopAnalysis();
        await analyst.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Check(!runtime.AnalysisEnabled && !runtime.Automatic && runtime.Accounts.Single() == Broker.Stock &&
            store.Plans(Broker.Stock.Key).Length == 0 && broker.Submissions.IsEmpty, "stop cancels analysis and disarms orders");
        runtime.Configure(runtime.Accounts, auto: false);
        await analyst.Restarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Check(runtime.AnalysisEnabled && !runtime.Automatic, "manual restart starts analysis only");
    }

    private static async Task VerifyWatchlistExclusionAsync(string folder, SupervisorCatalog catalog)
    {
        var state = new MarketReadState(TimeProvider.System);
        state.SetStockWatchlist([" 999999 "]);
        state.SetFutureWatchlist(["testz26"]);
        var other = Broker.Equity with { Id = "Stock/KOSPI/000123", Symbol = "000123" };
        var items = new[] { Broker.Equity, Broker.Contract, other };
        var scan = new SupervisorUniverse(items.ToDictionary(i => i.Id),
            items.Select(i => new SupervisorCandidate(i, 125, 5, 1000)).ToArray(), "watchlists");
        var tagged = scan.Candidates[0] with { IsWatchlist = true };
        Check(!XingSupervisorBroker.IsTradableCandidate(tagged) &&
            !(scan with { Candidates = [tagged] }).ExcludingManual(null).Instruments.ContainsKey(Broker.Equity.Id),
            "a tagged candidate cannot re-enter through the instrument master");

        using var feed = new MarketFeedCoordinator(watchlists: state);
        var analyst = new ConcurrentAnalyst();
        var broker = new Broker { Scan = scan };
        var store = new SupervisorStore(Path.Combine(folder, "watchlists.db"));
        await using var runtime = new MarketSupervisor(broker, analyst, store, catalog, TimeProvider.System,
            new LoggingService(), state, feed);
        runtime.Configure([Broker.Stock, Broker.Future], auto: true);
        feed.TrackAnalysis(items, DateTimeOffset.UtcNow.AddMinutes(5));
        runtime.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (analyst.Calls.Count < 2) await Task.Delay(20, timeout.Token);
        Check(analyst.Calls.All(c => c.Instruments.Values.Single() == other && c.Candidates.Single().Instrument == other)
            && analyst.Accounts.All(a => a.Positions.Count == 0 && a.Orders.Count == 0)
            && feed.AnalysisTargets("OFuture").Length == 0 && feed.AnalysisTargets("Stock").Single() == other,
            "manual stocks and held futures with pending orders stay out of AI inputs and subscriptions");
        state.SetStockWatchlist([other.Symbol, Broker.Equity.Symbol]);
        Check(runtime.LatestScan!.Instruments.Count == 0 && feed.AnalysisTargets("Stock").Length == 0 &&
            runtime.Automatic, "manual registration immediately retires AI targets without disabling automation");
        state.SetStockWatchlist([other.Symbol]);
        while (runtime.LatestScan!.Instruments.Count != 1) await Task.Delay(20, timeout.Token);
        Check(runtime.LatestScan.Instruments.Values.Single() == Broker.Equity && broker.Submissions.IsEmpty &&
            broker.BookReads == 0, "removal restores only the released stock on a new scan");
    }

    private sealed class ConcurrentAnalyst : ISupervisorAnalyst
    {
        internal readonly ConcurrentQueue<SupervisorUniverse> Calls = new();
        internal readonly ConcurrentQueue<SupervisorAccountState> Accounts = new();
        internal readonly TaskCompletionSource FinishScan = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource FinishReviews = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<SupervisorPlan[]> PlanAsync(SupervisorAccountState account, SupervisorUniverse universe, CancellationToken token)
        {
            var now = DateTimeOffset.UtcNow;
            Accounts.Enqueue(account);
            Calls.Enqueue(universe);
            var scan = universe.ReviewContext is null;
            await (scan ? FinishScan : FinishReviews).Task.WaitAsync(token);
            return universe.Candidates.Where(c => c.Instrument.Market == account.Account.Market)
                .Select(c => new SupervisorPlan(account.Account.Key, new(c.Instrument.Id, "watch", null, universe.AnalysisKind, []),
                    now, now.AddMinutes(10), [])).ToArray();
        }
    }

    private static async Task VerifyConcurrentReviewsAsync(string folder, SupervisorCatalog catalog)
    {
        var at=DateTimeOffset.UtcNow;
        var input=new SupervisorAccountState(Broker.Stock,1,at,new Dictionary<string,SupervisorPosition>
            {{Broker.Equity.Symbol,new(Broker.Equity.Symbol,7,0,7,125)}},[]);
        var regular=new SupervisorPlan(Broker.Stock.Key,new(Broker.Equity.Id,"sell","profit-lock","정기",[]),at,at.AddMinutes(10),[]);
        var review=regular with {IssuedAt=at.AddSeconds(1), Selection=regular.Selection with {Direction="hold"}};
        string? Conflict(SupervisorPlan plan,SupervisorPlan? current,bool urgent,SupervisorAccountState snapshot) =>
            MarketSupervisor.PlanConflict(plan,current,urgent,Broker.Equity.Symbol,input,snapshot,input.ConnectionGeneration);
        Check(Conflict(regular,review,false,input)!=null && Conflict(review,regular,true,input)==null &&
            Conflict(regular with {IssuedAt=review.IssuedAt},review,false,input)!=null &&
            Conflict(review,regular with {IssuedAt=review.IssuedAt},true,input)==null &&
            Conflict(regular with {IssuedAt=at.AddMinutes(1)},review,false,input)==null &&
            Conflict(review,regular,true,input with {ObservedAt=at.AddSeconds(2),Positions=new Dictionary<string,SupervisorPosition>()})!=null,
            "regular and event results follow observation order and reject stale holdings");
        var items = Enumerable.Range(0, 7).Select(i => Broker.Equity with
            { Symbol = $"12345{i}", Id = $"Stock/KOSPI/12345{i}" }).ToArray();
        var scanned = items.Append(Broker.Equity).ToArray();
        var broker = new Broker { Scan = new(scanned.ToDictionary(i => i.Id),
            scanned.Select(i => new SupervisorCandidate(i, 100, 0, 100)).ToArray(), "parallel") };
        var market = new MarketReadState(TimeProvider.System) { Connected = true };
        var analyst = new ConcurrentAnalyst();
        var store = new SupervisorStore(Path.Combine(folder, "parallel.db"));
        using var supervisor = new MarketSupervisor(broker, analyst, store, catalog, TimeProvider.System, new LoggingService(), market);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        supervisor.Configure([Broker.Stock, Broker.Future], auto: false);
        supervisor.Start();
        while (analyst.Calls.Count < 2) await Task.Delay(25, timeout.Token);
        foreach (var item in items)
            foreach (var price in new[] { 100, 104 })
                market.ObserveStockTrade(new() { shcode = item.Symbol, price = price, chetime = "103000", cvolume = 1, volume = price });
        while (analyst.Calls.Count < 4) await Task.Delay(25, timeout.Token);
        var reviews = analyst.Calls.Where(c => c.AnalysisKind == "가격 급변").ToArray();
        Check(reviews.Length == 2 && reviews.All(r => r.RequestedAt <= r.ScannedAt && r.Candidates.Count <= 6) &&
            reviews.SelectMany(r => r.Candidates).All(c => c.LastPrice == 125 && c.BestAsk == 125) &&
            reviews.SelectMany(r => r.Instruments.Keys).Distinct().Count() == 7, "parallel reviews use refreshed quotes during both market scans");
        analyst.FinishReviews.SetResult();
        while (store.Plans(Broker.Stock.Key).Length < 7) await Task.Delay(25, timeout.Token);
        analyst.FinishScan.SetResult();
        while (store.Plans(Broker.Stock.Key).Length < 8) await Task.Delay(25, timeout.Token);
        Check(store.Plans(Broker.Stock.Key).Count(p => p.Selection.Reason == "가격 급변") == 7 && broker.Submissions.IsEmpty,
            "older regular response preserves newer reviews");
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

    private static void VerifyTokenUsage(string folder)
    {
        var reader = new CodexUsageReader();
        reader.Append("bad turn.completed\n" + new string('x', 40000) + "\n");
        reader.Append("{\"type\":\"turn.com");
        reader.Append("""
            pleted","usage":{"input_tokens":100,"cached_input_tokens":80,"output_tokens":20,"reasoning_output_tokens":10}}
            {"type":"turn.completed","usage":{"input_tokens":300,"cached_input_tokens":20,"output_tokens":40}}
            {"type":"turn.completed","usage":{"input_tokens":50,"output_tokens":5}}
            """);
        reader.CompleteLine();
        Check(reader.Tokens == new CodexTokens(450, 65, 100, 400, 10, 3), "chunked usage, missing cache fields and final line");
        var at = new DateTimeOffset(2026, 12, 17, 14, 59, 0, TimeSpan.Zero);
        var usage = new CodexUsageStore(folder);
        usage.Record(at, Guid.NewGuid(), null, 50, default);
        Check(usage.Read(at).HitRate == "—", "missing usage is not a zero percent hit rate");
        Parallel.For(0, 8, i => usage.Record(at, Guid.NewGuid(), "fixture", 100, reader.Tokens));
        var today = usage.Read(at);
        Check(today.Calls == 9 && today.Missing == 1 && today.Tokens.Input == 3600 &&
            today.HitRate == $"{25d:F1}%" && today == new CodexUsageStore(folder).Read(at) &&
            usage.Read(at.AddMinutes(1)).Calls == 0, "weighted usage, concurrency, restart and KST midnight");
    }

    internal static async Task CheckAnalystAsync(XingQueryExecutor executor, CancellationToken token, MarketDataService? history = null,
        TimeProvider? marketClock = null)
    {
        var root = Directory.CreateTempSubdirectory("supervisor-analyst-").FullName;
        try
        {
            var options = new StrategyCandidateRepository(root);
            options.SaveOptions(new() { Model = "legacy-fixture", WorkRoot = Path.Combine(root, "jobs"),
                CliPath = Path.Combine(AppContext.BaseDirectory, "MarketRead.Tests.exe"), TimeoutSeconds = 15 });
            var clock = marketClock ?? TimeProvider.System;
            var catalog = new SupervisorCatalog(Path.Combine(AppContext.BaseDirectory, "strategy", "supervisor"));
            var storePath = Path.Combine(root, "supervisor.db");
            var store = new SupervisorStore(storePath);
            Check(store.LoadCodexSettings() is null, "an existing database starts with inherited model settings");
            var legacy = JsonSerializer.Deserialize<SupervisorCodexSettings>("""{"Model":"old","Effort":"medium"}""")!;
            Check(legacy.StockStyle == "균형형" && legacy.FutureStyle == "균형형" &&
                legacy.StyleInstructions("Stock") == "", "legacy settings retain original selection rules");
            Check(legacy.WatchLimit("Stock") == 10 && legacy.WatchLimit("OFuture") == 10, "legacy watch limits");
            var saved = SupervisorCodexSettings.FromInput(" supervisor-fixture ", "high", "공격적", "보수적") with
                { StockWatchLimit = 4, FutureWatchLimit = 12 };
            store.SaveCodexSettings(saved);
            var reopened = new SupervisorStore(storePath);
            Check(reopened.LoadCodexSettings() == saved && saved.StyleInstructions("OFuture").Contains("보수적"),
                "market-specific styles survive reopening");
            var reasoningLog = new SupervisorReasoningLogBuffer(Path.Combine(root, "reasoning"));
            var broker = new Broker { Session = executor.SessionEpoch!.Value };
            var planner = new CodexSupervisorAnalyst(new(options), options, new(new(executor, clock),history), catalog, new NewsFixture(), clock, reopened, reasoningSink: reasoningLog, quoteBroker: broker);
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
            if (history != null)
            {
                var key=MarketDataService.BarsKey(history.EnvironmentId,new(Broker.Equity,1));
                var end=MarketSessionResolver.LastClose(new(Broker.Equity,1),at,[])!.Value;
                await history.Store.SaveAsync(Enumerable.Range(1,2).Select(i=>MarketDataStore.Bar(key,new(
                    end.AddMinutes(-i),end.AddMinutes(1-i),101,103,100,102,25,"t8412",end))),at,token);
            }
            var bookClock = new FixtureClock(at);
            using (var feed = new MarketFeedCoordinator(clock: bookClock, executor: executor))
            {
                feed.TrackAnalysis([Broker.Contract], at.AddSeconds(5));
                Check(feed.AnalysisTargets("OFuture").Single().Id == Broker.Contract.Id &&
                    feed.FutureDiagnostics(Broker.Contract.Symbol, at).Contains("서비스 없음"),
                    "future interest is visible even when no real-time service is configured");
                var probe = new CodexSupervisorAnalyst(new(options), options, new(new(executor, bookClock), history),
                    catalog, new NewsFixture(), bookClock, reopened, feed: feed, quoteBroker: broker);
                var epoch = snapshot.Epoch;
                feed.RecordAnalysisBook("Stock", held.Symbol, 120, 121, at, at, "H1/HA");
                var page = new Dictionary<string, SupervisorBook>();
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                broker.BookWait = release.Task;
                var first = probe.LoadBooksAsync(broker, [held, Broker.Equity], epoch, Guid.NewGuid(), page, token);
                var duplicate = probe.ReadBookAsync("test", Broker.Equity, epoch, null,
                    _ => throw new Exception("duplicate single TR"), token);
                release.SetResult();
                await first;
                Check((await duplicate).Book?.Bid == 125 && broker.BookReads == 1 && page[held.Id].Bid == 120 &&
                    feed.AnalysisBook(held, epoch + 1) is null, "live preferred, pending batch shared and epoch isolated");
                bookClock.Now = at.AddSeconds(7);
                Check(feed.AnalysisTargets("OFuture").Length == 0, "expired future interest removed");
                broker.BookWait = Task.FromException(new TimeoutException("미전송 테스트"));
                await probe.LoadBooksAsync(broker, [held], epoch, Guid.NewGuid(), page, token);
                var retained = page[held.Id];
                Check(retained.Bid == 120 && retained.ReceivedUtc == at && !retained.Recent(bookClock.Now) &&
                    retained.Describe(bookClock.Now).Contains("참고 전용") && retained.Status.Contains("미전송 테스트"),
                    "failed refresh retains original receipt and failure reason");
                var stale = await probe.ReadBookAsync("test", held, epoch, null,
                    _ => throw new Exception("cooldown bypassed"), token);
                Check(!stale.SupportsEntry && stale.Book?.ReceivedUtc == at, "no repeated fallback during cooldown");
                broker.BookWait = Task.CompletedTask;
                var pending = probe.ReadBookAsync("test", Broker.Equity, epoch, null, async ct =>
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                    throw new Exception("single TR should be cancelled");
                }, token);
                feed.RecordAnalysisBook("Stock", Broker.Equity.Symbol, 122, 123, bookClock.Now, bookClock.Now, "H1/HA");
                Check((await pending).Book is { Bid: 122, Ask: 123 }, "queued single replaced by feed");
                var batch = new Dictionary<string, SupervisorBook>();
                bookClock.Now = at.AddSeconds(30);
                broker.DeferPreparation = true;
                var queued = probe.LoadBooksAsync(broker, [held], epoch, Guid.NewGuid(), batch, token);
                var readsBefore = broker.BookReads;
                feed.RecordAnalysisBook("Stock", held.Symbol, 126, 127, bookClock.Now, bookClock.Now, "H1/HA");
                await queued;
                Check(batch[held.Id].Bid == 126 && readsBefore == broker.BookReads, "queued batch replaced before transmission");
                broker.DeferPreparation = false;
            }
            var result = await planner.PlanAsync(snapshot, universe, token);
            var usage = options.CodexUsage.Read(DateTimeOffset.UtcNow);
            Check(usage.Calls > 0 && usage.Missing == 0 && usage.Tokens.Cached == usage.Calls * 800,
                "mock CLI usage survives diagnostic truncation");
            Check(result.Any(row => row.Selection is { StrategyId: "defensive", Direction: "sell" }), "model sees held quantity");
            var entry = result.Single(row => row.Selection.InstrumentId == Broker.Equity.Id);
            Check(entry.Evidence.Any(row => row.Id == $"market/{Broker.Equity.Id}" && row.Data.Contains("\"quote\"")),
                "the stored plan retains full market evidence");
            Check(entry.Armed && entry.Profile is { Horizon:"Swing",HoldingSessions:2 } && entry.Profile.Requested==saved.Profile("Stock") && entry.Selection.StrategyId == "trend-long" && entry.Evidence.Any(row => row.Data == "opened article"),
                "Codex response uses catalog selection and fetched evidence");
            var (_, loggedSessions) = reasoningLog.Snapshot();
            Check(loggedSessions.Length == 1 && loggedSessions[0].Status == "완료", "reasoning log captures completed session");
            Check(loggedSessions[0].TradingStyle == "공격적", "session records applied stock style");
            if (history!=null)
                Check(entry.Evidence.Any(e=>e.Id=="market/data/2" && !e.SupportsEntry && e.Observations.Length==10),
                    "semantic history retains samples without entry authority");
            string[] expectedSteps=history==null ? ["open_source","search_tr","describe_tr","finish"] :
                ["open_source","get_data_availability","get_market_bars","finish"];
            Check(loggedSessions[0].Steps.First() is { Action: "batch_orderbook", Detail: { } books } &&
                books.Contains("매수 125 / 매도 125") && books.Contains("기준 미확인") &&
                loggedSessions[0].Steps.Skip(1).Select(s => s.Action).SequenceEqual(expectedSteps),
                "reasoning log records every tool round and finish in order");
            Check(CodexSupervisorAnalyst.LookupError(null, "Stock", universe, _ => true)!.Contains("누락") &&
                CodexSupervisorAnalyst.LookupError(held.Symbol, "Stock", universe, _ => true)!.Contains("형식") &&
                CodexSupervisorAnalyst.LookupError(held.Id, "Stock", universe, _ => false)!.Contains("전체 후보") &&
                CodexSupervisorAnalyst.LookupError(held.Id, "Stock", universe, _ => true) == null,
                "query scope spans batches but excludes unauthorized symbols");
            Check(new SupervisorBook(100, null, null, at.AddSeconds(-10), "test", "ok").Describe(at).Contains("지연") &&
                new SupervisorBook(null, null, null, null, "test", "empty").Quality == "호가 없음",
                "stale and missing order books are identified");
            Check(loggedSessions[0].Steps[^1].Detail?.Contains("사유:", StringComparison.Ordinal) == true,
                "reasoning log finish step includes selection reasons");
            if (history != null)
            {
                await planner.PlanAsync(snapshot, universe with { ReviewContext = "repair-book" }, token);
                var steps = reasoningLog.Snapshot().Sessions.Single(s => s.Steps.Any(t => t.Action == "get_orderbook")).Steps;
                Check(steps[1].Detail!.Contains("InstrumentId 누락") && steps[1].Detail!.Contains(held.Id) &&
                    steps[2].Detail!.Contains("매도") && steps[2].Detail!.Contains("수신") && steps.Last().Action == "finish",
                    "missing InstrumentId is logged, corrected and retried");
            }
            var expanded = universe.Instruments.ToDictionary(p => p.Key, p => p.Value);
            for (var n = 0; n < 6; n++)
            {
                var item = held with { Id = $"Stock/KOSPI/22222{n}", Symbol = $"22222{n}" };
                expanded.Add(item.Id, item);
            }
            var busy = expanded.Values.Last();
            var prioritized = CodexSupervisorAnalyst.AnalysisGroups(expanded.Keys, snapshot, universe with { Instruments = expanded },
                new Dictionary<string, SupervisorCandidate> { [busy.Id] = new(busy, 100, 2, 5000) { TradingValue = 500000 } }, true);
            Check(prioritized[0].SequenceEqual([held.Id, busy.Id]) && prioritized.SelectMany(g => g).Distinct().Count() == 8,
                "held and most liquid contracts go first with full coverage");
            Check(prioritized.Select(g => g.Length).SequenceEqual([2,3,3]),"smaller regular batches, fast first pair");
            var streamed = new ConcurrentQueue<int>();
            var all = await planner.PlanAsync(snapshot, universe with
            {
                Instruments = expanded, ReviewContext = "batch",
                OnPlansReady = plans =>
                {
                    streamed.Enqueue(plans.Length);
                    if (plans.Length == 2) File.WriteAllText(Path.Combine(root, "jobs", "second-ready"), "ok");
                }
            }, token);
            Check(streamed.SequenceEqual([2, 5, 1]), "later group publishes while first group is blocked, then only missing ID");
            var batchLog = reasoningLog.Snapshot().Sessions.Single(s => s.CandidateCount == expanded.Count);
            Check(all.Length == 8 && all.All(p => !p.Omitted && p.Selection.Reason == p.Selection.InstrumentId + " 관망 근거") &&
                batchLog.Steps.Count(s => s.Action == "batch") == 3 &&
                batchLog.Steps.Last().Detail?.Contains("관망(null)") == false, "split analysis retries only missing candidates");
            if (history is null)
            {
                // Regular discovery caps new candidates at 30. The held position is independently mandatory.
                var many = Enumerable.Range(0, 30).Select(i =>
                {
                    var item = held with { Id = $"Stock/KOSPI/{300000+i}", Symbol = (300000+i).ToString() };
                    return new SupervisorCandidate(item, 125, i is >=10 and <20 ? 5 : 0, i >=28 ? 999 : 1)
                    { TradingValue = i < 10 ? 1000 : 1, VolumeSurgePercent = i is >=20 and <28 ? 500 : 0 };
                }).ToArray();
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                long firstPublished = -1;
                var timings = await planner.PlanAsync(snapshot,
                    new SupervisorUniverse(many.Select(m => m.Instrument).Append(held).ToDictionary(i => i.Id), many, "timing-31")
                    { OnPlansReady = plans => Interlocked.CompareExchange(ref firstPublished, elapsed.ElapsedMilliseconds, -1) }, token);
                Check(firstPublished >= 0 && firstPublished < 30000 && elapsed.ElapsedMilliseconds < 90000 &&
                    timings.Length == 31 && timings.All(p => !p.Omitted) && timings.Any(p=>p.Selection.InstrumentId==held.Id),
                    $"31 candidate fixture meets publication targets ({timings.Length}, first={firstPublished}ms, total={elapsed.ElapsedMilliseconds}ms)");
                Console.WriteLine($"Mock CLI 31/31: first {firstPublished}ms, all {elapsed.ElapsedMilliseconds}ms.");
                var timer = new AnalysisClock(at);
                var partialLog = new SupervisorReasoningLogBuffer(Path.Combine(root, "partial"));
                var timed = new CodexSupervisorAnalyst(new(options), options, new(new(executor, timer), null),
                    catalog, new NewsFixture(), timer, reopened, reasoningSink: partialLog, quoteBroker: broker);
                var six = expanded.Take(6).ToDictionary(p => p.Key, p => p.Value);
                var published = 0;
                try
                {
                    await timed.PlanAsync(snapshot, universe with
                    {
                        Instruments = six, ReviewContext = "batch",
                        OnPlansReady = plans => { published += plans.Length; timer.Expire(); }
                    }, token);
                    throw new Exception("expected analysis deadline");
                }
                catch (TimeoutException)
                {
                    var log = partialLog.Snapshot().Sessions.Single();
                    Check(published == 5 && log.Status == "부분 완료" && log.Steps.Last().Action == "timeout" &&
                        log.Steps.Last().Detail!.Contains(six.Values.Last().DisplayLabel) &&
                        log.FinalSummary!.Contains("5/6"), "deadline keeps five published decisions and identifies the missing candidate");
                }
                foreach (var context in new[] { "repair-horizon", "invalid-horizon" })
                {
                    var previousCalls = options.CodexUsage.Read(DateTimeOffset.UtcNow).Calls;
                    var delivered = new List<string>();
                    var reviewed = await planner.PlanAsync(snapshot, universe with
                    {
                        ReviewContext = context,
                        OnPlansReady = plans => delivered.AddRange(plans.Select(p => p.Selection.InstrumentId))
                    }, token);
                    Check(options.CodexUsage.Read(DateTimeOffset.UtcNow).Calls == previousCalls + 2 &&
                        reviewed.Single(p => p.Selection.InstrumentId == held.Id).Selection.Direction == "hold",
                        "one horizon repair preserves the valid holding");
                    Check(context == "repair-horizon"
                        ? delivered.SequenceEqual([held.Id, Broker.Equity.Id]) &&
                            reviewed.Single(p => p.Selection.InstrumentId == Broker.Equity.Id).Selection is
                                { Direction: "watch", StrategyId: null, Horizon: null }
                        : delivered.SequenceEqual([held.Id]) && reviewed.Length == 1,
                        "publish valid peer first, accept a corrected watch and exclude persistent mismatches");
                }
            }
            reopened.SaveCodexSettings(saved with { StockHorizon = "Scalp", StockRevision = Guid.NewGuid() });
            var scalp = reopened.LoadCodexSettings()!.Profile("Stock");
            var id = Broker.Equity.Id;
            var reference = entry.Evidence.Single(e=>e.Id=="market/"+id);
            var monitor = new SupervisorSelection(id,"monitor_long",RealtimeStrategies.Id,"감시",[reference.Id]);
            bool Denied(SupervisorSelection[] picks, SupervisorEvidence proof, SupervisorUniverse market)
            {
                var error = CodexSupervisorAnalyst.ValidateSelections(picks,snapshot,market,[id],
                    new() { [proof.Id]=proof },RealtimeStrategies.All.ToDictionary(s=>s.Id),scalp,
                    [],[],out var good);
                return error != null && good.Length==0;
            }
            Check(Denied([monitor with { Direction="buy" }],reference,universe) &&
                Denied([monitor with { Direction="monitor_short" }],reference,universe) &&
                Denied([monitor],reference with { InstrumentId=held.Id },universe) &&
                Denied([monitor with { Rationale=new("buy",[],["unknown"],null) }],reference,universe) &&
                Denied([monitor],reference with { SupportsEntry=false },universe) &&
                Denied([monitor,monitor],reference,universe) &&
                Denied([monitor with { Rationale=new("buy",[reference.Id],[reference.Id],null) }],reference,universe) &&
                Denied([monitor],reference,universe with { Candidates=[universe.Candidates[0] with { BestBid=100, BestAsk=101 }] }) &&
                Denied([monitor],reference,universe with { Candidates=[universe.Candidates[0] with { ChangePercent=15 }] }),
                "scalp directions, evidence, duplicates, spread and overheating fail closed");
            string[] excluded = [];
            var monitoring = await planner.PlanAsync(snapshot, universe with
                { ReviewContext = "scalp-mixed", OnSelectionsExcluded = ids => excluded = ids }, token);
            Check(excluded.SequenceEqual([held.Id]), "only the invalid instrument is excluded from replacement");
            Check(monitoring.Single() is { Selection: { Direction: "buy", StrategyId: RealtimeStrategies.Id,
                Rationale.Support.Length: 1 }, RealtimeSource: not null, Profile.Horizon: "Scalp" } &&
                reasoningLog.Snapshot().Sessions.Any(s=>s.Status=="부분 완료" &&
                    s.Steps.Any(t=>t.Action=="validation" && t.Detail.Contains("종목 제외"))),
                "valid monitored direction survives a malformed peer and retains a realtime rule");
            var repairPublished = new List<string>();
            var fixedPlans = await planner.PlanAsync(snapshot, universe with
            {
                ReviewContext = "repair-rationale",
                OnPlansReady = plans => repairPublished.AddRange(plans.Select(p=>p.Selection.InstrumentId))
            }, token);
            Check(fixedPlans.Length == 2 && repairPublished.SequenceEqual([held.Id,id]) &&
                fixedPlans.Single(p=>p.Selection.InstrumentId==id).Selection.Rationale!.Support.Single()==reference.Id,
                "publish valid peer first and revalidate only malformed rationale");
            var recovered = await planner.PlanAsync(snapshot, universe with { ReviewContext = "scalp-watch" }, token);
            Check(recovered.Length==2 && recovered.Single(p=>p.Selection.InstrumentId==Broker.Equity.Id).Selection is
                { Direction:"watch", StrategyId:null, Rationale:null, EvidenceIds.Length:1 },
                "an ambiguous watch remains a watch without contradictory attribution");
            reopened.SaveCodexSettings(saved);
            foreach (var (scenario, expected) in new[]
            {
                ("bad-evidence", $"Selections[0] InstrumentId={Broker.Equity.Id} Direction=buy · 미등록 EvidenceIds[0]=market/missing"),
                ("bad-tool", "Action=open_source] 도구 조회 시 Selections는 null"),
                ("empty-recheck", "Recheck 범위 오류")
            })
            {
                try
                {
                    await planner.PlanAsync(snapshot, universe with { ReviewContext = scenario }, token);
                    throw new Exception("Invalid fixture was accepted");
                }
                catch (InvalidOperationException ex)
                {
                    var failed = reasoningLog.Snapshot().Sessions.Single(s => s.FinalSummary == ex.Message);
                    Check(failed.Status == "실패" && failed.Steps[^1].Detail == ex.Message &&
                        ex.Message.Contains(expected) && !ex.Message.Contains("PRIVATE_REASON"), "validation detail in UI");
                    var runId = Guid.ParseExact(ex.Message[^33..^1], "N");
                    using var log = JsonDocument.Parse(options.ReadArtifact(runId, "codex-run.json"));
                    Check(log.RootElement.GetProperty("Outcome").GetString() == ex.Message, "matching CLI failure log");
                }
            }
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); Directory.Delete(root, recursive: true); }
    }

    internal static async Task RespondAsync(string[] args, string input)
    {
        Console.WriteLine("""{"type":"turn.completed","usage":{"input_tokens":1000,"cached_input_tokens":800,"output_tokens":50}}""");
        Console.WriteLine(new string('x', 9000));

        Check(input.Contains("매매 성향은 공격적") && !input.Contains("매매 성향은 보수적") &&
            input.Contains("0.5% 초과") && input.Contains("SupportsEntry == true"), "stock style preserves entry restrictions");
        Check(!input.Contains("FIXTURE_PRIVATE_NUMBER", StringComparison.Ordinal), "account number stays out of the model prompt");
        var body = input.Split('\n', StringSplitOptions.RemoveEmptyEntries).Last(line => line.StartsWith('{'));
        using var json = JsonDocument.Parse(body);
        var payload = json.RootElement;
        // Inspect the actual CLI inputs for tool calls, finish-only batches and repairs.
        var schemaText = await File.ReadAllTextAsync(args[Array.IndexOf(args, "--output-schema") + 1]);
        using var schema = JsonDocument.Parse(schemaText);
        var fields = schema.RootElement.GetProperty("properties").GetProperty("Selections")
            .GetProperty("items").GetProperty("properties");
        var rationale = fields.GetProperty("Rationale").GetProperty("properties");
        foreach (var list in new[] { fields.GetProperty("EvidenceIds"), rationale.GetProperty("Support"), rationale.GetProperty("Oppose") })
        {
            var items = list.GetProperty("items");
            Check(items.GetProperty("type").GetString() == "string" && !items.TryGetProperty("enum", out _),
                "batch evidence must not change the structured output prefix");
        }
        const string marker = "허용 목록=";
        var tail = input.LastIndexOf(marker, StringComparison.Ordinal);
        Check(tail > input.IndexOf(body, StringComparison.Ordinal), "evidence scope follows the candidate payload");
        using var allowed = JsonDocument.Parse(input[(tail + marker.Length)..]);
        var subjects = payload.GetProperty("candidates").EnumerateArray().Select(c=>c.GetProperty("id").GetString()!).ToHashSet();
        Check(subjects.SetEquals(allowed.RootElement.EnumerateObject().Select(p=>p.Name)), "only current candidates in evidence scope");
        foreach (var source in payload.GetProperty("sources").EnumerateArray())
        {
            var key = source.GetProperty("id").GetString();
            var owner = source.GetProperty("instrumentId").GetString();
            foreach (var subject in subjects)
                Check(allowed.RootElement.GetProperty(subject).EnumerateArray().Any(x=>x.GetString()==key) ==
                    (owner == null || owner == subject), "prompt preserves per-instrument evidence ownership");
        }
        var strategyIds = payload.GetProperty("strategies").EnumerateArray().Select(s => s.GetProperty("id").GetString()!).ToArray();
        Check(body.Contains("양방향") && strategyIds.SequenceEqual(strategyIds.Order(StringComparer.Ordinal)) &&
            body.IndexOf("\"strategies\":", StringComparison.Ordinal) < body.IndexOf("\"observedAt\":", StringComparison.Ordinal),
            "native Hangul and stable strategy prefix precede observation time");
        Check(Path.GetFileName(Environment.CurrentDirectory) == "cli" &&
            Path.GetDirectoryName(args[Array.IndexOf(args, "--output-last-message") + 1]) != Environment.CurrentDirectory,
            "stable CLI directory with isolated response files");
        var expectedEffort = payload.GetProperty("reviewContext").ValueKind == JsonValueKind.Null ? "medium" : "high";
        Check(args.Contains($"model_reasoning_effort=\"{expectedEffort}\""), "regular and precise reasoning effort reaches CLI");
        Check(payload.GetProperty("candidates").EnumerateArray().All(c =>
            c.GetProperty("orderBook").GetString()!.Contains("양방향")), "preloaded quotes available before each analysis");
        if (payload.GetProperty("reviewContext").GetString() is "repair-horizon" or "invalid-horizon")
        {
            var retryHorizon = input.Contains("자동 기간 교정 요청");
            var subjectId = Broker.Equity.Id;
            Check(input.Contains("AutoChoices[StrategyId]") && input.Contains("MaxSwingSessions가 2 미만") &&
                payload.GetProperty("autoChoices").GetProperty("trend-long").EnumerateArray().Single().GetString() == "Swing",
                "the prompt distinguishes Swing-only strategies and unavailable sessions");
            if (retryHorizon)
                Check(subjects.SetEquals([subjectId]) && payload.GetProperty("remainingCalls").GetInt32() == 0,
                    "retry only the mismatched candidate with no research calls");
            var repairPicks = new List<SupervisorSelection>();
            if (!retryHorizon) repairPicks.Add(new("Stock/KOSPI/111111", "hold", null, "보유 관리", []));
            repairPicks.Add(retryHorizon && payload.GetProperty("reviewContext").GetString() == "repair-horizon"
                ? new(subjectId, "watch", null, "확인된 세션 부족", [])
                : new(subjectId, "buy", "trend-long", "기간 불일치", ["market/" + subjectId])
                    { Horizon = "Day", HoldingSessions = 1 });
            await File.WriteAllTextAsync(args[Array.IndexOf(args, "--output-last-message") + 1],
                JsonSerializer.Serialize(new { Action = "finish", Selections = repairPicks }));
            return;
        }
        if (payload.GetProperty("universe").GetString() == "timing-31")
        {
            var selections = payload.GetProperty("candidates").EnumerateArray()
                .Select(c => new SupervisorSelection(c.GetProperty("id").GetString()!, "watch", null, "모의 관망", []));
            await File.WriteAllTextAsync(args[Array.IndexOf(args, "--output-last-message") + 1],
                JsonSerializer.Serialize(new { Action = "finish", Selections = selections }));
            return;
        }
        if (payload.GetProperty("reviewContext").GetString() == "repair-book")
        {
            var trace = payload.GetProperty("toolResults");
            var count = trace.GetArrayLength();
            if (count > 0) Check(trace[0].GetProperty("error").GetString()!.Contains("누락") &&
                trace[0].GetProperty("validIds").EnumerateArray().Any(x => x.GetString() == Broker.Equity.Id), "correction provided");
            object answer = count < 2
                ? new { Action = "get_orderbook", InstrumentId = count == 0 ? null : Broker.Equity.Id }
                : new { Action = "finish", Selections = payload.GetProperty("candidates").EnumerateArray()
                    .Select(c => new SupervisorSelection(c.GetProperty("id").GetString()!, "watch", null, "호가 확인", [])) };
            await File.WriteAllTextAsync(args[Array.IndexOf(args, "--output-last-message") + 1], JsonSerializer.Serialize(answer));
            return;
        }
        if (payload.GetProperty("reviewContext").GetString() == "batch")
        {
            var ids = payload.GetProperty("candidates").EnumerateArray().Select(c => c.GetProperty("id").GetString()!).ToArray();
            Check(ids.Length is 6 or 1 or 2, "bounded batch size");
            if (ids.Length == 6)
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(9));
                while (!File.Exists(Path.Combine(Environment.CurrentDirectory, "..", "second-ready")))
                    await Task.Delay(25, limit.Token);
            }
            var picks = ids.Take(ids.Length == 6 ? 5 : ids.Length)
                .Select(id => new SupervisorSelection(id, "watch", null, id + " 관망 근거", []));
            await File.WriteAllTextAsync(args[Array.IndexOf(args, "--output-last-message") + 1],
                JsonSerializer.Serialize(new { Action = "finish", Selections = picks }));
            return;
        }
        var retryEvidence = input.Contains("근거 ID 교정 요청");
        if (!retryEvidence || payload.GetProperty("reviewContext").GetString() != "repair-rationale")
        {
            var held = payload.GetProperty("candidates").EnumerateArray().Single(item =>
                item.GetProperty("id").GetString() == "Stock/KOSPI/111111");
            Check(held.GetProperty("position").GetProperty("longQuantity").GetInt64() == 3, "model prompt contains current holding");
        }
        var opened = payload.GetProperty("sources").EnumerateArray().Any(item =>
            item.GetProperty("data").GetString() == "opened article");
        if (!retryEvidence || payload.GetProperty("reviewContext").GetString() != "scalp-mixed")
            Check(payload.GetProperty("sources").EnumerateArray().Any(item =>
            item.GetProperty("id").GetString() == $"market/{Broker.Equity.Id}" &&
            item.GetProperty("data").GetString()!.Contains("candidates")), "market evidence reuses the candidate quote");
        var tools = payload.GetProperty("toolResults").GetArrayLength();
        var semantic=input.Contains("시장 자료 도구 v1",StringComparison.Ordinal);
        var action = !opened ? "open_source" : tools == 0 ? semantic ? "get_data_availability" : "search_tr"
            : tools == 1 ? semantic ? "get_market_bars" : "describe_tr" : "finish";
        var entry = Broker.Equity.Id;
        var result = new
        {
            Action = action, Query = semantic ? opened && tools<2 ? "2" : null : tools == 0 ? "ETF NAV" : null, EvidenceId = opened ? null : "source/fixture",
            QueryId = tools == 1 ? "stock.etf_nav" : null, Version = (string?)null, InstrumentId = semantic && opened && tools<2 ? entry : null,
            StartDate = (string?)null, EndDate = (string?)null, Category = (string?)null,
            Selections = action == "finish" ? new SupervisorSelection[]
            {
                new(entry, "buy", "trend-long", "가상 상승", semantic ? [$"market/{entry}", "source/fixture","market/data/2"] : [$"market/{entry}", "source/fixture"]) { Horizon="Swing",HoldingSessions=2 },
                new("Stock/KOSPI/111111", "sell", "defensive", "가상 약세", [])
            } : null
        };
        var response=JsonSerializer.SerializeToNode(result)!.AsObject();
        if (payload.GetProperty("reviewContext").GetString() is "scalp-mixed" or "scalp-watch")
        {
            Check(schemaText.Contains("monitor_long") && schemaText.Contains("monitor_short") &&
                input.Contains("실시간 감시 대상을 선정"), "explicit monitoring directions in the scalp request");
            var key = $"market/{entry}";
            var mixed = payload.GetProperty("reviewContext").GetString() == "scalp-mixed";
            response["Action"] = "finish";
            response["Selections"] = JsonSerializer.SerializeToNode(new SupervisorSelection[]
            {
                mixed ? new(entry,"monitor_long",RealtimeStrategies.Id,"돌파 감시",[key])
                    { Rationale=new("buy",[key,key],[],null) } :
                    new(entry,"watch",null,"관망",[key]) { Rationale=new("buy",[key],[key],null) },
                new("Stock/KOSPI/111111","hold",null,"보유 관리",mixed ? ["unknown"] : [])
            });
        }
        if (payload.GetProperty("reviewContext").GetString() == "repair-rationale")
        {
            var correcting = input.Contains("근거 ID 교정 요청");
            var key = $"market/{entry}";
            if (correcting) Check(payload.GetProperty("candidates").GetArrayLength()==1 &&
                payload.GetProperty("candidates")[0].GetProperty("id").GetString()==entry,"retry scope");
            var pick = new SupervisorSelection(entry,"monitor_long",RealtimeStrategies.Id,"감시",[key])
                { Rationale=new("buy",[correcting ? key : "상승 근거 설명"],[],null) };
            response["Action"] = "finish";
            response["Selections"] = JsonSerializer.SerializeToNode<SupervisorSelection[]>(correcting ? [pick] :
                [pick,new("Stock/KOSPI/111111","hold",null,"보유 관리",[])]);
        }
        if (payload.GetProperty("reviewContext").GetString() == "empty-recheck")
        {
            response["Action"] = "finish";
            response["Selections"] = JsonSerializer.SerializeToNode(new[]
            {
                new SupervisorSelection(entry, "watch", null, "PRIVATE_REASON", [$"market/{entry}"])
                    { Recheck = new(5, null, null, 30) }
            });
        }
        if (payload.GetProperty("reviewContext").GetString() == "bad-evidence")
        {
            response["Action"] = "finish";
            response["Selections"] = JsonSerializer.SerializeToNode(new[]
            {
                new SupervisorSelection(entry, "buy", "trend-long", "PRIVATE_REASON", ["market/missing"])
            });
        }
        if (payload.GetProperty("reviewContext").GetString() == "bad-tool")
            response["Selections"] = new System.Text.Json.Nodes.JsonArray();
        if (semantic)
        {
            response.Remove("QueryId"); response.Remove("Version");
            response["Ids"]=null; response["Offset"]=null; response["Experiment"]=null;
        }
        await File.WriteAllTextAsync(args[Array.IndexOf(args, "--output-last-message") + 1], response.ToJsonString());
    }

    private static async Task CheckFutureRecoveryAsync(string path)
    {
        var now = new DateTimeOffset(2026, 12, 17, 1, 0, 0, TimeSpan.Zero);
        var clock = new AnalysisClock(now);
        var broker = new Broker { AccountClock = clock };
        var reader = new SupervisorAccountReader(broker, clock);
        var account = Broker.Future;
        var store = new SupervisorStore(path);
        var local = new SupervisorSubmission(account.Key, Broker.Contract.Id, 1, now.AddHours(-10),
            new(SupervisorOrderSide.Sell, 2, 100), "00042", "accepted")
            { TradingDay = "20261217", Opening = true, SignalId = "test", QuantityBeforeScalpOrder = 0 };
        Check(store.Reserve(local) && store.UnresolvedOrders(account.Key).Single().Bar == 1, "restart sees old signal");
        var flat = new SupervisorAccountState(account, broker.Session, now,
            new Dictionary<string, SupervisorPosition>(), []) { TradeDay = new(2026,12,17) };
        var row = new SupervisorBrokerOrder(Broker.Contract.Symbol, "42", SupervisorOrderSide.Sell, 2, 100, 0, local.At)
            { ConfirmedDay = flat.TradeDay, Cancelled = 2 };
        SupervisorSubmission Resolve(SupervisorAccountState state, params SupervisorBrokerOrder[] history) =>
            SupervisorOrderRules.ReconcileFuture(local, state, history);
        Check(Resolve(flat) == local && Resolve(flat, row with { Cancelled = 0 }) == local &&
            Resolve(flat, row with { Number = "43" }) == local &&
            Resolve(flat, row with { ConfirmedDay = flat.TradeDay.AddDays(-1) }) == local &&
            Resolve(flat with { Incomplete = true }, row) == local, "absence, incomplete or unrelated evidence never closes an order");
        var held = flat with { Positions = new Dictionary<string, SupervisorPosition>
            { [row.Symbol] = new(row.Symbol, 0, 1, 0, 100) } };
        var partial = row with { Executed = 1, Cancelled = 1 };
        var exposed = held with { Positions = new Dictionary<string, SupervisorPosition>
            { [row.Symbol] = new(row.Symbol, 0, 2, 0, 101) } };
        var first = new FutureExecution(flat.TradeDay, "42", "1", row.Symbol, row.Side, 2, 100, 1, 100);
        var second = first with { ExecutionNumber = "2", Price = 102 };
        SupervisorSubmission Recover(SupervisorAccountState snapshot, params FutureExecution[] fills) =>
            SupervisorOrderRules.RecoverFutureEntry(local, snapshot, fills, out _);
        var recovered = Recover(exposed, first, first, second);
        Check(SupervisorOrderRules.RecoverFutureEntry(local,held,[first],out _,[partial]) is
            { State:"reconciled", BalanceConfirmedFills:1 } &&
            SupervisorOrderRules.RecoverFutureEntry(local,held,[first],out _,[partial with { Cancelled=0 }])==local &&
            SupervisorOrderRules.RecoverFutureEntry(local,held,[first],out _,[partial with { Remaining=1 }])==local &&
            SupervisorOrderRules.RecoverFutureEntry(local,exposed,[first],out _,[partial])==local,
            "partial entry needs exact execution, terminal remainder and matching balance");
        var extra = exposed with { Positions = new Dictionary<string,SupervisorPosition>
            { [row.Symbol] = new(row.Symbol,0,3,0,101) } };
        Check(Recover(extra,first,second)==local,"unattributed extra short must never be covered automatically");
        var overnight = local with { InstrumentId = "OFuture/HKEX/HSIZ26@2026-12",
            At = new DateTimeOffset(2026,12,16,15,3,47,TimeSpan.Zero) };
        var historic = flat with { TradeDay = flat.TradeDay.AddDays(5) };
        var cancellation = row with { Symbol="HSIZ26", ConfirmedDay=new(2026,12,16),
            SubmittedAt=new DateTimeOffset(2026,12,16,23,3,48,TimeSpan.FromHours(9)) };
        SupervisorSubmission NightCancel(params SupervisorBrokerOrder[] previous) =>
            SupervisorOrderRules.RecoverOvernightCancellation(overnight,historic,flat.TradeDay,[],previous);
        Check(NightCancel(cancellation) is { State:"cancelled",TradingDay:"20261216" } &&
            NightCancel(cancellation with { SubmittedAt=cancellation.SubmittedAt!.Value.AddHours(-23) }).State=="cancelled" &&
            NightCancel()==overnight && NightCancel(cancellation,cancellation)==overnight &&
            NightCancel(cancellation with { SubmittedAt=null })==overnight &&
            NightCancel(cancellation with { Cancelled=1 })==overnight &&
            NightCancel(cancellation with { Number="43" })==overnight,
            "overnight cancellation requires unique dated, timed and balanced terminal evidence");
        var expired = cancellation with { Cancelled=0,TerminalStatus="expired" };
        SupervisorSubmission Terminal(params SupervisorBrokerOrder[] ledger) =>
            SupervisorOrderRules.RecoverTerminalStatus(overnight,historic,flat.TradeDay,ledger,[],out _);
        var parent = expired with { TerminalStatus=null };
        var child = cancellation with { TerminalStatus="cancelled",OriginalNumber="42",Number="44" };
        Check(Terminal(expired).State=="cancelled" && Terminal(parent,child).State=="cancelled" &&
            Terminal(expired with { TerminalStatus="rejected" }).State=="rejected" &&
            Terminal(parent)==overnight && Terminal(expired with { Remaining=1 })==overnight &&
            Terminal(parent,child with { Cancelled=1 })==overnight && Terminal(expired,expired)==overnight &&
            Terminal(expired with { Modified=1 })==overnight && Terminal(expired with { SubmittedAt=null })==overnight &&
            SupervisorOrderRules.RecoverTerminalStatus(overnight,historic,flat.TradeDay,[expired],
                [first with { Symbol="HSIZ26" }],out _)==overnight,"terminal status requires unique proof without contradictory fills");
        Check(SupervisorOrderRules.RecoverTerminalStatus(overnight,historic,flat.TradeDay,[],[],out _,[expired]).State=="cancelled" &&
            SupervisorOrderRules.RecoverTerminalStatus(overnight,historic,flat.TradeDay,[expired],[],out _,
                [expired with { TerminalStatus="rejected" }])==overnight,"detail terminal proof cannot override conflicting ledger");
        var hk = exposed with { Positions = new Dictionary<string,SupervisorPosition>
            { ["HSIZ26"] = new("HSIZ26",0,2,0,101) } };
        var nightFill = first with { Symbol="HSIZ26", Day=new(2026,12,16), Quantity=2, Price=101,
            SentLocal=new(2026,12,16,23,3,48), FilledLocal=new(2026,12,16,23,3,49) };
        var closing = nightFill with { OrderNumber="66", ExecutionNumber="88", Side=SupervisorOrderSide.Buy,
            FilledLocal=nightFill.FilledLocal!.Value.AddMinutes(3) };
        SupervisorSubmission Closed(params FutureExecution[] rows) => SupervisorOrderRules.RecoverClosedEntry(
            overnight,historic,flat.TradeDay,rows,[cancellation with { Cancelled=0, Executed=2 }],out _);
        Check(Closed(nightFill,closing).State=="reconciled" && Closed(nightFill)==overnight &&
            Closed(nightFill,closing with { Quantity=1 })==overnight && Closed(nightFill,closing,closing)==overnight &&
            Closed(nightFill,closing with { FilledLocal=nightFill.FilledLocal })==overnight,"closed entry needs complete ordered proof");
        var prior = nightFill with { OrderNumber="11", ExecutionNumber="17", FilledLocal=new(2026,12,16,20,30,0) };
        // The two overnight contracts returned 9 and 11 fills, including unrelated earlier trades.
        foreach (var (symbol,qty,count) in new[]{("HSIZ26",2,9),("HMHZ26",8,11)})
        {
            var submission = overnight with { InstrumentId=$"OFuture/HKEX/{symbol}@2026-12",
                Order=overnight.Order with { Quantity=qty } };
            var open = nightFill with { Symbol=symbol, Quantity=qty, OrderQuantity=qty };
            var cover = closing with { Symbol=symbol, Quantity=qty, OrderQuantity=qty, SentLocal=closing.FilledLocal };
            var proof = cancellation with { Symbol=symbol, Quantity=qty, Cancelled=0, Executed=qty };
            var past = Enumerable.Range(0,count-2).Select(i=>prior with { Symbol=symbol,
                OrderNumber=(100+i).ToString(), ExecutionNumber=(200+i).ToString(),
                SentLocal=new(2026,12,16,20,29,59) }).ToArray();
            SupervisorSubmission Reconcile(FutureExecution[] trades,params SupervisorBrokerOrder[] exits) =>
                SupervisorOrderRules.RecoverClosedEntry(submission,historic,flat.TradeDay,
                    [..past,..trades],[proof,..exits],out _);
            Check(Reconcile([cover,open]) is { State:"reconciled" } done && done.KnownFilled==qty &&
                Reconcile([open])==submission &&
                Reconcile([open,cover,prior with { Symbol=symbol, FilledLocal=new(2026,12,16,23,30,0) }])==submission &&
                Reconcile([open,cover,prior with { Symbol=symbol, FilledLocal=null }])==submission &&
                Reconcile([open,cover,cover])==submission &&
                Reconcile([open,cover with { Side=open.Side }])==submission &&
                Reconcile([open,cover with { Quantity=qty-1 }])==submission &&
                Reconcile([open,cover with { Quantity=qty+1 }])==submission,
                "overnight history isolates only provably earlier fills and never infers a missing cover");
            var half = cover with { Quantity=qty/2, OrderQuantity=qty/2 };
            var other = half with { ExecutionNumber="89",OrderNumber="67", Day=flat.TradeDay,
                FilledLocal=new(2026,12,17,0,1,0) };
            var one = proof with { Side=cover.Side, Number="66",Quantity=qty/2,Executed=qty/2 };
            var two = one with { Number="67",ConfirmedDay=flat.TradeDay };
            Check(Reconcile([half,open,other],one,two).State=="reconciled" &&
                Reconcile([half,open,other],one)==submission &&
                Reconcile([half,open,other],one,two with { Remaining=1 })==submission &&
                Reconcile([half,open,other],one,two with { Executed=0 })==submission &&
                Reconcile([half,open,other],one,two,two)==submission,
                "multiple cover orders require individual terminal proof even across midnight");
            var split = cover with { Quantity=qty/2 };
            var tail = split with { ExecutionNumber="89",OrderQuantity=0,LimitPrice=0 };
            var full = proof with { Side=cover.Side,Number="66" };
            if (symbol=="HSIZ26")
            {
                var amended=full with {Executed=1,Modified=1};
                var childOrder=one with {Number="67",OriginalNumber="00066"};
                var childFill=half with {OrderNumber="67",ExecutionNumber="89",OriginalNumber="66",
                    SentLocal=cover.FilledLocal!.Value.AddSeconds(1),FilledLocal=cover.FilledLocal.Value.AddSeconds(2)};
                Check(Reconcile([open,split,childFill],amended,childOrder).State=="reconciled" &&
                    Reconcile([open,split,childFill],amended,childOrder with {OriginalNumber=null})==submission &&
                    Reconcile([open,split,childFill with {OriginalNumber=""}],amended,childOrder)==submission &&
                    Reconcile([open,split,childFill],amended with {Executed=2},childOrder)==submission &&
                    Reconcile([open,split,childFill],amended,childOrder with {Remaining=1})==submission &&
                    Reconcile([open,split,childFill],amended,childOrder with {OriginalNumber="67"})==submission &&
                    Reconcile([open,split,childFill],amended,childOrder,one with {Number="68"})==submission &&
                    Reconcile([open,split,childFill,childFill],amended,childOrder)==submission,
                    "HSI correction requires a unique ordered parent/child and noncumulative executions");
            }
            if (symbol=="HMHZ26")
            {
                var next=flat.TradeDay.AddDays(1);
                var later=open with {Day=flat.TradeDay,OrderNumber="67",ExecutionNumber="90",Quantity=9,OrderQuantity=9,
                    SentLocal=new(2026,12,18,0,4,0),FilledLocal=new(2026,12,18,0,4,1)};
                var back=later with {Day=next,OrderNumber="68",ExecutionNumber="91",Side=cover.Side,
                    SentLocal=new(2026,12,18,0,6,0),FilledLocal=new(2026,12,18,0,6,1)};
                var laterRow=proof with {Number="67",Quantity=9,Executed=9,ConfirmedDay=flat.TradeDay};
                var backRow=laterRow with {Number="68",Side=cover.Side,ConfirmedDay=next};
                SupervisorSubmission Replay(params FutureExecution[] rest) =>
                    SupervisorOrderRules.RecoverClosedEntry(submission,historic,flat.TradeDay,
                        [open,cover,..rest],[proof,full,laterRow,backRow],out _,next);
                Check(SupervisorOrderRules.NeedsFollowingLedger(submission,flat.TradeDay,[open,cover,later]) &&
                    !SupervisorOrderRules.NeedsFollowingLedger(submission,flat.TradeDay,[open,cover]) &&
                    SupervisorOrderRules.RecoverClosedEntry(submission,historic,flat.TradeDay,
                        [open,cover,later],[proof,full,laterRow],out _)==submission &&
                    Replay(later,back).State=="reconciled" && Replay(later)==submission &&
                    Replay(later with {SentLocal=cover.FilledLocal},back)==submission &&
                    Replay(later,back with {Quantity=8})==submission && Replay(later,back,back)==submission,
                    "HMH subsequent nine contracts need an independent flat boundary and proven terminal fills");

                // The 24 Dec log showed 8 short -> 8 covered -> 9 short, then
                // 5/9 and 3/4. The final link was truncated, so exercise both
                // an unproven remainder and a separate synthetic proof of it.
                var five=back with {Quantity=5,Price=100,SentLocal=new(2026,12,18,16,37,17),
                    FilledLocal=new(2026,12,18,16,37,30)};
                var three=five with {OrderNumber="69",OriginalNumber="68",ExecutionNumber="92",
                    Quantity=3,OrderQuantity=4,SentLocal=new(2026,12,18,16,37,35),FilledLocal=new(2026,12,18,16,37,42)};
                var final=three with {OrderNumber="70",OriginalNumber="69",ExecutionNumber="93",
                    Quantity=1,OrderQuantity=1,SentLocal=new(2026,12,18,16,38,0),FilledLocal=new(2026,12,18,16,38,1)};
                var root=backRow with {Executed=5,Modified=4};
                var middle=backRow with {Number="69",OriginalNumber="00068",Quantity=4,Executed=3,Modified=1};
                var end=backRow with {Number="70",OriginalNumber="00069",Quantity=1,Executed=1};
                SupervisorSubmission Amend(FutureExecution[] closingFills,out string message,params SupervisorBrokerOrder[] closes) =>
                    SupervisorOrderRules.RecoverClosedEntry(submission,historic,flat.TradeDay,
                        [open,cover,later,..closingFills],[proof,full,laterRow,..closes],out message,next);
                Check(Amend([final,three,five],out var trace,end,middle,root) is
                        {State:"reconciled",KnownFilled:8,BalanceConfirmedFills:8} &&
                    trace.Contains("#5") && trace.Contains("부모 #4") && trace.Contains("독립 거래 종결 확인") &&
                    !trace.Contains("00069"), "verified ordered replacements close only the original eight");
                Check(Amend([five,three],out _,root,middle)==submission &&
                    Amend([five,three],out _,root,middle,end)==submission &&
                    Amend([five,three,final],out _,root,middle)==submission &&
                    Amend([five,three,final],out _,root,middle,end with {OriginalNumber="68"})==submission &&
                    Amend([five,three,final with {OriginalNumber="68"}],out _,root,middle,end)==submission &&
                    Amend([five,three,final with {OriginalNumber=""}],out _,root,middle,end)==submission &&
                    Amend([five,three,final with {SentLocal=three.FilledLocal}],out _,root,middle,end)==submission &&
                    Amend([five,three,final with {ExecutionNumber="92"}],out _,root,middle,end)==submission &&
                    Amend([five,three,final],out _,root,middle with {Modified=2},end)==submission &&
                    Amend([five,three,final],out _,root,middle,end with {Remaining=1})==submission &&
                    Amend([five,three,final],out _,root,middle,end,end with {Number="71"})==submission &&
                    Amend([five,three,final],out _,root with {OriginalNumber="70"},middle,end)==submission,
                    "incomplete, out-of-order, ambiguous and cyclic replacement evidence must keep the entry pending");
            }
            Check(Reconcile([open,split,tail],full).State=="reconciled" &&
                Reconcile([open,split,tail])==submission &&
                Reconcile([open,split,tail with { OrderQuantity=qty+1 }],full)==submission &&
                Reconcile([open,split,tail with { LimitPrice=99 }],full)==submission,
                "only independently proved split fills may omit repeated order fields");
            var add = open with { OrderNumber="67",ExecutionNumber="90",
                SentLocal=open.FilledLocal!.Value.AddSeconds(1),FilledLocal=open.FilledLocal.Value.AddSeconds(2) };
            var larger = cover with { OrderQuantity=qty*2,Quantity=qty*2 };
            var addRow = proof with { Number="67" };
            var largerRow = full with { Quantity=qty*2,Executed=qty*2 };
            SupervisorSubmission Additional(FutureExecution[] trades,out string reason,params SupervisorBrokerOrder[] ledger) =>
                SupervisorOrderRules.RecoverClosedEntry(submission,historic,flat.TradeDay,
                    [open,..trades],[proof,..ledger],out reason);
            Check(Additional([larger,add],out _,addRow,largerRow) is { State:"reconciled" } scaled &&
                scaled.KnownFilled==qty &&
                Additional([larger,add],out var why,largerRow)==submission && why.Contains("#2") &&
                !why.Contains("00042") && Additional([add,larger],out _,addRow,largerRow,one)==submission &&
                Additional([add,larger],out _,addRow,largerRow with { Remaining=1 })==submission &&
                Additional([cover,add,larger with { OrderNumber="68",Quantity=qty,OrderQuantity=qty,
                    ExecutionNumber="91",FilledLocal=cover.FilledLocal!.Value.AddSeconds(4) }],out _,full,addRow,
                    full with { Number="68" }).State=="reconciled" &&
                Additional([cover,add with { FilledLocal=cover.FilledLocal!.Value.AddSeconds(1) },
                    cover with { OrderNumber="68",ExecutionNumber="91",FilledLocal=cover.FilledLocal.Value.AddSeconds(2) }],
                    out _,full,addRow,full with { Number="68" })==submission,
                "verified additions close only a single continuous position with a complete ledger");
        }
        SupervisorSubmission Night(params FutureExecution[] fills) =>
            SupervisorOrderRules.RecoverFutureEntry(overnight,hk,fills,out _);
        Check(SupervisorOrderRules.ExecutionStart(overnight,flat.TradeDay)==nightFill.Day &&
            Night(prior,nightFill) is { State:"reconciled", TradingDay:"20261216", KnownFilled:2 } &&
            Night(nightFill with { SentLocal=new(2026,12,17,0,3,48) }).State=="reconciled",
            "prior Hong Kong date requires verified dispatch time and matching position");
        Check(Night(nightFill with { SentLocal=null })==overnight &&
            Night(nightFill with { SentLocal=new(2026,12,16,22,3,48) })==overnight &&
            Night(nightFill,nightFill with { Day=flat.TradeDay })==overnight &&
            Night(nightFill,prior with { FilledLocal=null })==overnight &&
            Night(nightFill,prior with { FilledLocal=new(2026,12,17,0,10,0) })==overnight &&
            SupervisorOrderRules.RecoverFutureEntry(overnight,flat,[nightFill],out _)==overnight,
            "ambiguous date, intervening execution or missing position cannot change the ledger");
        Check(recovered is { State: "reconciled", KnownFilled: 2, BalanceConfirmedFills: 2 } &&
            Recover(exposed, first, first) == local && Recover(held, first, second) == local &&
            Recover(exposed, first, second with { ExecutionNumber = "1" }) == local &&
            Recover(exposed, first, second with { Price = 103 }) == local &&
            Recover(exposed, first, second with { OrderNumber = "43" }) == local &&
            Recover(exposed, first, second, second with { OrderNumber = "43", ExecutionNumber = "3" }) == local &&
            Recover(exposed, first, second with { Side = SupervisorOrderSide.Buy }) == local &&
            Recover(exposed, first, second with { Day = flat.TradeDay.AddDays(-1) }) == local &&
            Recover(exposed with { Orders = [row with { Remaining = 1 }] }, first, second) == local,
            "only matching distinct executions and the correct balance unlock a held short");
        var close = new SupervisorScriptOrder(SupervisorOrderSide.Buy, 2, 102);
        Check(SupervisorOrderRules.Reduces(exposed.Positions[row.Symbol], close) &&
            !SupervisorOrderRules.Reduces(held.Positions[row.Symbol], close) &&
            !SupervisorOrderRules.Reduces(exposed.Positions[row.Symbol], close with { Side = SupervisorOrderSide.Sell }),
            "no reversal or oversized protective exit");
        var exit = local with { Bar = 2, Order = close, Opening = false, State = "pending", BrokerNumber = null };
        Check(!store.Reserve(exit), "unverified entry cannot be bypassed");
        var restart = new SupervisorStore(path + ".verified");
        Check(restart.Reserve(local), "reserve for verified recovery");
        restart.RecordOrder(recovered);
        Check(restart.Reserve(exit) && !new SupervisorStore(path + ".verified").Reserve(exit with { Bar = 3 }),
            "verified entry allows one protective order, never a duplicate across restart");
        var watch = new SupervisorSelection("Stock/KOSDAQ/271160", "watch", null, "관망", ["market/1"])
            { Rationale = new("buy", [], [], null) };
        Check(CodexSupervisorAnalyst.NormalizeWatch(watch, "Stock").Rationale == null &&
            CodexSupervisorAnalyst.NormalizeWatch(watch with { Direction = "buy" }, "Stock").Rationale != null &&
            CodexSupervisorAnalyst.NormalizeWatch(watch with { Rationale = new("short", [], [], null) }, "Stock").Rationale != null &&
            !CodexSupervisorAnalyst.ValidRationale(watch with { Direction = "buy" }, watch.Rationale!, "Stock"),
            "normalize only empty optional watch rationale");
        Check(Resolve(flat, partial) == local && Resolve(held, row) == local &&
            Resolve(held, partial) is { State: "reconciled", KnownFilled: 1 } &&
            Resolve(flat, row with { Cancelled = 0, Rejected = 2 }).State == "rejected", "balance and terminal quantities agree");
        store.RecordOrder(Resolve(flat with { TradeDay = flat.TradeDay.AddDays(1) }, row));
        Check(!new SupervisorStore(path).HasUnresolvedOrder(account.Key), "verified historic cancellation survives restart");
        void Supply(SupervisorAccountState state)
        {
            broker.PendingRead = new();
            broker.PendingRead.SetResult(state with { ObservedAt = clock.GetUtcNow() });
        }
        Task<SupervisorAccountState> Retry(bool aged = true) =>
            reader.ReadAsync(account, default, execution: true, unresolved: true, agedFuture: aged);
        Supply(flat);
        await Retry();
        foreach (var seconds in new[] { 3, 6, 12, 24, 45, 45 })
        {
            var count = broker.AccountReads;
            clock.Advance(seconds - 1);
            await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Retry()));
            Check(broker.AccountReads == count, "flat retry burst coalesced");
            clock.Advance(1);
            Supply(flat);
            await Retry();
            Check(broker.AccountReads == count + 1, "bounded reconciliation backoff");
        }
        Check(broker.RiskReads == 1, "old flat retries do not consume emergency capacity");
        await Retry(false);
        reader.Invalidate(account.Key);
        Supply(held);
        await Retry();
        Check(broker.RiskReads == 3 && reader.RecentHolding(account) != null, "urgent and invalidated reads bypass delay");
        await Retry();
        Check(broker.RiskReads == 4, "exposed unresolved order bypasses delay");
        Supply(flat with { Orders = [row with { Remaining = 2, Cancelled = 0 }] });
        await Retry();
        await Retry();
        Check(broker.RiskReads == 6 && reader.RecentHolding(account) == null, "live cancellations always get fresh data");
        Task<SupervisorAccountState> Risk(string cause) =>
            reader.ReadAsync(account, default, execution: true, unresolved: true, riskCause: cause);
        Supply(exposed);
        await Risk("protect");
        clock.Advance(14);
        await Task.WhenAll(Enumerable.Range(0, 30).Select(_ => Risk("protect")));
        Check(broker.RiskReads == 7, "identical urgent wakes share one held account observation");
        clock.Advance(1);
        Supply(exposed);
        await Risk("protect");
        await Risk("deadline");
        reader.Invalidate(account.Key);
        await Risk("deadline");
        Check(broker.RiskReads == 10, "expiry, changed urgency and notice invalidate monitoring reuse");
        var check = await reader.PreflightAsync(account, default, exit: true);
        reader.Invalidate(account.Key);
        Check(broker.RiskReads == 11 && !check.StillCurrent(), "notice during protective dispatch invalidates exit");
        Console.WriteLine("Future reconciliation, historic cancellation, backoff and emergency refresh passed.");
    }

    private static async Task CheckAccountReadsAsync()
    {
        var at = new DateTimeOffset(2026, 12, 15, 4, 0, 0, TimeSpan.Zero);
        var clock = new AnalysisClock(at);
        var broker = new Broker { AccountClock = clock };
        var reader = new SupervisorAccountReader(broker, clock);
        var stock = Broker.Stock;
        Task<SupervisorAccountState> Read(bool pending = false) =>
            reader.ReadAsync(stock, CancellationToken.None, execution: true, unresolved: pending);
        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Read()));
        Check(broker.AccountReads == 1, "idle execution wakes share a single account snapshot");
        clock.Advance(45);
        await Read();
        Check(broker.AccountReads == 2 && broker.RoutineReads == 1, "flat refresh uses routine priority");
        await Read(true);
        reader.Invalidate(stock.Key);
        await Read();
        Check(broker.AccountReads == 4 && broker.RoutineReads == 1, "order and broker events force priority refresh");
        await reader.ReadAsync(Broker.Future, default, true);
        await reader.ReadAsync(Broker.Future, default, true);
        broker.ClearFuturePending();
        await reader.ReadAsync(Broker.Future, default, true);
        await reader.ReadAsync(Broker.Future, default, true);
        Check(broker.AccountReads == 8 && broker.RoutineReads == 1, "pending and held risk checks bypass reuse");
        broker.Session++;
        Check((await Read()).Epoch == 2 && broker.AccountReads == 9, "login boundary invalidates an idle snapshot");
        var preflight = await reader.PreflightAsync(stock, default);
        Check(preflight.StillCurrent() && broker.AccountReads == 10 && broker.RoutineReads == 1,
            "entry preflight never reuses flat state");
        reader.Invalidate(stock.Key);
        Check(!preflight.StillCurrent(), "broker update during dispatch invalidates preflight");
        SupervisorBrokerOrder? Parse(string side, string kind, long remaining = 1, string number = "00042") =>
            XingSupervisorBroker.StockOrder("005930", number, side, kind, 2, 100, remaining, at, 1);
        Check(Parse("매도 정정","현금매도") is { Number: "42", Side: SupervisorOrderSide.Sell, Executed: 1 } &&
            Parse("","현금매수")?.Side == SupervisorOrderSide.Buy &&
            Parse("정정","",0) == null, "explicit correction direction and closed unknown row");
        foreach (var (side, kind, number) in new[] { ("정정","","42"), ("매수","매도","42"), ("매도","","000") })
        {
            try { Parse(side, kind, 1, number); throw new Exception("accepted unidentified open order"); }
            catch (StockOrderIdentityException) { }
        }
        broker.UnknownOrder = true;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try { await Read(); throw new Exception("accepted invalid snapshot"); }
            catch (XingQueryException ex) when (ex.InnerException is StockOrderIdentityException) { }
            clock.Advance((2 << attempt) - 1);
            try { await Read(); throw new Exception("expected retry delay"); }
            catch (OrderReadDeferredException) { }
            clock.Advance(1);
        }
        broker.UnknownOrder = false;
        await Read();
        Check(broker.AccountReads == 13, "failed reads back off and recover without a stale balance");
        var exposed = await reader.ReadAsync(Broker.Future,default,true);
        broker.PendingRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstRead = reader.ReadAsync(Broker.Future,default,true);
        var overlap = reader.ReadAsync(Broker.Future,default,true);
        broker.PendingRead.SetResult(exposed);
        broker.PendingRead = null;
        await Task.WhenAll(firstRead,overlap);
        Check(broker.AccountReads == 15, "overlapping checks share one fresh priority read");
        await reader.ReadAsync(Broker.Future,default,true);
        Check(broker.AccountReads == 16, "a later risk check still reads the broker");
        var position = new SupervisorPosition(Broker.Equity.Symbol, 10, 0, 10, 100);
        var held = new SupervisorAccountState(stock, broker.Session, clock.GetUtcNow(),
            new Dictionary<string, SupervisorPosition> { [position.Symbol] = position }, [])
            { StockOrdersVerified = true, TradeDay = new(2026, 12, 15) };
        broker.PendingRead = new();
        broker.PendingRead.SetResult(held);
        var riskReads = broker.RiskReads;
        await Read(true);
        clock.Advance(2);
        Check(reader.RecentHolding(stock) == held && broker.AccountReads == 17, "verified holdings can share a short monitoring read");
        var exit = await reader.PreflightAsync(stock, default, exit: true);
        Check(broker.AccountReads == 18 && broker.RiskReads == riskReads + 2 && exit.StillCurrent() &&
            SupervisorAccountReader.CanExitHolding(held, exit.State, position, out var same) && !same,
            "exit revalidates cached holdings without an immediate poll");
        var changed = held with { Orders = [new(position.Symbol, "42", SupervisorOrderSide.Sell, 1, 100, 1, clock.GetUtcNow())] };
        Check(!SupervisorAccountReader.CanExitHolding(held, changed, position, out var newPending) && newPending &&
            !SupervisorAccountReader.CanExitHolding(held, held with { Positions = new Dictionary<string, SupervisorPosition>() },
                position, out var sold) && sold, "verified changes block stale exits and request one fresh poll");
        Check(!SupervisorAccountReader.CanExitHolding(changed, changed, position, out var repeated) && !repeated &&
            !SupervisorAccountReader.CanExitHolding(held, changed with { StockOrdersVerified=false }, position, out var unverified) && !unverified &&
            !SupervisorAccountReader.CanExitHolding(held, changed with { Incomplete=true }, position, out var incomplete) && !incomplete &&
            !SupervisorAccountReader.CanExitHolding(held, changed with { Epoch=held.Epoch+1 }, position, out var replaced) && !replaced,
            "repeated pending orders and untrusted exit preflights cannot trigger an immediate polling loop");
        var amended=new SupervisorSubmission(stock.Key,Broker.Equity.Id,1,at,
            new(SupervisorOrderSide.Sell,2,100),"42","accepted"){ ReplaceAttempts=1 };
        var cancelled=amended with {State="cancelled"};
        Check(!MarketSupervisor.NeedsOrderRefresh(amended,amended) &&
            !MarketSupervisor.NeedsOrderRefresh(amended,amended with {LastOrderIssue="price unavailable"}) &&
            !MarketSupervisor.NeedsOrderRefresh(cancelled,cancelled) &&
            MarketSupervisor.NeedsOrderRefresh(amended,amended with {ReplaceAttempts=2}) &&
            MarketSupervisor.NeedsOrderRefresh(amended,cancelled), "only new replacement attempts or cancellations force an immediate poll");
        reader.Invalidate(stock.Key);
        Check(!exit.StillCurrent() && reader.RecentHolding(stock) == null, "notice invalidates exit and cached holding");
        await Read(true);
        clock.Advance(1);
        Check(reader.RecentHolding(stock) == null, "holding lifetime measured from original observation");
        broker.PendingRead = new();
        broker.PendingRead.SetResult(changed with { ObservedAt = clock.GetUtcNow() });
        await Read(true);
        Check(reader.RecentHolding(stock) == null, "pending orders prevent monitoring reuse");
        broker.PendingRead = null;
        Check(XingTrQuerySchedulerService.EstimateQuoteBudget(TimeSpan.Zero, 0).TotalSeconds == 3 &&
            XingTrQuerySchedulerService.EstimateQuoteBudget(TimeSpan.Zero, 2).TotalSeconds == 5 &&
            XingTrQuerySchedulerService.EstimateQuoteBudget(TimeSpan.FromSeconds(12), 5).TotalSeconds == 7,
            "quote budget follows queue within bounds");
        var index = Broker.Contract with { Exchange = "HKEX", Symbol = "HSIZ26" };
        Check(MarketCalendar.HongKongBreak(index, at) &&
            !MarketCalendar.HongKongBreak(index with { Symbol = "CUSF27" }, at) &&
            !MarketCalendar.HongKongBreak(index, at.AddMinutes(60)) &&
            !MarketCalendar.HongKongBreak(index, at.AddSeconds(-1)), "HKEX lunch by product and local time");
        using var feed = new MarketFeedCoordinator();
        for (int i = 0; i <= 5; i++)
            feed.ObserveTrade("OFuture", index.Symbol, 100 + i, 2, at.AddMinutes(i));
        Check(feed.AnalysisBars(index, 1, 1, at.AddMinutes(5)).Length == 5 &&
            feed.AnalysisBars(index, 5, 1, at.AddMinutes(5)).Single() == new SupervisorBar(at.AddMinutes(5),100,104,100,104,10),
            "unseeded analysis captures closed one and five minute bars only");
        for(int i=0;i<=11;i++) feed.ObserveTrade("Stock",Broker.Equity.Symbol,100+i,1,at.AddMinutes(i));
        Check(feed.FreshMinute(Broker.Equity,1,at.AddMinutes(11)) &&
              !feed.FreshMinute(Broker.Equity,1,at.AddMinutes(12)),"live minute continuity expires at the next boundary");
        Console.WriteLine("Account sharing, urgent refresh, login isolation, quote budget, HKEX lunch and live bars passed.");
    }

    private sealed class AnalysisClock(DateTimeOffset now) : TimeProvider
    {
        internal void Advance(int seconds) => now = now.AddSeconds(seconds);
        private Action? _expire;
        public override DateTimeOffset GetUtcNow() => now;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime != TimeSpan.FromSeconds(90)) return base.CreateTimer(callback, state, dueTime, period);
            _expire = () => { now += dueTime; callback(state); };
            return base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, period);
        }
        public void Expire() => _expire!.Invoke();
    }

    private sealed class NewsFixture : ISupervisorNews
    {
        public Task<SupervisorEvidence[]> SearchAsync(string query, CancellationToken token) => Task.FromResult<SupervisorEvidence[]>(
            [new("source/fixture", "새 후보 뉴스", "https://example.org/article", null, DateTimeOffset.UtcNow, "fixture")]);
        public Task<SupervisorEvidence[]> DisclosuresAsync(CancellationToken token) => Task.FromResult<SupervisorEvidence[]>([]);
        public Task<SupervisorEvidence> OpenAsync(SupervisorEvidence item, CancellationToken token) =>
            Task.FromResult(item with { Data = "opened article" });
    }

    private sealed class Analyst(TimeProvider clock) : ISupervisorAnalyst
    {
        internal bool SawHeldContract { get; private set; }
        internal bool SawOutsideCandidate { get; private set; }

        public Task<SupervisorPlan[]> PlanAsync(SupervisorAccountState account, SupervisorUniverse universe, CancellationToken token)
        {
            var instrument = account.Account.Market == "Stock" ? Broker.Equity : Broker.Contract;
            SawHeldContract |= account.Positions.ContainsKey(Broker.Contract.Symbol);
            SawOutsideCandidate |= universe.Candidates.Any(row => row.Instrument.Id == Broker.Equity.Id);
            var holding = account.Positions.ContainsKey(instrument.Symbol);
            var at = clock.GetUtcNow();
            return Task.FromResult<SupervisorPlan[]>([new(account.Account.Key,
                new(instrument.Id, holding ? "sell" : "buy", holding ? "defensive" : "trend-long", "가상 운용안", []),
                at, at.AddMinutes(15), [])]);
        }
    }

    private class Broker : ISupervisorBroker
    {
        internal static readonly SupervisorAccount Stock = new("fixture-stock", "주식", "Stock") { Key = "stock" };
        internal static readonly SupervisorAccount Future = new("fixture-future", "선물", "OFuture") { Key = "future" };
        internal static readonly SupervisorInstrument Equity = new("Stock/KOSPI/999999", "Stock", "999999", "새 후보", "KOSPI", null);
        internal static readonly SupervisorInstrument Contract = new("OFuture/CME/TESTZ26@2026-12", "OFuture", "TESTZ26", "보유 계약", "CME", "2026-12");
        internal readonly ConcurrentQueue<(string Instrument, SupervisorOrderSide Side, long Quantity)> Submissions = new();
        private int _pendingFuture = 1;
        internal void ClearFuturePending() => Interlocked.Exchange(ref _pendingFuture, 0);
        internal long Session { get; set; } = 1;
        public long? Epoch => Session;

        public Task<SupervisorAccount[]> ListAccountsAsync(CancellationToken token) => Task.FromResult<SupervisorAccount[]>([Stock, Future]);

        internal TimeProvider AccountClock { get; init; } = TimeProvider.System;
        internal int AccountReads, RoutineReads, RiskReads;
        public Task<SupervisorAccountState> ReadRiskAccountAsync(SupervisorAccount account, CancellationToken token)
        {
            Interlocked.Increment(ref RiskReads);
            return ReadAccountAsync(account, token);
        }
        internal bool UnknownOrder;
        internal TaskCompletionSource<SupervisorAccountState>? PendingRead;
        public Task<SupervisorAccountState> ReadRoutineAccountAsync(SupervisorAccount account, CancellationToken token)
        {
            Interlocked.Increment(ref RoutineReads);
            return ReadAccountAsync(account, token);
        }

        public virtual Task<SupervisorAccountState> ReadAccountAsync(SupervisorAccount account, CancellationToken token)
        {
            Interlocked.Increment(ref AccountReads);
            if (PendingRead != null) return PendingRead.Task;
            if (UnknownOrder)
                throw new XingQueryException("response_error", "test", new StockOrderIdentityException("test"));
            var positions = new Dictionary<string, SupervisorPosition>();
            if (account == Future) positions[Contract.Symbol] = new(Contract.Symbol, 0, 2, 0, 100);
            SupervisorBrokerOrder[] pending = account == Future && Volatile.Read(ref _pendingFuture) != 0
                ? [new(Contract.Symbol, "42", SupervisorOrderSide.Buy, 1, 125, 1, AccountClock.GetUtcNow())] : [];
            return Task.FromResult(new SupervisorAccountState(account, Session, AccountClock.GetUtcNow(), positions, pending)
            { Funds = new Dictionary<string, decimal> { ["KRW"] = 1000, ["USD"] = 1000 } });
        }

        internal SupervisorUniverse? Scan { get; init; }
        internal IReadOnlySet<string>? ScannedMarkets;
        public Task<SupervisorUniverse> ReadUniverseAsync(IReadOnlySet<string> markets, CancellationToken token)
        {
            ScannedMarkets = markets;
            var universe = Scan ?? new SupervisorUniverse(new Dictionary<string, SupervisorInstrument>
                { [Equity.Id] = Equity, [Contract.Id] = Contract }, [new(Equity, 125, 5, 1000)], "가상 시장");
            return Task.FromResult(universe.ForMarkets(markets)!);
        }

        internal bool DeferPreparation;
        public async Task<SupervisorCandidate[]> ReadAnalysisQuotesAsync(SupervisorInstrument[] items,
            Func<SupervisorInstrument[]> beforeSend, CancellationToken token)
        {
            if (DeferPreparation) await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return await ((ISupervisorBroker)this).ReadBatchQuotesAsync(beforeSend(), token);
        }

        internal Task BookWait = Task.CompletedTask;
        internal int BookReads;
        public virtual async Task<SupervisorQuote> ReadScalpQuoteAsync(SupervisorInstrument instrument,long epoch,CancellationToken token)
        {
            var quote = await ReadQuoteAsync(instrument,1,token);
            return quote with { BestBid=124.5m, BestAsk=125, BookReceivedAt=quote.ObservedAt, AskDepth=100, BidDepth=100 };
        }

        public virtual async Task<SupervisorQuote> ReadQuoteAsync(SupervisorInstrument instrument, int intervalMinutes, CancellationToken token)
        {
            Interlocked.Increment(ref BookReads);
            await BookWait.WaitAsync(token);
            var now = AccountClock.GetUtcNow();
            return new SupervisorQuote(instrument, now, 125, 1,
                instrument.Market == "Stock" ? "KRW" : "USD", 0, 0, Series(now, true))
            { Tradable = true, EntryMargin = 1, BestBid = 125, BestAsk = 125, BookObservedAt = now };
        }

        public virtual Task<SupervisorDispatch> ModifyAsync(SupervisorAccountState account, SupervisorQuote quote,
            SupervisorBrokerOrder pendingOrder, decimal newLimitPrice, Func<bool> stillCurrent, CancellationToken token) =>
            Task.FromResult(new SupervisorDispatch(false,null));

        public Task<SupervisorDispatch> SubmitAsync(SupervisorAccountState account, SupervisorQuote quote,
            SupervisorScriptOrder order, Func<bool> stillCurrent, CancellationToken token)
        {
            if (!stillCurrent()) return Task.FromResult(new SupervisorDispatch(false, null));
            Submissions.Enqueue((quote.Instrument.Id, order.Side, order.Quantity));
            return Task.FromResult(new SupervisorDispatch(true, "100"));
        }
    }

    private sealed class DeadlineBroker(string mode) : Broker, IRealtimeSimulation
    {
        internal int Replacements;
        public override Task<SupervisorDispatch> ModifyAsync(SupervisorAccountState account, SupervisorQuote quote,
            SupervisorBrokerOrder pendingOrder, decimal newLimitPrice, Func<bool> stillCurrent, CancellationToken token)
        {
            Check(stillCurrent() && pendingOrder.Remaining==2 && newLimitPrice==125,"verified pending exit only");
            Interlocked.Increment(ref Replacements);
            return Task.FromResult(new SupervisorDispatch(true,"43"));
        }
        public TradingWindow? WindowFor(SupervisorInstrument item, DateTimeOffset now) =>
            new("20261215",now.AddHours(-1),now.AddHours(1),now.AddHours(2),now.AddHours(3));

        public override async Task<SupervisorAccountState> ReadAccountAsync(SupervisorAccount account,CancellationToken token)
        {
            var state=await base.ReadAccountAsync(account,token);
            return state with
            {
                StockOrdersVerified=mode!="unverified", TradeDay=new(2026,12,15),
                Positions=new Dictionary<string,SupervisorPosition>{{Equity.Symbol,new(Equity.Symbol,7,0,5,125)}},
                Orders=mode is "pending" or "replace" ? [new(Equity.Symbol,"42",SupervisorOrderSide.Sell,2,126,2,
                    state.ObservedAt.AddMinutes(-1))] : []
            };
        }

        public override Task<SupervisorQuote> ReadQuoteAsync(SupervisorInstrument item,int minutes,CancellationToken token) =>
            throw new InvalidOperationException("분봉 미수신");

        public override Task<SupervisorQuote> ReadScalpQuoteAsync(SupervisorInstrument item,long epoch,CancellationToken token)
        {
            var at=AccountClock.GetUtcNow();
            return Task.FromResult(new SupervisorQuote(item,at,125,1,"KRW",0,0,[])
            { Tradable=mode!="closed", BestBid=125,BestAsk=126,BookObservedAt=mode=="stale" ? at.AddMinutes(-1) : at,
                SessionClose=mode=="ended" ? at : at.AddHours(1) });
        }
    }

    private static async Task CheckDayRecoveryAsync(SupervisorCatalog catalog,string folder)
    {
        foreach (var mode in new[]{"restart","journal","stop","off","pending","replace","unverified","closed","ended","stale"})
        {
            var clock=new TradingHoursClock();
            var broker=new DeadlineBroker(mode){AccountClock=clock};
            var path=Path.Combine(folder,"day-"+mode+".db");
            var first=clock.GetUtcNow().AddDays(-1);
            var due=first.AddHours(2);
            var saved=await catalog.AssignAsync(Broker.Stock.Key,Broker.Equity.Id,catalog.Strategies["breakout"],first,default);
            var before=new SupervisorStore(path);
            before.Assign(saved with {Profile=TradingProfile.Default with {Horizon="Day"},FirstFill=first,
                ExitBy=mode=="journal" ? null : due});
            if (mode=="journal")
                Check(before.Reserve(new(Broker.Stock.Key,Broker.Equity.Id,first.UtcTicks,first,
                    new(SupervisorOrderSide.Buy,7,125),"77","reconciled")
                    {Opening=true,Horizon="Day",Filled=7,StrategyId=saved.StrategyId,SourceHash=saved.SourceHash,PlannedExit=due}),
                    "confirmed entry journal");
            if (mode=="stop") before.SaveProtection(new(Broker.Stock.Key,Broker.Equity.Id,126,null,130,125,first));
            var reservedAt=clock.GetUtcNow().AddMinutes(-1);
            if (mode=="replace")
                Check(before.Reserve(new(Broker.Stock.Key,Broker.Equity.Id,first.UtcTicks,reservedAt,
                    new(SupervisorOrderSide.Sell,2,126),"42","accepted")
                    {Horizon="Day",TradingDay="20261215",PlannedExit=due}),"pending deadline exit");
            var journal=new SupervisorStore(path);
            await using var supervisor=new MarketSupervisor(broker,new WatchAnalyst(clock),journal,catalog,clock,new LoggingService());
            supervisor.Configure([Broker.Stock],mode!="off");
            supervisor.Start();
            for (int i=0;i<100 && !supervisor.GetStatus().Any();i++) await Task.Delay(50);
            var last=journal.LastOrder(Broker.Stock.Key,Broker.Equity.Id);
            Check(supervisor.GetStatus().Any() && journal.Assignments(Broker.Stock.Key).Single().ExitBy==due &&
                broker.Replacements==(mode=="replace" ? 1 : 0) &&
                (mode is "restart" or "journal" or "stop" ? broker.Submissions.Count==1 && last is {Opening:false,Order.Quantity:5}
                    && last.Order.Tag==(mode=="stop" ? "hard-stop-loss" : "holding-deadline") && last.PlannedExit==due
                    : broker.Submissions.IsEmpty),
                "Day recovery "+mode+" · "+string.Join(",",supervisor.GetStatus().Select(x=>x.State)));
            if (mode=="replace")
            {
                var other=Broker.Stock with {Key="other-stock"};
                var later=reservedAt.AddSeconds(30);
                Check(journal.Reserve(new(other.Key,Broker.Equity.Id,later.UtcTicks,later,
                    new(SupervisorOrderSide.Sell,2,125),"44","reconciled")
                    {Horizon="Day",Filled=2,FirstFill=later.AddSeconds(1),ExitAt=later.AddSeconds(3)}),
                    "second reservation before replacement");
                var rows=journal.ReadTradeOrders([Broker.Stock,other]);
                static string Kst(DateTimeOffset at)=>TimeZoneInfo.ConvertTime(at,MarketTime.Seoul).ToString("MM/dd HH:mm:ss");
                Check(rows.Length==2 && rows[0].ReservedAt==later && rows[1].ReservedAt==reservedAt &&
                    rows[1].When==Kst(reservedAt) && rows[1].Order.At>later &&
                    rows[1].Details.Contains($"마지막 정정 시도 {Kst(rows[1].Order.At)}") &&
                    !rows[0].Details.Contains("정정 시도") &&
                    rows[0].Details.Contains($"첫 체결 {Kst(later.AddSeconds(1))}") &&
                    rows[0].Details.Contains($"최근 청산 체결 {Kst(later.AddSeconds(3))}"),
                    "order monitor keeps original reservation time and separates replacement and fill times");
            }
        }
    }

    private sealed class PeriodBroker(SupervisorStore journal) : Broker,IRealtimeSimulation
    {
        public TradingWindow? WindowFor(SupervisorInstrument item,DateTimeOffset now) =>
            new("20261215",now.AddHours(-1),now.AddHours(1),now.AddDays(2),now.AddHours(2));

        public override async Task<SupervisorAccountState> ReadAccountAsync(SupervisorAccount account,CancellationToken token)
        {
            var snapshot=await base.ReadAccountAsync(account,token);
            if (journal.LastOrder(account.Key,Equity.Id) is not {Opening:true,BrokerNumber:"100"} row) return snapshot;
            var qty=row.Order.Quantity;
            return snapshot with
            {
                Positions=new Dictionary<string,SupervisorPosition>{{Equity.Symbol,new(Equity.Symbol,qty,0,qty,row.Order.LimitPrice)}},
                Orders=[new(Equity.Symbol,"100",row.Order.Side,qty,row.Order.LimitPrice,0,row.At){Executed=qty}]
            };
        }

        public override async Task<SupervisorQuote> ReadQuoteAsync(SupervisorInstrument item,int intervalMinutes,CancellationToken token)
        {
            var quote=await base.ReadQuoteAsync(item,intervalMinutes,token);
            return journal.LastOrder(Stock.Key,Equity.Id) is {Opening:true,ProfitTarget:decimal target}
                ? quote with {LastPrice=target,BestBid=target,BestAsk=target+1} : quote;
        }
    }

    private sealed class PeriodAnalyst(SupervisorCatalog catalog,TimeProvider clock) : ISupervisorAnalyst
    {
        public Task<SupervisorPlan[]> PlanAsync(SupervisorAccountState account,SupervisorUniverse universe,CancellationToken token)
        {
            var now=clock.GetUtcNow();
            var selection=new SupervisorSelection(Broker.Equity.Id,"buy","trend-long","상승 추세",[])
                { Horizon="Swing",HoldingSessions=3,TargetR=2 };
            var profile=AutoHorizon.Resolve(TradingProfile.Default,selection);
            return Task.FromResult<SupervisorPlan[]>([new(account.Account.Key,selection,now,now.AddMinutes(10),[])
                { Profile=profile,PolicyHash=catalog.PolicyHash(catalog.Strategies["trend-long"],profile) }]);
        }
    }

    private static async Task CheckAutoHorizonAsync(SupervisorCatalog catalog,string path)
    {
        var at=new DateTimeOffset(2026,12,22,10,0,0,TimeSpan.FromHours(9));
        var stock=Broker.Equity;
        var id=stock.Id;
        var profile=TradingProfile.Default with { Revision=Guid.NewGuid() };
        var universe=new SupervisorUniverse(new Dictionary<string,SupervisorInstrument>{{id,stock}},[new(stock,1000,2,100)],"fixture");
        var account=new SupervisorAccountState(Broker.Stock,1,at,new Dictionary<string,SupervisorPosition>(),[]);
        var proof=new SupervisorEvidence("market/"+id,"test",null,null,at,"ok"){InstrumentId=id,SupportsEntry=true};
        var choices=catalog.Eligible("Stock",profile).Concat(RealtimeStrategies.All).ToDictionary(s=>s.Id);
        bool Accept(SupervisorSelection selection)=>CodexSupervisorAnalyst.ValidateSelections([selection],account,universe,[id],
            new(){{proof.Id,proof}},choices,profile,[],[],out var picks)==null && picks.Length==1;
        var pick=new SupervisorSelection(id,"buy","trend-long","상승 추세",[proof.Id])
            { Horizon="Swing",HoldingSessions=3,TargetR=2 };
        var day=pick with { StrategyId="vwap-reclaim",Horizon="Day",HoldingSessions=1 };
        var scalp=pick with { StrategyId=RealtimeStrategies.Id,Horizon="Scalp",HoldingSessions=0,TargetR=null };
        Check(Accept(pick) && Accept(day) && Accept(scalp) && !Accept(pick with {HoldingSessions=11}) &&
            !Accept(day with {StrategyId="trend-long"}) && !Accept(scalp with { TargetR=1 }) &&
            !Accept(pick with {Horizon=null}) && !Accept(pick with {TargetR=6}),"automatic period and strategy validation");
        var swing=AutoHorizon.Resolve(profile,pick);
        Check(swing.Requested==profile && swing.Requested!=profile with { Revision=Guid.NewGuid() } &&
            AutoHorizon.Resolve(profile with {Horizon="Day"},pick).Horizon=="Day","manual setting and generation");
        var policy=ScalpingPolicy.Observation;
        var first=new TradingSession("KRX","20261222",at.AddHours(-1),at.AddHours(2),"calendar/open/test",at);
        var segment=first with {StartUtc=at.AddHours(3),EndUtc=at.AddHours(5)};
        var second=first with {TradingDay="20261223",StartUtc=at.AddHours(23),EndUtc=at.AddHours(29)};
        var closed=first with {TradingDay="20261224",StartUtc=at.AddDays(2),EndUtc=at.AddDays(2)};
        var last=first with {TradingDay="20261228",StartUtc=at.AddDays(6).AddHours(-1),EndUtc=at.AddDays(6).AddHours(5)};
        TradingSession[] calendar=[first,segment,second,closed,last];
        var window=TradingWindow.Resolve(stock,swing,calendar,at,policy);
        Check(window?.Flatten==last.EndUtc-policy.FlattenBeforeClose && AutoHorizon.Available(calendar,at)==3 &&
            TradingWindow.Resolve(stock,swing,calendar[..^1],at,policy)==null &&
            TradingWindow.Resolve(stock,AutoHorizon.Resolve(profile,day),calendar,at,policy)?.Flatten==first.EndUtc-policy.FlattenBeforeClose,
            "session breaks, closures, date horizon and missing calendar");
        var order=new SupervisorScriptOrder(SupervisorOrderSide.Buy,1,1000){StopLossPrice=990};
        var target=AutoHorizon.Target(swing,order,1);
        var shortTarget=AutoHorizon.Target(swing,order with {Side=SupervisorOrderSide.Sell,StopLossPrice=1010},1);
        var book=new SupervisorQuote(stock,at,1021,1,"KRW",0,0,[]){BestBid=1020,BestAsk=1021,BookObservedAt=at};
        var longPosition=new SupervisorPosition("s",1,0,1,1000);
        Check(target==1020 && shortTarget==980 && AutoHorizon.Reached(target,longPosition,book,at) &&
            !AutoHorizon.Reached(target,longPosition,book with {BestBid=1019},at) &&
            !AutoHorizon.Reached(target,longPosition,book,at.AddSeconds(6)) &&
            AutoHorizon.Reached(shortTarget,new("s",0,1,0,1000),book with {BestBid=979,BestAsk=980},at) &&
            AutoHorizon.Target(swing,order with {StopLossPrice=1001},1)==null,"directional risk multiple");
        var strategy=choices[pick.StrategyId!];
        var assignment=await catalog.AssignAsync("a",id,strategy,at,default);
        var saved=assignment with { Profile=swing,ProfitTarget=target,ExitBy=window!.Flatten,PolicyHash=catalog.PolicyHash(strategy,swing) };
        new SupervisorStore(path).Assign(saved);
        Check(new SupervisorStore(path).Assignments("a").Single()==saved &&
            catalog.PolicyHash(strategy,swing with {HoldingSessions=2})!=saved.PolicyHash,"restart retains timing and policy hash");
        var clock=new TradingHoursClock();
        var journal=new SupervisorStore(path+".execution");
        var broker=new PeriodBroker(journal){AccountClock=clock};
        await using var supervisor=new MarketSupervisor(broker,new PeriodAnalyst(catalog,clock),journal,catalog,clock,new LoggingService());
        supervisor.Configure([Broker.Stock],true);
        supervisor.Start();
        for(int i=0;i<300 && broker.Submissions.Count<2;i++) await Task.Delay(100);
        var exit=journal.LastOrder(Broker.Stock.Key,id);
        Check(broker.Submissions.Select(x=>x.Side).SequenceEqual([SupervisorOrderSide.Buy,SupervisorOrderSide.Sell]) &&
            exit is { Opening:false,Horizon:"Swing",AutoSessions:3,ProfitTarget:>125,Order.Tag:"profit-target" } &&
            exit.PlannedExit==journal.Assignments(Broker.Stock.Key).Single().ExitBy,
            "auto entry and target exit: "+string.Join(",",supervisor.GetStatus().Select(s=>s.State)));
        Console.WriteLine("Automatic per-symbol periods, calendar, targets, strategy constraints and restart passed.");
    }

    private static void CheckStopPolicies(string folder)
    {
        var at=new DateTimeOffset(2026,12,22,9,15,0,TimeSpan.FromHours(9));
        var signal=new SupervisorBar(at,7600,7700,7540,7680,100);
        string? Reject(int seconds,decimal price,SupervisorBar? minute=null) =>
            StockEntrySignal.Reject("vwap-reclaim",signal,at.AddSeconds(seconds),price,7349.54m,minute);
        Check(Reject(20,7680)==null && Reject(20,7470)!=null && Reject(176,7680)!=null &&
            Reject(78,7680)!=null && Reject(78,7680,signal with {ClosedAt=at.AddMinutes(1)})==null,
            "reject stale signals, drawdown and missing minute confirmation");
        var bars=Enumerable.Range(-14,15).Select(i=>new SupervisorBar(at.AddMinutes(i),999,1001,999,1000,100)).ToList();
        var study=new StockStopStudy();
        var buy=new SupervisorScriptOrder(SupervisorOrderSide.Buy,1,1000){ StopLossPrice=995,TrailingStopPercent=1 };
        var adaptive=study.Step(bars,buy,false,1,3).Single(x=>x.Policy=="adaptive");
        Check(adaptive.InitialStop==994 && adaptive.SizeRatio==5m/6,"wider stop reduces size");
        bars.Add(new(at.AddMinutes(1),1000,1006,999,1004,100));
        study.Step(bars,null,false,1,3);
        bars.Add(new(at.AddMinutes(2),1004,1004,995.5m,999,100));
        var events=study.Step(bars,null,false,1,3);
        Check(events.Any(x=>x.Policy=="original" && x.Reason=="trail") &&
            !events.Any(x=>x.Policy=="trail-1"),"activation threshold delays trailing");
        bars.Add(new(at.AddMinutes(3),990,991,989,990,100));
        Check(study.Step(bars,null,false,1,3).Any(x=>x.Policy=="confirm-5" && x.Reason=="hard" && x.Price==990),
            "hard stop does not wait for confirmation");
        var shadow=new StockStopStudy();
        shadow.Step(bars.Take(15).ToArray(),buy,false,1,3,observeClose:true);
        Check(shadow.Step(bars.Take(16).ToArray(),null,false,1,3,observeClose:true)
            .All(e=>e.Event=="expired") && !shadow.Holding,"late intrabar touches cannot fill in live observation");
        var path=Path.Combine(folder,"reviews.db");
        var store=new SupervisorStore(path);
        var order=new SupervisorSubmission("test","Stock/KOSPI/000001",1,at,
            new(SupervisorOrderSide.Sell,2,990){Tag="hard-stop-loss"},"42","accepted")
            {EntryBasis=1000,ReviewEnvironment="test"};
        ExecutionNotice Fill(string id,decimal price)=>new("Stock","","000001","20261222","SC1","42","",id,1,price,"1",false,at);
        Check(store.Reserve(order) && store.ApplyNotice(order,Fill("1",988)) &&
            !store.ApplyNotice(order,Fill("1",988)) && store.PendingStops("test","test").Count==0 &&
            store.ApplyNotice(order,Fill("2",992)), "review only after final execution");
        var filled=store.PendingStops("test","test").Single().Order;
        var one=StopReview.Measure(filled,1,bars.ToArray(),at.AddMinutes(1))!;
        Check(one.Exit==990 && one.Recovered==true && store.SaveStopReview(filled,one) &&
            !store.SaveStopReview(filled,one) && new SupervisorStore(path).PendingStops("test","test").Single().Remaining.Length==4,
            "volume weighted exit and persistent review deduplication");
        Check(StopReview.Measure(filled,3,[bars[^1]],at.AddMinutes(3)) is {Complete:false,Recovered:null},
            "incomplete range is not a failed recovery");
    }

    private static void CheckStockEntryDepth()
    {
        var now = new DateTimeOffset(2026,12,21,3,10,0,TimeSpan.Zero);
        var depth = new StockDepth(1,now.AddSeconds(-1),now,2375,2380,500,400);
        Check(depth.Reject(now,2380,100)==null && depth.Reject(now,2380,101)!=null &&
            depth.Reject(now.AddSeconds(3),2380,1)!=null && depth.Reject(now,2375,1)!=null &&
            (depth with { Bid=2355 }).Reject(now,2380,1)!=null &&
            (depth with { AskSize=0 }).Reject(now,2380,1)!=null &&
            (depth with { ObservedAt=null }).Reject(now,2380,1)!=null,"stock dispatch book guards");
        var bars = Enumerable.Range(0,21).Select(i=>new SupervisorBar(now.AddMinutes((i-20)*5),
            2375,2385,2370,2380,20000)).ToArray();
        var first = StockSlice.Create(39582,depth,bars,5,now,null)!;
        var next = StockSlice.Create(39582,depth,bars,5,now,first)!;
        var last = StockSlice.Create(240,depth,bars,5,now,next)!;
        Check(first.Target==300 && next.Target==300 && last.Target==240 && first.Quantity==100 && next.Before==100 && last.Quantity==40 &&
            StockSlice.Create(39582,depth,bars,5,now,last)==null &&
            StockSlice.Create(39582,depth with { AskSize=40000 },bars,5,now,null)?.Quantity==200 &&
            StockSlice.Create(39582,depth,bars.Select(b=>b with { Volume=99 }).ToArray(),5,now,null)==null &&
            StockSlice.Create(39582,depth,bars.Where((_,i)=>i!=19).ToArray(),5,now,null)==null,
            "depth, volume, cumulative and child limits");
        var prior = new SupervisorSubmission("fixture","stock",now.UtcTicks,now,
            new(SupervisorOrderSide.Buy,100,2380),"1","reconciled")
            { Slice=first,ReportedFilled=100,Opening=true,PlanIssuedAt=now,StrategyId="vwap-reclaim" };
        bool Allows(SupervisorSubmission order,long held=100) =>
            StockSlice.CanContinue(order,held,now,"vwap-reclaim",now.AddMinutes(5));
        Check(Allows(prior) && !Allows(prior,27) && !Allows(prior with { State="cancelled" }) &&
            !Allows(prior with { ReportedFilled=27 }) && !Allows(prior with { State="accepted" }) &&
            !Allows(prior with { PlanIssuedAt=now.AddMinutes(-5) }),"only fully reconciled same-plan children continue");
        var plan = new SupervisorPlan("fixture",new("Stock/KOSPI/005380","buy","vwap-reclaim","test",[]),
            now,now.AddMinutes(30),[]);
        var matched = prior with { InstrumentId=plan.Selection.InstrumentId };
        Check(StockSlice.ReviewFor(matched,plan,100,false,now,now) is { CanReassess:true,Number:1 } &&
            StockSlice.ReviewFor(matched,plan,100,true,now,now) is { CanReassess:false } &&
            StockSlice.ReviewFor(matched,plan,99,false,now,now)==null &&
            StockSlice.ReviewFor(matched,plan,100,false,now.AddSeconds(-1),now)==null,
            "AI slice review respects actual balance, pending and observation cutoff");
        var renewal = plan with { IssuedAt=now.AddMinutes(5) };
        bool Renew(SupervisorPlan old) => StockSlice.CanContinue(prior,100,renewal.IssuedAt,
            "vwap-reclaim",now.AddMinutes(6),renewal.ContinueBuy(old,now.AddMinutes(6)).BuySince);
        Check(Renew(plan) && !Renew(plan with { Selection=plan.Selection with { Direction="hold" } }) &&
            !Renew(plan with { ExpiresAt=now.AddMinutes(2) }) && !Renew(plan with { PolicyHash="changed" }) &&
            !Renew(plan with { NeedsBarRefresh=true }),"only uninterrupted buy renewals retain slice authority");
        var live = bars.Select(b=>new MarketBar(b.ClosedAt.AddMinutes(-5),b.ClosedAt,
            b.Open,b.High,b.Low,b.Close,b.Volume,"live-analysis",now)).ToArray();
        Check(CodexSupervisorAnalyst.LiveWindowComplete(live,5,now) &&
            !CodexSupervisorAnalyst.LiveWindowComplete(live,5,now.AddMinutes(5)) &&
            !CodexSupervisorAnalyst.LiveWindowComplete([live[1],..live[1..]],5,now),
            "current contiguous 5m live window required");
        var segment = new TradingSession(Broker.Contract.Id,"20261221",now.AddHours(-2),now.AddHours(1),"o3105",now);
        bool LiveFuture(params TradingSession[] sessions) =>
            CodexSupervisorAnalyst.FutureLiveWindow(new(Broker.Contract,5,21),live,now,sessions);
        Check(LiveFuture(segment) && !LiveFuture() &&
            !LiveFuture(segment with { StartUtc=now.AddMinutes(-60) }) &&
            !LiveFuture(segment with { StartUtc=now.AddMinutes(-121) }) &&
            !LiveFuture(segment with { ReceivedUtc=now.AddMinutes(1) }),
            "live futures require a known single segment with matching bar alignment");
        CodexSupervisorAnalyst.BarSnapshot Snapshot(int width) => new(width,21,now,105,95,100,100,100,true,0);
        var minute = Snapshot(1);
        var sparse = minute with { Complete=false };
        int Repair(params CodexSupervisorAnalyst.BarSnapshot[] windows) =>
            CodexSupervisorAnalyst.RepairInterval(windows,now,true,true);
        Check(Repair()==1 && Repair(sparse with { ClosedAt=now.AddMinutes(-3) })==1 &&
            CodexSupervisorAnalyst.RepairInterval([],now,true,true,true)==10 &&
            CodexSupervisorAnalyst.RepairInterval([],now,true,true,true,width=>width==10)==5 &&
            CodexSupervisorAnalyst.RepairInterval([],now,false,true,true)==5 &&
            CodexSupervisorAnalyst.RepairInterval([],now,false,true,true,_=>true)==0 &&
            Repair(sparse)==10 && Repair(minute,Snapshot(5))==10 && Repair(minute,Snapshot(10))==5 &&
            Repair(minute,Snapshot(5),Snapshot(10))==0 &&
            CodexSupervisorAnalyst.RepairInterval([minute],now,false,true)==5 &&
            CodexSupervisorAnalyst.RepairInterval([sparse],now,true,false)==1,
            "repair a missing minute page first, then use native widths without promoting partial bars");
        Console.WriteLine("Stock depth, serial slices and live 5m completeness passed.");
    }

    private static SupervisorBar[] Series(DateTimeOffset now, bool rising) =>
        Enumerable.Range(0, 25).Select(i =>
        {
            var price = 100 + (rising ? i : -i);
            return new SupervisorBar(now.AddMinutes((i - 24) * 10), price, price + 1, price - 1, price, 200);
        }).ToArray();

    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }
}
