using System.Globalization;
using System.Windows;
using DumbTrader.Models;
using Microsoft.EntityFrameworkCore;

namespace DumbTrader.Services;

internal sealed class StockOrderIdentityException(string reason)
    : InvalidOperationException($"미체결 주문을 식별할 수 없습니다. ({reason})");

internal sealed partial class XingSupervisorBroker(IXASessionService session, AccountService accounts,
    AccountQuerySession login, XingQueryExecutor queries, StockOrderService stocks, OFutureOrderService futures,
    IDbContextFactory<DumbTraderDbContext> factory, TimeProvider clock, MarketReadState watchlists,
    StockDataService? stockMaster = null, OFutureDataService? futureMaster = null,
    MarketDataService? marketData = null, MarketFeedCoordinator? feeds = null) : ISupervisorBroker
{
    public long? Epoch => queries.SessionEpoch;
    public long ConnectionGeneration => queries.ConnectionGeneration;

    // Use the actual connection and the completed login, never a saved preference or an account label.
    internal static bool IsDemoLogin(string? host,string? authenticatedServer)
    {
        var demo = ViewModels.LoginViewModel.DemoServer;
        return authenticatedServer == demo.Id && string.Equals(host,demo.Host,StringComparison.OrdinalIgnoreCase);
    }

    private static string AccountKey(string server,string market,string number) =>
        RoslynScriptRunner.ComputeHash($"{server.ToLowerInvariant()}/{market}/{number}");

    internal static bool IsDemoAccount(string? host,string? authenticatedServer,long? connectedEpoch,
        SupervisorAccount account,long expectedEpoch) =>
        connectedEpoch == expectedEpoch && IsDemoLogin(host,authenticatedServer) &&
        account.Market is "Stock" or "OFuture" && !string.IsNullOrWhiteSpace(account.Number) &&
        account.Key == AccountKey(host!,account.Market,account.Number);

    private string? ConnectedHost => XingBridge.Host(session);
    internal bool DemoConnected => Epoch != null && IsDemoLogin(ConnectedHost,login.AuthenticatedServer);
    public bool CanSubmitScalp(SupervisorAccount account,long epoch) =>
        IsDemoAccount(ConnectedHost,login.AuthenticatedServer,Epoch,account,epoch);

    public Task<SupervisorAccount[]> ListAccountsAsync(CancellationToken token) =>
        Application.Current.Dispatcher.InvokeAsync<SupervisorAccount[]>(() =>
        {
            if (Epoch is null || ConnectedHost is not { } server) return [];
            return accounts.GetAccounts().Select(account =>
            {
                var kind = account.AccountDetailName.Replace(" ", "", StringComparison.Ordinal);
                var market = AccountBalanceService.IsStock(account) ? "Stock" :
                    kind.StartsWith("해외선물", StringComparison.Ordinal) ? "OFuture" : null;
                if (market is null) return null;
                var number = account.AccountNumber;
                var suffix = number.Length >= 4 ? number[^4..] : number;
                var alias = string.IsNullOrWhiteSpace(account.AccountNickname) ? "" : $" {account.AccountNickname}";
                return new SupervisorAccount(number, $"••••{suffix}{alias} · {server}", market)
                {
                    Key = AccountKey(server,market,number)
                };
            }).OfType<SupervisorAccount>().ToArray();
        }, System.Windows.Threading.DispatcherPriority.Normal, token).Task;

    public Task<SupervisorAccountState> ReadAccountAsync(SupervisorAccount account, CancellationToken token) =>
        ReadAccountCoreAsync(account, XingRequestPriority.Account, token);

    public Task<SupervisorAccountState> ReadRiskAccountAsync(SupervisorAccount account, CancellationToken token) =>
        ReadAccountCoreAsync(account, XingRequestPriority.Order, token);

    public async Task<SupervisorAccountState> RecheckEntryAsync(SupervisorAccountState recent, CancellationToken token)
    {
        var account = recent.Account;
        var epoch = RequireEpoch();
        if (account.Market!="Stock" || !CanSubmitScalp(account,epoch) || recent.Epoch!=epoch ||
            recent.ConnectionGeneration!=ConnectionGeneration || recent.TradeDay!=KoreaDay(clock.GetUtcNow()))
            throw new InvalidOperationException("모의 계좌 세션 변경");
        var (orders, verified) = await ReadStockOrdersAsync(account,Password(account),recent.TradeDay,epoch,
            XingRequestPriority.Account,token).ConfigureAwait(false);
        CheckEpoch(epoch);
        // A new order/fill between the balance and this read invalidates the optimization.
        if (!verified || !recent.StockOrdersVerified ||
            !orders.OrderBy(o=>o.Number).SequenceEqual(recent.Orders.OrderBy(o=>o.Number)))
            return recent with { Orders=orders, Incomplete=true };
        return recent with { Orders=orders };
    }

    public Task<SupervisorAccountState> ReadRoutineAccountAsync(SupervisorAccount account, CancellationToken token) =>
        ReadAccountCoreAsync(account, XingRequestPriority.Background, token);

    private async Task<SupervisorAccountState> ReadAccountCoreAsync(SupervisorAccount account, XingRequestPriority priority, CancellationToken token)
    {
        var epoch = RequireEpoch();
        var generation = queries.ConnectionGeneration;
        void CheckConnection()
        {
            CheckEpoch(epoch);
            if (generation != queries.ConnectionGeneration)
                throw new InvalidOperationException("Xing 연결 상태가 변경되어 잔고와 주문 내역을 다시 확인해야 합니다.");
        }
        if (!(await ListAccountsAsync(token).ConfigureAwait(false)).Any(item => item.Key == account.Key))
            throw new InvalidOperationException("현재 로그인에서 선택 계좌를 찾을 수 없습니다.");
        var password = Password(account);
        var date = KoreaDay(clock.GetUtcNow());
        var beginning = clock.GetUtcNow();
        if (account.Market == "Stock")
        {
            var (orders, verified) = await ReadStockOrdersAsync(account, password, date, epoch, priority, token).ConfigureAwait(false);
            var expected = orders.GroupBy(o => o.Symbol)
                .Where(g => g.Sum(o => o.Side == SupervisorOrderSide.Buy ? o.Executed : -o.Executed) > 0)
                .Select(g => g.Key).ToArray();
            StockAccountSnapshot balances;
            try
            {
                balances = await StockAccountSnapshot.ReadAsync(queries,account.Number,()=>password,CheckConnection,
                    priority,token,expected,allowMaskedEcho:true).ConfigureAwait(false);
            }
            catch (XingQueryException error) when (error.Code is "timeout" or "busy" &&
                orders.Any(o => o.Remaining > 0) && !token.IsCancellationRequested)
            {
                // t0425 succeeded. Permit only a verified cancellation while the balance is unavailable.
                balances = new([],null,null,null,true);
            }
            CheckConnection();
            var holdings = Positions(balances.Rows.Select(h => new SupervisorPosition(h.Symbol,h.Quantity,0,
                h.SellableQuantity,(decimal)h.AveragePrice)));
            return new(account, epoch, beginning, holdings, orders)
            {
                ConnectionGeneration=generation, TradeDay=date, StockEquity=balances.Equity, StockOrdersVerified=verified,
                Incomplete=balances.Incomplete, EntryRestricted=balances.Available is null || balances.Equity is null or <=0,
                Funds = new Dictionary<string,decimal> { ["KRW"] = balances.Available ?? 0 }
            };
        }

        var cash = await ReadFutureCashAsync(account, password, epoch, priority, token).ConfigureAwait(false);
        var days = cash.Select(item => item.Day).OfType<DateOnly>().Distinct().ToArray();
        if (days.Any(day => Math.Abs(day.DayNumber - date.DayNumber) > 1))
            throw new InvalidOperationException("해외선물 예탁금의 거래일을 확인할 수 없습니다.");
        if (days.Length > 0)
            date = days.Max();
        var positions = await ReadFuturePositionsAsync(account, password, date, epoch, priority, token).ConfigureAwait(false);
        var history = await ReadFutureOrdersAsync(account, password, date, epoch, priority, token).ConfigureAwait(false);
        CheckConnection();
        return new(account, epoch, beginning, positions, history)
        {
            ConnectionGeneration = generation,
            TradeDay = date,
            Funds = cash.Where(item => item.Currency.Length > 0)
                .GroupBy(item => item.Currency, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.Min(x => x.Cash), StringComparer.OrdinalIgnoreCase)
        };
    }

    private async Task<(SupervisorBrokerOrder[] Orders, bool Verified)> ReadStockOrdersAsync(SupervisorAccount account, string password,
        DateOnly date, long epoch, XingRequestPriority priority, CancellationToken token)
    {
        long total = 0, buys = 0, sells = 0;
        var verified = true;
        var pages = await PagesAsync("t0425", epoch, (q, cursor) => XingTrInput.Set(q, "t0425InBlock",
            ("accno", account.Number), ("passwd", password), ("expcode", ""), ("chegb", "0"), ("medosu", "0"),
            ("sortgb", "1"), ("cts_ordno", cursor ?? "")), q =>
        {
            const string block = "t0425OutBlock1";
            var rows = Enumerable.Range(0, BlockCount(q, block)).Select(i => StockOrder(
                StockSymbol(Text(q, block, "expcode", i)), Text(q, block, "ordno", i), Text(q, block, "medosu", i), Text(q, block, "ordgb", i),
                Integer(q, block, "qty", i), Decimal(q, block, "price", i), Integer(q, block, "ordrem", i),
                KoreaTime(date, Text(q, block, "ordtime", i)),OptionalInteger(q,block,"cheqty",i))).OfType<SupervisorBrokerOrder>().ToArray();
            // Optional evidence for the journal. Never fail an order query on missing totals.
            long Summary(string field) => long.TryParse(Text(q,"t0425OutBlock",field),
                NumberStyles.Integer,CultureInfo.InvariantCulture,out var value) ? value : 0;
            if (rows.Length == BlockCount(q,block))
                (total,buys,sells) = (Summary("tcheqty"),Summary("tmsamt"),Summary("tmdamt"));
            else verified = false;
            return (rows, Next(q, Text(q, "t0425OutBlock", "cts_ordno")));
        }, token, priority).ConfigureAwait(false);
        if (pages.Length == 1) AttachExecutionAmounts(pages[0], total, buys, sells);
        var orders = UniqueOrders(pages.SelectMany(page => page));
        return (orders, verified && orders.Length == pages.Sum(page => page.Length));
    }

    // t0425 reports amounts per side for the *account*. They are only attributable
    // when all rows reconcile and exactly one order on that side has executions.
    internal static void AttachExecutionAmounts(SupervisorBrokerOrder[] rows, long total, long buys, long sells)
    {
        if (total <= 0 || rows.Any(r=>r.Executed < 0 || r.Executed > r.Quantity) ||
            rows.Sum(r=>(decimal)r.Executed) != total || rows.DistinctBy(r=>r.Number).Count()!=rows.Length) return;
        foreach (var group in rows.Where(r=>r.Executed>0).GroupBy(r=>r.Side))
        {
            if (group.Count()!=1) continue;
            var row = group.Single();
            var amount = row.Side == SupervisorOrderSide.Buy ? buys : sells;
            if (amount <= 0 || row.Remaining != 0 || row.Executed != row.Quantity) continue;
            var limitAmount = row.Price * row.Quantity;
            if (limitAmount > 0 && (row.Side == SupervisorOrderSide.Buy ? amount > limitAmount : amount < limitAmount))
                continue;
            rows[Array.IndexOf(rows,row)] = row with { ExecutionAmount = amount };
        }
    }

    private async Task<(DateOnly? Day, string Currency, decimal Cash)[]> ReadFutureCashAsync(SupervisorAccount account,
        string password, long epoch, XingRequestPriority priority, CancellationToken token)
    {
        var pages = await PagesAsync("CIDBQ03000", epoch, (q, _) => XingTrInput.Set(q, "CIDBQ03000InBlock1",
            ("RecCnt", "1"), ("AcntTpCode", "1"), ("AcntNo", account.Number), ("AcntPwd", password), ("TrdDt", "")),
            q => ParseFutureCashPage(q, account), token, priority).ConfigureAwait(false);
        return pages.SelectMany(page => page).ToArray();
    }

    internal static ((DateOnly? Day, string Currency, decimal Cash)[] Rows, string? Continuation) ParseFutureCashPage(
        IXAQueryService q, SupervisorAccount account)
    {
        RequireAccount(Text(q, "CIDBQ03000OutBlock1", "AcntNo"), account);
        var blockDay = TryParseDay(Text(q, "CIDBQ03000OutBlock1", "TrdDt"));
        const string block = "CIDBQ03000OutBlock2";
        var rows = Enumerable.Range(0, BlockCount(q, block)).Select(i =>
        {
            RequireAccount(Text(q, block, "AcntNo", i), account);
            var day = TryParseDay(Text(q, block, "TrdDt", i)) ?? blockDay;
            var currency = Text(q, block, "CrcyObjCode", i).ToUpperInvariant();
            var cash = currency.Length > 0 ? OptionalDecimal(q, block, "AbrdFutsOrdAbleAmt", i) : 0m;
            return (day, currency, cash);
        }).ToArray();
        return (rows, NextBlockB(q));
    }

    private async Task<IReadOnlyDictionary<string, SupervisorPosition>> ReadFuturePositionsAsync(SupervisorAccount account,
        string password, DateOnly date, long epoch, XingRequestPriority priority, CancellationToken token)
    {
        var pages = await PagesAsync("CIDBQ01500", epoch,
            (q, _) => AccountBalanceService.PrepareFutureHoldingsInput(q, account.Number, password, DateKey(date)),
            q => ParseFuturePositionsPage(q, account),
            token, priority).ConfigureAwait(false);
        return Positions(pages.SelectMany(page => page));
    }

    internal static (SupervisorPosition[] Rows, string? Continuation) ParseFuturePositionsPage(
        IXAQueryService q, SupervisorAccount account)
    {
        RequireAccount(Text(q, "CIDBQ01500OutBlock1", "AcntNo"), account);
        const string block = "CIDBQ01500OutBlock2";
        var rows = Enumerable.Range(0, BlockCount(q, block)).Select(i =>
        {
            var quantity = Integer(q, block, "BalQty", i);
            var symbol = Text(q, block, "IsuCodeVal", i);
            if (quantity == 0) return null;
            if (symbol.Length == 0) throw new InvalidOperationException("해외선물 잔고 종목 누락");
            var price = OptionalDecimal(q, block, "PchsPrc", i);
            return Text(q, block, "BnsTpCode", i) switch
            {
                "2" => new SupervisorPosition(symbol, quantity, 0, quantity, price),
                "1" => new SupervisorPosition(symbol, 0, quantity, 0, price),
                _ => throw new InvalidOperationException("해외선물 포지션 방향을 확인할 수 없습니다.")
            };
        }).OfType<SupervisorPosition>().ToArray();
        return (rows, NextBlockB(q));
    }

    public async Task<FutureExecution[]> ReadFutureExecutionsAsync(SupervisorAccountState state, DateOnly start, DateOnly date, CancellationToken token) =>
        (await ReadFutureLedgerAsync(state,start,date,token).ConfigureAwait(false)).Fills;

    public async Task<FutureLedger> ReadFutureLedgerAsync(SupervisorAccountState state,DateOnly start,DateOnly date,CancellationToken token)
    {
        var zeroFills=new List<SupervisorBrokerOrder>();
        if (state.Account.Market != "OFuture" || date > state.TradeDay || date.DayNumber - start.DayNumber is < 0 or > 1 ||
            state.ConnectionGeneration != ConnectionGeneration || state.Epoch != RequireEpoch())
            throw new InvalidOperationException("해외선물 체결 대사 세션 변경");
        var account = state.Account;
        var password = Password(account);
        var pages = await PagesAsync("CIDBQ02400", state.Epoch, (q, _) =>
            XingTrInput.Set(q, "CIDBQ02400InBlock1", ("RecCnt", "1"), ("AcntNo", account.Number),
                ("Pwd", password), ("IsuCodeVal", " "), ("QrySrtDt", DateKey(start)), ("QryEndDt", DateKey(date)),
                ("ThdayTpCode", " "), ("OrdStatCode", "0"), ("BnsTpCode", "0"), ("QryTpCode", "2"),
                ("OrdPtnCode", "00"), ("OvrsDrvtFnoTpCode", "A")),
            q => ParseFutureExecutions(q, account, date, start, zeroFills), token, XingRequestPriority.Order).ConfigureAwait(false);
        if (state.ConnectionGeneration != ConnectionGeneration) throw new InvalidOperationException("체결 대사 중 재접속");
        return new(pages.SelectMany(page => page).Distinct().ToArray(),zeroFills.Distinct().ToArray());
    }

    private static string? Terminal(string text) => text.Replace(" ","") switch
    {
        "전량취소" or "취소완료" => "cancelled",
        "주문만료" or "기간만료" or "만료" => "expired",
        "주문거부" or "전량거부" => "rejected",
        _ => null
    };

    internal static (FutureExecution[] Rows, string? Continuation) ParseFutureExecutions(
        IXAQueryService q, SupervisorAccount account, DateOnly date, DateOnly? start = null,
        List<SupervisorBrokerOrder>? zeroFills=null)
    {
        const string header = "CIDBQ02400OutBlock1", block = "CIDBQ02400OutBlock2";
        static DateTime? Timestamp(string value) => DateTime.TryParseExact(value,
            ["yyyyMMddHHmmssfff", "yyyyMMddHHmmss"], CultureInfo.InvariantCulture, DateTimeStyles.None,
            out var at) ? at : null;
        var rows=BlockCount(q,block);
        int zeroBefore=zeroFills?.Count??0;
        XingDiagnostics.Write($"future_detail stage=header rows={rows}");
        var echo = Text(q, header, "AcntNo");
        if (echo.Length == 0 || Text(q, header, "QrySrtDt") != DateKey(start ?? date) || Text(q, header, "QryEndDt") != DateKey(date))
            throw new InvalidOperationException("해외선물 체결 조회 계좌 또는 기간 불일치");
        RequireAccount(echo, account);
        var fills = new List<FutureExecution>();
        for (var i = 0; i < BlockCount(q, block); i++)
        {
            var qty = OptionalInteger(q, block, "ExecQty", i);
            if (qty == 0)
            {
                // CIDBQ02400 also carries non-executed orders. Never treat a
                // blank quantity, a generic processing status or a cancel request as proof.
                if (zeroFills==null || Text(q,block,"ExecQty",i) is "" or "-" ||
                    TryParseDay(Text(q,block,"OrdDt",i)) is not { } day || day<(start??date) || day>date ||
                    Timestamp(Text(q,block,"OrdSndDttm",i)) is not { } sent ||
                    Text(q,block,"UnercQty",i) is "" or "-" || Text(q,block,"OrdQty",i) is "" or "-") continue;
                var status=Terminal(Text(q,block,"TpCodeNm",i));
                var processing=Terminal(Text(q,block,"TrxStatCodeNm",i));
                if (status!=null && processing!=null && status!=processing) status=null;
                var row=Order(Text(q,block,"IsuCodeVal",i),Text(q,block,"OvrsFutsOrdNo",i),
                    Text(q,block,"BnsTpCode",i),Integer(q,block,"OrdQty",i),OptionalDecimal(q,block,"OvrsDrvtOrdPrc",i),
                    Integer(q,block,"UnercQty",i),new DateTimeOffset(sent,TimeSpan.FromHours(9)));
                if (row!=null) zeroFills.Add(row with { ConfirmedDay=day,TerminalStatus=status,
                    OriginalNumber=Text(q,block,"OvrsFutsOrgOrdNo",i).TrimStart('0') });
                continue;
            }
            var number = Text(q, block, "OvrsFutsOrdNo", i).TrimStart('0');
            var execution = Text(q, block, "OvrsFutsExecNo", i).TrimStart('0');
            var symbol = Text(q, block, "IsuCodeVal", i);
            var side = Text(q, block, "BnsTpCode", i);
            if (TryParseDay(Text(q, block, "OrdDt", i)) is not { } orderDay || orderDay < (start ?? date) ||
                orderDay > date || number.Length == 0 || execution.Length == 0 ||
                symbol.Length == 0 || side is not ("1" or "2") ||
                Text(q, block, "ExecBnsTpCode", i) is { Length: > 0 } execSide && execSide != side ||
                Text(q, block, "OvrsDrvtExecIsuCode", i) is { Length: > 0 } execSymbol && execSymbol != symbol)
                throw new InvalidOperationException("해외선물 체결 식별 정보 불일치");
            fills.Add(new(orderDay, number, execution, symbol, side == "2" ? SupervisorOrderSide.Buy : SupervisorOrderSide.Sell,
                Integer(q, block, "OrdQty", i), Decimal(q, block, "OvrsDrvtOrdPrc", i), qty,
                Decimal(q, block, "AbrdFutsExecPrc", i), Timestamp(Text(q, block, "OrdSndDttm", i)),
                Timestamp(Text(q, block, "ExecDttm", i)))
                { OriginalNumber=Text(q,block,"OvrsFutsOrgOrdNo",i).TrimStart('0') });
        }
        var zero=(zeroFills?.Count??0)-zeroBefore;
        XingDiagnostics.Write($"future_detail stage=parsed executions={fills.Count} zero={zero} skipped={rows-fills.Count-zero}");
        return (fills.ToArray(), NextBlockB(q));
    }

    public async Task<SupervisorBrokerOrder[]> ReadPastOrdersAsync(SupervisorAccountState state, DateOnly date, CancellationToken token)
    {
        if (state.Account.Market != "OFuture" || date >= state.TradeDay ||
            state.ConnectionGeneration != ConnectionGeneration || state.Epoch != RequireEpoch())
            throw new InvalidOperationException("해외선물 주문 대사 계좌 또는 거래일 변경");
        var rows = await ReadFutureOrdersAsync(state.Account, Password(state.Account), date, state.Epoch,
            XingRequestPriority.Account, token).ConfigureAwait(false);
        CheckEpoch(state.Epoch);
        if (state.ConnectionGeneration != ConnectionGeneration)
            throw new InvalidOperationException("해외선물 주문 대사 중 연결 변경");
        return rows;
    }

    private async Task<SupervisorBrokerOrder[]> ReadFutureOrdersAsync(SupervisorAccount account, string password,
        DateOnly date, long epoch, XingRequestPriority priority, CancellationToken token)
    {
        var pages = await PagesAsync("CIDBQ01800", epoch, (q, _) => PrepareFutureOrdersInput(q, account, password, date),
            q => ParseFutureOrdersPage(q, account, date), token, priority).ConfigureAwait(false);
        var rows = pages.SelectMany(page => page).ToArray();
        if (rows.GroupBy(o => o.Number).Any(g => g.Distinct().Skip(1).Any()))
            throw new InvalidOperationException("해외선물 주문번호별 조회 결과 불일치");
        return UniqueOrders(rows);
    }

    internal static void PrepareFutureOrdersInput(IXAQueryService q, SupervisorAccount account, string password, DateOnly date) =>
        XingTrInput.Set(q, "CIDBQ01800InBlock1",
            ("RecCnt", "1"), ("AcntNo", account.Number), ("Pwd", password), ("IsuCodeVal", " "),
            ("OrdDt", DateKey(date)), ("ThdayTpCode", " "), ("OrdStatCode", "0"), ("BnsTpCode", "0"),
            ("QryTpCode", "2"), ("OrdPtnCode", "00"), ("OvrsDrvtFnoTpCode", "A"));

    internal static (SupervisorBrokerOrder[] Rows, string? Continuation) ParseFutureOrdersPage(
        IXAQueryService q, SupervisorAccount account, DateOnly date)
    {
        RequireAccount(Text(q, "CIDBQ01800OutBlock1", "AcntNo"), account);
        const string block = "CIDBQ01800OutBlock2";
        var rows = Enumerable.Range(0, BlockCount(q, block)).Select(i =>
        {
            if (TryParseDay(Text(q, block, "OrdDt", i)) is { } orderDay && orderDay != date)
                throw new InvalidOperationException("해외선물 주문 응답의 거래일이 일치하지 않습니다.");
            var symbol = Text(q, block, "IsuCodeVal", i);
            var number = Text(q, block, "OvrsFutsOrdNo", i);
            if (symbol.Length == 0 && number.TrimStart('0').Length == 0 && OptionalInteger(q, block, "UnercQty", i) == 0) return null;
            var remaining = Integer(q, block, "UnercQty", i);
            var row = Order(symbol, number, Text(q, block, "BnsTpCode", i), OptionalInteger(q, block, "OrdQty", i),
                OptionalDecimal(q, block, "OvrsDrvtOrdPrc", i), remaining,
                KoreaTime(date, Text(q, block, "OrdTime", i)));
            return row == null ? null : row with
            {
                ConfirmedDay = TryParseDay(Text(q, block, "OrdDt", i)),
                Executed = OptionalInteger(q, block, "ExecQty", i),
                Cancelled = OptionalInteger(q, block, "CancQty", i),
                Rejected = OptionalInteger(q, block, "RjtQty", i),
                Modified = OptionalInteger(q, block, "MdfyQty", i),
                OriginalNumber = Text(q,block,"OvrsFutsOrgOrdNo",i).TrimStart('0'),
                TerminalStatus = Text(q,block,"ExecQty",i) is "" or "-" ? null : Terminal(Text(q,block,"TpCodeNm",i))
            };
        }).OfType<SupervisorBrokerOrder>().ToArray();
        return (rows, NextBlockB(q));
    }

    internal static SupervisorBrokerOrder? StockOrder(string symbol, string number, string side, string kind,
        long quantity, decimal price, long remaining, DateTimeOffset? at, long executed)
    {
        // Only explicit sides are usable. A correction alone does not tell us the direction.
        static string? Direction(string value) => value.Replace(" ", "") switch
        {
            "2" or "02" or "매수" or "현금매수" or "신용매수" or "매수정정" or "정정매수" => "2",
            "1" or "01" or "매도" or "현금매도" or "신용매도" or "매도정정" or "정정매도" => "1",
            _ => null
        };
        var direction = Direction(side);
        var other = Direction(kind);
        if (side is "" or "정정") direction = other;
        if (direction is null || other != null && other != direction || symbol.Length == 0 || number.TrimStart('0').Length == 0)
        {
            if (remaining <= 0) return null;
            // Keep account, order numbers and arbitrary response text out of the log.
            static string Label(string value) => value.Length == 0 ? "빈 값" :
                value.Length <= 12 && value.All(c => c is >= '가' and <= '힣' or ' ') ? value : "기타";
            throw new StockOrderIdentityException($"medosu={Label(side)}, ordgb={Label(kind)}, " +
                $"종목코드 있음={symbol.Length > 0}, 주문번호 있음={number.TrimStart('0').Length > 0}");
        }
        return Order(symbol, number, direction, quantity, price, remaining, at, executed);
    }

    private static SupervisorBrokerOrder? Order(string symbol, string number, string side, long quantity, decimal price,
        long remaining, DateTimeOffset? at, long executed = 0)
    {
        var direction = side switch { "2" or "매수" or "현금매수" => SupervisorOrderSide.Buy, "1" or "매도" or "현금매도" => SupervisorOrderSide.Sell, _ => (SupervisorOrderSide?)null };
        var id = number.TrimStart('0');
        if (direction is null || symbol.Length == 0 || id.Length == 0)
        {
            if (remaining > 0) throw new InvalidOperationException("미체결 주문을 식별할 수 없습니다.");
            return null;
        }
        return new(symbol, id, direction.Value, quantity, price, remaining, at) { Executed=executed };
    }

    private static SupervisorBrokerOrder[] UniqueOrders(IEnumerable<SupervisorBrokerOrder> orders) =>
        orders.GroupBy(order => order.Number).Select(group => group.OrderByDescending(order => order.Remaining).First()).ToArray();

    private static IReadOnlyDictionary<string, SupervisorPosition> Positions(IEnumerable<SupervisorPosition> rows) =>
        rows.Where(row => row.Symbol.Length > 0 && (row.LongQuantity > 0 || row.ShortQuantity > 0))
            .GroupBy(row => row.Symbol, StringComparer.Ordinal).ToDictionary(group => group.Key, group =>
            {
                var longs = group.Sum(row => row.LongQuantity);
                var shorts = group.Sum(row => row.ShortQuantity);
                var amount = group.Sum(row => (row.LongQuantity + row.ShortQuantity) * row.AveragePrice);
                return new SupervisorPosition(group.Key, longs, shorts, group.Sum(row => row.SellableQuantity), amount / (longs + shorts));
            }, StringComparer.Ordinal);

    private async Task<T[]> PagesAsync<T>(string code, long epoch, Action<IXAQueryService, string?> prepare,
        Func<IXAQueryService, (T Value, string? Continuation)> read, CancellationToken token, XingRequestPriority priority)
    {
        var rows = new List<T>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        await queries.ReadAsync(code, (q, _) => { CheckEpoch(epoch); prepare(q, cursor); }, read, page =>
        {
            CheckEpoch(epoch);
            rows.Add(page.Value);
            cursor = page.Continuation;
            if (code is "CIDBQ01800" or "CIDBQ02400")
                XingDiagnostics.Write($"future_page code={code} page={rows.Count} parsed={(page.Value as Array)?.Length??0} more={cursor!=null}");
            if (cursor is not null && ((cursor.Length > 0 && !seen.Add(cursor)) || rows.Count >= 20))
                throw new InvalidOperationException($"{code} 연속 조회가 완료되지 않았습니다.");
            return cursor is not null;
        }, token, priority, paged: true, lifetime: TimeSpan.FromSeconds(25)).ConfigureAwait(false);
        CheckEpoch(epoch);
        return rows.ToArray();
    }

    private async Task<T> OnceAsync<T>(string code, long epoch, Action<IXAQueryService> prepare, Func<IXAQueryService, T> read,
        CancellationToken token, XingRequestPriority priority = XingRequestPriority.Background)
    {
        var rows = await PagesAsync(code, epoch, (q, _) => prepare(q), q => (read(q), (string?)null), token, priority).ConfigureAwait(false);
        return rows.Single();
    }

    private long RequireEpoch() => Epoch ?? throw new InvalidOperationException("Xing 로그인 후 AI 운용을 시작할 수 있습니다.");

    private string Password(SupervisorAccount account) => login.RequirePassword(account.Number);

    public void ValidateCredentials(SupervisorAccount account)
    {
        try { Password(account); }
        catch (XingQueryException error) { throw new InvalidOperationException($"{account.Label} · {error.Message}", error); }
    }

    public Func<string, string> PasswordRedactor(SupervisorAccount account)
    {
        var password = Password(account);
        return text => text.Replace(password, "••••", StringComparison.Ordinal);
    }

    private void CheckEpoch(long epoch)
    {
        if (Epoch != epoch) throw new InvalidOperationException("조회 시작 후 Xing 로그인 세션이 변경되었습니다.");
    }

    private static void RequireAccount(string actual, SupervisorAccount account)
    {
        if (!XingAccountAccess.MatchesOptionalEcho(actual, account.Number))
            throw new InvalidOperationException("계좌 조회 응답이 선택 계좌와 일치하지 않습니다.");
    }

    private static string? Next(IXAQueryService q, string value) => !q.IsNext ? null :
        value.Trim('\0', ' ', '\t', '\r', '\n') is { Length: > 0 } key ? key
        : throw new InvalidOperationException("TR 연속 조회 키가 없습니다.");
    private static string? NextBlockB(IXAQueryService q) => !q.IsNext ? null :
        (q.ContinueKey ?? string.Empty).Trim('\0', ' ', '\t', '\r', '\n');
    private static int BlockCount(IXAQueryService q, string block) => Math.Max(0, q.GetBlockCount(block));
    private static string Text(IXAQueryService q, string block, string field, int row = 0) =>
        (q.GetFieldData(block, field, row) ?? string.Empty).Trim('\0', ' ', '\t', '\r', '\n');
    private static decimal OptionalDecimal(IXAQueryService q, string block, string field, int row = 0) =>
        Text(q, block, field, row) is { Length: > 0 } text && text != "-" ? Decimal(q, block, field, row) : 0m;
    private static long OptionalInteger(IXAQueryService q, string block, string field, int row = 0) =>
        Text(q, block, field, row) is { Length: > 0 } text && text != "-" ? Integer(q, block, field, row) : 0L;
    private static decimal Decimal(IXAQueryService q, string block, string field, int row = 0) =>
        decimal.TryParse(Text(q, block, field, row), NumberStyles.Number, CultureInfo.InvariantCulture, out var number) ? number :
            throw new InvalidOperationException($"{block}/{field} 시세 또는 계좌 응답 형식을 확인하세요.");
    private static long Integer(IXAQueryService q, string block, string field, int row = 0) =>
        long.TryParse(Text(q, block, field, row), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) && number >= 0 ? number :
            throw new InvalidOperationException($"{block}/{field} 수량 응답 형식을 확인하세요.");
    private static DateOnly KoreaDay(DateTimeOffset at) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, MarketTime.Seoul).Date);
    private static string DateKey(DateOnly date) => date.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
    private static DateOnly? TryParseDay(string value)
    {
        if (string.IsNullOrEmpty(value) || value.All(c => c is '0' or '-')) return null;
        if (DateOnly.TryParseExact(value, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var compact))
            return compact;
        if (DateOnly.TryParseExact(value, ["yyyy-MM-dd", "yyyy/MM/dd"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var separated))
            return separated;
        return null;
    }
    private static DateOnly ParseDay(string value) =>
        TryParseDay(value) ?? throw new InvalidOperationException("계좌 또는 시세 응답의 날짜 형식을 확인하세요.");
    private static DateTimeOffset? KoreaTime(DateOnly day, string time) =>
        time.Length >= 6 ? MarketReadState.KoreaTradeTime(DateKey(day), time[..6]) : null;
    private static string StockSymbol(string value) => StockAccountSnapshot.Symbol(value);
}
