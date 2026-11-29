using System.Globalization;
using System.Windows;
using System.Windows.Threading;
using DumbTrader.Models;
using Microsoft.EntityFrameworkCore;

namespace DumbTrader.Services;

internal sealed partial class XingFutureReviewBroker(XingReviewSession demo, XingAccountQueries queries, OFutureOrderService orders,
    OFutureRealDataService feed, MarketReadState market, IDbContextFactory<DumbTraderDbContext> factory, TimeProvider clock)
    : IReviewedOrderBroker
{
    private const string QuoteOwner = "future-demo-order-review";
    private (string Symbol, string Session)? _subscription;
    public string Market => "OFuture";
    public string? Session => demo.Key;
    public ReviewedAccount[] Accounts() => demo.Accounts(Market);

    internal sealed record ContractQuote(string InstrumentId, string Currency, decimal Price, decimal Tick, decimal TickValue,
        decimal Margin, DateOnly LastDay, DateTimeOffset Open, DateTimeOffset Close, DateTimeOffset LastTrade, DateTimeOffset Observed);

    public async Task<LiveBrokerSnapshot> ReadAsync(ReviewedAccount account, RunTarget target, string password, CancellationToken token)
    {
        var key = await EnsureAccountAsync(account, password, token).ConfigureAwait(false);
        var symbol = target.Instrument.Symbol;
        await Application.Current.Dispatcher.InvokeAsync(() => FollowQuote(symbol, key), DispatcherPriority.Normal, token)
            .Task.ConfigureAwait(false);
        var currency = target.Instrument.Currency;
        var cash = (await ReadCashAsync(key, account, password, token).ConfigureAwait(false)).SelectMany(page => page).ToArray();
        var cashAt = clock.GetUtcNow();
        var funds = cash.Where(row => row.Currency == currency).ToArray();
        var days = cash.Select(row => row.Day).Distinct().ToArray();
        var today = DailyResearchMemory.KoreaDay(cashAt);
        if (days.Length != 1 || Math.Abs(days[0].DayNumber - today.DayNumber) > 1)
            throw new MarketReadException("BROKER_ACCOUNT", "예탁금 응답의 거래일이 현재 해외선물 세션과 일치하지 않습니다.");
        var tradeDay = days[0];
        var positions = await ReadPositionsAsync(key, account, password, symbol, tradeDay, token).ConfigureAwait(false);
        var history = await ReadOrderRowsAsync(key, account, password, tradeDay, token).ConfigureAwait(false);
        var quote = await ReadContractAsync(key, target, token).ConfigureAwait(false);
        var now = clock.GetUtcNow();
        var trade = market.LastTrade(Market, symbol);
        var longs = positions.Sum(row => row.Long);
        var shorts = positions.Sum(row => row.Short);
        var complete = key == Session && funds.Length == 1 && (longs == 0 || shorts == 0);
        return new(key, tradeDay, cashAt, complete, AllowsTrading(target, quote, trade, now), funds.FirstOrDefault().Cash,
            longs - shorts, 0, quote.Price, quote.LastTrade, quote.Tick, quote.Margin, history,
            Currency: funds.Length == 1 ? currency : null, ContractMultiplier: quote.Tick > 0 ? quote.TickValue / quote.Tick : 0,
            MarginPerUnit: quote.Margin, MarginAtUtc: quote.Observed, VenueClosesAtUtc: quote.Close);
    }

    internal static bool AllowsTrading(RunTarget target, ContractQuote quote, MarketReadState.TradeObservation? observed,
        DateTimeOffset now)
    {
        var parts = target.InstrumentId.Split('/');
        if (parts.Length != 3 || MarketTime.FutureZone(parts[1]) is not { } zone ||
            quote.InstrumentId != target.InstrumentId || quote.Currency != target.Instrument.Currency || quote.Margin <= 0 ||
            quote.Tick <= 0 || quote.TickValue <= 0 ||
            (double)quote.Tick != target.Instrument.TickSize || (double)quote.TickValue != target.Instrument.TickValue)
            return false;
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).Date);
        return quote.Close > quote.Open && now >= quote.Open && now < quote.Close && day < quote.LastDay &&
            observed?.TradeAtUtc is { } at && (at - quote.LastTrade).Duration() <= TimeSpan.FromSeconds(10) &&
            now - observed.ReceivedAtUtc < TimeSpan.FromSeconds(10) && observed.ReceivedAtUtc <= now.AddSeconds(1);
    }

    public async Task<BrokerOrderHistory> ReadHistoryAsync(ReviewedAccount account, RunTarget target, DateOnly day,
        string password, CancellationToken token)
    {
        var key = await EnsureAccountAsync(account, password, token).ConfigureAwait(false);
        var history = await ReadOrderRowsAsync(key, account, password, day, token).ConfigureAwait(false);
        return new(key, day, clock.GetUtcNow(), key == Session, history);
    }

    public Task<LiveBrokerReceipt> SendAsync(ReviewedAccount account, LiveOrderProposal order, string password,
        Func<bool> stillValid, CancellationToken token) =>
        DispatchAsync(account, order, password, stillValid, token);

    public Task<LiveBrokerReceipt> CancelAsync(ReviewedAccount account, LiveOrderProposal order, long brokerNumber, long remaining,
        string password, Func<bool> stillValid, CancellationToken token) =>
        DispatchAsync(account, order, password, stillValid, token, original: brokerNumber);

    public Task<LiveBrokerReceipt> AmendLimitAsync(ReviewedAccount account, LiveOrderProposal order, ReviewedPriceChange change,
        string password, Func<bool> stillValid, CancellationToken token) =>
        DispatchAsync(account, order, password, stillValid, token, change.OriginalNumber, change.LimitPrice);

    private async Task<LiveBrokerReceipt> DispatchAsync(ReviewedAccount account, LiveOrderProposal order, string secret,
        Func<bool> stillValid, CancellationToken token, long? original = null, decimal? revisedPrice = null)
    {
        var key = Session;
        bool Permitted() => key is not null && Session == key && stillValid();
        if (!Permitted() || account.Market != Market || account.Key != order.AccountKey ||
            (original is null && order.Session != key)) return new(false, null);
        await using var db = await factory.CreateDbContextAsync(token).ConfigureAwait(false);
        var symbol = order.Target.Instrument.Symbol;
        var contract = await db.OFutureContracts.AsNoTracking().SingleOrDefaultAsync(row => row.Symbol == symbol, token).ConfigureAwait(false);
        if (contract is null || CreateDemoRequest(account, order, contract, secret, original, revisedPrice) is not { } request || !Permitted())
            return new(false, null);
        var attempted = false;
        void Attempt() => Volatile.Write(ref attempted, true);
        var dispatch = await Application.Current.Dispatcher.InvokeAsync(() => request.OrderTypeCode switch
        {
            "2" => orders.ModifyDemoReviewedOrderAsync(request, Permitted, Attempt, token),
            "3" => orders.CancelDemoReviewedOrderAsync(request, Permitted, Attempt, token),
            _ => orders.PlaceDemoReviewedOrderAsync(request, Permitted, Attempt, token)
        },
            DispatcherPriority.Normal, token).Task.ConfigureAwait(false);
        var receipt = await dispatch.ConfigureAwait(false);
        return new(Volatile.Read(ref attempted), long.TryParse(receipt.OrderNumber, out var number) && number > 0 ? number : null);
    }

    internal static OFutureOrderRequest? CreateDemoRequest(ReviewedAccount account, LiveOrderProposal order,
        OFutureContract contract, string password, long? original = null, decimal? revisedPrice = null)
    {
        if (account.Market != "OFuture" || order.AccountKey != account.Key || order.Side is not ("BUY" or "SELL") ||
            MarketReadService.InstrumentId(contract) != order.Target.InstrumentId ||
            contract.Symbol != order.Target.Instrument.Symbol || contract.CurrencyCode.Trim() != order.Target.Instrument.Currency ||
            string.IsNullOrWhiteSpace(contract.ProductCode) || original is <= 0 || revisedPrice is <= 0 ||
            (revisedPrice is not null && original is null) ||
            !int.TryParse(contract.MaturityYear, out var year) || !int.TryParse(contract.MaturityMonth, out var month))
            return null;
        return new()
        {
            AccountNumber = account.Number, Password = password, Symbol = contract.Symbol, ExchangeCode = contract.ExchangeCode,
            OrderDate = order.TradeDay.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
            CurrencyCode = contract.CurrencyCode, ProductCode = contract.ProductCode, ProductTypeCode = "1",
            MaturityYearMonth = FormattableString.Invariant($"{year:D4}{month:D2}"),
            OrderTypeCode = original is null ? "1" : revisedPrice is null ? "3" : "2", OrderPatternCode = "2",
            BuySellCode = order.Side == "BUY" ? "2" : "1", Price = (double)(revisedPrice ?? order.LimitPrice), Quantity = order.Quantity,
            OriginalOrderNumber = original?.ToString("D10", CultureInfo.InvariantCulture) ?? ""
        };
    }

    private async Task<string> EnsureAccountAsync(ReviewedAccount account, string password, CancellationToken token)
    {
        var key = Session ?? throw new MarketReadException("BROKER_OFFLINE", "Xing 모의 서버 로그인이 필요합니다.");
        if (account.Market != Market || string.IsNullOrWhiteSpace(password) ||
            !await demo.HasAccountAsync(account, token).ConfigureAwait(false) || Session != key)
            throw new MarketReadException("BROKER_ACCOUNT", "로그인 세션의 해외선물 모의 계좌와 계좌 비밀번호를 확인하세요.");
        return key;
    }

    internal void ReleaseQuote()
    {
        if (_subscription is not { } prior) return;
        _subscription = null;
        feed.UnsubscribeTrade(prior.Symbol, QuoteOwner);
    }

    private void FollowQuote(string symbol, string key)
    {
        if (Session != key || _subscription == (symbol, key)) return;
        var refresh = _subscription is { } prior && prior.Symbol == symbol && prior.Session != key;
        if (!refresh) ReleaseQuote();
        if (feed.SubscribeTrade(symbol, QuoteOwner, refresh)) _subscription = (symbol, key);
    }
}
