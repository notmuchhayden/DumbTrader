using System.Globalization;
using System.Windows;
using DumbTrader.Models;
using Microsoft.EntityFrameworkCore;

namespace DumbTrader.Services;

internal sealed partial class XingSupervisorBroker(IXASessionService session, AccountService accounts,
    AccountQuerySession login, XingQueryExecutor queries, StockOrderService stocks, OFutureOrderService futures,
    IDbContextFactory<DumbTraderDbContext> factory, TimeProvider clock,
    StockDataService? stockMaster = null, OFutureDataService? futureMaster = null,
    StrategyService? stockWatchlist = null) : ISupervisorBroker
{
    public long? Epoch => queries.SessionEpoch;

    public Task<SupervisorAccount[]> ListAccountsAsync(CancellationToken token) =>
        Application.Current.Dispatcher.InvokeAsync<SupervisorAccount[]>(() =>
        {
            if (Epoch is null || session is not XASessionService { ConnectedServer: { } server }) return [];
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
                    Key = RoslynScriptRunner.ComputeHash($"{server.ToLowerInvariant()}/{market}/{number}")
                };
            }).OfType<SupervisorAccount>().ToArray();
        }, System.Windows.Threading.DispatcherPriority.Normal, token).Task;

    public async Task<SupervisorAccountState> ReadAccountAsync(SupervisorAccount account, CancellationToken token)
    {
        var epoch = RequireEpoch();
        if (!(await ListAccountsAsync(token).ConfigureAwait(false)).Any(item => item.Key == account.Key))
            throw new InvalidOperationException("현재 로그인에서 선택 계좌를 찾을 수 없습니다.");
        var password = Password(account);
        var date = KoreaDay(clock.GetUtcNow());
        var beginning = clock.GetUtcNow();
        if (account.Market == "Stock")
        {
            var balances = await ReadStockBalancesAsync(account, password, epoch, token).ConfigureAwait(false);
            var orders = await ReadStockOrdersAsync(account, password, date, epoch, token).ConfigureAwait(false);
            CheckEpoch(epoch);
            return new(account, epoch, beginning, balances.Positions, orders)
            { TradeDay = date, Funds = new Dictionary<string, decimal> { ["KRW"] = balances.Cash } };
        }

        var cash = await ReadFutureCashAsync(account, password, epoch, token).ConfigureAwait(false);
        var days = cash.Select(item => item.Day).Distinct().ToArray();
        if (days.Length != 1 || Math.Abs(days[0].DayNumber - date.DayNumber) > 1)
            throw new InvalidOperationException("해외선물 예탁금의 거래일을 확인할 수 없습니다.");
        date = days[0];
        var positions = await ReadFuturePositionsAsync(account, password, date, epoch, token).ConfigureAwait(false);
        var history = await ReadFutureOrdersAsync(account, password, date, epoch, token).ConfigureAwait(false);
        CheckEpoch(epoch);
        return new(account, epoch, beginning, positions, history)
        { TradeDay = date, Funds = cash.GroupBy(item => item.Currency).ToDictionary(group => group.Key, group => group.Min(x => x.Cash)) };
    }

    private async Task<(IReadOnlyDictionary<string, SupervisorPosition> Positions, decimal Cash)> ReadStockBalancesAsync(
        SupervisorAccount account, string password, long epoch, CancellationToken token)
    {
        var pages = await PagesAsync("CSPAQ12300", epoch, (q, _) => XingTrInput.Set(q, "CSPAQ12300InBlock1",
            ("RecCnt", "1"), ("AcntNo", account.Number), ("Pwd", password), ("BalCreTp", "0"), ("CmsnAppTpCode", "0"),
            ("D2balBaseQryTp", "0"), ("UprcTpCode", "0")), q =>
        {
            RequireAccount(Text(q, "CSPAQ12300OutBlock1", "AcntNo"), account);
            const string block = "CSPAQ12300OutBlock3";
            var rows = Enumerable.Range(0, q.GetBlockCount(block)).Select(i =>
            {
                var quantity = Integer(q, block, "BalQty", i);
                var cashHolding = Text(q, block, "LoanDt", i) is "" or "00000000";
                return new SupervisorPosition(StockSymbol(Text(q, block, "IsuNo", i)), quantity, 0,
                    cashHolding ? Math.Min(quantity, Integer(q, block, "SellAbleQty", i)) : 0,
                    Decimal(q, block, "AvrUprc", i));
            }).ToArray();
            return ((Rows: rows, Cash: Decimal(q, "CSPAQ12300OutBlock2", "MgnRat100pctOrdAbleAmt")), Next(q, q.ContinueKey));
        }, token, XingRequestPriority.Order).ConfigureAwait(false);
        return (Positions(pages.SelectMany(page => page.Rows)), pages[0].Cash);
    }

    private async Task<SupervisorBrokerOrder[]> ReadStockOrdersAsync(SupervisorAccount account, string password,
        DateOnly date, long epoch, CancellationToken token)
    {
        var pages = await PagesAsync("t0425", epoch, (q, cursor) => XingTrInput.Set(q, "t0425InBlock",
            ("accno", account.Number), ("passwd", password), ("expcode", ""), ("chegb", "0"), ("medosu", "0"),
            ("sortgb", "1"), ("cts_ordno", cursor ?? "")), q =>
        {
            const string block = "t0425OutBlock1";
            var rows = Enumerable.Range(0, q.GetBlockCount(block)).Select(i => Order(
                StockSymbol(Text(q, block, "expcode", i)), Text(q, block, "ordno", i), Text(q, block, "medosu", i),
                Integer(q, block, "qty", i), Decimal(q, block, "price", i), Integer(q, block, "ordrem", i),
                KoreaTime(date, Text(q, block, "ordtime", i)))).OfType<SupervisorBrokerOrder>().ToArray();
            return (rows, Next(q, Text(q, "t0425OutBlock", "cts_ordno")));
        }, token, XingRequestPriority.Order).ConfigureAwait(false);
        return UniqueOrders(pages.SelectMany(page => page));
    }

    private async Task<(DateOnly Day, string Currency, decimal Cash)[]> ReadFutureCashAsync(SupervisorAccount account,
        string password, long epoch, CancellationToken token)
    {
        var pages = await PagesAsync("CIDBQ03000", epoch, (q, _) => XingTrInput.Set(q, "CIDBQ03000InBlock1",
            ("RecCnt", "1"), ("AcntTpCode", "1"), ("AcntNo", account.Number), ("AcntPwd", password), ("TrdDt", "")), q =>
        {
            const string block = "CIDBQ03000OutBlock2";
            var rows = Enumerable.Range(0, q.GetBlockCount(block)).Select(i =>
            {
                RequireAccount(Text(q, block, "AcntNo", i), account);
                return (ParseDay(Text(q, block, "TrdDt", i)), Text(q, block, "CrcyObjCode", i).ToUpperInvariant(),
                    Decimal(q, block, "AbrdFutsOrdAbleAmt", i));
            }).ToArray();
            return (rows, Next(q, q.ContinueKey));
        }, token, XingRequestPriority.Order).ConfigureAwait(false);
        return pages.SelectMany(page => page).ToArray();
    }

    private async Task<IReadOnlyDictionary<string, SupervisorPosition>> ReadFuturePositionsAsync(SupervisorAccount account,
        string password, DateOnly date, long epoch, CancellationToken token)
    {
        var pages = await PagesAsync("CIDBQ01500", epoch, (q, _) => XingTrInput.Set(q, "CIDBQ01500InBlock1",
            ("RecCnt", "1"), ("AcntTpCode", "1"), ("AcntNo", account.Number), ("Pwd", password),
            ("QryDt", DateKey(date)), ("FcmAcntNo", "")), q =>
        {
            RequireAccount(Text(q, "CIDBQ01500OutBlock1", "AcntNo"), account);
            const string block = "CIDBQ01500OutBlock2";
            var rows = Enumerable.Range(0, q.GetBlockCount(block)).Select(i =>
            {
                var quantity = Integer(q, block, "BalQty", i);
                var symbol = Text(q, block, "IsuCodeVal", i);
                var price = Decimal(q, block, "PchsPrc", i);
                return Text(q, block, "BnsTpCode", i) switch
                {
                    "2" => new SupervisorPosition(symbol, quantity, 0, quantity, price),
                    "1" => new SupervisorPosition(symbol, 0, quantity, 0, price),
                    _ => throw new InvalidOperationException("해외선물 포지션 방향을 확인할 수 없습니다.")
                };
            }).ToArray();
            return (rows, Next(q, q.ContinueKey));
        }, token, XingRequestPriority.Order).ConfigureAwait(false);
        return Positions(pages.SelectMany(page => page));
    }

    private async Task<SupervisorBrokerOrder[]> ReadFutureOrdersAsync(SupervisorAccount account, string password,
        DateOnly date, long epoch, CancellationToken token)
    {
        var pages = await PagesAsync("CIDBQ01800", epoch, (q, _) => XingTrInput.Set(q, "CIDBQ01800InBlock1",
            ("RecCnt", "1"), ("AcntTpCode", "1"), ("AcntNo", account.Number), ("Pwd", password), ("OrdDt", DateKey(date)),
            ("ThdayTpCode", "0"), ("OrdStatCode", "0"), ("BnsTpCode", "0"), ("QryTpCode", "0")), q =>
        {
            RequireAccount(Text(q, "CIDBQ01800OutBlock1", "AcntNo"), account);
            const string block = "CIDBQ01800OutBlock2";
            var rows = Enumerable.Range(0, q.GetBlockCount(block)).Select(i =>
            {
                if (ParseDay(Text(q, block, "OrdDt", i)) != date)
                    throw new InvalidOperationException("해외선물 주문 응답의 거래일이 일치하지 않습니다.");
                return Order(Text(q, block, "IsuCodeVal", i), Text(q, block, "OvrsFutsOrdNo", i),
                    Text(q, block, "BnsTpCode", i), Integer(q, block, "OrdQty", i),
                    Decimal(q, block, "OvrsDrvtOrdPrc", i), Integer(q, block, "UnercQty", i),
                    KoreaTime(date, Text(q, block, "OrdTime", i)));
            }).OfType<SupervisorBrokerOrder>().ToArray();
            return (rows, Next(q, q.ContinueKey));
        }, token, XingRequestPriority.Order).ConfigureAwait(false);
        return UniqueOrders(pages.SelectMany(page => page));
    }

    private static SupervisorBrokerOrder? Order(string symbol, string number, string side, long quantity, decimal price,
        long remaining, DateTimeOffset? at)
    {
        var direction = side switch { "2" or "매수" => SupervisorOrderSide.Buy, "1" or "매도" => SupervisorOrderSide.Sell, _ => (SupervisorOrderSide?)null };
        var id = number.TrimStart('0');
        if (direction is null || symbol.Length == 0 || id.Length == 0)
        {
            if (remaining > 0) throw new InvalidOperationException("미체결 주문을 식별할 수 없습니다.");
            return null;
        }
        return new(symbol, id, direction.Value, quantity, price, remaining, at);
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
            if (cursor is not null && (!seen.Add(cursor) || rows.Count >= 20))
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

    private string Password(SupervisorAccount account) => account.Password is { Length: >= 1 and <= 8 } password
        ? password : login.RequirePassword();
    private void CheckEpoch(long epoch)
    {
        if (Epoch != epoch) throw new InvalidOperationException("조회 시작 후 Xing 로그인 세션이 변경되었습니다.");
    }

    private static void RequireAccount(string actual, SupervisorAccount account)
    {
        if (!XingAccountAccess.Matches(actual, account.Number))
            throw new InvalidOperationException("계좌 조회 응답이 선택 계좌와 일치하지 않습니다.");
    }

    private static string? Next(IXAQueryService q, string value) => !q.IsNext ? null :
        value.Trim() is { Length: > 0 } key ? key : throw new InvalidOperationException("TR 연속 조회 키가 없습니다.");
    private static string Text(IXAQueryService q, string block, string field, int row = 0) => q.GetFieldData(block, field, row).Trim();
    private static decimal Decimal(IXAQueryService q, string block, string field, int row = 0) =>
        decimal.TryParse(Text(q, block, field, row), NumberStyles.Number, CultureInfo.InvariantCulture, out var number) ? number :
            throw new InvalidOperationException($"{block}/{field} 시세 또는 계좌 응답 형식을 확인하세요.");
    private static long Integer(IXAQueryService q, string block, string field, int row = 0) =>
        long.TryParse(Text(q, block, field, row), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) && number >= 0 ? number :
            throw new InvalidOperationException($"{block}/{field} 수량 응답 형식을 확인하세요.");
    private static DateOnly KoreaDay(DateTimeOffset at) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, MarketTime.Seoul).Date);
    private static string DateKey(DateOnly date) => date.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
    private static DateOnly ParseDay(string value) => DateOnly.ParseExact(value, "yyyyMMdd", CultureInfo.InvariantCulture);
    private static DateTimeOffset? KoreaTime(DateOnly day, string time) =>
        time.Length >= 6 ? MarketReadState.KoreaTradeTime(DateKey(day), time[..6]) : null;
    private static string StockSymbol(string value) => value.Length == 7 && value[0] == 'A' ? value[1..] : value;
}
