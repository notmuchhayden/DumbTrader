using System.Collections.Concurrent;
using System.Reflection;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Threading;
using DumbTrader.Mcp;
using DumbTrader.Models;
using DumbTrader.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

internal static class XingQueryChecks
{
    private const string Instrument = "Stock/KOSPI/069500";

    internal static async Task RunAsync(bool loadComResources, bool researchOnly = false)
    {
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(researchOnly ? 180 : 80));
        var token = lifetime.Token;
        var stage = System.Diagnostics.Stopwatch.StartNew();
        void Completed(string name)
        {
            token.ThrowIfCancellationRequested();
            Console.WriteLine($"Xing {name} {stage.Elapsed.TotalSeconds:F1}s");
            // Each group uses the real scheduler (1.1 s between sends). Resource
            // scanning and earlier groups must not consume the next group's budget.
            lifetime.CancelAfter(TimeSpan.FromSeconds(80));
            stage.Restart();
        }
        var ready = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
        var owner = new Thread(() => { ready.SetResult(Dispatcher.CurrentDispatcher); Dispatcher.Run(); }) { IsBackground = true };
        owner.SetApartmentState(ApartmentState.STA);
        owner.Start();
        var dispatcher = await ready.Task.WaitAsync(token);
        if (loadComResources)
        {
            try
            {
                await dispatcher.InvokeAsync(() =>
                {
                    foreach (var code in Resources)
                    {
                        using var query = new XAQueryService();
                        Check(query.LoadFromResFile(XingTrResource.ResourcePath(code)), $"Xing COM resource load for {code}");
                    }
                    Console.WriteLine($"Xing COM loaded {Resources.Length} resources without a broker session.");
                }).Task;
            }
            finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            return;
        }
        var session = DispatchProxy.Create<IXASessionService, SessionProxy>();
        var sessionState = (SessionProxy)session;
        var sender = new FakeBroker();
        var executor = await dispatcher.InvokeAsync(() => new XingQueryExecutor(new XingTrQuerySchedulerService(), session,
            new LoggingService(), dispatcher, sender.CreateQuery)).Task;
        try
        {
            if (researchOnly) { await MarketResearchChecks.RunAsync(executor,token); return; }
            foreach (var code in Resources) Check(XingTrResource.Load(code).Blocks.Any(block => !block.Input), $"response blocks for {code}");
            Check(XingTrResource.Load("o3107").Blocks.Any(block => block.Input && block.Repeated), "repeating input schema");
            Check(XingTrResource.Load("t8407").Blocks.Any(block => block.Name == "t8407OutBlock1" && block.Repeated), "t8407 correct repeated block");
            VerifyResourceDirectory();
            VerifyPeriodReturnEcho();
            Completed("resource inventory");

            await FutureOrderChecksAsync(dispatcher, token);
            await OrderPacingAsync(token);
            foreach (var host in new[] { "demo.ebestsec.co.kr", "hts.ebestsec.co.kr" })
                await IndependentRatesAsync(host, token);
            await SchedulerBudgetAsync(token);
            await SameTrAsync(dispatcher, executor, sender, token);
            await SharedReadAsync(dispatcher, executor, sender, token);
            await QueuePriorityAsync(dispatcher, executor, sender, token);
            await CatalogAsync(dispatcher, executor, sender, token);
            await CatalogCacheAsync(dispatcher, executor, sessionState, sender, token);
            await CatalogMcpAsync(dispatcher, executor, sessionState, sender, token);
            await ReconnectAsync(dispatcher, executor, sessionState, sender, token);
            await TimeoutAndErrorAsync(dispatcher, executor, sender, token);
            Completed("market queries and permissions");
            await BalanceAccountScopeAsync(dispatcher, executor, session, sender, token);
            var credentials = Directory.CreateTempSubdirectory("dumbtrader-accounts-");
            try { await SummaryBalancesAsync(dispatcher, executor, session, sender, credentials.FullName, token); }
            finally { credentials.Delete(recursive: true); }
            await LoginServerSelectionAsync(dispatcher);
            await SupervisorFutureAccountReadsAsync(dispatcher, executor, sender, token);
            Completed("account scope");
            await StockMappingAsync(dispatcher, executor, sender, token);
            await SupervisorChecks.CheckAnalystAsync(executor, token);
            Completed("stock mapping and analyst");
            Console.WriteLine("Xing TR checks passed (inventory, coalescing and cache, rate limits, MCP grants, reconnect, account scope, stock storage, supervisor evidence).");
        }
        finally
        {
            await dispatcher.InvokeAsync(executor.Dispose).Task;
            dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
            Check(owner.Join(TimeSpan.FromSeconds(3)), "dispatcher shutdown");
        }
    }

    private static readonly string[] Resources = ["t1101", "t8407", "t1302", "t8410", "t8430", "o3101", "o3103", "o3104",
        "o3105", "o3106", "o3107", "o3108", "CSPAQ12300", "CFOBQ10500", "CIDBQ03000", "FOCCQ33600", "t1702", "t1901", "t1405",
        "t1452", "t8412", "t0424", "t0425", "CSPAT00700", "CSPAT00800", "CIDBQ01500", "CIDBQ01800", "CSPAT00600", "CIDBT00100", "CIDBT00900", "CIDBT01000"];

    private static void VerifyResourceDirectory()
    {
        var paths = Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Res"), "*.res");
        var functions = new HashSet<string>(StringComparer.Ordinal);
        var feeds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            XingTrResource definition;
            try { definition = XingTrResource.Parse(File.ReadLines(path, System.Text.Encoding.GetEncoding(949))); }
            catch (InvalidDataException error) { throw new InvalidDataException($"Cannot parse {Path.GetFileName(path)}.", error); }
            (definition.Kind == "Func" ? functions : feeds).Add(definition.Code);
        }
        Check(functions.Contains("t1109") && feeds.Contains("S3_") && feeds.Contains("s3_"),
            "resource catalog distinguishes functions and case-sensitive feed codes");
        var inventory = JsonSerializer.Deserialize<XingTrInventoryEntry[]>(File.ReadAllBytes(
            Path.Combine(AppContext.BaseDirectory, "Res", XingTrInventory.FileName)))!;
        Check(inventory.Length == functions.Count + feeds.Count &&
            inventory.Sum(row => row.Variants.Sum(variant => variant.Files.Length)) == paths.Length &&
            inventory.Single(row => row.Code == "t1109").Variants.Single().Files.Length == 2 &&
            inventory.Count(row => row.Code is "S3_" or "s3_") == 2, "build inventory covers exact duplicate and case collision");
        // An incremental build can leave a newer, incompatible .res beside a fresh inventory.
        var hashes = inventory.SelectMany(entry => entry.Variants)
            .SelectMany(variant => variant.Files.Select(file => (file, variant.Schema.ContentHash)))
            .ToDictionary(pair => pair.file, pair => pair.ContentHash, StringComparer.Ordinal);
        foreach (var path in paths)
        {
            var file = Path.GetFileName(path);
            Check(hashes.TryGetValue(file, out var expected) && XingTrResource.ReadFile(path).ContentHash == expected,
                $"installed resource differs from inventory: {file}");
        }
        var schema = XingTrResource.Load("t1101");
        Check(XingTrInventory.MatchesInstalled(schema, "t1101.res") &&
            !XingTrInventory.MatchesInstalled(schema with { ContentHash = "CHANGED" }, "t1101.res"),
            "installed resource must match the published inventory hash");
        Console.WriteLine($"Parsed {paths.Length} resource files covering {functions.Count} function and {feeds.Count} feed codes.");
    }

    private static void VerifyPeriodReturnEcho()
    {
        const string account = "1234567801";
        var start = new DateTime(2026, 11, 1);
        var end = new DateTime(2026, 12, 4);
        var query = DispatchProxy.Create<IXAQueryService, QueryProxy>();
        var output = ((QueryProxy)query).Output;
        output["FOCCQ33600OutBlock2"] = [new() { ["InvstErnrat"] = "2.50", ["InvstPlAmt"] = "5000" }];
        StockPeriodReturn? Parse() => AccountService.ReadPeriodReturn(new XingTrResponse("FOCCQ33600", query), account, start, end);

        Check(Parse() is { Rate: 2.50m, Profit: 5000 }, "a missing optional period-return echo retains valid data");
        output["FOCCQ33600OutBlock1"] = [new() { ["AcntNo"] = "1234****01", ["QrySrtDt"] = "20261101" }];
        Check(Parse() is { Profit: 5000 }, "a matching masked account retains period-return data");
        output["FOCCQ33600OutBlock1"][0]["AcntNo"] = "1234-＊＊＊＊＊＊＊＊＊＊-01\0  ";
        Check(Parse() is { Profit: 5000 }, "a fixed-width mask of different length retains matching visible account digits");
        output["FOCCQ33600OutBlock1"][0]["AcntNo"] = " 1234 5678-01\0";
        Check(Parse() is { Profit: 5000 }, "account display separators and trailing NUL bytes are normalized");
        output["FOCCQ33600OutBlock1"][0]["AcntNo"] = new string('0', 20);
        Check(Parse() is { Profit: 5000 }, "zero-fill in the optional account echo preserves request-bound data");
        output["FOCCQ33600OutBlock1"][0]["AcntNo"] = "1234***********02";
        Check(Rejects(), "a wider mask with conflicting visible account digits remains rejected");
        output["FOCCQ33600OutBlock1"][0]["AcntNo"] = "1234567801-00";
        Check(Rejects(), "an unmasked account with an extra suffix is still rejected");
        output["FOCCQ33600OutBlock1"][0]["AcntNo"] = "8765432102";
        Check(Rejects(), "an unmasked different account never publishes period returns");
        output["FOCCQ33600OutBlock1"][0]["AcntNo"] = account;
        output["FOCCQ33600OutBlock1"][0]["QrySrtDt"] = "20261102\0";
        Check(Rejects(), "period returns from a different date range are rejected");
        output["FOCCQ33600OutBlock1"][0]["QrySrtDt"] = "20261101";
        output["FOCCQ33600OutBlock2"] = [new()];
        Check(Parse() is null, "empty period-return fields are distinct from zero profit");
        output["FOCCQ33600OutBlock2"] = [new() { ["InvstErnrat"] = "0.00", ["InvstPlAmt"] = "0\0" }];
        Check(Parse() is { Rate: 0, Profit: 0 }, "a genuine zero period return remains displayable");

        bool Rejects()
        {
            try { Parse(); return false; }
            catch (XingQueryException error) when (error.Code == "response_error")
            {
                Check(!error.Message.Contains(account, StringComparison.Ordinal) &&
                    !error.Message.Contains(output["FOCCQ33600OutBlock1"][0]["AcntNo"], StringComparison.Ordinal),
                    "period-return mismatch logs contain no account identifiers");
                return true;
            }
        }
    }

    private static async Task SchedulerBudgetAsync(CancellationToken token)
    {
        var clock = new SchedulerClock();
        var logs = Directory.CreateTempSubdirectory("tr-events-");
        using var journal = new XingTrafficLog(logs.FullName);
        var scheduler = await Task.Run(() => new XingTrQuerySchedulerService(clock) { TrafficLog = journal }, token);
        for (var i = 0; i < 200; i++)
        {
            if (i==184)
            {
                using var background=CancellationTokenSource.CreateLinkedTokenSource(token);
                var held=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var leaked=false;
                Check(scheduler.Enqueue("t1702",new object(),()=>{ leaked=true; return -1; },
                    cancellationToken:background.Token,priority:XingRequestPriority.AnalysisQuote,
                    onStatusChanged:status=>{ if (status=="주문·위험 관리용 전송 여력 확보") held.TrySetResult(); }),
                    "research admitted before protected capacity");
                await held.Task.WaitAsync(token);
                Check(!scheduler.CanQueueResearch(TimeSpan.FromSeconds(12), out var blocked) &&
                    blocked.Contains("잔여 0회"), "research admission observes the protected order reserve");
                Check(!leaked && scheduler.Transmissions==184 && scheduler.CapacityText.Contains("전체 잔여 16회"),"reserve must stop research");
                background.Cancel();
            }
            if (i is 194 or 198)
            {
                using var account = CancellationTokenSource.CreateLinkedTokenSource(token);
                var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var leaked = false;
                Check(scheduler.Enqueue("t0425", new object(), () => { leaked = true; return -1; },
                    cancellationToken: account.Token, priority: i == 194 ? XingRequestPriority.Account : XingRequestPriority.Order,
                    onStatusChanged: status => { if (status == (i == 194 ? "주문 전송·긴급 대사용 여력 확보" : "실제 주문 전송 전용 여력 확보")) held.TrySetResult(); }),
                    "account read queued at dispatch reserve");
                await held.Task.WaitAsync(token);
                Check(!leaked && scheduler.Transmissions == i, "ordinary and risk reads preserve dispatch capacity");
                account.Cancel();
            }
            var code = i == 199 ? "CIDBT01000" : i == 198 ? "CSPAT00800" : i % 2 == 0 ? "t1101" : "o3105";
            var id = new object();
            var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Check(scheduler.Enqueue(code, id, () => { scheduler.Complete(code, id); sent.TrySetResult(); return 0; },
                cancellationToken: token, priority:i>=194 ? XingRequestPriority.Order :
                    i>=184 ? XingRequestPriority.Account : XingRequestPriority.Interactive,
                responseTimeout: Timeout.InfiniteTimeSpan), "shared budget admits requests");
            await sent.Task.WaitAsync(token);
            clock.Advance(TimeSpan.FromMilliseconds(1100));
        }
        Check(scheduler.Transmissions==200,"all sixteen protected sends remain available");
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(token);
        var waitingForLimit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unexpected = false;
        for (var i = 0; i < 16; i++)
            Check(scheduler.Enqueue("t1702", new object(), () => { unexpected = true; return -1; },
                cancellationToken: waiting.Token, priority: XingRequestPriority.Research,
                onStatusChanged: status => { if (status == "전역 10분 한도 대기") waitingForLimit.TrySetResult(); }), "AI pending quota");
        await waitingForLimit.Task.WaitAsync(token);
        Check(!unexpected, "201st request remains queued across both markets");
        Check(!scheduler.Enqueue("t1901", new object(), () => 0, cancellationToken: waiting.Token,
            priority: XingRequestPriority.Research), "AI pending capacity is bounded");

        var orderSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new object();
        Check(scheduler.Enqueue("CSPAT00600", order, () =>
        {
            scheduler.Complete("CSPAT00600", order);
            orderSent.TrySetResult();
            return 0;
        }, cancellationToken: token, priority: XingRequestPriority.Order, responseTimeout: Timeout.InfiniteTimeSpan,
            onStatusChanged: status => { if (status == "대기열 등록") clock.Advance(TimeSpan.FromSeconds(380)); }), "order reserve permits admission");
        await orderSent.Task.WaitAsync(token);
        waiting.Cancel();
        Check(!unexpected, "next global permit at the window boundary was used by the higher-priority order");
        journal.Dispose();
        var events = logs.GetFiles("tr-*.jsonl").SelectMany(f => File.ReadLines(f.FullName))
            .Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
        Check(events.Count(e => e.GetProperty("outcome").GetString() == "sent") == scheduler.Transmissions &&
            events.Any(e => e.GetProperty("outcome").GetString() == "refused") &&
            events.Any(e => e.GetProperty("priority").GetString() == "AnalysisQuote" &&
                e.GetProperty("waitReasons").EnumerateArray().Any(r=>r.GetString()=="주문·위험 관리용 전송 여력 확보") &&
                e.GetProperty("outcome").GetString() == "cancelled_before_send") &&
            events.All(e => e.GetProperty("waitMs").GetDouble() >= 0), "durable TR counters include queue and refusal");
        logs.Delete(true);
    }

    private static async Task FutureOrderChecksAsync(Dispatcher dispatcher, CancellationToken token)
    {
        var session = DispatchProxy.Create<IXASessionService, SessionProxy>();
        var broker = new FakeBroker();
        var log = new LoggingService();
        var service = await dispatcher.InvokeAsync(() => new OFutureOrderService(session, log,
            new XingTrQuerySchedulerService(), broker.CreateQuery)).Task;
        var request = new OFutureOrderRequest
        {
            OrderDate = "20261216", AccountNumber = "1234567890", Symbol = "HMHZ26",
            OrderPatternCode = "2", BuySellCode = "2", Price = 21000, Quantity = 1
        };
        var missing = await service.PlaceOrderAsync(request, token);
        var blocked = XingSupervisorBroker.FutureDispatch(false, missing, "CIDBT00100");
        Check(!blocked.Attempted && blocked.Reason!.Contains("비밀번호") && !broker.TryTake(), "missing password blocks before send");
        request.Password = "8765";
        Check(!(await service.CancelOrderAsync(request, token)).Success && !broker.TryTake(), "cancel requires original order");

        var place = service.PlaceOrderAsync(request, token);
        var sent = await broker.NextAsync(token);
        var common = new Dictionary<string, string>
        {
            ["RecCnt"] = "1", ["OrdDt"] = "20261216", ["AcntNo"] = "1234567890", ["Pwd"] = "8765",
            ["IsuCodeVal"] = "HMHZ26", ["ExchCode"] = " "
        };
        var priced = new Dictionary<string, string>(common)
        {
            ["BnsTpCode"] = "2", ["OvrsDrvtOrdPrc"] = "21000", ["CndiOrdPrc"] = "0", ["OrdQty"] = "1", ["DueYymm"] = " "
        };
        Check(sent.Code == "CIDBT00100" && sent.Input.Count == 16 && !sent.Input.Except(new Dictionary<string, string>(priced)
        {
            ["BrnCode"] = " ", ["FutsOrdTpCode"] = "1", ["AbrdFutsOrdPtnCode"] = "2", ["CrcyCode"] = " ", ["PrdtCode"] = " "
        }).Any(), "new order without login branch uses SPACE and retains COM credentials");
        await dispatcher.InvokeAsync(() => sent.Query.Respond("CIDBT00100OutBlock2", new() { ["OvrsFutsOrdNo"] = "000123" })).Task;
        Check(XingSupervisorBroker.FutureDispatch(true, await place, sent.Code).BrokerNumber == "123", "new order receipt");
        request.OriginalOrderNumber = "123";
        request.OrderPatternCode = "1";
        Check(!(await service.ModifyOrderAsync(request, token)).Success && !broker.TryTake(), "only limit modification supported");
        request.OrderPatternCode = "2";
        // Older callers may supply metadata. It must never override SPACE or the operation.
        request.BranchCode = "032";
        request.OrderTypeCode = "1";
        request.CurrencyCode = "HKD";
        request.ExchangeCode = "HKEX";
        request.ProductCode = "001";
        request.ProductTypeCode = "1";
        request.MaturityYearMonth = "202612";
        var modify = service.ModifyOrderAsync(request, token);
        var mod = await broker.NextAsync(token);
        Check(mod.Code == "CIDBT00900" && mod.Input.Count == 17 && !mod.Input.Except(new Dictionary<string, string>(priced)
        {
            ["RegBrnNo"] = " ", ["FutsOrdTpCode"] = "2", ["FutsOrdPtnCode"] = "2", ["CrcyCodeVal"] = " ",
            ["OvrsDrvtPrdtCode"] = " ", ["OvrsFutsOrgOrdNo"] = "0000000123"
        }).Any(), "modify uses operation 2, SPACE and original order");
        await dispatcher.InvokeAsync(() =>
        {
            mod.Query.Callback("Message")!.DynamicInvoke(false, "12345", "정정 거절 1234567890 8765");
            mod.Query.Respond("CIDBT00900OutBlock2", new() { ["OvrsFutsOrdNo"] = "00000", ["InnerMsgCnts"] = "가격 확인" });
        }).Task;
        var notConfirmed = XingSupervisorBroker.FutureDispatch(true, await modify, mod.Code);
        Check(notConfirmed is { Attempted:true, BrokerNumber:null, Reason:{ } reason } &&
            reason.Contains("12345") && reason.Contains("가격 확인") && !reason.Contains(request.AccountNumber) &&
            !reason.Contains(request.Password), "receipt failure, message and redaction");
        var cancel = service.CancelOrderAsync(request, token);
        var can = await broker.NextAsync(token);
        Check(can.Code == "CIDBT01000" && can.Input.Count == 10 && !can.Input.Except(new Dictionary<string, string>(common)
        {
            ["BrnNo"] = " ", ["FutsOrdTpCode"] = "3", ["PrdtTpCode"] = " ", ["OvrsFutsOrgOrdNo"] = "0000000123"
        }).Any(), "cancel uses operation 3, SPACE and no price, side or quantity");
        await dispatcher.InvokeAsync(() => can.Query.Callback("Message")!.DynamicInvoke(true, "-99", "취소 불가 8765")).Task;
        var rejected = await cancel.WaitAsync(TimeSpan.FromSeconds(2), token);
        Check(!rejected.Success && rejected.Message.Contains("-99") && rejected.Message.Contains("취소 불가") &&
            !rejected.Message.Contains(request.Password) && log.Logs.All(x => !x.Contains(request.Password) &&
            !x.Contains(request.AccountNumber)), "system error completes correct request without timeout or secrets");
        Console.WriteLine("Future order inputs, validation, receipts and redacted rejection messages passed.");
    }

    private static async Task OrderPacingAsync(CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(6));
        var clock = new SchedulerClock();
        var scheduler = await Task.Run(() => new XingTrQuerySchedulerService(clock), token);
        async Task Send(string code, int per, int seconds, int used, int limit,
            string? waitFor = null, int result = 0, XingRequestPriority priority = XingRequestPriority.Order)
        {
            var query = DispatchProxy.Create<IXAQueryService, CounterProxy>();
            ((CounterProxy)query).Values = (per, seconds, used, limit);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            var observed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            Check(scheduler.Enqueue(code, query, () =>
            {
                if (result >= 0) scheduler.Complete(code, query);
                observed.TrySetResult("sent");
                return result;
            }, priority: priority, responseTimeout: Timeout.InfiniteTimeSpan, cancellationToken: stop.Token,
                onStatusChanged: status =>
                {
                    if (status.EndsWith("대기", StringComparison.Ordinal)) observed.TrySetResult(status);
                }), "accept test TR");
            var actual = await observed.Task.WaitAsync(deadline.Token);
            stop.Cancel();
            Check(actual == (waitFor ?? "sent"), $"{code} expected {waitFor ?? "sent"}, got {actual}");
        }

        const string trWait = "TR 단기 전송 간격 대기", pace = "전역 전송 간격 대기";
        // No clock advancement between account checks and the order.
        await Send("t0425", 1, 1, 1, 0);
        await Send("CSPAT00600", 1, 1, 0, 0);
        await Send("CSPAT00600", 1, 1, 0, 0, trWait);
        await Send("t0425", 1, 1, 2, 0, trWait);
        await Send("t1102", 5, 1, 0, 0, pace, priority: XingRequestPriority.Background);
        await Send("CSPAT00800", -1, -1, -1, -1, pace);
        await Send("CSPAT00800", 1, 1, -1, 200, pace);
        await Send("CIDBQ01500", 1, 1, 200, 200, "서버 TR 10분 한도 대기");
        await Send("CIDBT00100", 2, 3, 0, 3);
        await Send("CIDBT00100", 2, 3, 1, 3);
        clock.Advance(TimeSpan.FromSeconds(2));
        await Send("CIDBT00100", 2, 3, 2, 3, trWait);
        await Send("CSPAT00600", 1, 1, 0, 0);
        clock.Advance(TimeSpan.FromSeconds(2));
        await Send("CIDBT00100", 2, 3, 2, 3);
        clock.Advance(TimeSpan.FromSeconds(5));
        await Send("CIDBT00100", 2, 3, 0, 3, "로컬 TR 10분 한도 대기"); // server count lagging local history
        clock.Advance(TimeSpan.FromMinutes(10));
        await Send("CIDBT00100", 2, 3, 0, 3);
        await Send("CSPAT00600", 1, 1, 0, 0, result: -21);
        await Send("CSPAT00800", 1, 1, 0, 0, pace);
        Check(scheduler.Transmissions == 8, "no duplicate dispatch or retry after -21");
        Console.WriteLine("Order pacing, same-code windows, missing counters and quota rejection passed.");
    }

    private static async Task IndependentRatesAsync(string host, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var clock = new SchedulerClock();
        var scheduler = await Task.Run(() => new XingTrQuerySchedulerService(clock), token);
        var interval = XingTrQuerySchedulerService.SelectMode(host, "interval");
        var independent = XingTrQuerySchedulerService.SelectMode(host, null);
        var legacy = XingTrQuerySchedulerService.SelectMode(host, "legacy");
        Check(independent == XingTrQuerySchedulerService.RateMode.Independent &&
            XingTrQuerySchedulerService.SelectMode(host, " ") == independent &&
            XingTrQuerySchedulerService.SelectMode(host, "independent") == independent,
            $"{host} defaults to independent without an environment override");
        Check(interval == XingTrQuerySchedulerService.RateMode.PerTrInterval &&
            legacy == XingTrQuerySchedulerService.RateMode.Legacy &&
            XingTrQuerySchedulerService.SelectMode(host, "invalid") == legacy,
            $"{host} overrides and invalid setting fallback");
        foreach (var setting in new string?[] { null, "independent", "interval", "legacy" })
            Check(XingTrQuerySchedulerService.SelectMode("unknown", setting) == legacy &&
                XingTrQuerySchedulerService.SelectMode(null, setting) == legacy, "unknown hosts retain legacy limits");

        async Task Probe(string code, int seconds = 1, int used = -1, int limit = 0,
            string expected = "sent", int result = 0)
        {
            var query = DispatchProxy.Create<IXAQueryService, CounterProxy>();
            ((CounterProxy)query).Values = (1, seconds, used, limit);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            var outcome = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            Check(scheduler.Enqueue(code, query, () =>
            {
                if (result >= 0) scheduler.Complete(code, query);
                outcome.TrySetResult("sent");
                return result;
            }, priority: XingRequestPriority.Background, cancellationToken: stop.Token,
                responseTimeout: Timeout.InfiniteTimeSpan, onStatusChanged: status =>
                {
                    if (status.EndsWith("대기") || status.EndsWith("확보")) outcome.TrySetResult(status);
                }), "rate test admission");
            var actual = await outcome.Task.WaitAsync(deadline.Token);
            stop.Cancel();
            Check(actual == expected, $"{code}: expected {expected}, received {actual}");
        }

        var zero = TimeSpan.Zero;
        var firstRead = new XingTrQuerySchedulerService.ServerRateCounters(1, 1, -1, 200);
        scheduler.BeginSession(legacy);
        scheduler.PrimeRate("t8412", firstRead, 0);
        Check(!firstRead.CanSchedule(scheduler.Mode) &&
            scheduler.BarPreparationBudget("t8412", 1, TimeSpan.FromSeconds(1)) == TimeSpan.FromSeconds(3),
            "legacy retains conservative first read and fixed three-second bar deadline");
        scheduler.BeginSession(interval);
        await Probe("t0425");
        await Probe("t1463");
        await Probe("t0425", expected: "TR 단기 전송 간격 대기");
        await Probe("o3103", limit: 200, expected: "전역 전송 간격 대기");
        await Probe("t2101", seconds: -1, limit: -1, expected: "전역 전송 간격 대기");
        await Probe("CSPAQ12200", seconds: 5);
        clock.Advance(TimeSpan.FromSeconds(4));
        await Probe("CSPAQ12200", seconds: 5, expected: "TR 단기 전송 간격 대기");
        clock.Advance(TimeSpan.FromSeconds(2));
        await Probe("CSPAQ12200", seconds: 5);
        for (int i = 4; i < 184; i++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(1050));
            await Probe("t8412", used: i, limit: 200);
        }
        await Probe("t1441", expected: "주문·위험 관리용 전송 여력 확보");
        scheduler.BeginSession(independent);
        scheduler.PrimeRate("t1441", new(1, 1, -1, 0), 0);
        scheduler.PrimeRate("t8410", firstRead, 0);
        scheduler.PrimeRate("t8412", firstRead, 0);
        Check(scheduler.CanQueueResearch(TimeSpan.FromSeconds(2), out _, code: "t8410") &&
            scheduler.ResearchCapacity("t8412").Remaining == 20,
            "unknown usage keeps local history across sessions without the common reserve");
        Check(scheduler.BarPreparationBudget("t8412", 1, zero) > TimeSpan.FromSeconds(5) &&
            scheduler.BarPreparationBudget("t8412", 1, TimeSpan.FromSeconds(2)) == TimeSpan.FromSeconds(6) &&
            scheduler.BarPreparationBudget("t8412", 1, TimeSpan.FromSeconds(3)) == zero,
            "bar budget accounts for local delay, planned reads, elapsed time and response margin");
        await Probe("t8410", limit: 200);
        await Probe("t8410", limit: 200, expected: "TR 단기 전송 간격 대기");
        using (var head = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token))
        {
            var query = DispatchProxy.Create<IXAQueryService, CounterProxy>();
            ((CounterProxy)query).Values = (1, 1, 1, 200);
            var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Check(scheduler.Enqueue("t8410", query, () => -1, priority: XingRequestPriority.Background,
                cancellationToken: head.Token, onStatusChanged: s =>
                {
                    if (s=="TR 단기 전송 간격 대기") blocked.TrySetResult();
                }), "same-code head admitted");
            await blocked.Task.WaitAsync(deadline.Token);
            await Probe("t8410", limit: 200, expected: "동일 TR 선행 요청 대기");
            head.Cancel();
        }
        await Probe("o3103", used: -2, limit: 200, expected: "주문·위험 관리용 전송 여력 확보");
        await Probe("t2101", seconds: -1, limit: -1, expected: "주문·위험 관리용 전송 여력 확보");
        Check(scheduler.CanQueueResearch(TimeSpan.FromSeconds(2), out _, code: "t1441"),
            "unrelated TRs do not exhaust independent AI budget");
        await Probe("t1441");
        await Probe("o3103", used: 200, limit: 200, expected: "서버 TR 10분 한도 대기");
        for (int i = 0; i < 20; i++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(1050));
            await Probe("t8412", used: 0, limit: 200);
        }
        clock.Advance(TimeSpan.FromSeconds(2));
        await Probe("t8412", used: 0, limit: 200, expected: "로컬 TR 10분 한도 대기");
        await Probe("t8412", limit: 200, expected: "로컬 TR 10분 한도 대기");
        Check(scheduler.BarPreparationBudget("t8412", 0, zero) == zero,
            "missing usage cannot bypass the local ten-minute ceiling");
        Check(!scheduler.CanQueueResearch(TimeSpan.FromSeconds(2), out _, code: "t8412"),
            "AI observes local ten minute ceiling despite stale server usage");
        await Probe("t1452", result: -21);
        await Probe("t1466", expected: "전역 10분 한도 대기");
        Check(scheduler.Mode == XingTrQuerySchedulerService.RateMode.Legacy &&
            scheduler.Transmissions == 207, "quota rejection restores common budget without replay");
        await Probe("o3108", limit: 200, expected: "전역 10분 한도 대기");
        clock.Advance(TimeSpan.FromMinutes(10));
        await Probe("t8412", used: 0, limit: 200);
        Console.WriteLine($"{host} simulated interval, independent quotas, AI admission and fallback passed.");
    }

    public class CounterProxy : DispatchProxy
    {
        internal (int Per, int Base, int Used, int Limit) Values;
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod!.Name switch
        {
            "GetTRCountPerSec" => Values.Per,
            "GetTRCountBaseSec" => Values.Base,
            "GetTRCountRequest" => Values.Used,
            "GetTRCountLimit" => Values.Limit,
            "GetErrorMessage" => "",
            _ => throw new NotSupportedException()
        };
    }

    private sealed class SchedulerClock : TimeProvider
    {
        private long _timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _timestamp);
        internal void Advance(TimeSpan interval) => Interlocked.Add(ref _timestamp, interval.Ticks);
    }

    private static async Task SameTrAsync(Dispatcher dispatcher, XingQueryExecutor executor, FakeBroker sender, CancellationToken token)
    {
        var values = new List<string>();
        Task Start(string symbol) => executor.ReadAsync("t1101",
            (query, _) => XingTrInput.Set(query, "t1101InBlock", ("shcode", symbol)),
            query => query.GetFieldData("t1101OutBlock", "shcode", 0), answer => { values.Add(answer); return false; },
            token, XingRequestPriority.Interactive, paged: false, lifetime: TimeSpan.FromSeconds(8));
        var first = Start("005930");
        var second = Start("000660");
        var one = await sender.NextAsync(token);
        var stale = one.Query.Callback("Data");
        Check(one.Code == "t1101" && one.Input["shcode"] == "005930", "first request input");
        Check(!second.IsCompleted && !sender.TryTake(), "same TR cannot overlap");
        await dispatcher.InvokeAsync(() => one.Query.Respond("t1101OutBlock", new() { ["shcode"] = "005930" })).Task;
        await first.WaitAsync(token);
        var two = await sender.NextAsync(token);
        Check(!ReferenceEquals(one.Query, two.Query) && two.Input["shcode"] == "000660", "next request owns a new Query");
        await dispatcher.InvokeAsync(() =>
        {
            stale?.DynamicInvoke("t1101");
            two.Query.Respond("t1101OutBlock", new() { ["shcode"] = "000660" });
        }).Task;
        await second.WaitAsync(token);
        Check(values.SequenceEqual(["005930", "000660"]), "response remains paired to its request");
    }

    private static async Task QueuePriorityAsync(Dispatcher dispatcher, XingQueryExecutor executor, FakeBroker sender, CancellationToken token)
    {
        using var blocked = CancellationTokenSource.CreateLinkedTokenSource(token);
        sender.RateLimited["t1702"] = true;
        Task Start(string code, CancellationToken cancel, XingRequestPriority priority) => executor.ReadAsync(code,
            (_, _) => { }, _ => code, _ => false, cancel, priority, paged: false, lifetime: TimeSpan.FromSeconds(8));
        var pending = Start("t1702", blocked.Token, XingRequestPriority.Research);
        await sender.RateChecked.Task.WaitAsync(token);
        var screen = Start("o3105", token, XingRequestPriority.Interactive);
        var next = await sender.NextAsync(token);
        Check(next.Code == "o3105" && !pending.IsCompleted, "blocked TR does not hold another TR in the queue");
        await dispatcher.InvokeAsync(() => next.Query.Respond("o3105OutBlock", new())).Task;
        await screen.WaitAsync(token);
        blocked.Cancel();
        try { await pending; throw new InvalidOperationException("queue cancellation expected"); }
        catch (OperationCanceledException) when (blocked.IsCancellationRequested) { }
        sender.RateLimited.TryRemove("t1702", out _);
    }

    private static async Task SharedReadAsync(Dispatcher dispatcher, XingQueryExecutor executor, FakeBroker sender, CancellationToken token)
    {
        using var canceled = CancellationTokenSource.CreateLinkedTokenSource(token);
        var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelledConsumerRan = false;
        bool Start(CancellationToken caller, Action<XingTrResponse> consume) => executor.TryReadResource("t1101",
            query => XingTrInput.Set(query, "t1101InBlock", ("shcode", "005930")), consume, caller, sharedInput: "005930");
        Check(Start(canceled.Token, _ => cancelledConsumerRan = true), "first consumer accepted");
        var sending = await sender.NextAsync(token);
        Check(Start(token, response => received.TrySetResult(response.GetFieldData("t1101OutBlock", "shcode", 0))), "second consumer accepted");
        canceled.Cancel();
        await dispatcher.InvokeAsync(() => sending.Query.Respond("t1101OutBlock", new() { ["shcode"] = "005930" })).Task;
        Check(await received.Task.WaitAsync(token) == "005930" && !cancelledConsumerRan && !sender.TryTake(), "one consumer's cancel preserves the shared send");
    }

    private static async Task CatalogAsync(Dispatcher dispatcher, XingQueryExecutor executor, FakeBroker sender, CancellationToken token)
    {
        var catalog = new BrokerQueryCatalog(executor, TimeProvider.System);
        Check(ResearchJson.Write(catalog.Search("매매정지")).Contains("t1405", StringComparison.Ordinal), "catalog search");
        const string id = "stock.market_alert";
        using var details = JsonDocument.Parse(ResearchJson.Write(catalog.Describe(id)));
        var version = details.RootElement.GetProperty("catalogVersion").GetString()!;
        var pages = 0;
        var reading = catalog.RunAsync(id, version, new("Stock/KOSPI/005930", null, null, "halt"), () => ++pages <= 2, token);
        var first = await sender.NextAsync(token);
        Check(first.Code == "t1405" && !first.Next && first.Input["jongchk"] == "2", "initial alert request");
        await dispatcher.InvokeAsync(() =>
        {
            first.Query.Output["t1405OutBlock"] = [new() { ["cts_shcode"] = "000660" }];
            first.Query.IsNext = true;
            first.Query.Respond("t1405OutBlock1", new() { ["shcode"] = "000660" });
        }).Task;
        var second = await sender.NextAsync(token);
        Check(second.Next && ReferenceEquals(first.Query, second.Query) && second.Input["cts_shcode"] == "000660", "continuation stays on its Query");
        await dispatcher.InvokeAsync(() =>
        {
            second.Query.IsNext = false;
            second.Query.Respond("t1405OutBlock1", new() { ["shcode"] = "005930", ["date"] = "20261204" });
        }).Task;
        var result = await reading.WaitAsync(token);
        Check(result.Status == "ok" && result.Rows.Count == 1 && Equals(result.Rows[0]["symbol"], "005930") && pages == 2,
            "only requested instrument returned across pages");
    }

    private static async Task CatalogCacheAsync(Dispatcher dispatcher, XingQueryExecutor executor, SessionProxy session,
        FakeBroker sender, CancellationToken token)
    {
        var catalog = new BrokerQueryCatalog(executor, TimeProvider.System);
        const string id = "stock.order_book";
        var version = CatalogVersion(catalog, id);
        var input = new BrokerQueryInput("Stock/KOSPI/005930", null, null, null);
        int reservations = 0;
        bool Reserve() { Interlocked.Increment(ref reservations); return true; }
        using var canceled = CancellationTokenSource.CreateLinkedTokenSource(token);
        var first = catalog.RunAsync(id, version, input, Reserve, canceled.Token);
        var send = await sender.NextAsync(token);
        var shared = catalog.RunAsync(id, version, input, Reserve, token);
        canceled.Cancel();
        try { await first; throw new InvalidOperationException("canceled research consumer must stop"); }
        catch (OperationCanceledException) { }
        await Respond(send);
        var live = await shared.WaitAsync(token);
        var cached = await catalog.RunAsync(id, version, input, Reserve, token);
        Check(send.Code == "t1101" && live.Source == "xing" && cached.Source == "xing_cache" &&
            live.ReceivedAtUtc == cached.ReceivedAtUtc && cached.ReceivedAgeSeconds >= 0 && cached.DataAgeSeconds is null &&
            Equals(cached.Rows.Single()["bestAsk"], 70100m) && reservations == 1 && !sender.TryTake(),
            "shared broker research and subsequent fresh cache consume one physical request");
        await dispatcher.InvokeAsync(() => { session.Disconnect(); session.Login(); }).Task;
        var refreshed = catalog.RunAsync(id, version, input, Reserve, token);
        await Respond(await sender.NextAsync(token));
        Check((await refreshed.WaitAsync(token)).Source == "xing" && reservations == 2, "cache is isolated by session");
        try
        {
            await catalog.RunAsync(id, version, input, Reserve, token, canSend: () => false);
            throw new InvalidOperationException("revoked caller received cached data");
        }
        catch (XingQueryException error) when (error.Code == "not_entitled") { }
        var now = MarketTime.KoreaDay(DateTimeOffset.UtcNow).ToString("yyyy-MM-dd");
        const string bars = "stock.daily_bars";
        var daily = catalog.RunAsync(bars, CatalogVersion(catalog, bars), input with { StartDate = now, EndDate = now },
            Reserve, token);
        var historical = await sender.NextAsync(token);
        await dispatcher.InvokeAsync(() =>
        {
            historical.Query.Output["t8410OutBlock"] = [new() { ["shcode"] = "005930" }];
            historical.Query.Respond("t8410OutBlock1", new() { ["date"] = "20261204", ["close"] = "70100", ["jdiff_vol"] = "0" });
        }).Task;
        var history = await daily.WaitAsync(token);
        Check(historical.Code == "t8410" && historical.Query.Decompressed == "t8410OutBlock1" &&
            Equals(history.Rows.Single()["volume"], 0m) && history.Rows.Single()["open"] is null, "projected compressed daily bars preserve zero and missing");
        const string contract = "future.contract_info";
        var future = catalog.RunAsync(contract, CatalogVersion(catalog, contract), new("OFuture/HKEX/CUSZ26@2026-12", null, null, null),
            Reserve, token);
        var specification = await sender.NextAsync(token);
        await dispatcher.InvokeAsync(() => specification.Query.Respond("o3105OutBlock", new()
        {
            ["Symbol"] = "CUSZ26", ["ExchCd"] = "HKEX", ["LstngYr"] = "2026", ["LstngM"] = "Z", ["CrncyCd"] = "USD"
        })).Task;
        Check(specification.Input["symbol"] == "CUSZ26" && Equals((await future.WaitAsync(token)).Rows.Single()["currency"], "USD"),
            "futures output matches the requested exchange and contract month code");

        var bookInput=new BrokerQueryInput("OFuture/HKEX/CUSZ26@2026-12",null,null,null);
        var futureBook=catalog.RunAsync("future.order_book",version,bookInput,Reserve,token);
        var bookRequest=await sender.NextAsync(token);
        await dispatcher.InvokeAsync(()=>bookRequest.Query.Respond("o3106OutBlock",new(){
            ["symbol"]="CUSZ26",["offerho1"]="100.25",["offerrem1"]="11",["hotime"]="130503"})).Task;
        var levels=(await futureBook).Rows.Single();
        Check(bookRequest.Code=="o3106" && Equals(levels["bestAsk"],100.25m) && levels["bestBid"] is null &&
            Equals(levels["askSize"],11m) && Equals(levels["quoteTime"],"130503"),"one-sided o3106 preserves raw time and missing bid");
        var mismatch=catalog.RunAsync("future.order_book",version,bookInput with{InstrumentId="OFuture/HKEX/CUSH27@2027-03"},Reserve,token);
        var wrong=await sender.NextAsync(token);
        await dispatcher.InvokeAsync(()=>wrong.Query.Respond("o3106OutBlock",new(){["symbol"]="CUSZ26",["bidho1"]="100"})).Task;
        try { await mismatch; throw new InvalidOperationException("cross-contract book accepted"); }
        catch(XingQueryException e) when(e.Code=="response_error") { }

        Task Respond(Sent request) => dispatcher.InvokeAsync(() => request.Query.Respond("t1101OutBlock",
            new() { ["shcode"] = "005930", ["offerho1"] = "70100" })).Task;
    }

    private static async Task CatalogMcpAsync(Dispatcher dispatcher, XingQueryExecutor executor, SessionProxy session,
        FakeBroker sender, CancellationToken token)
    {
        var directory = Path.Combine(Path.GetTempPath(), "DumbTrader-Broker-Mcp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var grants = new ClientGrants(Path.Combine(directory, "grants.dpapi"));
            var first = grants.Issue("Broker owner", ReadScope.BrokerQueries);
            var other = grants.Issue("Broker other", ReadScope.BrokerQueries);
            var denied = grants.Issue("Market reader", ReadScope.Market);
            grants.SetEnabled(true);
            var catalog = new BrokerQueryCatalog(executor, TimeProvider.System);
            using var service = new BrokerQueryMcpService(catalog, TimeProvider.System);
            using var bridge = new MarketPipeBridge(grants, null!, new LoggingService(), brokerQueries: service);
            var pipeName = "DumbTrader.Tests.Broker." + Guid.NewGuid().ToString("N");
            bridge.Start(pipeName);

            Task<BridgeReply> Call(ClientGrant client, string tool, object args) =>
                BridgeProtocol.SendAsync(new(Guid.NewGuid().ToString("N"), client.Id, client.Credential,
                    tool, JsonSerializer.SerializeToElement(args)), token, pipeName);
            static JsonElement Data(BridgeReply reply) => reply.Data ?? throw new InvalidOperationException(reply.Error?.Message);
            async Task<JsonElement> Poll(string requestId, string expected)
            {
                while (true)
                {
                    var data = Data(await Call(first, "get_broker_query", new { requestId }));
                    var state = data.GetProperty("state").GetString();
                    if (state == expected) return data;
                    Check(state == "accepted", $"unexpected broker state {state}");
                    await Task.Delay(25, token);
                }
            }
            Check(Data(await Call(first, BridgeProtocol.ListTool, new { })).GetArrayLength() == 4,
                "broker grant lists the four broker tools");
            Check((await Call(denied, "search_broker_queries", new { query = "매매정지" })).Error?.Code == "FORBIDDEN",
                "market grants cannot search broker tools");
            Check((await Call(first, "run_broker_query", new { arguments = new { instrumentId = Instrument, password = "test" } }))
                .Error?.Code == "INVALID_ARGUMENT", "raw fields cannot be passed through the broker MCP tool");
            var futureQueries = Data(await Call(first, "search_broker_queries", new { query = "", market = "OFuture" }))
                .EnumerateArray().Select(row => row.GetProperty("queryId").GetString()).ToArray();
            Check(futureQueries.Contains("future.contract_info") && futureQueries.Contains("future.order_book") &&
                futureQueries.All(id => id?.StartsWith("future.", StringComparison.Ordinal) == true), "broker search filters by market");
            const string queryId = "stock.market_alert";
            var version = CatalogVersion(catalog, queryId);
            object Args(string? cursor = null, string category = "halt")
            {
                var args = new Dictionary<string, object>
                {
                    ["queryId"] = queryId, ["catalogVersion"] = version, ["reason"] = "매매정지 확인",
                    ["arguments"] = new { instrumentId = "Stock/KOSPI/005930", category }, ["requestKey"] = "alert-check"
                };
                if (cursor is not null) args["cursor"] = cursor;
                return args;
            }
            var run = Data(await Call(first, "run_broker_query", Args()));
            var requestId = run.GetProperty("requestId").GetString()!;
            Check(run.GetProperty("state").GetString() == "accepted" &&
                Data(await Call(first, "run_broker_query", Args())).GetProperty("requestId").GetString() == requestId &&
                (await Call(other, "get_broker_query", new { requestId })).Error?.Code == "NOT_FOUND",
                "request is asynchronous, idempotent and scoped to its owner");
            var initial = await sender.NextAsync(token);
            await dispatcher.InvokeAsync(() =>
            {
                initial.Query.Output["t1405OutBlock"] = [new() { ["cts_shcode"] = "000660" }];
                initial.Query.IsNext = true;
                initial.Query.Respond("t1405OutBlock1", new() { ["shcode"] = "000660" });
            }).Task;
            var firstPage = await Poll(requestId, "awaiting_continuation");
            var cursor = firstPage.GetProperty("nextCursor").GetString()!;
            Check(!sender.TryTake() && (await Call(other, "run_broker_query", Args(cursor))).Error?.Code == "NOT_FOUND" &&
                (await Call(first, "run_broker_query", Args(cursor, "warning"))).Error?.Code == "NOT_FOUND",
                "continuation requires the original owner and arguments");
            await Call(first, "run_broker_query", Args(cursor));
            var next = await sender.NextAsync(token);
            Check(next.Next && ReferenceEquals(initial.Query, next.Query), "MCP continuation uses the same COM query");
            await dispatcher.InvokeAsync(() =>
            {
                next.Query.IsNext = false;
                next.Query.Respond("t1405OutBlock1", new() { ["shcode"] = "005930" });
            }).Task;
            Check((await Poll(requestId, "completed")).GetProperty("result").GetProperty("status").GetString() == "ok",
                "MCP continuation returns normalized result");
            await dispatcher.InvokeAsync(() => { session.Disconnect(); session.Login(); }).Task;
            Check((await Call(first, "get_broker_query", new { requestId })).Error?.Code == "BROKER_OFFLINE",
                "completed MCP requests are bound to the broker session");
            grants.Revoke(first.Id);
            Check((await Call(first, "search_broker_queries", new { query = "ETF" })).Error?.Code == "FORBIDDEN",
                "revoked credentials cannot read the broker catalog");
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static string CatalogVersion(BrokerQueryCatalog catalog, string id)
    {
        using var json = JsonDocument.Parse(ResearchJson.Write(catalog.Describe(id)));
        return json.RootElement.GetProperty("catalogVersion").GetString()!;
    }

    private static async Task ReconnectAsync(Dispatcher dispatcher, XingQueryExecutor executor, SessionProxy session,
        FakeBroker sender, CancellationToken token)
    {
        var published = 0;
        Task Start() => executor.ReadAsync("o3105", (_, _) => { }, _ => true, _ => { published++; return false; },
            token, XingRequestPriority.Interactive, paged: false, lifetime: TimeSpan.FromSeconds(8));
        var closed = Start();
        var old = await sender.NextAsync(token);
        var oldCallback = old.Query.Callback("Data");
        await dispatcher.InvokeAsync(() => { session.Disconnect(); session.Login(); }).Task;
        try { await closed; throw new InvalidOperationException("session replacement must cancel its old request"); }
        catch (XingQueryException error) when (error.Code == "broker_offline") { }
        var current = Start();
        var next = await sender.NextAsync(token);
        await dispatcher.InvokeAsync(() =>
        {
            oldCallback?.DynamicInvoke(old.Code);
            next.Query.Respond("o3105OutBlock", new());
        }).Task;
        await current.WaitAsync(token);
        Check(published == 1, "only the current session publishes a result");
    }

    private static async Task TimeoutAndErrorAsync(Dispatcher dispatcher, XingQueryExecutor executor, FakeBroker sender, CancellationToken token)
    {
        var publications = 0;
        Task Start(TimeSpan deadline) => executor.ReadAsync("o3106", (_, _) => { }, _ => true,
            _ => { publications++; return false; }, token, XingRequestPriority.Interactive, paged: false, lifetime: deadline);
        var shortRead = Start(TimeSpan.FromSeconds(3));
        var timedOut = await sender.NextAsync(token);
        var late = timedOut.Query.Callback("Data");
        try { await Start(TimeSpan.FromMilliseconds(150)); throw new InvalidOperationException("expected queue timeout"); }
        catch (XingQueryException error) when (error.Code == "timeout")
        {
            Check(error.Message.Contains("미전송") && error.Message.Contains("응답 해당 없음") &&
                error.Message.Contains("마지막 상태"), "queue expiration cannot be attributed to server response time");
        }
        try { await shortRead; throw new InvalidOperationException("expected timeout"); }
        catch (XingQueryException error) when (error.Code == "timeout")
        {
            Check(error.Message.Contains("전송 후 응답 대기") && error.Message.Contains("o3106") &&
                error.Message.Contains("대기열") && error.Message.Contains("응답 "), "timeout includes sent phase and queue");
        }

        var rejectedRead = Start(TimeSpan.FromSeconds(5));
        var rejected = await sender.NextAsync(token);
        await dispatcher.InvokeAsync(() =>
        {
            late?.DynamicInvoke("o3106");
            rejected.Query.Callback("Message")?.DynamicInvoke(true, "-1", "test rejection");
            rejected.Query.Respond("o3106OutBlock", new());
        }).Task;
        try { await rejectedRead; throw new InvalidOperationException("expected error response"); }
        catch (XingQueryException error) when (error.Code == "broker_error") { }
        Check(publications == 0, "late data and a later data event after rejection do not consume an expired response");
    }

    private static async Task BalanceAccountScopeAsync(Dispatcher dispatcher, XingQueryExecutor executor, IXASessionService session,
        FakeBroker sender, CancellationToken token)
    {
        var accounts = (SessionProxy)session;
        accounts.Accounts = ["1234567801", "8765432102"];
        var balances = new OFutureBalanceService(executor, new LoggingService(), session);
        var outsideSession = await balances.QueryAsync(new("1", "9999999999", "1234"), token);
        Check(!outsideSession.Success && !sender.TryTake(), "an account outside the current session is rejected before Request");

        var first = balances.QueryAsync(new("1", "12345678-01", "1234"), token);
        var second = balances.QueryAsync(new("1", "8765432102", "1234"), token);
        var firstSend = await sender.NextAsync(token);
        Check(firstSend.Code == "CIDBQ03000" && firstSend.Input["AcntNo"] == "1234567801", "broker-specific account format is used");
        await dispatcher.InvokeAsync(() => firstSend.Query.Respond("CIDBQ03000OutBlock1",
            new() { ["AcntNo"] = "8765432102" })).Task;
        Check(!(await first.WaitAsync(token)).Success, "foreign account echo is rejected even with zero result rows");

        var secondSend = await sender.NextAsync(token);
        Check(secondSend.Input["AcntNo"] == "8765432102", "second request retains its own account");
        await dispatcher.InvokeAsync(() => secondSend.Query.Respond("CIDBQ03000OutBlock2",
            new() { ["AcntNo"] = "87654321-02", ["CrcyObjCode"] = "USD", ["OvrsFutsDps"] = "250.00" })).Task;
        var result = await second.WaitAsync(token);
        Check(result.Success && result.Rows is [{ Deposit: "250.00", CurrencyCode: "USD" }], "only the selected account's rows are published");

        foreach (var wrongAccount in new[] { true, false })
        {
            var pending = balances.QueryAsync(new("1", accounts.Accounts[0], "1234", "20261211"), token);
            var firstPage = await sender.NextAsync(token);
            await dispatcher.InvokeAsync(() =>
            {
                firstPage.Query.IsNext = true;
                firstPage.Query.ContinueKey = "cursor";
                firstPage.Query.Respond("CIDBQ03000OutBlock2",
                    new() { ["AcntNo"] = accounts.Accounts[0], ["CrcyObjCode"] = "USD", ["OvrsFutsDps"] = "125.00" });
            }).Task;
            var next = await sender.NextAsync(token);
            Check(next.Next && next.Input["TrdDt"] == "20261211", "explicit trade date survives continuation");
            await dispatcher.InvokeAsync(() =>
            {
                next.Query.IsNext = !wrongAccount;
                next.Query.ContinueKey = "cursor ";
                next.Query.Respond("CIDBQ03000OutBlock2",
                    new() { ["AcntNo"] = accounts.Accounts[wrongAccount ? 1 : 0], ["CrcyObjCode"] = "JPY", ["OvrsFutsDps"] = "500" });
            }).Task;
            Check(await pending.WaitAsync(token) is { Success: false, Rows.Count: 0 } && !sender.TryTake(),
                wrongAccount ? "reject foreign account on later page" : "reject repeated cursor without publishing partial balances");
        }
    }

    private static async Task SummaryBalancesAsync(Dispatcher dispatcher, XingQueryExecutor executor, IXASessionService session,
        FakeBroker sender, string directory, CancellationToken token)
    {
        var proxy = (SessionProxy)session;
        using var login = await dispatcher.InvokeAsync(() => new AccountQuerySession(session, directory)).Task;
        var service = new AccountBalanceService(executor, session, login, new OFutureBalanceService(executor, new LoggingService(), session));
        const string loginPassword = "long-login-password";
        const string stockPassword = "0012", domesticPassword = "2345", overseasPassword = "6789";
        var stock = new AccountInfo { AccountNumber = proxy.Accounts[0], AccountDetailName = "종합매매" };
        var domestic = new AccountInfo { AccountNumber = proxy.Accounts[1], AccountDetailName = "선물옵션" };
        var overseas = new AccountInfo { AccountNumber = "5555555503", AccountDetailName = "해외선물" };
        proxy.Accounts = [.. proxy.Accounts, overseas.AccountNumber];
        await dispatcher.InvokeAsync(() =>
        {
            Check(login.Login("demo", "fixture", loginPassword) && !login.IsAuthenticated, "wait for authentication");
            proxy.CompleteLogin("9000");
            Check(!login.IsAuthenticated, "failed login clears pending account access");
            Check(login.Login("demo", "fixture", loginPassword), "second login accepted");
            proxy.Login();
            Check(login.IsAuthenticated, "long login password is accepted separately");
        }).Task;
        Check((await service.QueryAsync(stock, token)).Status.Contains("계좌 관리") && !sender.TryTake(),
            "missing account password never sends the login password");
        await dispatcher.InvokeAsync(() =>
        {
            login.SetPassword(stock.AccountNumber.Insert(4, "-"), stockPassword);
            login.SetPassword(domestic.AccountNumber, domesticPassword);
            login.SetPassword(overseas.AccountNumber, overseasPassword);
        }).Task;

        var stockResult = service.QueryAsync(stock, token);
        await ReplyAsync("CSPAQ12300", stock.AccountNumber, "Pwd", new() { ["Dps"] = "12345" });
        Check((await stockResult).Sections is [{ Currency: "KRW", Items: [{ Label: "예수금", Value: "12,345" }] }],
            "stock balance is mapped to its own account");

        // The summary has a non-zero valuation but settlement detail has not arrived.
        var detail = service.QueryStockHoldingsAsync(stock,token);
        await ReplyAsync("CSPAQ12300",stock.AccountNumber,"Pwd",new()
            { ["BalEvalAmt"]="7787700", ["DpsastTotamt"]="500025450", ["MgnRat100pctOrdAbleAmt"]="400002700" });
        var intraday = await sender.NextAsync(token);
        Check(intraday.Code=="t0424" && intraday.Input["accno"]==stock.AccountNumber &&
            intraday.Input["passwd"]==stockPassword && intraday.Input["chegb"]=="2","execution-basis stock fallback");
        await dispatcher.InvokeAsync(() =>
        {
            intraday.Query.Output["t0424OutBlock"] = [new() { ["tappamt"]="7787700", ["sunamt"]="500025450" }];
            intraday.Query.Respond("t0424OutBlock1",new() { ["expcode"]="A475040", ["janqty"]="2545",
                ["mdposqt"]="2545", ["pamt"]="3050", ["price"]="3060", ["dtsunik"]="25450" });
        }).Task;
        Check(await detail is { Holdings:[{Symbol:"475040",Quantity:2545,SellableQuantity:2545}],
            Summary:{TotalPurchaseAmount:7762250,TotalEvaluationAmount:7787700,TotalProfitLoss:25450} },
            "account holdings restore same-day partial fill and totals");

        var domesticResult = service.QueryAsync(domestic, token);
        await ReplyAsync("CFOBQ10500", domestic.AccountNumber, "Pwd", new() { ["Mgn"] = "5678" });
        Check((await domesticResult).Sections is [{ Currency: "KRW", Items: [{ Label: "증거금", Value: "5,678" }] }],
            "domestic futures margin is mapped from its own balance TR");

        var overseasResult = service.QueryAsync(overseas, token);
        var request = await sender.NextAsync(token);
        Check(request.Code == "CIDBQ03000" && request.Input["AcntNo"] == overseas.AccountNumber && request.Input["AcntPwd"] == overseasPassword,
            "overseas account uses its own account password");
        await dispatcher.InvokeAsync(() =>
        {
            request.Query.IsNext = true;
            request.Query.RespondRows("CIDBQ03000OutBlock2");
        }).Task;
        var second = await sender.NextAsync(token);
        Check(second.Next && second.Query == request.Query && second.Input["AcntNo"] == overseas.AccountNumber &&
            second.Input["AcntPwd"] == overseasPassword && second.Input["TrdDt"] == "",
            "continue an empty first page with the same account and default trade date");
        await dispatcher.InvokeAsync(() =>
        {
            second.Query.IsNext = true;
            second.Query.Respond("CIDBQ03000OutBlock2",
                new() { ["AcntNo"] = overseas.AccountNumber, ["CrcyObjCode"] = "USD", ["OvrsFutsDps"] = "125.00" });
        }).Task;
        var last = await sender.NextAsync(token);
        Check(last.Next && last.Query == request.Query, "continue with an empty headtype B key");
        await dispatcher.InvokeAsync(() =>
        {
            last.Query.IsNext = false;
            last.Query.Respond("CIDBQ03000OutBlock2",
                new() { ["AcntNo"] = overseas.AccountNumber, ["CrcyObjCode"] = "HKD", ["OvrsFutsDps"] = "250.00" });
        }).Task;
        Check((await overseasResult).Sections is [
            { Currency: "USD", Items: [{ Label: "예수금", Value: "125.00" }] },
            { Currency: "HKD", Items: [{ Label: "예수금", Value: "250.00" }] }] && !sender.TryTake(),
            "all account currencies are kept across pages in response order");

        var start = new DateTime(2026, 11, 1);
        var end = new DateTime(2026, 11, 30);
        var period = service.QueryStockReturnAsync(stock, start, end, token);
        await ReplyAsync("FOCCQ33600", stock.AccountNumber, "Pwd", new() { ["InvstErnrat"] = "1.25", ["InvstPlAmt"] = "10" });
        Check(await period is { Rate: 1.25m, Profit: 10 }, "period return reuses the active password");
        var unsupported = await service.QueryAsync(new AccountInfo { AccountDetailName = "테스트 기타" }, token);
        Check(unsupported.Sections.Count == 0 && unsupported.Status.Length > 0 && !sender.TryTake(),
            "unmapped account type has its own status and sends no balance request");

        await dispatcher.InvokeAsync(proxy.Disconnect).Task;
        Check(!login.IsAuthenticated && (await service.QueryAsync(overseas, token)).Sections.Count == 0 && !sender.TryTake(),
            "disconnect clears the password and blocks balance requests");
        await dispatcher.InvokeAsync(proxy.Login).Task;

        async Task ReplyAsync(string code, string account, string passwordField, Dictionary<string, string> output)
        {
            var sent = await sender.NextAsync(token);
            Check(sent.Code == code && sent.Input["AcntNo"] == account &&
                sent.Input[passwordField] == (account == stock.AccountNumber ? stockPassword : domesticPassword),
                "request uses the password for the requested account");
            await dispatcher.InvokeAsync(() =>
            {
                sent.Query.Output[code + "OutBlock1"] = [new() { ["AcntNo"] = account }];
                sent.Query.Respond(code + "OutBlock2", output);
            }).Task;
        }
    }

    private static async Task LoginServerSelectionAsync(Dispatcher dispatcher)
    {
        var directory = Directory.CreateTempSubdirectory("dumbtrader-login-test-");
        try
        {
            var loginPath = Path.Combine(directory.FullName, "login.json");
            var session = DispatchProxy.Create<IXASessionService, SessionProxy>();
            var proxy = (SessionProxy)session;

            await dispatcher.InvokeAsync(() =>
            {
                using var accountSession = new AccountQuerySession(session, directory.FullName);
                var store = new LoginService(loginPath);
                var vm = new DumbTrader.ViewModels.LoginViewModel(session, store, accountSession);
                Check(vm.SelectedServer == DumbTrader.ViewModels.LoginViewModel.DemoServer && !vm.RequiresCertificate,
                    "login defaults to demo server without certificate requirement");

                vm.Username = "user1";
                vm.Password = "pw1234";
                vm.CertPassword = "ignored-in-demo";
                Check(vm.LoginCommand.CanExecute(null), "demo login is ready without certificate password");
                vm.LoginCommand.Execute(null);
                Check(proxy.LastConnected == ("demo.ebestsec.co.kr", 20001) &&
                      proxy.LastLogin == ("user1", "pw1234", "", 0, false),
                    "demo login connects to demo.ebestsec.co.kr:20001 and omits cert password");
                proxy.Login();
                Check(accountSession.IsAuthenticated && vm.Password.Length == 0 && vm.CertPassword.Length == 0,
                    "successful demo login clears view-model secrets");
                const string account = "1234567801";
                proxy.Accounts = [account];
                accountSession.SetPassword(account, "demo001");
                var file = Directory.GetFiles(directory.FullName, "*.bin").Single();
                Check(!file.Contains(account) && !File.ReadAllText(file).Contains("demo001"), "protected account password file");

                var vmLive = new DumbTrader.ViewModels.LoginViewModel(session, store, accountSession)
                {
                    SelectedServer = DumbTrader.ViewModels.LoginViewModel.LiveServer,
                    Username = "liveUser",
                    Password = "acctPw",
                    SavePassword = true
                };
                Check(vmLive.RequiresCertificate && !vmLive.LoginCommand.CanExecute(null),
                    "live server requires a certificate password before login");
                vmLive.CertPassword = "certSecret!";
                Check(vmLive.LoginCommand.CanExecute(null), "live login enables once certificate password is entered");
                vmLive.LoginCommand.Execute(null);
                Check(proxy.LastConnected == ("hts.ebestsec.co.kr", 20001) &&
                      proxy.LastLogin == ("liveUser", "acctPw", "certSecret!", 0, false),
                    "live login connects to hts.ebestsec.co.kr:20001 and forwards certificate password");
                proxy.Login();
                Check(accountSession.IsAuthenticated && vmLive.Password.Length == 0 && vmLive.CertPassword.Length == 0,
                    "live login clears in-memory view-model secrets");

                var rawJson = File.ReadAllText(loginPath);
                Check(!rawJson.Contains("acctPw", StringComparison.Ordinal) &&
                      !rawJson.Contains("certSecret!", StringComparison.Ordinal),
                    "saved login file never stores plain passwords");

                var reloaded = new DumbTrader.ViewModels.LoginViewModel(session, new LoginService(loginPath), accountSession);
                Check(reloaded.SelectedServer == DumbTrader.ViewModels.LoginViewModel.LiveServer &&
                      reloaded.Username == "liveUser" &&
                      reloaded.Password == "acctPw" &&
                      reloaded.CertPassword == "certSecret!" &&
                      reloaded.SavePassword,
                    "reloaded login restores live server selection and DPAPI-protected passwords");

                accountSession.Dispose();
                using var restart = new AccountQuerySession(session, directory.FullName);
                void SignIn(string server, string user)
                {
                    Check(restart.Login(server, user, "other-login"), "login submitted");
                    proxy.Login();
                }
                void ExpectError(Action action, string code)
                {
                    try { action(); }
                    catch (XingQueryException ex) when (ex.Code == code) { return; }
                    throw new InvalidOperationException($"Expected {code}");
                }
                SignIn("live", "user1");
                ExpectError(() => restart.RequirePassword(account), "credential_missing");
                SignIn("demo", "another");
                ExpectError(() => restart.RequirePassword(account), "credential_missing");
                SignIn("demo", "user1");
                Check(restart.RequirePassword(account) == "demo001", "account password survives restart without saved login");
                ExpectError(() => restart.SetPassword("9999", "1111"), "not_entitled");
                ExpectError(() => restart.SetPassword(account, "123456789"), "credential_error");
                ExpectError(() => restart.SetPassword(account, ""), "credential_error");
                restart.SetPassword(account, "0099");
                Check(restart.RequirePassword(account) == "0099", "account password replacement");
                File.WriteAllBytes(file, [1, 2, 3]);
                ExpectError(() => restart.RequirePassword(account), "credential_error");
                restart.SetPassword(account, "0008");
                restart.SetPassword(account, null);
                ExpectError(() => restart.RequirePassword(account), "credential_missing");
                Check(!File.Exists(file), "delete removes protected credential");
            }).Task;
        }
        finally
        {
            Directory.Delete(directory.FullName, recursive: true);
        }
    }

    private static async Task SupervisorFutureAccountReadsAsync(Dispatcher dispatcher, XingQueryExecutor executor,
        FakeBroker sender, CancellationToken token)
    {
        var account = new SupervisorAccount("1234567801", "해외선물 테스트", "OFuture") { Key = "ofuture-test" };
        var rows = new List<(DateOnly? Day, string Currency, decimal Cash)>();
        var readTask = executor.ReadAsync("CIDBQ03000", (q, _) => XingTrInput.Set(q, "CIDBQ03000InBlock1",
                ("RecCnt", "1"), ("AcntTpCode", "1"), ("AcntNo", account.Number), ("AcntPwd", "1234"), ("TrdDt", "")),
            q => XingSupervisorBroker.ParseFutureCashPage(q, account),
            page =>
            {
                rows.AddRange(page.Rows);
                return page.Continuation is not null;
            }, token, XingRequestPriority.Order, paged: true, lifetime: TimeSpan.FromSeconds(15));

        var page1 = await sender.NextAsync(token);
        await dispatcher.InvokeAsync(() =>
        {
            page1.Query.IsNext = true;
            page1.Query.Output["CIDBQ03000OutBlock1"] = [new() { ["AcntNo"] = "1234****01\0", ["TrdDt"] = "" }];
            page1.Query.RespondRows("CIDBQ03000OutBlock2",
                new() { ["AcntNo"] = "12345678-01\0", ["TrdDt"] = "", ["CrcyObjCode"] = "USD\0", ["AbrdFutsOrdAbleAmt"] = "1250.50\0" },
                new() { ["AcntNo"] = "", ["TrdDt"] = "00000000", ["CrcyObjCode"] = "EUR", ["AbrdFutsOrdAbleAmt"] = "" },
                new() { ["AcntNo"] = "", ["TrdDt"] = "-", ["CrcyObjCode"] = "", ["AbrdFutsOrdAbleAmt"] = "-" });
        }).Task;

        var page2 = await sender.NextAsync(token);
        Check(page2.Next, "CIDBQ03000 continues paging even when headtype=B ContinueKey is empty");
        await dispatcher.InvokeAsync(() =>
        {
            page2.Query.IsNext = false;
            page2.Query.Output["CIDBQ03000OutBlock1"] = [new() { ["AcntNo"] = account.Number }];
            page2.Query.Respond("CIDBQ03000OutBlock2",
                new() { ["AcntNo"] = account.Number, ["TrdDt"] = "2026-12-09\0", ["CrcyObjCode"] = "JPY", ["AbrdFutsOrdAbleAmt"] = "100000" });
        }).Task;
        await readTask;
        Check(rows.Count == 4 && rows[0] == (null, "USD", 1250.50m) && rows[1] == (null, "EUR", 0m) &&
              rows[3] == (new DateOnly(2026, 12, 9), "JPY", 100000m),
            "CIDBQ03000 handles empty/formatted TrdDt, masked/blank AcntNo, NUL bytes, empty cash and headtype=B paging");

        var mismatch = executor.ReadAsync("CIDBQ03000", (q, _) => XingTrInput.Set(q, "CIDBQ03000InBlock1",
                ("RecCnt", "1"), ("AcntTpCode", "1"), ("AcntNo", account.Number), ("AcntPwd", "1234"), ("TrdDt", "")),
            q => XingSupervisorBroker.ParseFutureCashPage(q, account), _ => false,
            token, XingRequestPriority.Order, paged: true, lifetime: TimeSpan.FromSeconds(15));
        var badSend = await sender.NextAsync(token);
        await dispatcher.InvokeAsync(() => badSend.Query.Respond("CIDBQ03000OutBlock2",
            new() { ["AcntNo"] = "8765432102", ["TrdDt"] = "20261209", ["CrcyObjCode"] = "USD", ["AbrdFutsOrdAbleAmt"] = "10" })).Task;
        try { await mismatch; throw new InvalidOperationException("expected mismatched CIDBQ03000 account rejection"); }
        catch (XingQueryException error) when (error.Code == "response_error" && error.InnerException is InvalidOperationException) { }

        var posProxy = DispatchProxy.Create<IXAQueryService, QueryProxy>();
        posProxy.LoadFromResFile(Path.Combine(AppContext.BaseDirectory, "Res", "CIDBQ01500.res"));
        AccountBalanceService.PrepareFutureHoldingsInput(posProxy, account.Number, "1234", "20261209");
        var balance = ((QueryProxy)posProxy).Input;
        Check(balance.Count == 7 && balance["BalTpCode"] == "1" && balance["FcmAcntNo"] == " " &&
            balance["AcntNo"] == account.Number && balance["QryDt"] == "20261209", "CIDBQ01500 aggregate positions");
        ((QueryProxy)posProxy).Output["CIDBQ01500OutBlock1"] = [new() { ["AcntNo"] = "" }];
        ((QueryProxy)posProxy).Output["CIDBQ01500OutBlock2"] =
        [
            new() { ["BalQty"] = "0", ["IsuCodeVal"] = "", ["BnsTpCode"] = "", ["PchsPrc"] = "" },
            new() { ["BalQty"] = "2", ["IsuCodeVal"] = "LHCZ26", ["BnsTpCode"] = "1", ["PchsPrc"] = "85.25" }
        ];
        var parsedPos = XingSupervisorBroker.ParseFuturePositionsPage(posProxy, account);
        Check(parsedPos.Rows is [{ Symbol: "LHCZ26", ShortQuantity: 2, AveragePrice: 85.25m }],
            "CIDBQ01500 skips zero-quantity rows and parses active futures positions");

        var ordProxy = DispatchProxy.Create<IXAQueryService, QueryProxy>();
        ordProxy.LoadFromResFile(Path.Combine(AppContext.BaseDirectory, "Res", "CIDBQ01800.res"));
        var tradeDay = new DateOnly(2026, 12, 9);
        XingSupervisorBroker.PrepareFutureOrdersInput(ordProxy, account, "1234", tradeDay);
        var history = ((QueryProxy)ordProxy).Input;
        Check(history.Count == 11 && history["OrdDt"] == "20261209" && history["AcntNo"] == account.Number &&
            history["IsuCodeVal"] == " " && history["ThdayTpCode"] == " " && history["QryTpCode"] == "2" &&
            history["OrdStatCode"] == "0" && history["BnsTpCode"] == "0" && history["OrdPtnCode"] == "00" &&
            history["OvrsDrvtFnoTpCode"] == "A", "CIDBQ01800 chronological history with all orders and symbols");
        ((QueryProxy)ordProxy).Output["CIDBQ01800OutBlock1"] = [new() { ["AcntNo"] = account.Number }];
        ((QueryProxy)ordProxy).Output["CIDBQ01800OutBlock2"] =
        [
            new() { ["OrdDt"] = "", ["IsuCodeVal"] = "", ["OvrsFutsOrdNo"] = "", ["BnsTpCode"] = "", ["OrdQty"] = "", ["OvrsDrvtOrdPrc"] = "", ["UnercQty"] = "", ["OrdTime"] = "" },
            new() { ["OrdDt"] = "20261209", ["IsuCodeVal"] = "LHCZ26", ["OvrsFutsOrdNo"] = "00012", ["BnsTpCode"] = "2", ["OrdQty"] = "1", ["OvrsDrvtOrdPrc"] = "85.10", ["UnercQty"] = "1", ["OrdTime"] = "221500" }
        ];
        var parsedOrd = XingSupervisorBroker.ParseFutureOrdersPage(ordProxy, account, tradeDay);
        Check(parsedOrd.Rows is [{ Symbol: "LHCZ26", Number: "12", Side: SupervisorOrderSide.Buy, Remaining: 1 }],
            "CIDBQ01800 ignores blank rows and parses active futures orders");
        var closed = ((QueryProxy)ordProxy).Output["CIDBQ01800OutBlock2"][1];
        closed["UnercQty"] = "0";
        closed["OrdQty"] = "4";
        closed["ExecQty"] = "1";
        closed["CancQty"] = "2";
        closed["RjtQty"] = "1";
        var terminal = XingSupervisorBroker.ParseFutureOrdersPage(ordProxy, account, tradeDay).Rows.Single();
        Check(terminal.ConfirmedDay == tradeDay && terminal is { Executed: 1, Cancelled: 2, Rejected: 1 },
            "CIDBQ01800 retains evidence for reconciliation");
        var detail = DispatchProxy.Create<IXAQueryService, QueryProxy>();
        detail.LoadFromResFile(Path.Combine(AppContext.BaseDirectory, "Res", "CIDBQ02400.res"));
        var output = ((QueryProxy)detail).Output;
        output["CIDBQ02400OutBlock1"] = [new() { ["AcntNo"] = account.Number,
            ["QrySrtDt"] = "20261209", ["QryEndDt"] = "20261209" }];
        output["CIDBQ02400OutBlock2"] = [new() { ["OrdDt"] = "20261209", ["IsuCodeVal"] = "LHCZ26",
            ["OvrsFutsOrdNo"] = "00012", ["OvrsFutsExecNo"] = "00023", ["BnsTpCode"] = "1", ["OvrsFutsOrgOrdNo"]="00007",
            ["OrdQty"] = "2", ["OvrsDrvtOrdPrc"] = "85.10", ["ExecQty"] = "1", ["AbrdFutsExecPrc"] = "85.25" }];
        Check(XingSupervisorBroker.ParseFutureExecutions(detail,account,tradeDay).Rows is
            [{ OrderNumber: "12", ExecutionNumber: "23", OriginalNumber:"7", Side: SupervisorOrderSide.Sell, Price: 85.25m }],
            "CIDBQ02400 retains execution identity, order limit and fill price");
        var detailRow=output["CIDBQ02400OutBlock2"][0];
        detailRow["ExecQty"]="0";
        detailRow["UnercQty"]="0";
        detailRow["OrdSndDttm"]="20261209120347000";
        detailRow["TpCodeNm"]="기간만료";
        var terminalOrders=new List<SupervisorBrokerOrder>();
        Check(XingSupervisorBroker.ParseFutureExecutions(detail,account,tradeDay,null,terminalOrders).Rows.Length==0 &&
            terminalOrders is [{ TerminalStatus:"expired", Number:"12",Remaining:0 }],"retain explicit expired order without inventing a fill");
        detailRow["ExecQty"]="1";
        detailRow.Remove("TpCodeNm");
        output["CIDBQ02400OutBlock1"][0]["QryEndDt"] = "20261208";
        try { XingSupervisorBroker.ParseFutureExecutions(detail,account,tradeDay); throw new Exception("accepted wrong history day"); }
        catch (InvalidOperationException) { }
        output["CIDBQ02400OutBlock1"][0]["QryEndDt"] = "20261210";
        output["CIDBQ02400OutBlock2"][0]["OrdSndDttm"] = "20261209230348000";
        output["CIDBQ02400OutBlock2"][0]["ExecDttm"] = "20261209230349001";
        var overnight = XingSupervisorBroker.ParseFutureExecutions(detail,account,tradeDay.AddDays(1),tradeDay).Rows.Single();
        Check(overnight.Day==tradeDay && overnight.SentLocal?.Hour==23 && overnight.FilledLocal?.Millisecond==1,
            "detail range preserves broker day and millisecond timestamps");

        var monthPairs = new (string Code, string Expected)[]
        {
            ("F", "2026-01"), ("G", "2026-02"), ("H", "2026-03"), ("J", "2026-04"),
            ("K", "2026-05"), ("M", "2026-06"), ("N", "2026-07"), ("Q", "2026-08"),
            ("U", "2026-09"), ("V", "2026-10"), ("X", "2026-11"), ("Z", "2026-12"),
            ("12", "2026-12")
        };
        foreach (var (code, expected) in monthPairs)
        {
            var inst = XingSupervisorBroker.FutureInstrument(new OFutureContract
            {
                Symbol = "CUSZ26",
                Name = "USD/CNH",
                ExchangeCode = "HKEX",
                MaturityYear = "2026",
                MaturityMonth = code
            });
            Check(inst is { ContractMonth: var m } && m == expected && inst.Id == $"OFuture/HKEX/CUSZ26@{expected}",
                $"OFuture month code {code} maps to {expected}");
        }
    }

    private static async Task StockMappingAsync(Dispatcher dispatcher, XingQueryExecutor executor, FakeBroker sender, CancellationToken token)
    {
        var directory = Directory.CreateTempSubdirectory("dumbtrader-xing-stock-test-");
        try
        {
            var options = new DbContextOptionsBuilder<DumbTraderDbContext>()
                .UseSqlite(new SqliteConnectionStringBuilder { DataSource = Path.Combine(directory.FullName, "market.db"), Pooling = false }.ToString()).Options;
            var contexts = new PooledDbContextFactory<DumbTraderDbContext>(options);
            using (var db = contexts.CreateDbContext())
            {
                db.Database.EnsureCreated();
                db.Stocks.Add(new() { shcode = "005930", hname = "이전 종목명", expcode = "005930", gubun = "1", etfgubun = "0" });
                db.SaveChanges();
            }
            var stock = new StockDataService(contexts, executor);
            var listUpdated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            stock.StockListUpdated += (_, _) => listUpdated.TrySetResult();
            Check(stock.RequestStockList(), "stock list queued");
            var list = await sender.NextAsync(token);
            await dispatcher.InvokeAsync(() => list.Query.Respond("t8430OutBlock",
                new() { ["shcode"] = "005930", ["hname"] = "새 종목명", ["expcode"] = "005930", ["gubun"] = "1", ["etfgubun"] = "0" })).Task;
            await listUpdated.Task.WaitAsync(token);
            Check(stock.GetStockList().Single().hname == "새 종목명", "master update commits before the event, including existing keys");

            var quoted = new List<string>();
            var quotesUpdated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            stock.CurrentPriceDataUpdated += (_, response) =>
            {
                quoted.Add(response.shcode);
                if (quoted.Count == 2) quotesUpdated.TrySetResult();
            };
            Check(stock.RequestCurrentPrice("005930000660", 2), "multi quote queued");
            var quotes = await sender.NextAsync(token);
            Check(quotes.Input["nrec"] == "2", "multi quote count");
            await dispatcher.InvokeAsync(() =>
            {
                var first = ZeroRow("t8407", "t8407OutBlock1");
                first["shcode"] = "005930";
                var second = new Dictionary<string, string>(first) { ["shcode"] = "000660" };
                quotes.Query.RespondRows("t8407OutBlock1", first, second);
            }).Task;
            await quotesUpdated.Task.WaitAsync(token);
            Check(quoted.SequenceEqual(["005930", "000660"]), "all rows from the correct t8407 block are published");

            var failed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            Check(stock.ExecuteStockChartRequest("005930", new(2026, 10, 12), new(2026, 10, 15),
                XingRequestPriority.Interactive, token, error => failed.TrySetResult(error)), "empty chart queued");
            var empty = await sender.NextAsync(token);
            var joinedChart = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            Check(stock.ExecuteStockChartRequest("005930", new(2026, 10, 12), new(2026, 10, 15),
                XingRequestPriority.Interactive, token, error => joinedChart.TrySetResult(error)), "join active chart");
            await dispatcher.InvokeAsync(() =>
            {
                var header = ZeroRow("t8410", "t8410OutBlock");
                header["shcode"] = "005930";
                empty.Query.Output["t8410OutBlock"] = [header];
                empty.Query.RespondRows("t8410OutBlock1");
            }).Task;
            Check((await failed.Task.WaitAsync(token)).Contains("일봉"), "empty history triggers explicit retry callback");
            Check(await joinedChart.Task.WaitAsync(token) == await failed.Task && !sender.TryTake(),
                "one chart transmission delivers errors to both consumers");
            const string date = "20261012";
            var chart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            stock.StockChartDataInfoUpdated += (_, _) => chart.TrySetResult();
            Check(stock.RequestStockChartData("005930", new(2026, 10, 12), new(2026, 10, 15)), "compressed chart queued");
            var history = await sender.NextAsync(token);
            Check(history.Input["comp_yn"] == "Y", "chart requests broker compression");
            await dispatcher.InvokeAsync(() =>
            {
                var header = ZeroRow("t8410", "t8410OutBlock");
                header["shcode"] = "005930";
                history.Query.Output["t8410OutBlock"] = [header];
                var row = ZeroRow("t8410", "t8410OutBlock1");
                row["date"] = date;
                row["close"] = "74100";
                history.Query.Respond("t8410OutBlock1", row);
            }).Task;
            await chart.Task.WaitAsync(token);
            using var persisted = contexts.CreateDbContext();
            Check(history.Query.Decompressed == "t8410OutBlock1" && persisted.StockChartDatas.Find("005930", date)?.close == 74100,
                "the compressed chart is decoded and committed before notification");
        }
        finally { directory.Delete(recursive: true); }
    }

    private static Dictionary<string, string> ZeroRow(string code, string block) =>
        XingTrResource.Load(code).Blocks.Single(item => item.Name == block).Fields
            .Select(field => field.Name).Distinct().ToDictionary(name => name, _ => "0");

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException($"Xing TR check failed: {name}");
    }

    public class SessionProxy : DispatchProxy
    {
        private readonly Dictionary<string, Delegate?> _handlers = [];
        internal string[] Accounts { get; set; } = [];
        internal bool Connected { get; set; } = true;
        internal (string Host, int Port)? LastConnected { get; private set; }
        internal (string Id, string Pwd, string CertPwd, int Type, bool ShowErr)? LastLogin { get; private set; }
        internal void Disconnect() => _handlers.GetValueOrDefault("Disconnect")?.DynamicInvoke();
        internal void Login() => CompleteLogin("0000");
        internal void CompleteLogin(string code) => _handlers.GetValueOrDefault("Login")?.DynamicInvoke(code, "");

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var name = targetMethod!.Name;
            if (name == "get_IsConnected") return Connected;
            if (name == "Connect") { LastConnected = ((string)args![0]!, (int)args[1]!); return true; }
            if (name == "GetAccountListCount") return Accounts.Length;
            if (name == "GetAccountList") return Accounts[(int)args![0]!];
            if (name == "Login")
            {
                LastLogin = ((string)args![0]!, (string)args[1]!, (string)args[2]!, (int)args[3]!, (bool)args[4]!);
                return true;
            }
            if (name.StartsWith("Add", StringComparison.Ordinal))
                _handlers[name[3..^12]] = Delegate.Combine(_handlers.GetValueOrDefault(name[3..^12]), (Delegate)args![0]!);
            if (name.StartsWith("Remove", StringComparison.Ordinal))
                _handlers[name[6..^12]] = Delegate.Remove(_handlers.GetValueOrDefault(name[6..^12]), (Delegate)args![0]!);
            return null;
        }
    }

    internal sealed record Sent(string Code, bool Next, Dictionary<string, string> Input, QueryProxy Query);

    internal sealed class FakeBroker
    {
        private readonly SemaphoreSlim _available = new(0);
        private readonly ConcurrentQueue<Sent> _sent = new();
        internal ConcurrentDictionary<string, bool> RateLimited { get; } = new();
        internal TaskCompletionSource RateChecked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal IXAQueryService CreateQuery()
        {
            var proxy = DispatchProxy.Create<IXAQueryService, QueryProxy>();
            ((QueryProxy)proxy).Broker = this;
            return proxy;
        }
        internal void Publish(Sent request) { _sent.Enqueue(request); _available.Release(); }
        internal bool TryTake() => _available.CurrentCount != 0;
        internal async Task<Sent> NextAsync(CancellationToken token)
        {
            await _available.WaitAsync(token);
            return _sent.TryDequeue(out var request) ? request : throw new InvalidOperationException("Expected a queued send");
        }
    }

    public class QueryProxy : DispatchProxy
    {
        private string _code = "";
        private readonly Dictionary<string, string> _input = [];
        internal IReadOnlyDictionary<string, string> Input => _input;
        private readonly Dictionary<string, Delegate> _handlers = [];
        internal FakeBroker Broker { get; set; } = null!;
        internal bool IsNext { get; set; }
        internal string ContinueKey { get; set; } = "";
        internal string? Decompressed { get; private set; }
        internal Dictionary<string, Dictionary<string, string>[]> Output { get; } = [];
        internal Delegate? Callback(string type) => _handlers.GetValueOrDefault(type);
        internal void Respond(string block, Dictionary<string, string> value) => RespondRows(block, value);
        internal void RespondRows(string block, params Dictionary<string, string>[] values)
        {
            Output[block] = values;
            Callback("Data")?.DynamicInvoke(_code);
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod!.Name)
            {
                case "LoadFromResFile":
                    var path = (string)args![0]!;
                    _code = Path.GetFileNameWithoutExtension(path);
                    Check(path == Path.Combine(AppContext.BaseDirectory, "Res", _code + ".res"), "absolute app TR path");
                    return true;
                case "get_ResFileName": return string.Empty; // Observed with XAQuery even after successful load.
                case "ClearBlockdata": _input.Clear(); return null;
                case "SetFieldData":
                    var blockName = (string)args![0]!;
                    var fieldName = (string)args[1]!;
                    if (_code.Length > 0 && File.Exists(Path.Combine(AppContext.BaseDirectory, "Res", _code + ".res")))
                    {
                        var schema = XingTrResource.Load(_code);
                        var block = schema.Blocks.FirstOrDefault(b => b.Name == blockName && b.Input)
                            ?? throw new InvalidOperationException($"Unknown input block {_code}.{blockName}");
                        if (!block.Fields.Any(f => f.Name == fieldName))
                            throw new InvalidOperationException($"Unknown input field {_code}.{blockName}.{fieldName}");
                    }
                    _input[fieldName] = (string)args[3]!;
                    return null;
                case "Request": Broker.Publish(new(_code, (bool)args![0]!, new(_input), this)); return 0;
                // Model a real rolling window. A limit of one would also prohibit
                // the second page of every successful query for ten minutes.
                case "GetTRCountLimit": return 200;
                case "GetTRCountRequest":
                    if (!Broker.RateLimited.GetValueOrDefault(_code)) return 0;
                    Broker.RateChecked.TrySetResult();
                    return 200;
                case "GetTRCountPerSec" or "GetTRCountBaseSec": return -1;
                case "AddReceiveDataEventHandler": _handlers["Data"] = (Delegate)args![0]!; return null;
                case "AddReceiveMessageEventHandler": _handlers["Message"] = (Delegate)args![0]!; return null;
                case "RemoveReceiveDataEventHandler": _handlers.Remove("Data"); return null;
                case "RemoveReceiveMessageEventHandler": _handlers.Remove("Message"); return null;
                case "get_IsNext": return IsNext;
                case "get_ContinueKey": return ContinueKey;
                case "Decompress": Decompressed = (string)args![0]!; return 1;
                case "GetBlockCount": return Output.GetValueOrDefault((string)args![0]!)?.Length ?? 0;
                case "GetFieldData":
                    var rows = Output.GetValueOrDefault((string)args![0]!);
                    var index = (int)args[2]!;
                    return rows is not null && index < rows.Length ? rows[index].GetValueOrDefault((string)args[1]!, "") : "";
                default: throw new NotSupportedException(targetMethod.Name);
            }
        }
    }
}
