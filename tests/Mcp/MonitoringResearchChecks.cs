using System.Reflection;
using System.Windows.Threading;
using DumbTrader.Services;
using Request = DumbTrader.Services.BrokerQueryCatalog.MonitorRequest;
using Row = System.Collections.Generic.Dictionary<string, object?>;

internal static class MonitoringResearchChecks
{
    private const string Stock = "Stock/KOSPI/005930";
    private const string Future = "OFuture/CME/NQH27@2027-03";

    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException("Monitoring research: " + message);
    }

    internal static void Run()
    {
        var today = new DateOnly(2026, 11, 20);
        foreach (var (code, target) in new[]
        {
            ("t8424", "KRX"), ("t1511", "001"), ("t1516", "013"), ("t8409", "001"),
            ("t1664", "KOSPI"), ("t1637", Stock), ("t1404", "KOSDAQ"), ("t1410", "KOSPI"),
            ("t1102", Stock), ("t1532", Stock), ("t1537", "1234"), ("o3108", Future),
            ("t1302", Stock), ("t1475", Stock), ("t1926", Stock), ("t1927", Stock), ("t1941", Stock),
            ("t1485", "001"), ("t1486", Stock), ("t1488", "KOSPI"), ("t1489", "KOSDAQ")
        })
            Require(Request.Create(code, target, 5, today).CheckSchema().Length > 0, code + " schema");
        foreach (var (code, target) in new[] { ("t1511", Stock), ("t1637", Future), ("CSPAT00600", Stock) })
        {
            try { Request.Create(code, target, 5); throw new InvalidOperationException("invalid scope accepted"); }
            catch (XingQueryException ex) when (ex.Code == "invalid_arguments") { }
        }
        Require(Request.ValidCursor("cts_date", "20261120") && !Request.ValidCursor("cts_date", "20260229") &&
            Request.ValidCursor("cts_time", "1015000000") && !Request.ValidCursor("cts_time", "250000") &&
            !Request.ValidCursor("cts_idx", "0") && Request.ValidCursor("shcode", "000001"), "continuation validation");

        var clock = new FixtureClock(DateTimeOffset.Parse("2026-11-20T02:00:00Z"));
        var budget = new MonitoringBudget(clock);
        var accepted = 0;
        Parallel.For(0, 80, _ => { if (budget.Reserve()) Interlocked.Increment(ref accepted); });
        Require(accepted == 60 && budget.Exhausted, "one physical quota across simultaneous readers");
        static void CheckDenied(Func<bool> reserve, string expected)
        {
            try { reserve(); }
            catch (XingQueryException error) when (error.Code == "budget_exhausted" && error.Message == expected) { return; }
            throw new Exception("Unexpected budget denial: " + expected);
        }
        CheckDenied(budget.ReservePage, "[모니터링] 과거 조회 예산 소진 (60/60건, 최근 10분)");
        var analysis = new ResearchQueryBudget("AI 분석", ResearchQueryBudget.AnalysisLimit);
        var prefetch = new ResearchQueryBudget("AI 분봉 사전 수집", ResearchQueryBudget.PrefetchLimit, analysis.Reserve);
        for (int i = 0; i < 4; i++) Require(prefetch.Reserve(), "four prefetch pages");
        CheckDenied(prefetch.Reserve, "[AI 분봉 사전 수집] 조회 예산 소진 (4/4건)");
        Require(analysis.Used == 4 && ResearchQueryBudget.ReserveAny([prefetch.Reserve, analysis.Reserve])
            && analysis.Used == 5, "merged send charged to one eligible caller");
        for (int i = 0; i < 5; i++) Require(analysis.Reserve(), "shared analysis allowance");
        var other = new ResearchQueryBudget("AI 분봉 사전 수집", ResearchQueryBudget.PrefetchLimit, analysis.Reserve);
        CheckDenied(() => ResearchQueryBudget.ReserveAny([other.Reserve, analysis.Reserve]), "[AI 분석] 조회 예산 소진 (10/10건)");
        Require(other.Used == 0 && analysis.Used == 10, "rejected pages consume no credit");
        clock.Now = clock.Now.AddSeconds(599);
        Require(!budget.Reserve(), "sliding budget before expiry");
        clock.Now = clock.Now.AddSeconds(1);
        Require(budget.Reserve() && budget.Remaining == 59, "rolling ten-minute release");

        var index = new Row { ["highjo"] = "38", ["lowjo"] = "50", ["unchgjo"] = "12",
            ["upjo"] = "4", ["downjo"] = "5", ["uprate"] = "42" };
        Require(MonitoringResearch.Breadth(index, out var computed) == 38 && computed, "no double counting limit moves");
        var result = new BrokerQueryResult("partial", "monitor.t1516", "t1516", "Sector/KRX/013", "version",
            null, clock.Now, [new() { ["shcode"] = "005930", ["diff"] = "3", ["jdiff"] = "1.5" },
                new() { ["shcode"] = "000001", ["diff"] = "-1" }, new() { ["shcode"] = "005930", ["diff"] = "3" }], true);
        var sector = MonitoringResearch.Sector("013", "테스트", result, "005930", out var relative);
        Require(sector.Count == 2 && sector.Partial && sector.BreadthPercent == 50 && relative == 1.5m, "partial sector");

        var bar = new Row { ["tradeDate"] = "20261120", ["tradeTime"] = "101500", ["open"] = 1m,
            ["high"] = 3m, ["low"] = 1m, ["close"] = 2m, ["volume"] = 0m };
        var bars = MonitoringResearch.Bars(result with { TrCode = "t8412", Rows =
            [bar, new(bar) { ["tradeTime"] = "111500" }, new(bar) { ["tradeTime"] = "095900", ["volume"] = null }] },
            MarketTime.Seoul, 5);
        Require(bars is [{ Volume: 0 }] && bars[0].AtUtc == DateTimeOffset.Parse("2026-11-20T01:15:00Z"),
            "zero volume accepted, incomplete and missing omitted, closes stamped");
        var trade = new Row { ["chetime"] = "101500", ["msvolumetm"] = "30", ["mdvolumetm"] = "50",
            ["chdegree"] = "60", ["close"] = "2" };
        var trades = result with { TrCode = "t1302", Rows = [trade] };
        var sample = MonitoringResearch.Trades(trades, [bars[0] with { Volume = 80 }], 5);
        Require(sample.Flow is [{ Value: -25 }] && sample.Strength is [{ Value: 60 }] &&
            MonitoringResearch.Trades(trades, bars, 5).Flow.Length == 0, "accept only matching t1302 intervals");
        var intraday = result with { TrCode = "t1664", Rows = [new() { ["dt"] = "1015", ["tjj17"] = "-4" },
            new() { ["dt"] = "20261120", ["tjj17"] = "3" }] };
        Require(MonitoringResearch.Points(intraday, "tjj17", today) is [{ Value: -4 }] &&
            MonitoringResearch.Points(intraday, "tjj17", today.AddDays(-1)).Length == 0, "do not invent a flow date");

        var auction = result with { TrCode = "t1486", Rows =
            [new() { ["chetime"] = "08590000", ["price"] = "999", ["exchname"] = "NXT" },
             new() { ["chetime"] = "25590000", ["price"] = "888", ["exchname"] = "KRX" },
             new() { ["chetime"] = "08590123", ["price"] = "123", ["exchname"] = "KRX", ["cvolume"] = "0" }] };
        var preview = MonitoringResearch.AuctionLine("t1486", auction);
        Require(preview.Contains("123원 0주") && preview.Contains("수신") && preview.Contains("일부") &&
            !preview.Contains("999원") && !preview.Contains("888원") &&
            MonitoringResearch.Bars(auction, MarketTime.Seoul, 1).Length == 0, "isolated expected price and KRX-only validation");

        var zone = MarketTime.FutureZone("CME");
        var session = new Row { ["sessionStartDate"] = "20261119", ["sessionStartTime"] = "170000",
            ["sessionEndDate"] = "20261120", ["sessionEndTime"] = "160000", ["tradeDateLocal"] = "20261119",
            ["tradeTimeLocal"] = "180000", ["tradeDateKorea"] = "20261120", ["tradeTimeKorea"] = "090000" };
        Require(MonitoringResearch.TrySession(session, zone, out var open, out var close) && close - open == TimeSpan.FromHours(23),
            "exchange session spans Korea midnight independently");
        session["tradeTimeKorea"] = "090001";
        Require(!MonitoringResearch.TrySession(session, zone, out _, out _) &&
            MonitoringResearch.Time("20261101", "013000", zone) == null, "reject disagreement and ambiguous local clock");
        Task.Run(ExerciseCatalogAsync).GetAwaiter().GetResult();
    }

    private static async Task ExerciseCatalogAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var token = timeout.Token;
        var ready = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
        var owner = new Thread(() => { ready.SetResult(Dispatcher.CurrentDispatcher); Dispatcher.Run(); }) { IsBackground = true };
        owner.SetApartmentState(ApartmentState.STA);
        owner.Start();
        var dispatcher = await ready.Task.WaitAsync(token);
        try
        {
            var session = DispatchProxy.Create<IXASessionService, XingQueryChecks.SessionProxy>();
            var broker = new XingQueryChecks.FakeBroker();
            var log = new LoggingService();
            using var executor = await dispatcher.InvokeAsync(() => new XingQueryExecutor(new XingTrQuerySchedulerService(),
                session, log, dispatcher, broker.CreateQuery)).Task;
            var catalog = new BrokerQueryCatalog(executor, TimeProvider.System);
            var budget = new MonitoringBudget(TimeProvider.System);
            Task<BrokerQueryResult> Sector() => catalog.ReadMonitoringAsync("t1516", "013", 5, budget.ReservePage, () => true, token);
            var first = Sector();
            var other = Sector();
            var sent = await broker.NextAsync(token);
            Require(sent.Code == "t1516" && sent.Input["upcode"] == "013" && !sent.Next, "sector request scope");
            await dispatcher.InvokeAsync(() =>
            {
                sent.Query.IsNext = true;
                sent.Query.Output["t1516OutBlock"] = [new() { ["shcode"] = "000001", ["jdiff"] = "1" }];
                sent.Query.Respond("t1516OutBlock1", new() { ["shcode"] = "000001", ["diff"] = "-1" });
            }).Task;
            var next = await broker.NextAsync(token);
            Require(next.Next && next.Input["shcode"] == "000001", "validated sector continuation");
            await dispatcher.InvokeAsync(() =>
            {
                next.Query.IsNext = false;
                next.Query.Respond("t1516OutBlock1", new() { ["shcode"] = "005930", ["diff"] = "3" });
            }).Task;
            Require((await first).Rows.Count == 2 && (await other).Status == "ok" && (await Sector()).Source == "xing_cache" &&
                budget.Remaining == 58 && !broker.TryTake(), "page budget counts actual sends after merging and caching");
            while (budget.Reserve()) { }
            try
            {
                await catalog.ReadMonitoringAsync("t1516", "014", 5, budget.ReservePage, () => true, token);
                throw new Exception("Exhausted monitoring page was accepted");
            }
            catch (XingQueryException ex) when (ex.Code == "budget_exhausted" && ex.Message == MonitoringBudget.ExhaustedMessage) { }
            await dispatcher.InvokeAsync(() => Require(!broker.TryTake() && log.Logs.Any(line =>
                line.Contains("t1516") && line.Contains("budget_exhausted") && line.Contains(MonitoringBudget.ExhaustedMessage)),
                "named budget in TR log without a broker send")).Task;

            var research = new MonitoringResearch(catalog, TimeProvider.System);
            var rejected = await research.AuctionAsync(new(Future, "OFuture", "NQH27", "테스트", "CME", "2027-03"), token);
            Require(rejected.Contains("국내주식") && !broker.TryTake(), "auction lookups limited to explicit stock targets");
            var read = research.ReadAsync(new(Future, "OFuture", "NQH27", "테스트", "CME", "2027-03"), 5, token);
            var specification = await broker.NextAsync(token);
            Require(specification.Code == "o3105", "contract identity before history");
            await dispatcher.InvokeAsync(() => specification.Query.Respond("o3105OutBlock", new()
            {
                ["Symbol"] = "NQH27", ["LstngYr"] = "2027", ["LstngM"] = "H", ["ExchCd"] = "CME",
                ["UntPrc"] = "0.25", ["BscGdsCd"] = "NQ", ["CrncyCd"] = "USD",
                ["OvsStrDay"] = "20261119", ["OvsStrTm"] = "170000", ["OvsEndDay"] = "20261120", ["OvsEndTm"] = "160000"
            })).Task;
            var minute = await broker.NextAsync(token);
            Require(minute.Code == "o3103" && minute.Input["ncnt"] == "5", "contract history interval");
            await dispatcher.InvokeAsync(() =>
            {
                minute.Query.Output["o3103OutBlock"] = [new() { ["shcode"] = "NQH27" }];
                minute.Query.Respond("o3103OutBlock1", new() { ["date"] = "20261119", ["time"] = "180000",
                    ["open"] = "100", ["high"] = "101", ["low"] = "99", ["close"] = "100", ["volume"] = "20" });
            }).Task;
            var book = await broker.NextAsync(token);
            Require(book.Code == "o3106", "contract quote");
            await dispatcher.InvokeAsync(() => book.Query.Respond("o3106OutBlock", new()
                { ["symbol"] = "NQH27", ["bidho1"] = "100", ["offerho1"] = "100.25", ["hotime"] = "180000" })).Task;
            var result = await read.WaitAsync(token);
            Require(result.Bars.Length == 1 && result.SessionOpenedUtc != null && result.BookAsOfUtc == null &&
                result.BestAsk == 100.25m && result.Sources.All(s => !s.SupportsEntry) && !broker.TryTake(),
                "verified month, no inferred quote date or order eligibility");

            await CheckStockRefreshAsync(dispatcher, broker, catalog, token);
        }
        finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
    }

    private static async Task CheckStockRefreshAsync(Dispatcher dispatcher, XingQueryChecks.FakeBroker broker,
        BrokerQueryCatalog catalog, CancellationToken token)
    {
        // Friday 23:59:59 KST. Cross midnight without releasing the rolling budget.
        var clock = new FixtureClock(DateTimeOffset.Parse("2026-11-20T14:59:59Z"));
        var research = new MonitoringResearch(catalog, clock);
        var stock = new SupervisorInstrument(Stock, "Stock", "005930", "가상전자", "KOSPI", null);
        // Leave five sends without making the scheduler wait through 25 unrelated requests.
        var budget = (MonitoringBudget)typeof(MonitoringResearch)
            .GetField("_budget", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(research)!;
        for (var i = 0; i < MonitoringBudget.Limit - 5; i++) Require(budget.Reserve(), "prefill monitoring budget");

        async Task Reply(string code, Dictionary<string, string> row, string? symbol = null)
        {
            var sent = await broker.NextAsync(token);
            Require(sent.Code == code, $"expected {code} before optional queries, got {sent.Code}");
            await dispatcher.InvokeAsync(() =>
            {
                if (symbol != null) sent.Query.Output[code + "OutBlock"] = [new() { ["shcode"] = symbol }];
                sent.Query.Respond(code == "t8424" ? "t8424OutBlock" : code + "OutBlock1", row);
            }).Task;
        }

        var read = research.ReadAsync(stock, 1, token);
        await Reply("t8412", new() { ["date"] = "20261120", ["time"] = "101500", ["open"] = "1",
            ["high"] = "3", ["low"] = "1", ["close"] = "2", ["jdiff_vol"] = "80" }, stock.Symbol);
        await Reply("t8424", new() { ["hname"] = "코스피", ["upcode"] = "001" });
        await Reply("t8409", new() { ["date"] = "20261120", ["time"] = "101500", ["close"] = "2500" }, "001");
        await Reply("t1302", new() { ["chetime"] = "101500", ["msvolumetm"] = "30", ["mdvolumetm"] = "50", ["close"] = "2" });
        await Reply("t1637", new() { ["shcode"] = stock.Symbol, ["date"] = "20261120", ["time"] = "101600", ["svalue"] = "-7" });
        var friday = await read.WaitAsync(token);
        Require(budget.Exhausted && friday.Status == MonitoringBudget.ExhaustedMessage && friday.Bars.Length == 1 && friday.Index is [{ Value: 2500 }] &&
            friday.Program is [{ Value: -7 }] && !broker.TryTake(), "charts before diagnostics with five sends left");

        clock.Now = clock.Now.AddSeconds(2);
        var saturday = await research.ReadAsync(stock, 1, token).WaitAsync(token);
        Require(saturday.Index.SequenceEqual(friday.Index) && saturday.Program.SequenceEqual(friday.Program) &&
            saturday.Bars.SequenceEqual(friday.Bars) && budget.Exhausted && !broker.TryTake(),
            "quota exhaustion still permits dated chart cache hits without further sends");
        Require(saturday.Sources.All(s => s.TrCode is not ("t1302" or "t1664")) && saturday.TradeFlow.Length == 0,
            "undated intraday feeds must not be attached to Friday on Saturday");
    }
}
