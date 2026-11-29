using System.Globalization;
using System.Windows;
using System.Windows.Threading;
using DumbTrader.Models;
using Microsoft.EntityFrameworkCore;

namespace DumbTrader.Services;

internal sealed class XingStockReviewBroker(XingReviewSession session, MarketReadState market, XingAccountQueries queries,
    StockOrderService orders, StockLiveOrderLedger ledger, StockRealDataService feed,
    IDbContextFactory<DumbTraderDbContext> factory, TimeProvider clock)
    : IReviewedOrderBroker
{
    public string Market => "Stock";
    public string? Session => session.Key;
    public ReviewedAccount[] Accounts() => session.Accounts(Market);
    private const string SubscriptionOwner = "stock-order-review";
    private (string Symbol, MarketType Board, string Session)? _subscription;

    public async Task<LiveBrokerSnapshot> ReadAsync(ReviewedAccount account, RunTarget target, string password, CancellationToken token)
    {
        var id = Session ?? throw new MarketReadException("BROKER_OFFLINE", "Xing 모의 서버 로그인 상태를 확인하세요.");
        var known = await session.HasAccountAsync(account, token).ConfigureAwait(false);
        if (!known || account.Market != Market || string.IsNullOrWhiteSpace(password))
            throw new MarketReadException("BROKER_ACCOUNT", "로그인 세션의 계좌와 계좌 비밀번호를 확인하세요.");
        var local = TimeZoneInfo.ConvertTime(clock.GetUtcNow(), MarketTime.Seoul);
        var date = MarketTime.DateKey(local.Date);
        var symbol = target.Instrument.Symbol;
        await Application.Current.Dispatcher.InvokeAsync(() => FollowQuote(target, id),
            DispatcherPriority.Normal, token).Task.ConfigureAwait(false);

        var balances = await ReadBalancesAsync(id, account, symbol, password, token).ConfigureAwait(false);
        var balanceAt = clock.GetUtcNow();
        var history = await ReadOrdersAsync(id, account, password, date, token).ConfigureAwait(false);
        var quote = await ReadQuoteAsync(id, symbol, date, token).ConfigureAwait(false);
        await using var db = await factory.CreateDbContextAsync(token).ConfigureAwait(false);
        var product = await db.Stocks.AsNoTracking().SingleOrDefaultAsync(row => row.shcode == symbol, token).ConfigureAwait(false);
        var fund = product?.etfgubun is { Length: > 0 } kind && kind != "0";
        var tick = LiveOrderReviewService.StockPriceTick(quote.Price, fund);
        var now = clock.GetUtcNow();
        var last = market.LastTrade(Market, symbol);
        var regular = local.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) &&
            local.TimeOfDay >= TimeSpan.FromHours(9) && local.TimeOfDay < TimeSpan.FromHours(15.5);
        var recentTrade = last?.TradeAtUtc is { } traded && traded <= now.AddSeconds(1) &&
            now - traded < TimeSpan.FromSeconds(30) && now - last.ReceivedAtUtc < TimeSpan.FromSeconds(30);
        return new(id, DateOnly.FromDateTime(local.Date), balanceAt, id == Session && product is not null,
            regular && recentTrade && quote.HasBook, balances.Min(row => row.Cash), balances.Sum(row => row.Position),
            balances.Sum(row => row.Sellable), quote.Price, quote.At, tick, 0, history.SelectMany(page => page)
                .GroupBy(row => row.Number).Select(group => group.Last()).ToArray(), quote.Floor, quote.Ceiling, fund);
    }

    public async Task<LiveBrokerReceipt> SendAsync(ReviewedAccount account, LiveOrderProposal order, string password,
        Func<bool> stillValid, CancellationToken token)
    {
        if (Session != order.Session || !stillValid()) return new(false, null);
        var intent = new StockLiveOrder
        {
            IntentId = order.Id, Account = account.Number, TradeDate = order.TradeDay.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
            Symbol = order.Target.Instrument.Symbol, Strategy = order.SourceHash, Side = order.Side,
            DecisionUtc = order.CreatedAtUtc.UtcDateTime, Quantity = order.Quantity, LimitPrice = (long)order.LimitPrice
        };
        if (!await ledger.ReserveAsync(intent).ConfigureAwait(false)) return new(false, null);
        var attempted = false;
        try
        {
            var request = new CSPAT00600InBlock1
            {
                AcntNo = account.Number, InptPwd = password, IsuNo = intent.Symbol, BnsTpCode = intent.Side == "BUY" ? "2" : "1",
                OrdQty = intent.Quantity, OrdPrc = intent.LimitPrice, OrdprcPtnCode = "00", MgntrnCode = "000", OrdCndiTpCode = "0"
            };
            var dispatch = await Application.Current.Dispatcher.InvokeAsync(() =>
                orders.PlaceReviewedOrderAsync(request, stillValid, () => Volatile.Write(ref attempted, true), token),
                DispatcherPriority.Normal, token).Task.ConfigureAwait(false);
            var result = await dispatch.ConfigureAwait(false);
            var number = result.OutBlock2?.OrdNo is > 0 ? result.OutBlock2.OrdNo : (long?)null;
            if (Volatile.Read(ref attempted))
                await ledger.ConfirmSubmissionAsync(order.Id, number).ConfigureAwait(false);
            else await ledger.MarkNotSentAsync(order.Id).ConfigureAwait(false);
            return new(Volatile.Read(ref attempted), number);
        }
        catch
        {
            if (Volatile.Read(ref attempted)) await ledger.ConfirmSubmissionAsync(order.Id, null).ConfigureAwait(false);
            else await ledger.MarkNotSentAsync(order.Id).ConfigureAwait(false);
            throw;
        }
    }

    public Task RecordReconciliationAsync(Guid id, LiveBrokerOrder order) => ledger.ApplyReconciledOrderAsync(id, order);

    // Called on the Xing owner thread. Dashboards and model runs retain their own subscription owners.
    internal void ReleaseQuote()
    {
        if (_subscription is not { } previous) return;
        _subscription = null;
        feed.UnsubscribeStockRealData(previous.Symbol, previous.Board, SubscriptionOwner);
    }

    private void FollowQuote(RunTarget target, string key)
    {
        if (Session != key) return;
        var symbol = target.Instrument.Symbol;
        var board = target.Instrument.Kosdaq ? MarketType.KOSDAQ : MarketType.KOSPI;
        if (_subscription == (symbol, board, key)) return;
        var refresh = _subscription is { } old && old.Session != key && old.Symbol == symbol && old.Board == board;
        if (!refresh) ReleaseQuote();
        feed.SubscribeStockRealData(symbol, board, SubscriptionOwner, refresh);
        _subscription = (symbol, board, key);
    }

    public async Task<LiveBrokerReceipt> CancelAsync(ReviewedAccount account, LiveOrderProposal order, long brokerNumber,
        long remaining, string password, Func<bool> stillValid, CancellationToken token)
    {
        var attempted = false;
        var request = new CSPAT00800InBlock1
        {
            AcntNo = account.Number, InptPwd = password, IsuNo = order.Target.Instrument.Symbol,
            OrdQty = remaining, OrgOrdNo = brokerNumber
        };
        var dispatch = await Application.Current.Dispatcher.InvokeAsync(() =>
            orders.CancelReviewedOrderAsync(request, stillValid, () => Volatile.Write(ref attempted, true), token),
            DispatcherPriority.Normal, token).Task.ConfigureAwait(false);
        var result = await dispatch.ConfigureAwait(false);
        return new(Volatile.Read(ref attempted), result.OutBlock2?.OrdNo);
    }

    private Task<(long Cash, long Position, long Sellable)[]> ReadBalancesAsync(string sessionKey, ReviewedAccount account, string symbol,
        string password, CancellationToken token) =>
        queries.ReadAsync(sessionKey, "CSPAQ12300", (q, _) => Set(q, "CSPAQ12300InBlock1", ("RecCnt", "1"), ("AcntNo", account.Number),
                ("Pwd", password), ("BalCreTp", "0"), ("CmsnAppTpCode", "0"), ("D2balBaseQryTp", "0"), ("UprcTpCode", "0")),
            q =>
            {
                const string response = "CSPAQ12300OutBlock3";
                if (q.GetFieldData("CSPAQ12300OutBlock1", "AcntNo", 0).Trim() != account.Number)
                    throw new MarketReadException("BROKER_ACCOUNT", "잔고 응답의 계좌가 일치하지 않습니다.");
                var cash = Long(q, "CSPAQ12300OutBlock2", "MnyOrdAbleAmt", 0);
                long position = 0, sellable = 0;
                for (var index = 0; index < q.GetBlockCount(response); index++)
                {
                    string Field(string field) => q.GetFieldData(response, field, index).Trim();
                    if (Symbol(Field("IsuNo")) != symbol) continue;
                    position += Long(q, response, "BalQty", index);
                    if (Field("LoanDt") is "" or "00000000" && Long(q, response, "CrdtAmt", index) == 0)
                        sellable += Long(q, response, "SellAbleQty", index);
                }
                return ((cash, position, sellable), Continuation(q, q.ContinueKey));
            }, token);

    private Task<LiveBrokerOrder[][]> ReadOrdersAsync(string sessionKey, ReviewedAccount account, string password, string date, CancellationToken token) =>
        queries.ReadAsync(sessionKey, "t0425", (q, cursor) => Set(q, "t0425InBlock", ("accno", account.Number), ("passwd", password),
                ("expcode", ""), ("chegb", "0"), ("medosu", "0"), ("sortgb", "1"), ("cts_ordno", cursor ?? "")),
            q =>
            {
                const string response = "t0425OutBlock1";
                var result = new List<LiveBrokerOrder>();
                for (var index = 0; index < q.GetBlockCount(response); index++)
                {
                    string Field(string field) => q.GetFieldData(response, field, index).Trim();
                    if (long.TryParse(Field("orgordno"), out var original) && original > 0 && Long(q, response, "ordrem", index) == 0)
                        continue;
                    var number = Long(q, response, "ordno", index);
                    var qty = Long(q, response, "qty", index);
                    var remaining = Long(q, response, "ordrem", index);
                    var filled = Long(q, response, "cheqty", index);
                    var side = Field("medosu") switch { "매수" or "2" => "BUY", "매도" or "1" => "SELL", _ => "" };
                    var status = Field("status").Contains("거부", StringComparison.Ordinal) ? "rejected" : "observed";
                    var price = Long(q, response, "price", index);
                    var average = filled == 1 ? Long(q, response, "cheprice", index) : (long?)null;
                    var time = ParseKoreaTime(date, Field("ordtime"));
                    result.Add(new(number, Symbol(Field("expcode")), side, qty, price, filled, remaining, average,
                        time ?? DateTimeOffset.MinValue, status));
                }
                return (result.ToArray(), Continuation(q, q.GetFieldData("t0425OutBlock", "cts_ordno", 0)));
            }, token);

    private async Task<(decimal Price, DateTimeOffset At, decimal Floor, decimal Ceiling, bool HasBook)> ReadQuoteAsync(string sessionKey, string symbol,
        string date, CancellationToken token)
    {
        try
        {
            var result = await queries.ReadAsync(sessionKey, "t1101", (q, _) => Set(q, "t1101InBlock", ("shcode", symbol)),
                q =>
                {
                    const string response = "t1101OutBlock";
                    long Value(string field) => Long(q, response, field, 0);
                    var actual = q.GetFieldData(response, "shcode", 0).Trim();
                    var at = ParseKoreaTime(date, q.GetFieldData(response, "hotime", 0).Trim());
                    return ((Price: (decimal)Value("price"), At: at ?? DateTimeOffset.MinValue,
                        Floor: (decimal)Value("dnlmtprice"), Ceiling: (decimal)Value("uplmtprice"),
                        HasBook: actual == symbol && Value("offerho1") > 0 && Value("bidho1") > 0 &&
                            Value("offerrem1") > 0 && Value("bidrem1") > 0), (string?)null);
                }, token).ConfigureAwait(false);
            return result.Single();
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is InvalidOperationException or OperationCanceledException)
        {
            return (0, DateTimeOffset.MinValue, 0, 0, false);
        }
    }

    private static string? Continuation(IXAQueryService query, string value) => !query.IsNext ? null :
        string.IsNullOrWhiteSpace(value) ? throw new InvalidOperationException("연속 조회 키가 없습니다.") : value.Trim();

    private static DateTimeOffset? ParseKoreaTime(string date, string time) =>
        time.Length < 6 ? null : MarketReadState.KoreaTradeTime(date, time[..6]);

    private static long Long(IXAQueryService query, string block, string field, int index) =>
        long.TryParse(query.GetFieldData(block, field, index).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value : throw new InvalidOperationException($"{block}/{field} 조회 형식이 일치하지 않습니다.");

    private static void Set(IXAQueryService query, string block, params (string Field, string Value)[] values)
    {
        query.ClearBlockdata(block);
        foreach (var (field, value) in values) query.SetFieldData(block, field, 0, value);
    }

    private static string Symbol(string value) => value.Length == 7 && value[0] == 'A' ? value[1..] : value;
}
