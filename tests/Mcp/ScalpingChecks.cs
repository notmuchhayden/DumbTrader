using DumbTrader.Services;
using DumbTrader.ViewModels;
using DumbTrader.Models;
using System.IO;
using System.Text.Json;

internal static class ScalpingChecks
{
    private static void Check(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException(reason);
    }
    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now = new(2026,12,15,1,10,0,TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
        public override long GetTimestamp() => Now.UtcTicks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    }
    private static readonly SupervisorAccount Account = new("0000","test","Stock") { Key = "test" };
    private static readonly SupervisorInstrument Stock = new("Stock/KOSPI/123456","Stock","123456","fixture","KOSPI",null);
    private static readonly TradingProfile Scalp = new("균형형","Scalp",Guid.Empty);
    private static readonly ScalpingPolicy Policy = ScalpingPolicy.Observation;

    private sealed class Simulation(Clock clock, SupervisorCatalog catalog) : ISupervisorBroker, IRealtimeSimulation, ISupervisorAnalyst
    {
        public long? Epoch { get; set; } = 1;
        internal int Sent, Reads, Quotes, Rechecks;
        internal bool RevealOnCancel;
        internal long Executed;
        internal bool ExpireOnPreflight, Holding, Pending, VerifiedBalance;
        internal string StrategyId = RealtimeStrategies.Id;
        internal int Cancelled;
        internal string? ExitTag;
        internal long HeldUnits = 3;
        internal Action? WhilePlanning;
        internal SupervisorInstrument[] Instruments = [Stock];
        public TradingWindow WindowFor(SupervisorInstrument item, DateTimeOffset now) =>
            new("session",now.AddHours(-1),now.AddMinutes(30),now.AddMinutes(40),now.AddMinutes(45));
        public Task<SupervisorAccount[]> ListAccountsAsync(CancellationToken token) => Task.FromResult(new[] { Account });
        public Task<SupervisorAccountState> ReadAccountAsync(SupervisorAccount account, CancellationToken token)
        {
            if (Interlocked.Increment(ref Reads) > 1 && ExpireOnPreflight) clock.Now += TimeSpan.FromSeconds(4);
            return Task.FromResult(new SupervisorAccountState(Account,1,clock.Now,
                Holding ? new Dictionary<string,SupervisorPosition> { [Stock.Symbol]=new(Stock.Symbol,HeldUnits,0,Math.Min(2,HeldUnits),1001) } :
                    new Dictionary<string,SupervisorPosition>(),
                Pending ? [new(Stock.Symbol,"123",SupervisorOrderSide.Buy,5,1001,2,clock.Now) { Executed=Executed }] : []) {
                    TradeDay = DateOnly.FromDateTime(clock.Now.ToOffset(TimeSpan.FromHours(9)).Date),
                    StockOrdersVerified = VerifiedBalance, StockEquity = VerifiedBalance ? 1000000m : null,
                    Funds = new Dictionary<string,decimal> {["KRW"]=1000000} });
        }
        public Task<SupervisorAccountState> RecheckEntryAsync(SupervisorAccountState recent,CancellationToken token)
        {
            Rechecks++;
            return Task.FromResult(recent);
        }
        public Task<SupervisorUniverse> ReadUniverseAsync(IReadOnlySet<string> markets, CancellationToken token) => Task.FromResult(new SupervisorUniverse(
            Instruments.ToDictionary(i => i.Id),Instruments.Select(i => new SupervisorCandidate(i,1000,1,1000000)).ToArray(),"test"));
        public Task<SupervisorQuote> ReadQuoteAsync(SupervisorInstrument instrument,int interval,CancellationToken token)
        {
            Interlocked.Increment(ref Quotes);
            return Task.FromResult(new SupervisorQuote(Stock,clock.Now,1001,1,"KRW",700,1300,[])
                { Tradable = true, BestBid = 1000, BestAsk = 1001, BookObservedAt = clock.Now });
        }
        public Task<SupervisorDispatch> SubmitAsync(SupervisorAccountState state,SupervisorQuote quote,SupervisorScriptOrder order,
            Func<bool> current,CancellationToken token)
        {
            Check(current() && order.Quantity > 0 && (Holding
                ? order.Side==SupervisorOrderSide.Sell && order.Quantity==2 && order.LimitPrice==1000 && !Pending
                : order.Side==SupervisorOrderSide.Buy && order.LimitPrice==1001 && order.Quantity<=5),"invalid dispatch or depth exceeded");
            if (Holding) ExitTag=order.Tag;
            Interlocked.Increment(ref Sent);
            return Task.FromResult(new SupervisorDispatch(true,Holding ? "456" : "123"));
        }
        public Task<SupervisorCancel> CancelAsync(SupervisorAccountState account,SupervisorInstrument item,SupervisorBrokerOrder order,
            Func<bool> current,CancellationToken token)
        {
            Check(current() && Pending && order.Remaining==2 && Sent==0,"cancel first");
            Pending=false;
            if (RevealOnCancel) Holding=true;
            Interlocked.Increment(ref Cancelled);
            return Task.FromResult(new SupervisorCancel(true));
        }
        public Task<SupervisorPlan[]> PlanAsync(SupervisorAccountState state, SupervisorUniverse universe, CancellationToken token)
        {
            var rule = catalog.LoadRealtimeRule(StrategyId);
            WhilePlanning?.Invoke();
            var plan = new SupervisorPlan(Account.Key,new(Stock.Id,"buy",StrategyId,"test",[]),
                clock.Now,clock.Now.AddMinutes(5),[]) { Profile = Scalp, RealtimeSource = rule.Source, PolicyHash = catalog.PolicyHash(RealtimeStrategies.Find(StrategyId)!,Scalp,rule.Source) };
            return Task.FromResult(Instruments.Select(i => plan with
                { Selection = plan.Selection with { InstrumentId = i.Id } }).ToArray());
        }
    }

    // Deliberately not IRealtimeSimulation. Exercise the same session, quote and account
    // checks as the Xing adapter, without connecting to a broker or constructing COM.
    private sealed class PaperBroker(Clock clock, SupervisorCatalog catalog, bool future, bool live, bool revoke)
        : ISupervisorBroker, ISupervisorAnalyst
    {
        internal readonly SupervisorInstrument Item = future
            ? new("OFuture/CME/TESTH27@2027-03","OFuture","TESTH27","fixture","CME","2027-03")
                { MasterTick=1,TickValue=1,Margin=1000,Currency="USD" } : Stock;
        internal SupervisorAccount Selected => new("0000","fixture",Item.Market)
        {
            Key=RoslynScriptRunner.ComputeHash($"{Host}/{Item.Market}/0000")
        };
        private string Host => live ? "hts.ebestsec.co.kr" : "demo.ebestsec.co.kr";
        internal TradingProfile Profile = Scalp;
        internal Func<Task>? OnPreflight;
        internal Action? BeforeDispatch;
        internal Action<ExecutionNotice>? Notify;
        internal int Sent, Quotes, Checks, Rechecks;
        internal bool RecoverShort, MissingProof, Closed;
        internal int DetailReads;
        public Task<SupervisorBrokerOrder[]> ReadPastOrdersAsync(SupervisorAccountState state,DateOnly day,CancellationToken token) =>
            Task.FromResult<SupervisorBrokerOrder[]>([new("OTHER","52",SupervisorOrderSide.Buy,1,999,0,null)
                { ConfirmedDay=day,Cancelled=1 }]);
        public async Task<FutureExecution[]> ReadFutureExecutionsAsync(SupervisorAccountState snapshot,DateOnly start,DateOnly day,CancellationToken token)
        {
            Interlocked.Increment(ref DetailReads);
            if (RecoverShort && !MissingProof) await Task.Delay(4200,token); // exceed the old shared 4 s deadline
            return MissingProof ? [] :
                [new(day,"42","11",Item.Symbol,SupervisorOrderSide.Sell,2,998,1,999),
                 new(day,"42","12",Item.Symbol,SupervisorOrderSide.Sell,2,998,1,1001)];
        }
        internal long Held;
        public long? Epoch { get; private set; } = 1;
        internal int EligibilityChecks;
        public bool CanSubmitScalp(SupervisorAccount account,long epoch)
        {
            Interlocked.Increment(ref EligibilityChecks);
            return XingSupervisorBroker.IsDemoAccount(Host,live ? "live" : "demo",Epoch,account,epoch);
        }
        internal bool BothMarkets { get; init; }
        public Task<SupervisorAccount[]> ListAccountsAsync(CancellationToken token) =>
            Task.FromResult<SupervisorAccount[]>(BothMarkets
                ? [Selected, new("1111","fixture futures","OFuture") { Key="future-fixture" }] : [Selected]);
        public Task<SupervisorUniverse> ReadUniverseAsync(IReadOnlySet<string> markets, CancellationToken token) =>
            Task.FromResult(new SupervisorUniverse(new Dictionary<string,SupervisorInstrument>{{Item.Id,Item}},
                [new(Item,1000,1,1000000)],"demo"));
        public async Task<SupervisorAccountState> ReadAccountAsync(SupervisorAccount account,CancellationToken token)
        {
            if (Interlocked.Exchange(ref OnPreflight,null) is { } refresh) await refresh();
            var positions = new Dictionary<string,SupervisorPosition>();
            var quantity = Interlocked.Read(ref Held);
            if (quantity>0) positions[Item.Symbol]=new(Item.Symbol,quantity,0,quantity,1001);
            if (RecoverShort) positions[Item.Symbol]=new(Item.Symbol,0,2,0,1000);
            return new SupervisorAccountState(account,Epoch!.Value,clock.Now,positions,[])
            {
                TradeDay = new(2026,12,15),
                StockOrdersVerified = !future, StockEquity = future ? null : 100000m,
                Funds = new Dictionary<string,decimal>{{future ? "USD" : "KRW",100000}}
            };
        }
        public async Task<SupervisorAccountState> RecheckEntryAsync(SupervisorAccountState recent,CancellationToken token)
        {
            Interlocked.Increment(ref Rechecks);
            if (Interlocked.Exchange(ref OnPreflight,null) is { } refresh) await refresh();
            return recent;
        }
        public Task<SupervisorQuote> ReadQuoteAsync(SupervisorInstrument item,int interval,CancellationToken token) =>
            throw new Exception("Scalp requested bar history");
        public Task<SupervisorQuote> ReadScalpQuoteAsync(SupervisorInstrument item,long epoch,CancellationToken token)
        {
            Interlocked.Increment(ref Quotes);
            return Task.FromResult(new SupervisorQuote(Item,clock.Now,1001,1,future ? "USD" : "KRW",700,1300,[])
            {
                Tradable=!Closed,SessionOpen=clock.Now.AddHours(-1),SessionClose=clock.Now.AddHours(3),
                EntryMargin=1000,TickValue=1,FinalTradeDay=new(2027,3,10),
                BestBid=future&&!RecoverShort?0:1000,BestAsk=future&&!RecoverShort?0:1001,BookObservedAt=future&&!RecoverShort?null:clock.Now
            });
        }
        public Task<SupervisorPlan[]> PlanAsync(SupervisorAccountState state,SupervisorUniverse universe,CancellationToken token)
        {
            if (!universe.Instruments.ContainsKey(Item.Id)) return Task.FromResult<SupervisorPlan[]>([]);
            var rule = catalog.LoadRealtimeRule();
            return Task.FromResult(new[]{new SupervisorPlan(Selected.Key,new(Item.Id,"buy",RealtimeStrategies.Id,"test",[]),
                clock.Now,clock.Now.AddMinutes(5),[]) { Profile=Profile,RealtimeSource=rule.Source,
                    PolicyHash=catalog.PolicyHash(RealtimeStrategies.Breakout,Profile,rule.Source) }});
        }
        public Task<SupervisorDispatch> SubmitAsync(SupervisorAccountState state,SupervisorQuote quote,SupervisorScriptOrder order,
            Func<bool> current,CancellationToken token)
        {
            Check(current() && !live && order.Quantity>0 && order.LimitPrice==1001,"invalid demo entry");
            if (RecoverShort)
            {
                Check(order.Side == SupervisorOrderSide.Buy && order.Quantity == 2 && order.Tag == "holding-deadline",
                    "only an exact cover of the confirmed short is permitted");
                Interlocked.Increment(ref Sent);
                return Task.FromResult(new SupervisorDispatch(true,"43"));
            }
            Interlocked.Increment(ref Checks);
            if (BeforeDispatch is { } register)
            {
                register();
                Check(!current(), "queued order after manual registration");
                return Task.FromResult(new SupervisorDispatch(false, null));
            }
            if (revoke)
            {
                Epoch=2;
                Check(!current(),"queued order after login change");
                return Task.FromResult(new SupervisorDispatch(false,null));
            }
            Interlocked.Increment(ref Sent);
            Interlocked.Exchange(ref Held,order.Quantity);
            var fill = new ExecutionNotice(Item.Market,Selected.Number,Item.Symbol,"20261215",future?"TC3":"SC1",
                "000123","","000007",order.Quantity,1001,"2",false,clock.Now);
            Notify!(fill);
            Notify!(fill);
            return Task.FromResult(new SupervisorDispatch(true,"123"));
        }
    }

    internal static ISupervisorBroker MonitoringBroker(SupervisorCatalog catalog) =>
        new PaperBroker(new Clock(),catalog,false,false,false) { BothMarkets=true };

    private static void VerifyJournal(string folder)
    {
        var path = Path.Combine(folder,"journal.db");
        var db = new SupervisorStore(path);
        var now = new Clock().Now;
        var signal = new ScalpSignal("short",Account.Key,"OFuture","contract","contract",RealtimeStrategies.PullbackId,
            now,-1,100,100,100.25m,"USD",0.25m,12.5m,"접수");
        var account = Account with { Market="OFuture" };
        db.SaveSignalCheck(new(Guid.NewGuid(),1,now,now,now,"접수"),signal);
        var entry = db.ReserveSignal(new(account.Key,"contract",0,now,new(SupervisorOrderSide.Sell,3,100),"123","accepted")
            { SignalId=signal.Id, ScalpTradeId=signal.Id, Opening=true, QuantityBeforeScalpOrder=0 })!;
        var fill = new ExecutionNotice("OFuture","0000","contract","20261215","TC3","123","","1",1,100,"1",false,now);
        Check(db.ApplyNotice(entry,fill) && db.ApplyNotice(entry,fill with { Execution="2",Price=100.75m,Quantity=2 }),
            "average entry fills");
        var flat = new SupervisorPosition("contract",0,0,0,0);
        var shortThree = flat with { ShortQuantity=3 };
        var opened = db.LastOrder(account.Key,"contract")!;
        Check(SupervisorOrderRules.AwaitingScalpBalance(opened,flat) &&
            !SupervisorOrderRules.AwaitingScalpBalance(opened,shortThree),"preserve stop while entry balance lags");
        var exit = new SupervisorSubmission(account.Key,"contract",entry.Bar+1,now.AddMinutes(1),
            new(SupervisorOrderSide.Buy,3,101){Tag="hard-stop-loss"},"456","accepted"){ScalpTradeId=signal.Id, QuantityBeforeScalpOrder=3};
        var partial = fill with { Number="456",Execution="3",Side="2",Price=101,At=exit.At };
        Check(db.Reserve(exit) && db.ApplyNotice(exit,partial) && !db.ApplyNotice(exit,partial),"exit fill deduplication");
        var reduced = db.LastOrder(account.Key,"contract")!;
        Check(SupervisorOrderRules.AwaitingScalpBalance(reduced,shortThree) &&
            !SupervisorOrderRules.AwaitingScalpBalance(reduced,shortThree with { ShortQuantity=2 }),"partial exit balance");
        ScalpMonitorRow Read() => new(new SupervisorStore(path).ReadScalps([account]).Single());
        Check(Read() is { Realized:-25,Closed:false,Reason:"손절가 도달" } &&
            Read().Strategy==RealtimeStrategies.Pullback.Label && db.ReadScalps([account with { Key="other" }]).Length==0,
            "partial realized short loss, tick value, account isolation and restart");
        Check(db.ApplyNotice(exit,partial with { Execution="4",Quantity=2,Price=100 }) &&
            Read() is { Realized:25,Closed:true } && Read().Details.Contains("#456"), "full exit P&L");
        var closed = new SupervisorStore(path).LastOrder(account.Key,"contract")!;
        Check(SupervisorOrderRules.AwaitingScalpBalance(closed,shortThree) &&
            !SupervisorOrderRules.AwaitingScalpBalance(closed,flat) &&
            !SupervisorOrderRules.AwaitingScalpBalance(closed with { BalanceConfirmedFills=3 },shortThree),
            "block duplicate exit until flat account confirmed");
        var trade = db.ReadScalps([account]).Single();
        Check(new ScalpMonitorRow(trade with { Signal=signal with { TickValue=0 } }).Realized==null,"missing tick data");
        Check(new ScalpMonitorRow(trade with { Signal=signal with { Market="Stock",Direction=1,Currency="KRW" } }).Realized==-0.5m,
            "long stock realized loss");
        var rejectionStore = new SupervisorStore(Path.Combine(folder, "reject.db"));
        rejectionStore.SaveSignalCheck(new(Guid.NewGuid(),1,now,now,now,"접수"),signal);
        var refused = rejectionStore.ReserveSignal(entry)!;
        const string reason = "TC2 거부 1001 · 주문 조건 확인";
        Check(rejectionStore.ApplyNotice(refused,fill with { Code="TC2", Rejected=true, Execution="",
            Quantity=0, Price=0, RejectionReason=reason }), "accept matched TC2 rejection");
        var refusedRow = new ScalpMonitorRow(new SupervisorStore(Path.Combine(folder, "reject.db")).ReadScalps([account]).Single());
        Check(refusedRow is { Category:"증권사 거부", Reason:reason } && refusedRow.Details.Contains(reason),
            "persist TC2 rejection reason across restart");
        const string localIssue = "CIDBT00100 · 계약코드 누락";
        var local = new ScalpMonitorRow(new(signal, [entry with { BrokerNumber=null, State="unsent", LastOrderIssue=localIssue }]));
        Check(local.Unsent && local.Reason == localIssue && local.Details.Contains(localIssue),
            "distinguish validation failure from broker rejection");
        var stockSignal = signal with { Id="stock-entry", Instrument=Stock.Id, Market="Stock", Currency="KRW", Direction=1 };
        var journal = new SupervisorStore(Path.Combine(folder,"stock-amounts.db"));
        journal.SaveSignalCheck(new(Guid.NewGuid(),1,now,now,now,"접수"),stockSignal);
        var buy = new SupervisorSubmission(Account.Key,Stock.Id,1,now,new(SupervisorOrderSide.Buy,3,110),"321","reconciled")
        {
            TradingDay="20261215", ScalpTradeId=stockSignal.Id, Opening=true, ReportedFilled=3,
            Filled=1, ScalpFills=[new(now,100,1,"321","1")]
        };
        var sell = buy with { Opening=false, Bar=2, BrokerNumber="322", Order=new(SupervisorOrderSide.Sell,3,108),
            Filled=3, ScalpFills=[new(now,108,3,"322","2")] };
        Check(journal.Reserve(buy) && journal.Reserve(sell),"stock orders persisted");
        ScalpMonitorRow Summary() => new(journal.ReadScalps([Account]).Single());
        Check(Summary() is { Closed:true,Realized:null } && Summary().Details.Contains("금액 미확인"),
            "cumulative fill fixes closed quantity but no guessed execution price");
        var single = new SupervisorBrokerOrder(Stock.Symbol,"321",SupervisorOrderSide.Buy,3,110,0,now) { Executed=3 };
        SupervisorBrokerOrder[] multiple = [single,single with { Number="323" }];
        XingSupervisorBroker.AttachExecutionAmounts(multiple,6,610,0);
        Check(multiple.All(r=>r.ExecutionAmount==null),"cannot allocate account total to two buys");
        SupervisorBrokerOrder[] rows = [single];
        XingSupervisorBroker.AttachExecutionAmounts(rows,4,310,0);
        Check(rows[0].ExecutionAmount==null,"reject incomplete page totals");
        XingSupervisorBroker.AttachExecutionAmounts(rows,3,310,0);
        var state = new SupervisorAccountState(Account,1,now,new Dictionary<string,SupervisorPosition>(),rows)
            { TradeDay=new DateOnly(2026,12,15) };
        journal.SaveScalpAmounts(state with { TradeDay=state.TradeDay.AddDays(1) });
        Check(Summary().Realized==null,"never match the same number on another date");
        journal.SaveScalpAmounts(state);
        journal.SaveScalpAmounts(state);
        Check(Summary() is { Closed:true, Realized:14 } && journal.ReadScalps([Account]).Single().Orders[0].Filled==1,
            "recover exact cost without creating executions or double counting");
        Check(new ScalpMonitorRow(new(stockSignal with { Outcome="AI 배정 방향과 신호 불일치" },[]))
            is { Candidate:false,Unsent:false } &&
            new ScalpMonitorRow(new(stockSignal,[buy with { State="rejected" }]))
            is { Category:"증권사 거부",Unsent:false,Sent:false },"classify decision and rejection separately");
        Console.WriteLine("Scalp journal: account isolation, restart, partial exits, fill prices, stock and futures P&L passed.");
    }

    private static async Task VerifyPaperOrders(string folder,SupervisorCatalog catalog)
    {
        var clock = new Clock();
        foreach (var missing in new[] { true, false })
        {
            var broker = new PaperBroker(clock,catalog,true,false,false) { RecoverShort = true, MissingProof = missing };
            var db = new SupervisorStore(Path.Combine(folder,$"missing-executions-{missing}.db"));
            var account = broker.Selected;
            var item = broker.Item;
            var first = clock.Now.AddHours(-10);
            var rule = catalog.LoadRealtimeRule();
            db.SaveCodexSettings(new(null,null){FutureHorizon="Scalp",FutureStyle=Scalp.Style});
            db.Assign(new(account.Key,item.Id,RealtimeStrategies.Id,rule.Source,rule.Hash,first)
            {
                Profile=Scalp, FirstFill=first, ExitBy=first+Policy.MaxHold, ScalpTradeId="old",
                PolicyHash=catalog.PolicyHash(RealtimeStrategies.Breakout,Scalp,rule.Source)
            });
            Check(db.Reserve(new(account.Key,item.Id,first.UtcTicks,first,new(SupervisorOrderSide.Sell,2,998),"42","accepted")
            {
                Opening=true, SignalId="old", ScalpTradeId="old", TradingDay="20261215", QuantityBeforeScalpOrder=0
            }),"seed unresolved future entry");
            const string other = "OFuture/CME/OTHER@2027-03";
            Check(db.Reserve(new(account.Key,other,1,first.AddDays(-1),new(SupervisorOrderSide.Buy,1,999),"52","accepted")
                { Opening=true,TradingDay="20261214",QuantityBeforeScalpOrder=0 }),"seed cancelled prior-day entry");
            await using var supervisor = new MarketSupervisor(broker,broker,db,catalog,clock,new LoggingService());
            supervisor.Configure([account],true);
            supervisor.Start();
            string Debug() => $"missing={missing}, sent={broker.Sent}, details={broker.DetailReads}, {supervisor.Message} " +
                string.Join(",",supervisor.GetStatus().Select(s=>s.State));
            await Until(()=> db.LastOrder(account.Key,other)?.State=="cancelled" && broker.DetailReads>0 &&
                (missing ? supervisor.GetStatus().Any(s=>s.State.StartsWith("보호 청산 보류")) :
                db.LastOrder(account.Key,item.Id)?.BrokerNumber=="43"), Debug);
            Check(broker.DetailReads == 1 && broker.Sent == (missing ? 0 : 1), Debug());
        }
        Console.WriteLine("Restart with an unrecorded short: no proof blocks dispatch, verified fills permit one cover.");
        foreach (var mode in new[]{"reconcile","stock","future","live","disconnect","manual","delayed","stale","watchStock","watchFuture","recover","noRecovery"})
        {
            var slow = mode is "delayed" or "stale";
            var future=mode is "future" or "watchFuture" or "reconcile" || slow;
            var broker = new PaperBroker(clock,catalog,future,mode=="live",mode=="disconnect");
            var account = broker.Selected;
            var db = new SupervisorStore(Path.Combine(folder,"paper-"+mode+".db"));
            var disturbance = mode is "recover" or "noRecovery";
            if (slow || disturbance) broker.Profile = Scalp with { Style="공격적" };
            db.SaveCodexSettings(new(null,null){StockHorizon="Scalp",FutureHorizon="Scalp",
                StockStyle=broker.Profile.Style, FutureStyle=broker.Profile.Style});
            var market = new MarketReadState(clock);
            await using var supervisor = new MarketSupervisor(broker,broker,db,catalog,clock,new LoggingService(),market);
            if (mode == "watchStock") broker.BeforeDispatch = () => market.SetStockWatchlist([broker.Item.Symbol]);
            if (mode == "watchFuture") broker.BeforeDispatch = () => market.SetFutureWatchlist([broker.Item.Symbol]);
            broker.Notify=supervisor.EnqueueNotice;
            supervisor.Configure([account],mode!="manual");
            const string prior = "OFuture/CME/PRIOR@2027-03";
            if (mode=="reconcile")
            {
                broker.Closed = true;
                Check(db.Reserve(new(account.Key,prior,1,clock.Now.AddDays(-1),new(SupervisorOrderSide.Buy,1,999),"77","accepted")
                    { Opening=true,TradingDay="20261214",QuantityBeforeScalpOrder=0 }),"unresolved order on another contract");
            }
            supervisor.Start();
            string Debug() => mode+" "+supervisor.Message+" "+supervisor.RealtimeDiagnostics+" "+
                string.Join(",",supervisor.GetStatus().Select(s=>s.State))+" "+string.Join(",",db.ReadSignalChecks().Select(s=>s.Outcome));
            if (mode=="reconcile")
            {
                await Until(()=>supervisor.GetStatus(broker.Item.Id).Any(s=>s.ScalpMonitoring && s.State.Contains("주문 대사 대기")),Debug);
                Check(broker.Quotes==0,Debug());
                db.RecordOrder(db.LastOrder(account.Key,prior)! with { State="cancelled" });
                supervisor.UpdateRiskSettings(supervisor.RiskSettings);
                await Until(()=>broker.Quotes==1 && supervisor.GetStatus().Any(s=>s.State.StartsWith("단타")),Debug);
                broker.Closed=false;
                clock.Now+=TimeSpan.FromSeconds(15);
                // Starting a second pass ensures the previous preparation finished.
                for (var pass=0;pass<2;pass++)
                {
                    var before = Volatile.Read(ref broker.EligibilityChecks);
                    supervisor.UpdateRiskSettings(supervisor.RiskSettings);
                    await Until(()=>Volatile.Read(ref broker.EligibilityChecks)>before,Debug);
                }
                Check(broker.Quotes==1 && broker.Sent==0,Debug());
                clock.Now+=TimeSpan.FromSeconds(16);
                supervisor.UpdateRiskSettings(supervisor.RiskSettings);
                await Until(()=>broker.Quotes>=2,Debug);
                Check(broker.Quotes==2 && broker.Sent==0,Debug());
                continue;
            }
            await Until(()=>supervisor.GetStatus().Any(s=>s.State.StartsWith("단타")),Debug);
            var checkingBook = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (disturbance)
            {
                // The periodic balance is still valid, but well outside the old three-second window.
                clock.Now += TimeSpan.FromSeconds(40);
                broker.OnPreflight = async () =>
                {
                    var book = Stream(clock).ToArray()[^3];
                    supervisor.OnSample(book with { Ask=1002 });
                    await Until(()=>supervisor.RealtimeDiagnostics.Contains(RealtimeScalpingEngine.RecheckingBook),Debug);
                    checkingBook.TrySetResult();
                };
            }
            if (slow) broker.OnPreflight = async () =>
            {
                for (var step=1; step<=2; step++)
                {
                    clock.Now += TimeSpan.FromSeconds(2);
                    if (mode=="stale") continue;
                    var now = clock.Now;
                    supervisor.OnSample(new("OFuture",broker.Item.Symbol,"OVH",now,now,clock.GetTimestamp(),
                        Bid:1000,Ask:1001,BidSize:20,AskSize:5));
                    supervisor.OnSample(new("OFuture",broker.Item.Symbol,"OVC",now,now,clock.GetTimestamp(),
                        1001,1,62+step,Direction:"+"));
                    await Until(()=>db.ReadSamples(broker.Item.Id).Any(t=>t.Sample.Total==62+step),Debug);
                }
            };
            foreach(var s in Stream(clock))
                supervisor.OnSample(future ? s with { Market="OFuture",Symbol=broker.Item.Symbol,Code=s.Trade?"OVC":"OVH",
                    Buys=slow?0:s.Buys, Direction=slow && s.Trade?"+":null } : s);
            if (disturbance)
            {
                await checkingBook.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await Task.Delay(50);
                Check(broker.Sent==0 && broker.Rechecks==1 && db.ReadSignalChecks().Length==0,Debug());
                if (mode=="recover")
                {
                    clock.Now += TimeSpan.FromMilliseconds(100);
                    supervisor.OnSample(Stream(clock).ToArray()[^3]);
                }
                else
                {
                    await Until(()=>db.ReadSignalChecks().Any(c=>c.Outcome.Contains("호가 재확인")),Debug);
                    Check(broker.Sent==0 && db.LastOrder(account.Key,broker.Item.Id)==null,Debug());
                    continue;
                }
            }
            await Until(()=>db.ReadSamples(broker.Item.Id).Any(r=>r.Decision?.Triggered==true),Debug);
            SupervisorSubmission? Order() => db.LastOrder(account.Key,broker.Item.Id);
            ScalpMonitorRow Row() => new(db.ReadScalps([account]).Single());
            if (mode is "live" or "manual")
            {
                Check(broker.Sent==0 && broker.Quotes==0 && Order()==null && db.ReadSignalChecks().Length==0,Debug());
                Check(Row().Category=="조건 미충족" && Row().Reason.Contains(mode=="live" ? "실서버" : "자동매매 꺼짐"),"missing blocked reason");
                continue;
            }
            if (mode=="stale")
            {
                await Until(()=>Row().Category=="신호 만료" && Row().Reason.Contains("유효시간"),Debug);
                Check(broker.Sent==0 && Order()==null,Debug());
                continue;
            }
            if (broker.BeforeDispatch != null)
            {
                await Until(()=>Order()?.State=="unsent",Debug);
                Check(broker.Checks == 1 && broker.Sent == 0 && supervisor.GetStatus().Length == 0 &&
                    supervisor.LatestScan!.Instruments.Count == 0 && supervisor.Automatic, Debug());
                continue;
            }
            if (mode=="disconnect")
            {
                await Until(()=>Order()?.State=="unsent",Debug);
                await Until(()=>Row().Unsent && Row().Reason.Contains("로그인 변경"),Debug);
                Check(broker.Checks==1 && broker.Sent==0,Debug());
                continue;
            }
            await Until(()=>Order()?.State=="reconciled" && db.Assignments(account.Key).SingleOrDefault()?.FirstFill!=null,Debug);
            Check(broker.Sent==1 && broker.Quotes==1 && Order()!.Filled==broker.Held && broker.Held is >0 and <=5,Debug());
            if (disturbance)
                await Until(()=>Row().Details.Contains("주문 내역 재조회") && Row().Details.Contains("호가 회복 대기"),Debug);
            var row = Row();
            Check(row is { Sent:true,HasEntryFill:true,Closed:false,Realized:null } &&
                row.Details.Contains("#123") && db.Assignments(account.Key).Single().ScalpTradeId == row.Signal.Id,
                "signal, order, fill and assignment identity");
        }
        Console.WriteLine("Demo-equivalent stock/future dispatch, early duplicate SC1/TC3 fills, live/manual blocks and reconnect passed.");
    }

    private static IEnumerable<FeedSample> Stream(Clock clock)
    {
        var now = clock.Now;
        var total = 0;
        FeedSample Trade(int offset, int price)
        {
            total++;
            return new("Stock",Stock.Symbol,"S3_",now.AddSeconds(offset),now,clock.GetTimestamp(),price,1,total,total,0);
        }
        for (int i=-60;i<0;i++) yield return Trade(i,1000);
        yield return new("Stock",Stock.Symbol,"H1_",now,now,clock.GetTimestamp(),Bid:1000,Ask:1001,BidSize:20,AskSize:5);
        yield return Trade(0,1000);
        yield return Trade(0,1001);
    }

    private static async Task Until(Func<bool> ready, Func<string> description)
    {
        for (var i=0;i<800;i++)
        {
            if (ready()) return;
            await Task.Delay(25);
        }
        throw new TimeoutException(description());
    }

    private static void CheckSubscriptions(Clock clock)
    {
        foreach (var (market,longQty,shortQty) in new[] { ("Stock",3,0), ("OFuture",1,0), ("OFuture",0,2) })
        {
            var item = Stock with { Market=market,Id=market + "/held" };
            var account = Account with { Market=market };
            var scan = new SupervisorUniverse(new Dictionary<string,SupervisorInstrument> { [item.Id]=item },[],"");
            var emptyScan = new SupervisorUniverse(new Dictionary<string,SupervisorInstrument>(),[],"");
            var held = new SupervisorAccountState(account,1,clock.Now,new Dictionary<string,SupervisorPosition>
                { [item.Symbol] = new(item.Symbol,longQty,shortQty,0,100) },[]);
            var exposure = MarketSupervisor.FeedExposure.Update(null,held,scan);
            var missing = held with { Positions=new Dictionary<string,SupervisorPosition>(),
                ObservedAt=clock.Now.AddSeconds(1), Incomplete=true };
            exposure = MarketSupervisor.FeedExposure.Update(exposure,missing,emptyScan);
            Check(exposure.Items.Single() == item,"keep holding on partial balance and missing master " + market);
            Check(MarketSupervisor.FeedExposure.Update(exposure,missing with { Epoch=2 },emptyScan).Items.Length == 0,
                "never reuse holding across sessions");
            var flat = missing with { Incomplete=false, ObservedAt=clock.Now.AddSeconds(2) };
            exposure = MarketSupervisor.FeedExposure.Update(exposure,flat,emptyScan);
            Check(MarketSupervisor.FeedExposure.Update(exposure,held,scan).Items.Length == 0,
                "confirmed close releases slot and older balance cannot restore position");
        }
        var proxies = new List<MonitoringViewChecks.StockFeedProxy>();
        IXARealService Create()
        {
            var service = System.Reflection.DispatchProxy.Create<IXARealService,MonitoringViewChecks.StockFeedProxy>();
            proxies.Add((MonitoringViewChecks.StockFeedProxy)(object)service);
            return service;
        }
        var prices = new StockRealDataService(Create);
        prices.Subscribe(Stock.Symbol,MarketType.KOSPI,"scout",false);
        Check(proxies[0].Starts.Count==1 && proxies[2].Starts.Count==0,"trade-only discovery");
        prices.SubscribeStockRealData(Stock.Symbol,MarketType.KOSPI);
        Check(proxies[0].Starts.Count==1 && proxies[2].Starts.Count==1,"share existing trade, add depth");
        prices.UnsubscribeDashboard();
        Check(proxies[0].Stops.Count==0 && proxies[2].Stops.Count==1,"preserve discovery owner");
        prices.UnsubscribeStockRealData(Stock.Symbol,MarketType.KOSPI,"scout");
        Check(proxies[0].Stops.Count==1,"last owner releases trade");
        using (var feed = new MarketFeedCoordinator(prices,clock:clock))
        {
            var candidates = Enumerable.Range(1,25).Select(n => Stock with
                { Id = $"Stock/KOSPI/{n:D6}", Symbol = $"{n:D6}" }).ToArray();
            feed.Explore(["Stock"],candidates);
            using (var previews = new MonitoringTape(prices,clock:clock,coordinator:feed))
            {
                previews.Sync(candidates.TakeLast(3));
                Check(prices.Subscriptions.Count == 10 && !prices.Subscriptions.ContainsKey("000025"),
                    "monitor previews cannot add subscriptions outside the AI budget");
                feed.ApplyLimits(new(null,null) { StockWatchLimit=3,FutureWatchLimit=12 });
                Check(prices.Subscriptions.Count == 3 && feed.RegisteredIds("Stock").Count == 3,
                    "saved limit immediately shrinks physical and dashboard subscriptions");
                feed.SyncActiveInstruments(candidates,candidates.TakeLast(4).Select(i => i.Id).ToHashSet());
                Check(prices.Subscriptions.Keys.ToHashSet().SetEquals(candidates.TakeLast(4).Select(i => i.Symbol)),
                    "only protected items can exceed a lowered limit");
                feed.SyncActiveInstruments([]);
                feed.ApplyLimits(new(null,null));
            }
            feed.ObserveResearch(candidates.Reverse(),clock.Now.AddMinutes(5));
            feed.TrackAnalysis(candidates.Skip(10),clock.Now.AddMinutes(5));
            feed.SyncActiveInstruments(candidates,[candidates[^1].Id]);
            Check(prices.Subscriptions.Count == 10 && prices.Subscriptions.ContainsKey("000025") &&
                !prices.Subscriptions.ContainsKey("000010"),"shared real subscription cap and protected replacement");
            feed.SyncActiveInstruments(candidates,[]);
            Check(prices.Subscriptions.Count == 10 && prices.Subscriptions.ContainsKey("000010") &&
                !prices.Subscriptions.ContainsKey("000025"),"reclaim slot after protection ends");
            var decisions = new MarketFeedCoordinator.FeedDecisions();
            decisions.Add(new(candidates[0].Id,"watch",null,"",[]),false);
            decisions.Add(new(candidates[1].Id,"watch",null,"",[]),false);
            decisions.Add(new(candidates[^1].Id,"buy","test","",[]),false);
            decisions.Add(new(candidates[^2].Id,"watch",null,"",[]),true);
            feed.SyncActiveInstruments(candidates,[candidates[1].Id],decisions);
            feed.TrackAnalysis(candidates,clock.Now.AddMinutes(10));
            Check(prices.Subscriptions.Count == 10 && !prices.Subscriptions.ContainsKey("000001") &&
                prices.Subscriptions.ContainsKey("000002") && prices.Subscriptions.ContainsKey("000025") &&
                prices.Subscriptions.ContainsKey("000024"),"AI rotation excludes watch across all owners except protection and rechecks");
            var allWatch = new MarketFeedCoordinator.FeedDecisions();
            foreach (var item in candidates) allWatch.Add(new(item.Id,"watch",null,"",[]),false);
            feed.SyncActiveInstruments([],[],allWatch);
            Check(prices.Subscriptions.Count==10 && prices.Subscriptions.ContainsKey("000025"),
                "unallocated stock watch slots keep minute observations without exceeding the limit");
            var next = new MarketFeedCoordinator.FeedDecisions();
            next.Add(new(candidates[^1].Id,"watch",null,"",[]),false);
            next.Add(new(candidates[0].Id,"buy","test","",[]),false);
            feed.SyncActiveInstruments(candidates,[],next);
            Check(prices.Subscriptions.Count == 10 && prices.Subscriptions.ContainsKey("000001") &&
                !prices.Subscriptions.ContainsKey("000025"),"new AI decision can restore a previously skipped candidate");
            feed.SyncActiveInstruments(candidates,[candidates[^1].Id],next);
            feed.ClearResearch();
            feed.RetainProtected();
            Check(prices.Subscriptions.Count == 1 && prices.Subscriptions.ContainsKey("000025"),
                "stopping AI analysis keeps the protected holding subscribed");
        }
        Check(prices.Subscriptions.Count == 0,"release shared subscriptions");
        proxies.Clear();
        var controls = new RealtimeControls(clock,Create);
        controls.Sync(1,[Stock],true);
        var count = proxies.Count;
        controls.Sync(1,[Stock],true);
        Check(proxies.Count==count && count==14,"control subscription sharing "+controls.Diagnostics);
        var vi = proxies.Single(p=>p.Code==Stock.Symbol);
        vi.Values["vi_gubun"]="1";
        vi.Tick!.DynamicInvoke("VI_");
        Check(controls.Block(Stock)!=null,"VI block");
        vi.Values["vi_gubun"]="0";
        vi.Tick.DynamicInvoke("VI_");
        Check(controls.Block(Stock)==null && !controls.Confirmed(Stock),"release requires fresh opening status");
        var jif=proxies[3];
        jif.Values["jangubun"]="1";
        jif.Values["jstatus"]="21";
        jif.Tick!.DynamicInvoke("JIF");
        Check(controls.Confirmed(Stock),"confirmed opening and VI");
        ExecutionNotice? notice=null;
        controls.Notice += n=>notice=n;
        var tc=proxies[2];
        tc.Values=new() { ["ac_no"]="0000",["is_cd"]="TEST",["ordr_dt"]="20261215",["ordr_no"]="11",
            ["orgn_ordr_no"]="0",["ccls_no"]="2",["ccls_prc"]="99.75",["ccls_q"]="1",["s_b_ccd"]="2" };
        tc.Tick!.DynamicInvoke("TC3");
        Check(notice is { Price:99.75m,Quantity:1,Execution:"2" },"future execution notification");
        controls.Sync(2,[Stock],false);
        vi.Values["vi_gubun"]="2";
        vi.Tick.DynamicInvoke("VI_");
        Check(!controls.Confirmed(Stock) && controls.Block(Stock)==null,"discard old epoch after reconnect");
        controls.Sync(3,[],false);
    }

    // Historical tape lost the raw OVH time. Keep missing clocks missing. This is a signal
    // sensitivity check for validated OVC totals, not a reconstruction of broker fills.
    internal static void CheckOvcTape(string path)
    {
        var catalog = new SupervisorCatalog(Path.Combine(AppContext.BaseDirectory,"strategy","supervisor"));
        var rule = catalog.LoadRealtimeRule();
        var rows = File.ReadLines(path).Select(s => JsonSerializer.Deserialize<RecordedTick>(s)!)
            .Where(t=>t.Strategy==RealtimeStrategies.Id && t.Sample.Market=="OFuture").ToArray();
        foreach (var fallback in new[] {false,true})
        {
            int edges=0, aligned=0, evaluated=0;
            foreach (var group in rows.GroupBy(t=>t.Generation))
            {
                var input = group.OrderBy(t=>t.Sequence).Select(t=>t with
                {
                    Aggressive=true,RuleHash=rule.Hash,RuleSource=rule.Source,
                    Sample = fallback && t.Sample is { Code:"OVC",Buys:0,Sells:0,Direction:"+" or "-",Size:>0 }
                        && t.Sample.Total>=t.Sample.Size ? t.Sample with { Invalid=false } : t.Sample
                }).ToArray();
                foreach(var (row, frame) in input.Zip(RecordedTick.Replay(input,Policy)))
                {
                    if (frame.Windows.Length>0) evaluated++;
                    if (!frame.Triggered || row.Holding!=null) continue;
                    edges++;
                    if (row.Direction==(frame.Direction>0?"buy":"short")) aligned++;
                }
            }
            Console.WriteLine($"OVC fallback={fallback} samples={rows.Length} evaluated={evaluated} edges={edges} aligned={aligned}");
        }
    }

    private static async Task CheckStockBalanceAsync(string folder, SupervisorCatalog catalog)
    {
        var q = System.Reflection.DispatchProxy.Create<IXAQueryService,XingQueryChecks.QueryProxy>();
        var tables = ((XingQueryChecks.QueryProxy)(object)q).Output;
        tables["CSPAQ12300OutBlock2"] = [new() { ["DpsastTotamt"]="500025450", ["BalEvalAmt"]="7787700",
            ["MgnRat100pctOrdAbleAmt"]="400002700" }];
        tables["CSPAQ12300OutBlock3"] = [new() { ["IsuNo"]="A475040", ["BalQty"]="0", ["BnsBaseBalQty"]="2545",
            ["SellAbleQty"]="2545", ["AvrUprc"]="3050", ["NowPrc"]="3060", ["EvalPnl"]="25450" }];
        var primary = StockAccountSnapshot.Parse(q,false);
        Check(!primary.Incomplete && primary.Rows.Single() is { Symbol:"475040", Quantity:2545, SellableQuantity:2545,
            EvaluationAmount:7787700, ProfitLoss:25450 } && primary.Available==400002700,"intraday buy before settlement");
        tables["CSPAQ12300OutBlock3"][0]["BnsBaseBalQty"]="0";
        Check(StockAccountSnapshot.Parse(q,false).Incomplete,"inconsistent detail");
        tables["t0424OutBlock"] = [new() { ["sunamt"]="500025450", ["tappamt"]="7787700" }];
        tables["t0424OutBlock1"] = [new() { ["expcode"]="KR7475040002", ["janqty"]="2545", ["mdposqt"]="1000",
            ["pamt"]="3050", ["price"]="3060" }];
        Check(StockAccountSnapshot.Parse(q,true).Rows.Single() is { Symbol:"475040", Quantity:2545,
            SellableQuantity:1000, ProfitLoss:25450 },"execution balance and sellable cap");

        var clock = new Clock();
        var broker = new Simulation(clock,catalog) { VerifiedBalance=true };
        var reader = new SupervisorAccountReader(broker,clock);
        var state = await reader.ReadAsync(Account,default);
        var manager = new SupervisorOrderManager(new SupervisorStore(Path.Combine(folder,"equity.db")),new LoggingService());
        bool Block(decimal? equity, decimal cash) => manager.IsKillSwitchActive(state with
            { StockEquity=equity, Funds=new Dictionary<string,decimal> { ["KRW"]=cash } },SupervisorRiskSettings.Default);
        Check(!Block(500000000,500000000) && !Block(primary.Equity,primary.Available!.Value) && !Block(null,0)
            && Block(480000000,480000000) && Block(500000000,500000000),"reservation vs daily equity loss");
        var fast = await reader.PreflightAsync(Account,default,true);
        Check(fast.StillCurrent() && broker.Rechecks==1 && broker.Reads==1,"fresh orders with verified flat account");
        reader.Invalidate(Account.Key);
        Check(!fast.StillCurrent(),"fill invalidates preflight");
        await reader.PreflightAsync(Account,default,true);
        clock.Now = clock.Now.AddSeconds(40);
        var flat = await reader.PreflightAsync(Account,default,true);
        Check(flat.StillCurrent() && broker.Rechecks==2 && broker.Reads==2,"recheck flat demo orders only");
        clock.Now += TimeSpan.FromSeconds(5);
        Check(!flat.StillCurrent(),"order checks never extend the original balance lifetime");
        await reader.PreflightAsync(Account,default,true);
        Check(broker.Rechecks==2 && broker.Reads==3,"invalidation and age force full reads");
        await reader.PreflightAsync(Account,default,false);
        Check(broker.Reads==4,"other profiles always refresh");
        reader.Invalidate(Account.Key);
        broker.VerifiedBalance=false;
        await reader.ReadAsync(Account,default);
        await reader.PreflightAsync(Account,default,true);
        Check(broker.Reads==6 && broker.Rechecks==2,"ambiguous history needs both account queries");
        broker.VerifiedBalance=true;
        broker.Pending=true;
        reader.Invalidate(Account.Key);
        await reader.ReadAsync(Account,default);
        await reader.PreflightAsync(Account,default,true);
        Check(broker.Reads==8 && broker.Rechecks==2,"pending orders need a full refresh");
        broker.Pending=false;

        var old = clock.Now.AddSeconds(-76);
        var outstanding = new SupervisorSubmission(Account.Key,Stock.Id,1,old,
            new(SupervisorOrderSide.Buy,2,1001),"123","accepted") { Opening=true, ScalpTradeId="unfilled" };
        broker.Pending=true;
        var pending = new SupervisorBrokerOrder(Stock.Symbol,"123",SupervisorOrderSide.Buy,2,1001,2,old);
        var cancel = await manager.ManageUnfilledOrderAsync(broker,state,Stock,new(Stock.Symbol,0,0,0,0),
            [pending],outstanding,SupervisorRiskSettings.Default,clock.Now,()=>true,default);
        Check(cancel.UpdatedOrder?.State=="cancelled" && broker.Cancelled==1,"unfilled entry timeout");
    }

    internal static async Task RunAsync(string folder)
    {
        var catalog = new SupervisorCatalog(Path.Combine(AppContext.BaseDirectory,"strategy","supervisor"));
        await CheckStockBalanceAsync(folder,catalog);
        var old = JsonSerializer.Deserialize<SupervisorCodexSettings>("{}")!;
        Check(old.Profile("Stock") == TradingProfile.Default && old.Profile("OFuture") == TradingProfile.Default,"legacy settings");
        foreach (var market in new[]{"Stock","OFuture"})
        foreach (var style in SupervisorCodexSettings.Styles)
        foreach (var h in SupervisorCodexSettings.Horizons.Keys)
        {
            var p = SupervisorCodexSettings.FromInput(null,null,style,style,h,h).Profile(market);
            var allowed = catalog.Eligible(market,p).ToArray();
            Check(p.Valid && p.Style == style && p.Horizon == h && allowed.Length > 0 &&
                allowed.All(s => (h == "Scalp") == (s.Trigger == "Realtime")), "strategy filter " + p);
        }
        var changed = (old with { StockHorizon="Day" }).Revise(old);
        Check(changed.StockRevision != old.StockRevision && changed.FutureRevision == old.FutureRevision &&
            old.Revise(changed).StockRevision != old.StockRevision,"market-specific version and ABA");
        Check(!(Scalp with { Horizon="invalid" }).Valid,"unknown horizon");
        foreach (var code in new[]{"SC0","SC1","SC2","SC3","SC4","TC1","TC2","TC3"})
            XingTrInventory.FeedPath(code,null,code[0]=='S'?"ordno":"ordr_no");
        foreach (var code in new[]{"S3_","K3_","H1_","HA_","VI_"}) XingTrInventory.FeedPath(code,"shcode","shcode");
        foreach (var code in new[]{"OVC","OVH"}) XingTrInventory.FeedPath(code,"symbol","symbol");
        XingTrInventory.FeedPath("JIF","jangubun","jstatus");
        Check(XingTrInventory.FeedPath("S3_","shcode") != XingTrInventory.FeedPath("s3_","shcode"),"case-sensitive feed");

        var clock = new Clock();
        CheckSubscriptions(clock);
        {
            var limitStore = new SupervisorStore(Path.Combine(folder,"dashboard-limit.db"));
            var settings = old with { StockHorizon="Scalp", StockWatchLimit=3 };
            limitStore.SaveCodexSettings(settings);
            var fake = new Simulation(clock,catalog) { Instruments = Enumerable.Range(1,12)
                .Select(n => Stock with { Id=$"Stock/KOSPI/{n:D6}",Symbol=$"{n:D6}" }).ToArray() };
            var prices = new StockRealDataService(() =>
                System.Reflection.DispatchProxy.Create<IXARealService,MonitoringViewChecks.StockFeedProxy>());
            using var feed = new MarketFeedCoordinator(prices,clock:clock);
            await using var runtime = new MarketSupervisor(fake,fake,limitStore,catalog,clock,new LoggingService(),feedCoordinator:feed);
            runtime.Configure([Account],false);
            runtime.Start();
            string DescribeLimit() => runtime.Message + runtime.RealtimeDiagnostics;
            await Until(() => runtime.GetStatus().Length == 12 && runtime.RealtimeDiagnostics.Contains("관찰 3종목"),DescribeLimit);
            Check(runtime.GetActiveMarketItems("Stock").Length == 3 && runtime.GetStatus().Count(s => s.Subscribed) == 3 &&
                prices.Subscriptions.Count == 3,"dashboard and watchers share the saved limit even with 12 AI plans");
            runtime.UpdatePreferences(settings with { StockWatchLimit=1 });
            await Until(() => runtime.RealtimeDiagnostics.Contains("관찰 1종목") &&
                runtime.GetActiveMarketItems("Stock").Length == 1,DescribeLimit);
            Check(prices.Subscriptions.Count == 1 && fake.Sent == 0,"live limit update without sending orders");
        }
        Check(XingSupervisorBroker.IsDemoLogin("demo.ebestsec.co.kr","demo") &&
            !XingSupervisorBroker.IsDemoLogin("hts.ebestsec.co.kr","demo") &&
            !XingSupervisorBroker.IsDemoLogin("demo.ebestsec.co.kr","live") &&
            !XingSupervisorBroker.IsDemoLogin(null,"demo") && !XingSupervisorBroker.IsDemoLogin("demo.ebestsec.co.kr",null) &&
            !XingSupervisorBroker.IsDemoAccount("demo.ebestsec.co.kr","demo",1,Account,1),"strict demo identity");
        VerifyJournal(folder);
        await VerifyPaperOrders(folder,catalog);
        var rule = catalog.LoadRealtimeRule();
        Check(ReferenceEquals(rule,catalog.LoadRealtimeRule()),"cache same script instance");
        foreach (var invalid in new[] { "return System.Environment.TickCount;", "while(true){} return 1;", "return s.Price.GetHashCode();" })
        {
            try { RealtimeRule.Compile(invalid); throw new Exception("unsafe script"); }
            catch (InvalidDataException) { }
        }
        var strategies = catalog.Eligible("Stock",Scalp).ToArray();
        Check(strategies.Length==3 && !strategies.Any(s=>SupervisorCatalog.Supports(s,"Stock","short")) &&
            RealtimeStrategies.Recommend("Pullback").Single()==RealtimeStrategies.PullbackId,"AI scalp choices");
        var pullback = catalog.LoadRealtimeRule(RealtimeStrategies.PullbackId);
        var imbalance = catalog.LoadRealtimeRule(RealtimeStrategies.ImbalanceId);
        var inputs = new RealtimeSignalInput(1001,1000,998,2,2,1,1,0.5m,-0.2m,0.4m,0.5m,0,1,100,0.1m,1m,0,0,0,0);
        var aggressive = ScalpingPolicy.For(Scalp with { Style="공격적" },RealtimeStrategies.Id);
        Check(aggressive.SignalTtl.TotalSeconds==6 && aggressive.Warmup.TotalSeconds==30 &&
            ScalpingPolicy.For(Scalp with { Style="공격적" },RealtimeStrategies.PullbackId).Warmup.TotalSeconds==60 &&
            ScalpingPolicy.For(Scalp,RealtimeStrategies.Id)==Policy,"profile isolation");
        var confirming = inputs with { Aggressive=1,PendingDirection=1,Level=1000,Rate10=0.9m,PreviousRate20=1,High=1001 };
        Check(rule.Evaluate(confirming)==1 && rule.Evaluate(confirming with { Price=1000 })==0 &&
            rule.Evaluate(confirming with { Rate10=0.6m })==0 && rule.Evaluate(confirming with { Pressure=-1 })==0 &&
            rule.Evaluate(confirming with { PendingDirection=0 })==0,"breakout continuation vs invalidation");
        var weak = inputs with { Imbalance=0.35m,Rate10=0.7m };
        Check(imbalance.Evaluate(weak)==0 && imbalance.Evaluate(weak with { Aggressive=1 })==1 &&
            imbalance.Evaluate(weak with { Aggressive=1,SpreadTicks=2 })==0,"aggressive depth vs spread");
        var now = new DateTimeOffset(2026,12,15,16,0,0,500,TimeSpan.Zero);
        Check(MonitoringTape.FutureBookTime("235959",now.AddSeconds(-2.5),"HKEX",now)==now.AddSeconds(-1.5)
            && MonitoringTape.FutureBookTime("010000",now.AddSeconds(-2.5),"HKEX",now)==now.AddSeconds(-0.5)
            && MonitoringTape.FutureBookTime("235958",now.AddSeconds(-2.5),"HKEX",now)==null
            && MonitoringTape.FutureBookTime("000001",now,"HKEX",now)==null
            && MonitoringTape.FutureBookTime("000000",null,"HKEX",now)==null,"independent OVH clock and midnight");
        var tradeData = new OFutureRealData { InvalidCounters=true,ValidTradeTotals=true,TradeDirection="+" };
        Check(MarketFeedCoordinator.UsableScalpCounters(tradeData),"OVC side fallback");
        tradeData.TradeDirection="?";
        Check(!MarketFeedCoordinator.UsableScalpCounters(tradeData) && !MarketFeedCoordinator.UsableScalpCounters(
            new() { InvalidCounters=true,TradeDirection="+" }),"malformed OVC counters");
        var testClock = new Clock();
        var testEngine = new RealtimeScalpingEngine(aggressive,testClock,rule);
        var ovcSamples = Stream(testClock).Skip(30).Select(s=>s with { Market="OFuture",Code=s.Trade?"OVC":"OVH",
            Buys=0,Direction=s.Trade?"+":null }).ToArray();
        foreach(var sample in ovcSamples[..^3]) testEngine.Observe(sample,1);
        testEngine.Observe(ovcSamples[^3] with { EventAt=null },1);
        testEngine.Observe(ovcSamples[^3],1);
        testEngine.Observe(ovcSamples[^2],1);
        var signal = testEngine.Observe(ovcSamples[^1],1);
        var pairing = new RealtimeScalpingEngine(aggressive,testClock,rule);
        var unpaired = ovcSamples[^3] with { EventAt=null, BookClock="091000", Venue="HKEX" };
        Check(pairing.Observe(unpaired,1).BookAt==null &&
            pairing.Observe(ovcSamples[^2],1).BookAt==testClock.Now,"a subsequent dated OVC verifies the original OVH time");
        pairing.Observe(unpaired with { BookClock="090957" },1);
        Check(pairing.Observe(ovcSamples[^1],1).BookAt==null,"stale undated book cannot be revived");
        var delayedClock = new Clock();
        var delayed = new RealtimeScalpingEngine(aggressive,delayedClock,rule);
        var ticks = Stream(delayedClock).ToArray();
        var delayedEdge = ticks.Select(s=>delayed.Observe(s,1)).ToArray()[^1];
        delayedClock.Now += TimeSpan.FromMilliseconds(2050);
        var stale = delayed.Observe(ticks[^1] with { Total=63,Buys=63,Received=delayedClock.Now,
            EventAt=delayedClock.Now,Stamp=delayedClock.GetTimestamp() },1);
        Check(delayedEdge.Triggered && delayedEdge.EntryDepth==5 && stale.ValidUntil==null && !stale.Triggered &&
            stale.RecheckUntil==delayedClock.Now.AddMilliseconds(300),"expired stock depth can only wait, never dispatch");
        delayedClock.Now += TimeSpan.FromMilliseconds(80);
        var refreshed = delayed.Observe(ticks[^3] with { Received=delayedClock.Now,EventAt=delayedClock.Now,
            Stamp=delayedClock.GetTimestamp(),AskSize=3 },1);
        Check(refreshed.EntryDepth==3 && !refreshed.Triggered && refreshed.ValidUntil==delayedEdge.ValidUntil &&
            refreshed.Transition==delayedEdge.Transition,"fresh depth rechecks the signal without extending lifetime");
        Check(signal.Triggered && signal.Direction==1 && signal.Windows[1].UnknownRatio==0 &&
            MarketSupervisor.EntryPriceCurrent(signal,signal with { Price=1000 },true,1) &&
            !MarketSupervisor.EntryPriceCurrent(signal,signal with { Ask=1002 },true,1) &&
            !MarketSupervisor.EntryPriceCurrent(signal,signal with { Price=1000 },false,1),"OVC history, signal and no chasing");
        var weakBook = ovcSamples[^3] with { BidSize=4,AskSize=6 };
        Check(testEngine.Observe(weakBook,1) is { Direction:0,ValidUntil:null,Status:RealtimeScalpingEngine.RecheckingBook },
            "transient book cannot dispatch");
        testClock.Now=testClock.Now.AddMilliseconds(100);
        var recovered = testEngine.Observe(ovcSamples[^3],1);
        Check(!recovered.Triggered && recovered.Direction==1 && recovered.ValidUntil==signal.ValidUntil &&
            recovered.Transition==signal.Transition,"same edge recovers with original expiry");
        testEngine.Observe(weakBook,1);
        testClock.Now=testClock.Now.AddMilliseconds(310);
        Check(testEngine.Observe(ovcSamples[^3],1).ValidUntil==null,"sustained book reversal invalidates");
        var depthClock = new Clock();
        var depthEngine = new RealtimeScalpingEngine(
            ScalpingPolicy.For(Scalp with { Style="공격적" },RealtimeStrategies.ImbalanceId),depthClock,imbalance);
        var depthFeed = Stream(depthClock).ToArray();
        foreach (var tick in depthFeed[..^1]) depthEngine.Observe(tick,1);
        var depthSignal = depthEngine.Observe(depthFeed[^1],1);
        var book = depthFeed[^3];
        var weakDepth = book with { BidSize=4, AskSize=6 };
        var wait = depthEngine.Observe(weakDepth,1);
        Check(depthSignal.Triggered && wait.RecheckUntil==depthClock.Now.AddMilliseconds(300) &&
            wait.ValidUntil==null && !wait.Triggered, "depth-only disturbance is non-executable");
        depthClock.Now += TimeSpan.FromMilliseconds(90);
        Check(depthEngine.Observe(weakDepth,1).RecheckUntil==wait.RecheckUntil,"repeated ticks cannot extend recovery");
        var depthBack = depthEngine.Observe(book,1);
        Check(depthBack.ValidUntil==depthSignal.ValidUntil && depthBack.Transition==depthSignal.Transition &&
            depthBack.Direction==1 && !depthBack.Triggered,"depth recovery preserves the original edge");
        depthEngine.Observe(weakDepth,1);
        var broken = depthEngine.Observe(depthFeed[^1] with { Price=1000,Total=63,Buys=63 },1);
        Check(broken.RecheckUntil==null && broken.ValidUntil==null && depthEngine.Observe(book,1).ValidUntil==null,
            "lost trade momentum cannot recover with the book");
        var opposite = new RealtimeScalpingEngine(aggressive,testClock,
            RealtimeRule.Compile("return s.Imbalance > 0 ? 1 : -1;"));
        var oppositeFrames = ovcSamples.Select(sample=>opposite.Observe(sample,1,entryDirection:"short")).ToArray();
        Check(oppositeFrames.Any(frame=>frame.Triggered && frame.Direction==1 && frame.ValidUntil==null) &&
            opposite.Observe(weakBook,1,entryDirection:"short") is { Triggered:true,Direction:-1 },
            "opposite AI direction cannot consume the entry cooldown");
        Check(testEngine.Observe(ovcSamples[^1] with { Total=64 },1).Status.Contains("단절"),"OVC missing trade");
        Check(pullback.Evaluate(inputs)==1 && pullback.Evaluate(inputs with { Return60=-1 })==0 &&
            pullback.Evaluate(inputs with { Side=1,Level=1002 })==-1 &&
            pullback.Evaluate(inputs with { Side=-1,Level=1000 })==1,"pullback recovery and failure");
        Check(imbalance.Evaluate(inputs)==1 && imbalance.Evaluate(inputs with { SpreadTicks=2 })==0 &&
            imbalance.Evaluate(inputs with { Side=1,Imbalance=0 })==-1 &&
            imbalance.Evaluate(inputs with { Side=-1,Pressure=1 })==1,"imbalance confirmation and loss");
        using (var feeds = new MarketFeedCoordinator(clock:clock))
        {
            var pool = new[] { "Stock", "OFuture" }.SelectMany(m => Enumerable.Range(1,15)
                .Select(n => new SupervisorCandidate(Stock with { Market=m, Symbol=n.ToString(), Id=$"{m}/{n}" },
                    100, m == "Stock" ? n : -n, n))).ToArray();
            var ranked = MarketFeedCoordinator.RankCandidates(pool).ToArray();
            var rotation = pool.Where(c => c.Instrument.Market=="Stock").Select(c => c with
                { LastPrice=10000,Volume=50000,ChangePercent=1,TradingValue=c.Instrument.Symbol=="9" ? 999m : null });
            var freshPicks = XingSupervisorBroker.RotationCandidates(rotation,new HashSet<string>{"Stock/1"}).ToArray();
            Check(freshPicks.Length==4 && freshPicks[0].Instrument.Symbol=="9" &&
                freshPicks.All(c=>c.Instrument.Symbol!="1"),"rotate only new eligible stocks with comparable KRW units");
            var priorities = ranked.Select((i,n) => (i.Id,n)).ToDictionary(x => x.Id,x => x.n);
            var custom = MarketFeedCoordinator.SelectTargets(ranked,[],[],[],new HashSet<string>(),priorities,
                limits:new(null,null) { StockWatchLimit=4,FutureWatchLimit=12 });
            Check(custom.Count(i => i.Market=="Stock") == 4 && custom.Count(i => i.Market=="OFuture") == 12,
                "independent custom limits");
            var selected = MarketFeedCoordinator.SelectTargets([ranked[14]],ranked.Reverse(),ranked,ranked,
                new HashSet<string> { "OFuture/1" }, priorities);
            Check(selected.Length == 20 && selected.GroupBy(i => i.Market).All(g => g.Count() == 10 &&
                g.Any(i => i.Symbol == "1") && g.Any(i => i.Symbol == "15") && !g.Any(i => i.Symbol == "2")),
                "independent market limits include active and protected items before ranked candidates");
            var protectedStocks = ranked.Take(11).Select(i => i.Id).ToHashSet();
            Check(MarketFeedCoordinator.SelectTargets(ranked,[],[],[],protectedStocks,priorities)
                .Where(i => i.Market == "Stock").Select(i => i.Id).ToHashSet().SetEquals(protectedStocks),
                "only protected exposure may exceed market capacity");
            feeds.Explore(["Stock"],[]);
            feeds.Scanned(clock.Now);
            var coverage = new MarketFeedCoordinator.Coverage(clock.Now,["a","b","c"],["b","d"]);
            coverage.Observe("a",clock.Now.AddSeconds(2));
            coverage.Observe("a",clock.Now.AddSeconds(4));
            coverage.Observe("b",clock.Now.AddSeconds(1));
            Check(coverage.Missing==2 && coverage.Description.Contains("이후 수신 1"),"unique comparison and discovery lag");
            Check(feeds.CanUseStockRanking(clock.Now,3) && !feeds.CanUseStockRanking(clock.Now,2) &&
                !feeds.CanUseStockRanking(clock.Now.AddMinutes(15),3),"scout coverage and full scan");
            feeds.RestrictExploration([]);
            Check(!feeds.CanUseStockRanking(clock.Now,3),"stop scout immediately");
        }
        var engine = new RealtimeScalpingEngine(Policy,clock,rule);
        var stream = Stream(clock).ToArray();
        var frames = stream.Select(s=>engine.Observe(s,1)).ToArray();
        Check(frames.Count(f=>f.Triggered)==1 && frames.Last().Direction==1 &&
            frames.Last().Windows[0].Volume==2,"same second trades and breakout");
        var heldEngine = new RealtimeScalpingEngine(Policy,clock,rule);
        foreach(var sample in stream) heldEngine.Observe(sample,1);
        Check(heldEngine.Observe(stream[^1] with { Price=1000,Total=63,Buys=63 },1,
            new(1,1001,1000,clock.Now)) is { Triggered:true,Direction:-1 },"exit ignores entry cooldown");
        Check(!heldEngine.Observe(stream[^3] with { Code="HA_" },1).Triggered,"venue reset");
        Check(!engine.Observe(stream[^2] with { Total=63,Buys=63,Price=1002 },1).Triggered,"latched");
        Check(engine.Observe(stream[^1],1).Status.Contains("단절"),"discontinuity");
        Check(!engine.Observe(stream[^1] with { EventAt=null },1).Triggered,"ambiguous time");
        var session = new TradingSession("KRX","20261215",clock.Now.AddHours(-1),clock.Now.AddHours(1),"test",clock.Now);
        var window = TradingWindow.Resolve(Stock,Scalp,[session],clock.Now,Policy)!;
        Check(window.ExitBy(clock.Now,Scalp,Policy)==clock.Now+Policy.MaxHold &&
            window.ExitBy(session.EndUtc.AddMinutes(-6),Scalp,Policy)==window.Flatten &&
            TradingWindow.Resolve(Stock,Scalp with { Horizon="Swing" },[session],clock.Now,Policy)==null,"deadlines");

        var future = Stock with { Id="OFuture/CME/H27",Market="OFuture",Symbol="H27",Exchange="CME",
            ContractMonth="2027-03",MasterTick=0.25m,Margin=1000,TickValue=12.5m };
        var watchOnly = RealtimeRule.Compile("return 0;");
        var revised = new RealtimeScalpingEngine(Policy,clock,watchOnly);
        Check(!stream.Select(s=>revised.Observe(s,1)).Any(f=>f.Triggered) &&
            catalog.PolicyHash(RealtimeStrategies.Breakout,Scalp,rule.Source) !=
            catalog.PolicyHash(RealtimeStrategies.Breakout,Scalp,watchOnly.Source),"script revision changes behavior and policy");
        var fut = new RealtimeScalpingEngine(Policy,clock,rule);
        var futureFrames = stream.Select(s => fut.Observe(s with { Market="OFuture",Symbol="H27",
            Code=s.Trade ? "OVC" : "OVH", Ask=s.Trade?0:1000.25m },0.25m)).ToArray();
        Check(futureFrames.Last().Triggered && futureFrames.Last().Windows[0].ValuePerSecond==null,
            "OVC/OVH use contract volume");
        Check(TradingWindow.Resolve(future,Scalp,[session],clock.Now,Policy)!=null &&
            TradingWindow.Resolve(future with { MasterTick=0 },Scalp,[session],clock.Now,Policy)==null,"contract metadata");
        Check(!fut.Observe(stream[^2] with { Code="OVC", EventAt=clock.Now.AddSeconds(-3) },0.25m).Triggered,
            "out of order event");
        var store = new SupervisorStore(Path.Combine(folder,"ledger.db"));
        var pending = new SupervisorSubmission("a","i",0,clock.Now,new(SupervisorOrderSide.Buy,3,1001),"123","accepted")
            { SignalId="a/i/one",Opening=true };
        var order = store.ReserveSignal(pending)!;
        Check(order != null && store.ReserveSignal(pending with { SignalId="a/i/two" })==null,"atomic reservation");
        var fill = new ExecutionNotice("Stock","0000","123456","20261215","SC1","123","","1",1,1001,"2",false,clock.Now);
        Check(store.ApplyNotice(order!,fill) && !store.ApplyNotice(order!,fill) &&
            store.LastOrder("a","i") is { State:"accepted", Filled:1 },"partial and duplicate");
        Check(!store.ApplyNotice(order!,fill with { Date="20261214",Execution="2" }) &&
            !store.ApplyNotice(order!,fill with { Execution="0001",Number="00123" }) &&
            store.ApplyNotice(order!,fill with { Code="SC2",Number="124",Original="123",Execution="" }) &&
            !store.ApplyNotice(order!,fill with { Execution="3",Quantity=4 }),"date, zero padding, correction and overfill");
        Check(store.ApplyNotice(order!,fill with { Execution="2",Quantity=2 }) &&
            store.LastOrder("a","i") is { State:"reconciled", Filled:3 } && store.ReserveSignal(pending)==null &&
            store.ReserveSignal(pending with { SignalId="a/i/two" }) != null,"durable deduplication");

        var correctedExit = pending with { Opening=false, BrokerNumber="456", PriorNumbers=["123"],
            Order=new(SupervisorOrderSide.Sell,3,1000), Filled=1 };
        Check(SupervisorOrderRules.Match(correctedExit,
            [new(Stock.Symbol,"456",SupervisorOrderSide.Sell,2,1000,0,clock.Now)],Stock.Symbol)!=null,
            "replaced exit reconciles only the remaining quantity");
        var lateEntry = store.NoticeOrder("a","i",fill with { Number="00124" });
        Check(lateEntry?.Bar==order!.Bar && store.NoticeOrder("a","i",fill with { Date="20261214" })==null,
            "late notice resolves the original submission by trading day and number");

        // Restart with a historic partial fill, a different current preference and a pending remainder.
        foreach (var mode in new[]{"lagged","cumulative","deadline","stalled","disabled","rearm","stop"})
        {
            var db = new SupervisorStore(Path.Combine(folder,mode+".db"));
            var lagged = mode is "lagged" or "cumulative";
            var first = clock.Now.AddSeconds(lagged ? -3 : mode=="stalled" ? -46 : -301);
            var fake = new Simulation(clock,catalog){Holding=!lagged,Pending=lagged || mode=="deadline",RevealOnCancel=lagged,Executed=lagged ? 3 : 0};
            if (mode is "rearm" or "stop")
            {
                fake.HeldUnits=2;
                if (mode=="rearm") db.SaveCodexSettings(old with { StockHorizon="Scalp" });
            }
            db.Assign(new(Account.Key,Stock.Id,RealtimeStrategies.Id,rule.Source,rule.Hash,first)
                { Profile=Scalp, FirstFill=lagged ? null : first, ExitBy=lagged ? clock.Now.AddHours(1) : first+Policy.MaxHold,
                    ScalpTradeId=lagged ? "original" : null,EntryLevel=1000,
                    PolicyHash=catalog.PolicyHash(RealtimeStrategies.Breakout,Scalp,rule.Source) });
            if (fake.Pending)
                db.ReserveSignal(new(Account.Key,Stock.Id,0,first,new(SupervisorOrderSide.Buy,5,1001)
                    { StopLossPrice=lagged ? 1000 : null },"123","accepted")
                    { Opening=true,SignalId="original",FirstFill=mode=="cumulative" ? null : first,Filled=mode=="cumulative" ? 0 : 3,
                      ScalpTradeId=lagged ? "original" : null, QuantityBeforeScalpOrder=0 });
            await using var supervisor = new MarketSupervisor(fake,fake,db,catalog,clock,new LoggingService());
            supervisor.Configure([Account],mode!="disabled");
            supervisor.Start();
            string Debug() => $"{mode} sent={fake.Sent} cancels={fake.Cancelled} {supervisor.Message} "+
                string.Join(",",supervisor.GetStatus().Select(s=>s.State));
            if (mode=="deadline")
            {
                await Until(()=>fake.Cancelled==1,Debug);
                supervisor.EnqueueNotice(fill with { Code="SC3",Number="124",Original="123",Execution="",Quantity=2 });
            }
            if (mode=="disabled") await Until(()=>supervisor.GetStatus().Any(s=>s.State.Contains("자동주문 꺼짐")),Debug);
            else await Until(()=>fake.Sent==1,Debug);
            Check(fake.Sent==(mode=="disabled"?0:1) && db.Assignments(Account.Key).Single().FirstFill==first,Debug());
            if (lagged) Check(fake.Cancelled==1 && fake.ExitTag=="hard-stop-loss" &&
                db.Assignments(Account.Key).Single().ExitBy==first+Policy.MaxHold,"partial before balance, cancel, protect, exit");
            if (mode=="deadline")
            {
                await Until(()=>db.LastOrder(Account.Key,Stock.Id)?.BrokerNumber=="456",Debug);
                Check(db.LastOrder(Account.Key,Stock.Id) is { Opening:false,State:"accepted" } && fake.Sent==1,
                    "late buy cancellation cannot cancel a newer exit");
            }
            if (mode=="stalled") Check(fake.ExitTag=="no-progress","failed trade exit");
            if (mode is "rearm" or "stop")
            {
                await Until(()=>db.LastOrder(Account.Key,Stock.Id)?.State=="accepted",Debug);
                fake.HeldUnits=1;
                supervisor.EnqueueNotice(fill with { Number="456",Side="1",Price=1000 });
                await Until(()=>db.LastOrder(Account.Key,Stock.Id)?.Filled==1 &&
                    supervisor.GetStatus().Any(s=>s.Holding.Contains("매수 1 ")),Debug);
                Check(supervisor.RealtimeDiagnostics.Contains("보유 보호"),"partial exit still protected");
                fake.Holding=false;
                supervisor.EnqueueNotice(fill with { Number="456",Side="1",Price=1000,Execution="2" });
                await Until(()=>db.LastOrder(Account.Key,Stock.Id)?.State=="reconciled" &&
                    supervisor.GetStatus().Any(s=>s.Holding=="보유 없음"),Debug);
                if (mode=="rearm")
                {
                    await Until(()=>supervisor.RealtimeDiagnostics.Contains("체결·호가 대기"),Debug);
                    supervisor.OnSample(stream[^3]);
                    supervisor.OnSample(stream[^1]);
                    await Until(()=>supervisor.RealtimeDiagnostics.Contains("관측 누적"),Debug);
                }
                else Check(supervisor.RealtimeDiagnostics.Contains("관찰 0종목"),"no plan means no script after exit");
                Check(fake.Sent==1,"no repeat order on exit");
            }
        }
        foreach (var mode in new[]{"observation","simulation","expired","changed","imbalance","late"})
        {
            var db = new SupervisorStore(Path.Combine(folder,mode+".db"));
            db.SaveCodexSettings(old with {StockHorizon="Scalp"});
            var fake = new Simulation(clock,catalog) { ExpireOnPreflight = mode=="expired" };
            await using var supervisor = new MarketSupervisor(fake,fake,db,catalog,clock,new LoggingService());
            if (mode=="imbalance") fake.StrategyId=RealtimeStrategies.ImbalanceId;
            bool late=false;
            if (mode=="late") fake.WhilePlanning=()=> { supervisor.UpdatePreferences(old); late=true; };
            supervisor.Configure([Account],mode!="observation");
            supervisor.Start();
            string Debug() => $"{mode} reads={fake.Reads} quotes={fake.Quotes} sends={fake.Sent} "+supervisor.Message+" "+supervisor.RealtimeDiagnostics+" "+string.Join(",",supervisor.GetStatus().Select(s=>s.State));
            if (mode=="late")
            {
                await Until(()=>late,Debug);
                await supervisor.DisposeAsync();
                Check(db.Plans(Account.Key).Length==0 && fake.Sent==0,"old analyst response after save");
                continue;
            }
            await Until(()=>supervisor.GetStatus().Any(s=>s.State.StartsWith("단타 관찰")),Debug);
            Check(fake.Sent==0 && supervisor.GetStatus().Any(s=>s.DirectionLabel=="롱 감시"),
                "monitoring alone cannot submit an order before a local signal");
            if (mode=="changed") supervisor.UpdatePreferences(old);
            foreach (var tick in Stream(clock)) supervisor.OnSample(tick);
            if (mode!="changed") await Until(()=>db.ReadSamples(Stock.Id).Any(r=>r.Decision?.Triggered==true),Debug);
            if (mode is "simulation" or "imbalance")
            {
                await Until(()=>fake.Sent==1,Debug);
                await Until(()=>db.ReadSignalChecks().Any(c=>c.Dispatch!=null && c.Preflight!=null),Debug);
                var samples = db.ReadSamples(Stock.Id);
                var edge = samples.Last();
                Check(edge.Strategy==fake.StrategyId && edge.RuleSource==catalog.LoadRealtimeRule(fake.StrategyId).Source,
                    "script snapshot preserved");
                RecordedTick Book(int seq,int seconds,decimal bid) => edge with
                {
                    Decision=null, Sequence=edge.Sequence+seq, Evaluated=clock.Now.AddSeconds(seconds),
                    Sample=stream[^3] with { Received=clock.Now.AddSeconds(seconds), EventAt=clock.Now.AddSeconds(seconds),
                        Bid=bid,Ask=bid+1 }
                };
                Check(ScalpingDiagnostics.Markout([edge,Book(1,1,1000),Book(2,31,1005)],0,new(1,0.5))==1 &&
                    ScalpingDiagnostics.Markout([edge,Book(1,1,1000),Book(3,31,1005)],0,new())==null,"costs and missing data");
                Check(supervisor.RealtimeReport().Contains("p50") && !supervisor.RealtimeReport().Contains("test/Stock"),"redacted timings");
                Check(RecordedTick.Replay(samples,Policy).Count(f=>f.Triggered)==1,"deterministic stored tick replay");
                Check(!RecordedTick.Replay(samples.Skip(5),Policy).Any(f=>f.Triggered),"missing prefix not reconstructed");
            }
            if (mode=="expired") await Until(()=>fake.Reads>1,Debug);
            Check(fake.Sent==(mode is "simulation" or "imbalance"?1:0) && fake.Quotes <= 1, Debug());
            if (mode=="changed" || mode=="observation") Check(fake.Quotes==0,"observation caused quote reads");
        }
        Console.WriteLine("Scalping checks passed: profiles, resources, windows, order ledger, observation, simulation, expiry and profile change.");
    }
}
