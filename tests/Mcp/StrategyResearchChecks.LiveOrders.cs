using System.IO;
using System.Text.Json;
using DumbTrader.Mcp;
using DumbTrader.Models;
using DumbTrader.Services;

internal static partial class StrategyResearchChecks
{
    internal static async Task VerifyReviewedStockOrdersAsync(string folder, CancellationToken token)
    {
        var path = Path.Combine(folder, "order-fixture", "research.db");
        var store = new ResearchStore(path);
        var clock = new FixtureClock(new DateTimeOffset(2028, 1, 4, 2, 0, 0, TimeSpan.Zero));
        var broker = new RecordingOrderBroker(clock);
        var review = new LiveOrderReviewService(store, clock);
        var account = new ReviewedAccount("fixture-account", "fixture alias", "Stock");
        var limits = new LiveOrderLimits(3, 300, 600, .01m, "fixture-v1");
        var validation = Guid.NewGuid();
        var decision = Guid.NewGuid();
        var stale = Propose("000001");
        await Expected("APPROVAL_MISMATCH", () => review.ApproveAsync(broker, account, stale.Proposal.Id, stale.Hash + "0",
            "fixture", _ => true, token));
        Check(broker.Sent == 0, "changing the reviewed order body hash cannot cause a send");
        broker.Quote = 104;
        var repriced = await Approve(review, stale);
        Check(repriced.State == "withheld" && broker.Sent == 0, "large price movement requires a new review");

        broker.Quote = 100;
        clock.Now = clock.Now.AddSeconds(3);
        var protectedProposal = Propose("000001");
        broker.Position = 1;
        Check((await Approve(review, protectedProposal)).State == "withheld" && broker.Sent == 0,
            "holdings changed by a separate order invalidate the prior review");
        broker.Position = 0;
        clock.Now = clock.Now.AddSeconds(2);
        var exact = Propose("000001");
        Check(Propose("000001").Proposal.Id == exact.Proposal.Id, "the same review snapshot has one identity");
        broker.LoseReceipt = true;
        var pair = await Task.WhenAll(Approve(review, exact), Approve(review, exact));
        Check(pair.All(result => result.State == "unknown") && broker.Sent == 1, "unknown receipt and duplicate click send at most once");

        var restart = new LiveOrderReviewService(new ResearchStore(path), clock);
        broker.Session = "after-restart";
        broker.LoseReceipt = false;
        var other = Propose("000002");
        await Expected("RECONCILIATION_REQUIRED", () => Approve(restart, other));
        Check(broker.Sent == 1, "the durable unresolved order blocks the account after reconnect");

        var knownTime = exact.Proposal.CreatedAtUtc.AddSeconds(1);
        var execution = new LiveBrokerOrder(42, "000001", "BUY", 3, 100, 1, 2, 100, knownTime, "observed");
        broker.Orders = [execution];
        var unlinked = await restart.ReconcileAsync(broker, account, exact.Proposal.Id, "fixture", null, token);
        Check(unlinked.State == "unknown" && unlinked.BrokerNumber is null, "similar broker rows are not guessed as the submitted order");
        broker.Orders = [execution with { SubmittedAtUtc = knownTime.AddMinutes(-1) }];
        await Expected("ORDER_LINK_MISMATCH", () => restart.ReconcileAsync(broker, account, exact.Proposal.Id, "fixture", 42, token));
        broker.Orders = [execution];
        var partial = await restart.ReconcileAsync(broker, account, exact.Proposal.Id, "fixture", 42, token);
        Check(partial is { State: "partially_filled", BrokerNumber: 42, Filled: 1, Remaining: 2 },
            "explicitly matched broker order resumes the original ledger with actual quantities");
        await Expected("CANCEL_CHANGED", () => restart.CancelAsync(broker, account, exact.Proposal.Id, 3, "fixture", token));
        var cancel = await restart.CancelAsync(broker, account, exact.Proposal.Id, 2, "fixture", token);
        Check(cancel.State == "cancel_requested" && cancel.Remaining == 2 && broker.Cancellations == 1,
            "cancel request keeps broker remaining until reconciliation");
        await restart.CancelAsync(broker, account, exact.Proposal.Id, 2, "fixture", token);
        Check(broker.Cancellations == 1, "cancel confirmation cannot send twice during an unknown response");
        broker.Orders = [execution with { Remaining = 0 }];
        var closed = await restart.ReconcileAsync(broker, account, exact.Proposal.Id, "fixture", null, token);
        Check(closed is { State: "cancelled", Filled: 1, Remaining: 0 } && broker.Sent == 1,
            "reconciliation preserves the partial fill and closes only the cancelled quantity");
        var history = store.ReviewedOrderEvents(exact.Proposal.Id).Reverse().Select(item => item.State).ToArray();
        Check(history.SequenceEqual(new[] { "review", "submitting", "unknown", "partially_filled", "cancel_requested",
            "cancel_requested", "cancelled" }), "approval, ambiguous response and cancel reconciliation survive as an audit trail");

        var next = Propose("000004");
        clock.Now = clock.Now.AddMinutes(3);
        Check((await Approve(restart, next)).State == "expired" && broker.Sent == 1,
            "expired review cannot be dispatched");
        var guarded = Propose("000005");
        broker.RevokeBeforeDispatch = true;
        var withheld = await restart.ApproveAsync(broker, account, guarded.Proposal.Id, guarded.Hash, "fixture",
            _ => !broker.Revoked, token);
        Check(withheld.State == "withheld" && broker.Sent == 1, "queue-edge recheck observes revoked authority");
        VerifyFutureReviewRisk(review, clock);
        await VerifyExecutionReadAsync(store, folder, account, closed, clock, token);
        await VerifyFutureDemoReviewAsync(store, review, clock, token);
        Console.WriteLine("Reviewed stock order, stale approval, recovery and cancellation checks passed.");

        ReviewedOrder Propose(string code)
        {
            var target = new RunTarget($"Stock/KOSPI/{code}", new StrategyInstrument(code, "KRW", 1, 1, 0, "Stock"), "1d");
            return review.Propose(account, target, broker.Snapshot(), validation, new string('A', 64), decision,
                clock.Now.AddDays(-1), clock.Now.AddHours(1), "BUY", 3, 100, limits);
        }

        Task<ReviewedOrder> Approve(LiveOrderReviewService current, ReviewedOrder proposal) =>
            current.ApproveAsync(broker, account, proposal.Proposal.Id, proposal.Hash, "fixture", _ => true, token);

        static async Task Expected(string expected, Func<Task> operation)
        {
            try { await operation(); }
            catch (MarketReadException ex) when (ex.Code == expected) { return; }
            throw new InvalidOperationException($"Expected {expected}.");
        }
    }

    private static void VerifyFutureReviewRisk(LiveOrderReviewService review, FixtureClock clock)
    {
        var account = new ReviewedAccount("future fixture", "fixture future", "OFuture");
        var contract = new RunTarget("OFuture/CME/ESH28@2028-03",
            new StrategyInstrument("ESH28", "USD", .25, 12.5, 2_000), "10m");
        var now = clock.Now;
        var ready = new LiveBrokerSnapshot("offline-fixture", DailyResearchMemory.KoreaDay(now), now, true, true,
            10_000, 0, 0, 100, now, .25m, 2_000, [],
            Currency: "USD", ContractMultiplier: 50, MarginPerUnit: 2_000, MarginAtUtc: now, VenueClosesAtUtc: now.AddSeconds(30));
        var limits = new LiveOrderLimits(3, 20_000, 50_000, .01m, "future-fixture-v1");
        Failure("RISK_LIMIT", () => Submit(ready with { Currency = "KRW" }));
        Failure("RISK_LIMIT", () => Submit(ready with { MarginAtUtc = now.AddSeconds(-16) }));
        Failure("RISK_LIMIT", () => Submit(ready with { Cash = 3_999 }));
        Failure("RISK_LIMIT", () => Submit(ready with { Position = 1 }));
        Failure("RISK_LIMIT", () => Submit(ready with { TradingAllowed = false }));
        Failure("RISK_LIMIT", () => Submit(ready, 100.1m));
        var shortOrder = Submit(ready);
        Check(shortOrder.Proposal.MaximumExposure == 10_000 &&
            shortOrder.Proposal.ExpiresAtUtc == ready.VenueClosesAtUtc &&
            shortOrder.Proposal.Target.InstrumentId.EndsWith("@2028-03", StringComparison.Ordinal),
            "future preview uses contract notional, venue-close expiry and frozen month");
        Check(Submit(ready with { Position = 2, Cash = 0 }).Proposal.Quantity == 2,
            "a position reduction fits the existing holding even with no fresh opening capacity");

        ReviewedOrder Submit(LiveBrokerSnapshot snapshot, decimal price = 100) => review.Propose(account, contract,
            snapshot, Guid.NewGuid(), new string('B', 64), Guid.NewGuid(), now.AddMinutes(-1), now.AddMinutes(5),
            "SELL", 2, price, limits);
    }

    private static async Task VerifyExecutionReadAsync(ResearchStore store, string folder, ReviewedAccount account,
        ReviewedOrder closed, FixtureClock clock, CancellationToken token)
    {
        var grants = new ClientGrants(Path.Combine(folder, "execution-reader.dpapi"));
        var allowed = grants.Issue("execution reader", ReadScope.Execution, new(account.Key, account.Alias));
        var wrong = grants.Issue("other account", ReadScope.Execution, new(new string('E', 64), account.Alias));
        var reader = grants.Issue("research reader", ReadScope.Research);
        grants.SetEnabled(true);
        var market = new MarketReadService(new MarketReadContextFactory(Path.Combine(folder, "fixture.db")),
            new MarketReadState(clock), new ReadSnapshots(clock), clock);
        var pipe = $"DumbTrader.ReviewedOrderFixture.{Guid.NewGuid():N}";
        using var bridge = new MarketPipeBridge(grants, market, new LoggingService(), execution: new(store));
        bridge.Start(pipe);
        var request = new { intentId = closed.Proposal.Id.ToString("D"), accountAlias = account.Alias };
        Check((await Call(reader, request)).Error?.Code == "FORBIDDEN" &&
            (await Call(wrong, request)).Error?.Code == "NOT_FOUND" &&
            (await Call(allowed, request with { accountAlias = "wrong alias" })).Error?.Code == "NOT_FOUND",
            "only a matching execution grant receives the locally recorded status");
        var result = (await Call(allowed, request)).Data!.Value;
        Check(result.GetProperty("filled").GetInt64() == 1 && result.GetProperty("brokerReference").GetString() == "••••0042" &&
            !result.TryGetProperty("accountKey", out _), "execution reader only gets a masked broker reference");

        Task<BridgeReply> Call(ClientGrant grant, object args) => BridgeProtocol.SendAsync(
            new(Guid.NewGuid().ToString("N"), grant.Id, grant.Credential, "get_execution_status",
                JsonSerializer.SerializeToElement(args, BridgeProtocol.Json)), token, pipe);
    }

    private static async Task VerifyFutureDemoReviewAsync(ResearchStore store, LiveOrderReviewService service,
        FixtureClock clock, CancellationToken token)
    {
        Check(XingReviewSession.IsDemoServer("demo.ebestsec.co.kr") &&
            !XingReviewSession.IsDemoServer("hts.ebestsec.co.kr") &&
            !XingReviewSession.IsDemoServer("demo.ebestsec.co.kr.example") &&
            !XingReviewSession.IsDemoServer(null), "only the explicit Xing demo hostname authorizes reviewed broker traffic");
        var account = new ReviewedAccount("future-demo-fixture", "••••0001", "OFuture");
        var broker = new RecordingOrderBroker(clock, "OFuture");
        var target = new RunTarget("OFuture/CME/ESH28@2028-03",
            new StrategyInstrument("ESH28", "USD", .25, 12.5, 2_000), "10m");
        var at = clock.Now;
        var quote = new XingFutureReviewBroker.ContractQuote(target.InstrumentId, "USD", 100, .25m, 12.5m, 2_000,
            new DateOnly(2028, 3, 10), at.AddHours(-2), at.AddHours(1), at, at);
        var received = new MarketReadState.TradeObservation(at, at);
        Check(XingFutureReviewBroker.AllowsTrading(target, quote, received, at) &&
            !XingFutureReviewBroker.AllowsTrading(target, quote with { InstrumentId = "OFuture/CME/ESM28@2028-06" }, received, at) &&
            !XingFutureReviewBroker.AllowsTrading(target, quote with { Close = at }, received, at) &&
            !XingFutureReviewBroker.AllowsTrading(target, quote with { LastDay = new(2028, 1, 3) }, received, at) &&
            !XingFutureReviewBroker.AllowsTrading(target, quote with { LastTrade = at.AddHours(-1) }, received, at),
            "contract rollover, expiry, session close and mismatched exchange/Korea times block transmission");
        var bar = at.AddMinutes(-3);
        var draft = service.Propose(account, target, broker.Snapshot(), Guid.NewGuid(), new string('C', 64), Guid.NewGuid(),
            bar, at.AddMinutes(4), "BUY", 2, 100, new(2, 12_000, 25_000, .01m, "demo-fixture"));
        var contract = new OFutureContract { Symbol = "ESH28", ExchangeCode = "CME", CurrencyCode = "USD", MaturityYear = "2028",
            MaturityMonth = "03", ProductCode = "ES" };
        var request = XingFutureReviewBroker.CreateDemoRequest(account, draft.Proposal, contract, "fixture")!;
        var cancelRequest = XingFutureReviewBroker.CreateDemoRequest(account, draft.Proposal, contract, "fixture", original: 42)!;
        var amendRequest = XingFutureReviewBroker.CreateDemoRequest(account, draft.Proposal, contract, "fixture", 42, 99.75m)!;
        Check(request is { OrderTypeCode: "1", OrderPatternCode: "2", BuySellCode: "2", Quantity: 2, Price: 100,
                  MaturityYearMonth: "202803", ExchangeCode: "CME", CurrencyCode: "USD", Symbol: "ESH28" } &&
            cancelRequest is { OrderTypeCode: "3", OriginalOrderNumber: "0000000042" } &&
            amendRequest is { OrderTypeCode: "2", OriginalOrderNumber: "0000000042", Price: 99.75 } &&
            XingFutureReviewBroker.CreateDemoRequest(account, draft.Proposal, new OFutureContract
            {
                Symbol = "ESH28", ExchangeCode = "CME", CurrencyCode = "USD", MaturityYear = "2028", MaturityMonth = "06", ProductCode = "ES"
            }, "fixture") is null,
            "Xing demo payload preserves the reviewed limit and exact contract month");

        var sent = await service.ApproveAsync(broker, account, draft.Proposal.Id, draft.Hash, "fixture", _ => true, token);
        Check(sent is { State: "accepted", BrokerNumber: 42, Filled: 0, Remaining: 2 } && broker.Sent == 1,
            "test-broker acceptance number leaves position unchanged");
        broker.Orders = [new(42, "ESH28", "BUY", 2, 100, 0, 2, null, at, "observed")];
        var edit = service.PreparePriceChange(sent, broker.Session, 99.75m);
        try
        {
            await service.ApprovePriceChangeAsync(broker, account, edit with { Hash = "invalid" }, "fixture", _ => true, token);
            throw new InvalidOperationException("Expected exact price-change approval.");
        }
        catch (MarketReadException error) when (error.Code == "AMEND_CHANGED") { }
        Check(broker.Amendments == 0, "a changed approval cannot amend the order");
        var pending = await service.ApprovePriceChangeAsync(broker, account, edit, "fixture", _ => true, token);
        Check(pending.State == "amend_requested" && pending.EffectiveLimitPrice == 100 && broker.Amendments == 1,
            "acknowledgement does not change the recorded price until matching broker history arrives");
        var successor = new LiveBrokerOrder(57, "ESH28", "BUY", 2, 99.75m, 0, 2, null, at, "observed", 42);
        broker.Orders = [broker.Orders[0], successor];
        Check((await service.ReconcileAsync(broker, account, draft.Proposal.Id, "fixture", null, token)).State == "amend_requested",
            "old order still open blocks the replacement");
        broker.Session = "fixture-reconnect";
        broker.Orders = [broker.Orders[0] with { Remaining = 0, State = "cancelled" }, successor];
        var reconciled = await new LiveOrderReviewService(store, clock).ReconcileAsync(broker, account, draft.Proposal.Id, "fixture", null, token);
        Check(reconciled is { BrokerNumber: 57, State: "accepted", EffectiveLimitPrice: 99.75m } && broker.Sent == 1 &&
            store.ReviewedOrderEvents(draft.Proposal.Id).Any(item => item.PriceChange?.Hash == edit.Hash),
            "on reconnect, corresponding original and amended orders determine the price with no new send");
        Check((await service.CancelAsync(broker, account, draft.Proposal.Id, 2, "fixture", token)).State == "cancel_requested" &&
            broker.Cancellations == 1, "cancellation is matched against the latest reconciled order number and limit");
        Console.WriteLine("Demo-only futures guards, request fields and price-change recovery passed.");
    }

    private sealed class RecordingOrderBroker(FixtureClock clock, string market = "Stock") : IReviewedOrderBroker
    {
        public string Market => market;
        public string? Session { get; set; } = "fixture-session";
        internal int Sent { get; private set; }
        internal int Cancellations { get; private set; }
        internal int Amendments { get; private set; }
        internal decimal Quote { get; set; } = 100;
        internal long Position { get; set; }
        internal bool LoseReceipt { get; set; }
        internal bool RevokeBeforeDispatch { get; set; }
        internal bool Revoked { get; private set; }
        internal LiveBrokerOrder[] Orders { get; set; } = [];

        internal LiveBrokerSnapshot Snapshot() => Market == "Stock"
            ? new(Session!, DailyResearchMemory.KoreaDay(clock.Now), clock.Now, true, true, 1_000, Position, Position, Quote,
                clock.Now, 1, 0, Orders)
            : new(Session!, DailyResearchMemory.KoreaDay(clock.Now), clock.Now, true, true, 10_000, Position, 0, Quote,
                clock.Now, .25m, 2_000, Orders, Currency: "USD", ContractMultiplier: 50, MarginPerUnit: 2_000, MarginAtUtc: clock.Now);

        public Task<LiveBrokerSnapshot> ReadAsync(ReviewedAccount account, RunTarget target, string password, CancellationToken token)
            => Task.FromResult(Snapshot());

        public Task<LiveBrokerReceipt> SendAsync(ReviewedAccount account, LiveOrderProposal order, string password,
            Func<bool> stillValid, CancellationToken token)
        {
            if (RevokeBeforeDispatch) Revoked = true;
            if (!stillValid()) return Task.FromResult(new LiveBrokerReceipt(false, null));
            Sent++;
            return Task.FromResult(new LiveBrokerReceipt(true, LoseReceipt ? null : 42));
        }

        public Task<LiveBrokerReceipt> CancelAsync(ReviewedAccount account, LiveOrderProposal order, long brokerNumber,
            long remaining, string password, Func<bool> stillValid, CancellationToken token)
        {
            if (!stillValid()) return Task.FromResult(new LiveBrokerReceipt(false, null));
            Cancellations++;
            return Task.FromResult(new LiveBrokerReceipt(true, 43));
        }

        public Task<LiveBrokerReceipt> AmendLimitAsync(ReviewedAccount account, LiveOrderProposal order, ReviewedPriceChange change,
            string password, Func<bool> stillValid, CancellationToken token)
        {
            if (!stillValid()) return Task.FromResult(new LiveBrokerReceipt(false, null));
            Amendments++;
            return Task.FromResult(new LiveBrokerReceipt(true, 57));
        }
    }
}
