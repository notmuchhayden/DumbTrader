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

    internal static async Task RunAsync(bool loadComResources)
    {
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(65));
        var token = lifetime.Token;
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
                        Check(query.LoadFromResFile(Path.Combine(AppContext.BaseDirectory, "Res", code + ".res")), $"Xing COM resource load for {code}");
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
            foreach (var code in Resources) Check(XingTrResource.Load(code).Blocks.Any(block => !block.Input), $"response blocks for {code}");
            Check(XingTrResource.Load("o3107").Blocks.Any(block => block.Input && block.Repeated), "repeating input schema");
            Check(XingTrResource.Load("t8407").Blocks.Any(block => block.Name == "t8407OutBlock1" && block.Repeated), "t8407 correct repeated block");
            VerifyResourceDirectory();
            VerifyPeriodReturnEcho();

            await SchedulerBudgetAsync(token);
            await SameTrAsync(dispatcher, executor, sender, token);
            await SharedReadAsync(dispatcher, executor, sender, token);
            await QueuePriorityAsync(dispatcher, executor, sender, token);
            await CatalogAsync(dispatcher, executor, sender, token);
            await CatalogCacheAsync(dispatcher, executor, sessionState, sender, token);
            await CatalogMcpAsync(dispatcher, executor, sessionState, sender, token);
            await ReconnectAsync(dispatcher, executor, sessionState, sender, token);
            await TimeoutAndErrorAsync(dispatcher, executor, sender, token);
            await BalanceAccountScopeAsync(dispatcher, executor, session, sender, token);
            await SummaryBalancesAsync(dispatcher, executor, session, sender, token);
            await StockMappingAsync(dispatcher, executor, sender, token);
            await AnalysisAsync(dispatcher, executor, sender, token);
            Console.WriteLine("Xing TR checks passed (inventory, coalescing and cache, rate limits, MCP grants and continuation, reconnect, account scope, stock storage, analysis evidence).");
        }
        finally
        {
            await dispatcher.InvokeAsync(executor.Dispose).Task;
            dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
            Check(owner.Join(TimeSpan.FromSeconds(3)), "dispatcher shutdown");
        }
    }

    private static readonly string[] Resources = ["t1101", "t8407", "t1302", "t8410", "t8430", "o3101", "o3103", "o3104",
        "o3105", "o3106", "o3107", "o3108", "CSPAQ12300", "CFOBQ10500", "CIDBQ03000", "FOCCQ33600", "t1702", "t1901", "t1405"];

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
        var scheduler = await Task.Run(() => new XingTrQuerySchedulerService(clock), token);
        for (var i = 0; i < 200; i++)
        {
            var code = i % 2 == 0 ? "t1101" : "o3105";
            var id = new object();
            var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Check(scheduler.Enqueue(code, id, () => { scheduler.Complete(code, id); sent.TrySetResult(); return 0; },
                cancellationToken: token, responseTimeout: Timeout.InfiniteTimeSpan), "shared budget admits requests");
            await sent.Task.WaitAsync(token);
            clock.Advance(TimeSpan.FromMilliseconds(1100));
        }
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(token);
        var waitingForLimit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unexpected = false;
        for (var i = 0; i < 16; i++)
            Check(scheduler.Enqueue("t1702", new object(), () => { unexpected = true; return -1; },
                cancellationToken: waiting.Token, priority: XingRequestPriority.Research,
                onStatusChanged: status => { if (status == "호출 한도 대기") waitingForLimit.TrySetResult(); }), "AI pending quota");
        await waitingForLimit.Task.WaitAsync(token);
        Check(!unexpected, "201st request remains queued across both markets");
        Check(!scheduler.Enqueue("t1901", new object(), () => 0, cancellationToken: waiting.Token,
            priority: XingRequestPriority.Research), "AI pending capacity is bounded");

        var orderSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new object();
        Check(scheduler.Enqueue("fixture-order", order, () =>
        {
            scheduler.Complete("fixture-order", order);
            orderSent.TrySetResult();
            return 0;
        }, cancellationToken: token, priority: XingRequestPriority.Order, responseTimeout: Timeout.InfiniteTimeSpan,
            onStatusChanged: status => { if (status == "대기열 등록") clock.Advance(TimeSpan.FromSeconds(380)); }), "order reserve permits admission");
        await orderSent.Task.WaitAsync(token);
        waiting.Cancel();
        Check(!unexpected, "next global permit at the window boundary was used by the higher-priority order");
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
        var now = DailyResearchMemory.KoreaDay(DateTimeOffset.UtcNow).ToString("yyyy-MM-dd");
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
            ["Symbol"] = "CUSZ26", ["ExchCd"] = "HKEX", ["LstngYr"] = "2026", ["LstngM"] = "12", ["CrncyCd"] = "USD"
        })).Task;
        Check(specification.Input["symbol"] == "CUSZ26" && Equals((await future.WaitAsync(token)).Rows.Single()["currency"], "USD"),
            "futures output matches the requested exchange and contract month");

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
            Check(Data(await Call(first, "search_broker_queries", new { query = "", market = "OFuture" }))[0]
                .GetProperty("queryId").GetString() == "future.contract_info", "broker search filters by market");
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
        try { await shortRead; throw new InvalidOperationException("expected timeout"); }
        catch (XingQueryException error) when (error.Code == "timeout") { }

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
    }

    private static async Task SummaryBalancesAsync(Dispatcher dispatcher, XingQueryExecutor executor, IXASessionService session,
        FakeBroker sender, CancellationToken token)
    {
        var proxy = (SessionProxy)session;
        using var login = await dispatcher.InvokeAsync(() => new AccountQuerySession(session)).Task;
        var service = new AccountBalanceService(executor, session, login, new OFutureBalanceService(executor, new LoggingService(), session));
        const string testPassword = "test1234";
        var stock = new AccountInfo { AccountNumber = proxy.Accounts[0], AccountDetailName = "종합매매" };
        var domestic = new AccountInfo { AccountNumber = proxy.Accounts[1], AccountDetailName = "선물옵션" };
        var overseas = new AccountInfo { AccountNumber = "5555555503", AccountDetailName = "해외선물" };
        proxy.Accounts = [.. proxy.Accounts, overseas.AccountNumber];
        await dispatcher.InvokeAsync(() =>
        {
            Check(login.Login("fixture", testPassword) && login.Password is null, "password becomes available after authentication only");
            proxy.CompleteLogin("9000");
            Check(login.Password is null, "failed login clears the pending password");
            Check(login.Login("fixture", testPassword), "second login accepted");
            proxy.Login();
            Check(login.Password == testPassword, "authenticated session retains its login password for read-only account TRs");
        }).Task;

        var stockResult = service.QueryAsync(stock, token);
        await ReplyAsync("CSPAQ12300", stock.AccountNumber, "Pwd", new() { ["Dps"] = "12345" });
        Check((await stockResult).Sections is [{ Currency: "KRW", Items: [{ Label: "예수금", Value: "12,345" }] }],
            "stock balance is mapped to its own account");

        var domesticResult = service.QueryAsync(domestic, token);
        await ReplyAsync("CFOBQ10500", domestic.AccountNumber, "Pwd", new() { ["Mgn"] = "5678" });
        Check((await domesticResult).Sections is [{ Currency: "KRW", Items: [{ Label: "증거금", Value: "5,678" }] }],
            "domestic futures margin is mapped from its own balance TR");

        var overseasResult = service.QueryAsync(overseas, token);
        var request = await sender.NextAsync(token);
        Check(request.Code == "CIDBQ03000" && request.Input["AcntNo"] == overseas.AccountNumber && request.Input["AcntPwd"] == testPassword,
            "overseas account uses the login password without another login");
        await dispatcher.InvokeAsync(() => request.Query.RespondRows("CIDBQ03000OutBlock2",
            new() { ["AcntNo"] = overseas.AccountNumber, ["CrcyObjCode"] = "USD", ["OvrsFutsDps"] = "125.00" },
            new() { ["AcntNo"] = overseas.AccountNumber, ["CrcyObjCode"] = "HKD", ["OvrsFutsDps"] = "250.00" })).Task;
        Check((await overseasResult).Sections.Select(row => row.Currency).SequenceEqual(["USD", "HKD"]), "all account currencies are kept");

        var start = new DateTime(2026, 11, 1);
        var end = new DateTime(2026, 11, 30);
        var period = service.QueryStockReturnAsync(stock, start, end, token);
        await ReplyAsync("FOCCQ33600", stock.AccountNumber, "Pwd", new() { ["InvstErnrat"] = "1.25", ["InvstPlAmt"] = "10" });
        Check(await period is { Rate: 1.25m, Profit: 10 }, "period return reuses the active password");
        var unsupported = await service.QueryAsync(new AccountInfo { AccountDetailName = "테스트 기타" }, token);
        Check(unsupported.Sections.Count == 0 && unsupported.Status.Length > 0 && !sender.TryTake(),
            "unmapped account type has its own status and sends no balance request");

        await dispatcher.InvokeAsync(proxy.Disconnect).Task;
        Check(login.Password is null && (await service.QueryAsync(overseas, token)).Sections.Count == 0 && !sender.TryTake(),
            "disconnect clears the password and blocks balance requests");
        await dispatcher.InvokeAsync(proxy.Login).Task;

        async Task ReplyAsync(string code, string account, string passwordField, Dictionary<string, string> output)
        {
            var sent = await sender.NextAsync(token);
            Check(sent.Code == code && sent.Input["AcntNo"] == account && sent.Input[passwordField] == testPassword,
                "request uses the current session's account number and login password");
            await dispatcher.InvokeAsync(() =>
            {
                sent.Query.Output[code + "OutBlock1"] = [new() { ["AcntNo"] = account }];
                sent.Query.Respond(code + "OutBlock2", output);
            }).Task;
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

    private static async Task AnalysisAsync(Dispatcher dispatcher, XingQueryExecutor executor, FakeBroker sender, CancellationToken token)
    {
        var directory = Directory.CreateTempSubdirectory("dumbtrader-xing-test-");
        try
        {
            var clock = TimeProvider.System;
            var store = new ResearchStore(Path.Combine(directory.FullName, "research.db"));
            var repo = new StrategyCandidateRepository(Path.Combine(directory.FullName, "codex"));
            const string model = "broker-research-fixture";
            repo.SaveOptions(new() { CliPath = Path.Combine(AppContext.BaseDirectory, "MarketRead.Tests.exe"), Model = model, TimeoutSeconds = 10 });
            var options = new ResearchOptions(Analyze: true, DailyAnalysisCalls: 4, Model: model, BrokerQueries: true);
            var now = clock.GetUtcNow();
            var input = new ResearchAnalysisInput([new(Instrument, "base", "1d", "ready", null, null, null, null, null, null)], [], null, null, 1);
            var request = new ResearchJobRequest("fixture/broker", "briefing", "Watchlist", now, now.AddMinutes(2), ResearchJson.Write(input));
            var job = store.Enqueue(request, now)!;
            var day = DailyResearchMemory.Start(DailyResearchMemory.KoreaDay(now));
            var lease = store.LeaseNext(now, TimeSpan.FromMinutes(1), day, options.DailyAnalysisCalls)!;
            var analysis = new ResearchAnalysis(store, repo, new CodexStrategyGenerator(repo), clock, new(executor, clock));
            var running = analysis.RunAsync(lease, options, token);
            var sending = sender.NextAsync(token);
            await Task.WhenAny(running, sending);
            Check(!running.IsCompleted, "model used search and detail before a broker call, state=" + store.Jobs().Single().State
                + ", error=" + store.Jobs().Single().Error);
            var send = await sending;
            Check(send.Code == "t1901" && send.Input["shcode"] == "069500", "model chose the candidate's ETF query");
            await dispatcher.InvokeAsync(() => send.Query.Respond("t1901OutBlock",
                new() { ["shcode"] = "069500", ["price"] = "32000", ["nav"] = "31912.5" })).Task;
            await running.WaitAsync(token);
            var decision = store.DecisionForJob(job.Id) ?? throw new InvalidOperationException("No brokerage evidence decision: " + store.Jobs().Single().Error);
            var id = ResearchJson.Read<ResearchAnalysisResult>(decision.Body).Judgments.Single().EvidenceIds.Single();
            Check(store.FindBrokerQueryEvidence(id)?.Result.Rows.Single()["nav"]?.ToString() == "31912.5", "stored evidence equals model's broker result");
            var tool = MarketTools.All.Single(item => item.Name == "get_evidence");
            var read = new ResearchReadService(store).Read(tool, JsonSerializer.SerializeToElement(new { evidenceId = id }));
            Check(ResearchJson.Write(read).Contains("t1901", StringComparison.Ordinal), "original broker evidence can be read by its ID");
            var memory = new DailyResearchMemory(store, Path.Combine(directory.FullName, "memory")).Synchronize(clock.GetUtcNow());
            Check(memory.Body.Contains(id, StringComparison.Ordinal), "daily handoff retains cited broker evidence IDs");
            var next = clock.GetUtcNow();
            store.Enqueue(request with { Cause = "fixture/other" }, next);
            Check(store.LeaseNext(next, TimeSpan.FromMinutes(1), day, options.DailyAnalysisCalls) is null, "all four model rounds use daily budget");
            var sufficient = store.Enqueue(request with { Cause = "fixture/sufficient", Subject = "fixture-sufficient-evidence", Priority = 30 }, next)!;
            var sufficientLease = store.LeaseNext(next, TimeSpan.FromMinutes(1), day, 8)!;
            Check(sufficientLease.Job.Id == sufficient.Id, "sufficient-evidence fixture leased");
            await analysis.RunAsync(sufficientLease, options with { DailyAnalysisCalls = 8 }, token);
            Check(store.DecisionForJob(sufficient.Id) is not null && !sender.TryTake(), "sufficient initial evidence skips broker sends");
            Check(store.AnalysisProgress(job.Id) == (1, 1, 4, 1), "job details report candidates, ready data, model rounds and broker sends");

            var retryAt = clock.GetUtcNow();
            var retryClock = new FixtureClock(retryAt);
            var retryOptions = options with { DailyAnalysisCalls = 12 };
            var stale = input with { Instruments = [input.Instruments[0] with { Quality = "stale" }] };
            var retryRequest = request with { Cause = "fixture/reply-retry", Subject = "fixture-reply-retry", Priority = 40,
                ExpiresAtUtc = retryAt.AddMinutes(2), InputJson = ResearchJson.Write(stale) };
            var retry = store.Enqueue(retryRequest, retryAt)!;
            var retryAnalysis = new ResearchAnalysis(store, repo, new CodexStrategyGenerator(repo), retryClock, new(executor, retryClock));
            var rejected = store.LeaseNext(retryAt, TimeSpan.FromMinutes(1), day, retryOptions.DailyAnalysisCalls)!;
            Check(rejected.Job.Id == retry.Id, "response retry fixture leased");
            await retryAnalysis.RunAsync(rejected, retryOptions, token);
            var waiting = store.FindJob(retry.Id)!;
            Check(waiting.State == "queued" && waiting.Error?.Contains("시세 자료가 준비되지 않았습니다", StringComparison.Ordinal) == true
                && store.DecisionForJob(retry.Id) is null, "invalid action produces a precise reason without committing a decision");
            retryClock.Now = retryAt.AddSeconds(21);
            var corrected = store.LeaseNext(retryClock.Now, TimeSpan.FromMinutes(1), day, retryOptions.DailyAnalysisCalls)!;
            Check(corrected.Job.Id == retry.Id && corrected.Job.Attempts == 2, "corrective attempt retains the same job identity");
            await retryAnalysis.RunAsync(corrected, retryOptions, token);
            var correction = store.DecisionForJob(retry.Id);
            Check(correction is not null && ResearchJson.Read<ResearchAnalysisResult>(correction.Body).Judgments.Single().Action == "defer"
                && store.AnalysisProgress(retry.Id) == (1, 0, 2, 0) && !sender.TryTake(),
                "retry feedback yields a valid deferral and retains the model budget");

            var manual = store.Enqueue(retryRequest with { Cause = "fixture/manual-retry", Subject = "fixture-manual-retry" }, retryClock.Now)!;
            var manualLease = store.LeaseNext(retryClock.Now, TimeSpan.FromMinutes(1), day, retryOptions.DailyAnalysisCalls)!;
            Check(manualLease.Job.Id == manual.Id && store.StartAttempt(manualLease, retryClock.Now, model, null, "fixture", "hash"),
                "manual retry fixture recorded a first attempt");
            store.Fail(manualLease, retryClock.Now, retryClock.Now, false, "실패");
            Check(!store.RetryAnalysis(manual.Id, retryClock.Now, 8, true)
                && !store.RetryAnalysis(manual.Id, retryRequest.ExpiresAtUtc, 12, true)
                && store.RetryAnalysis(manual.Id, retryClock.Now, 12, true)
                && !store.RetryAnalysis(manual.Id, retryClock.Now, 12, true),
                "manual retry honors daily limits and expiry and enqueues only once");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }

    internal static object ModelResponse(string prompt)
    {
        if (prompt.Contains("fixture-reply-retry", StringComparison.Ordinal))
        {
            var action = prompt.Contains("시세 자료가 준비되지 않았습니다", StringComparison.Ordinal) ? "defer" : "select";
            var result = new ResearchAnalysisResult("Retry fixture", "Data readiness check", [new(Instrument, action, [], [],
                "시세의 최신성을 확인했습니다.", "최신 시세 수신", ["최신 시세"], DateTimeOffset.UtcNow.AddMinutes(1), "다음 시세")], []);
            return new ResearchAnalysis.BrokerStep("finish", null, null, null, null, null, null, null, null, result);
        }
        if (prompt.Contains("fixture-sufficient-evidence", StringComparison.Ordinal))
        {
            var result = new ResearchAnalysisResult("Sufficient fixture", "No additional query needed", [new(Instrument, "defer", [], [],
                "기본 자료로 확인을 마쳤습니다.", "시세 정정", [], DateTimeOffset.UtcNow.AddMinutes(1), "다음 시세")], []);
            return new ResearchAnalysis.BrokerStep("finish", null, null, null, null, null, null, null, null, result);
        }
        if (prompt.Contains("\"action\":\"run_broker_query\"", StringComparison.Ordinal))
        {
            var id = Regex.Matches(prompt, "\"evidenceId\":\"([0-9a-f]{32})\"")[^1].Groups[1].Value;
            var result = new ResearchAnalysisResult("ETF fixture", "Price and NAV observed", [new(Instrument, "defer", [id], [],
                "현재가와 NAV를 확인했습니다.", "시세 정정", [], DateTimeOffset.UtcNow.AddMinutes(1), "다음 장중 시세")], []);
            return prompt.EndsWith("보류에 반영하라.", StringComparison.Ordinal) ? result
                : new ResearchAnalysis.BrokerStep("finish", null, null, null, null, null, null, null, null, result);
        }
        if (prompt.Contains("\"action\":\"describe_broker_query\"", StringComparison.Ordinal))
        {
            var version = Regex.Match(prompt, "\"catalogVersion\":\"([A-F0-9]+)\"").Groups[1].Value;
            return new ResearchAnalysis.BrokerStep("run_broker_query", null, "stock.etf_nav", version, Instrument, null, null, null,
                "ETF 가격과 NAV 차이를 확인합니다.", null);
        }
        if (prompt.Contains("\"action\":\"search_broker_queries\"", StringComparison.Ordinal))
            return new ResearchAnalysis.BrokerStep("describe_broker_query", null, "stock.etf_nav", null, null, null, null, null, null, null);
        return new ResearchAnalysis.BrokerStep("search_broker_queries", "ETF NAV", null, null, null, null, null, null, null, null);
    }

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException($"Xing TR check failed: {name}");
    }

    public class SessionProxy : DispatchProxy
    {
        private readonly Dictionary<string, Delegate?> _handlers = [];
        internal string[] Accounts { get; set; } = [];
        internal void Disconnect() => _handlers.GetValueOrDefault("Disconnect")?.DynamicInvoke();
        internal void Login() => CompleteLogin("0000");
        internal void CompleteLogin(string code) => _handlers.GetValueOrDefault("Login")?.DynamicInvoke(code, "");

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var name = targetMethod!.Name;
            if (name == "get_IsConnected") return true;
            if (name == "GetAccountListCount") return Accounts.Length;
            if (name == "GetAccountList") return Accounts[(int)args![0]!];
            if (name == "Login") return true;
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
        private readonly Dictionary<string, Delegate> _handlers = [];
        internal FakeBroker Broker { get; set; } = null!;
        internal bool IsNext { get; set; }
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
                case "LoadFromResFile": _code = System.IO.Path.GetFileNameWithoutExtension((string)args![0]!); return true;
                case "ClearBlockdata": _input.Clear(); return null;
                case "SetFieldData": _input[(string)args![1]!] = (string)args[3]!; return null;
                case "Request": Broker.Publish(new(_code, (bool)args![0]!, new(_input), this)); return 0;
                case "GetTRCountLimit": return 1;
                case "GetTRCountRequest":
                    if (!Broker.RateLimited.GetValueOrDefault(_code)) return 0;
                    Broker.RateChecked.TrySetResult();
                    return 1;
                case "GetTRCountPerSec" or "GetTRCountBaseSec": return -1;
                case "AddReceiveDataEventHandler": _handlers["Data"] = (Delegate)args![0]!; return null;
                case "AddReceiveMessageEventHandler": _handlers["Message"] = (Delegate)args![0]!; return null;
                case "RemoveReceiveDataEventHandler": _handlers.Remove("Data"); return null;
                case "RemoveReceiveMessageEventHandler": _handlers.Remove("Message"); return null;
                case "get_IsNext": return IsNext;
                case "get_ContinueKey": return "";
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
