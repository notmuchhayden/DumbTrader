using System.Globalization;
using System.Windows;
using DumbTrader.Models;
using Microsoft.EntityFrameworkCore;

namespace DumbTrader.Services;

internal sealed partial class XingSupervisorBroker
{
    private int _futurePage;

    public async Task<SupervisorUniverse> ReadUniverseAsync(CancellationToken token)
    {
        var epoch = RequireEpoch();
        await using var db = await factory.CreateDbContextAsync(token).ConfigureAwait(false);
        var stockList = await db.Stocks.AsNoTracking().ToArrayAsync(token).ConfigureAwait(false);
        var contracts = await db.OFutureContracts.AsNoTracking().ToArrayAsync(token).ConfigureAwait(false);
        var market = stockList.Select(row => new SupervisorInstrument(MarketReadService.InstrumentId(row),
            "Stock", row.shcode, row.hname, "KRX", null)).Concat(contracts.Select(FutureInstrument).OfType<SupervisorInstrument>())
            .ToDictionary(row => row.Id, StringComparer.Ordinal);
        var readings = new List<SupervisorCandidate>();
        var failures = new List<string>();
        try
        {
            var stockMap = market.Values.Where(item => item.Market == "Stock").ToDictionary(item => item.Symbol);
            foreach (var venue in new[] { "1", "2" })
                readings.AddRange(await StockMoversAsync(venue, stockMap, epoch, token).ConfigureAwait(false));
        }
        catch (Exception ex) when (IsQueryFailure(ex, token)) { failures.Add("국내주식 시장 조회 지연"); }

        try
        {
            var day = KoreaDay(clock.GetUtcNow()).ToString("yyyy-MM", CultureInfo.InvariantCulture);
            var futureMap = market.Values.Where(row => row.Market == "OFuture" &&
                string.CompareOrdinal(row.ContractMonth, day) >= 0).ToDictionary(row => row.Symbol);
            var pages = futureMap.Values.OrderBy(row => row.ContractMonth).ThenBy(row => row.Exchange).ThenBy(row => row.Symbol)
                .Chunk(40).ToArray();
            if (pages.Length > 0)
            {
                var page = (int)((uint)(Interlocked.Increment(ref _futurePage) - 1) % (uint)pages.Length);
                var selected = pages[page];
                readings.AddRange(await FutureMoversAsync(selected, futureMap, epoch, token).ConfigureAwait(false));
                if (pages.Length > 1) failures.Add($"해외선물 순환 조회 {page + 1}/{pages.Length}");
            }
        }
        catch (Exception ex) when (IsQueryFailure(ex, token)) { failures.Add("해외선물 시장 조회 지연"); }

        CheckEpoch(epoch);
        return new(market, readings.GroupBy(row => row.Instrument.Id).Select(group => group.First()).ToArray(),
            failures.Count == 0 ? "시장 조회 완료" : string.Join(" · ", failures));
    }

    private Task<SupervisorCandidate[]> StockMoversAsync(string venue, Dictionary<string, SupervisorInstrument> markets,
        long epoch, CancellationToken token) => OnceAsync("t1452", epoch, q => XingTrInput.Set(q, "t1452InBlock",
        ("gubun", venue), ("jnilgubun", "0"), ("sdiff", "0"), ("ediff", "0"), ("jc_num", "0"),
        ("sprice", "0"), ("eprice", "0"), ("volume", "0"), ("idx", "0")),
        q => Scan(q, "t1452OutBlock1", "shcode", markets), token);

    private Task<SupervisorCandidate[]> FutureMoversAsync(SupervisorInstrument[] selected,
        Dictionary<string, SupervisorInstrument> markets, long epoch, CancellationToken token) =>
        OnceAsync("o3107", epoch, q =>
        {
            q.ClearBlockdata("o3107InBlock");
            q.SetBlockCount("o3107InBlock", selected.Length);
            for (var i = 0; i < selected.Length; i++) q.SetFieldData("o3107InBlock", "symbol", i, selected[i].Symbol);
        }, q => Scan(q, "o3107OutBlock", "symbol", markets), token);

    private static SupervisorCandidate[] Scan(IXAQueryService q, string block, string field,
        Dictionary<string, SupervisorInstrument> markets) => Enumerable.Range(0, q.GetBlockCount(block))
        .Select(i => markets.TryGetValue(Text(q, block, field, i), out var item)
            ? new SupervisorCandidate(item, Decimal(q, block, "price", i), Decimal(q, block, "diff", i),
                Integer(q, block, "volume", i)) : null).OfType<SupervisorCandidate>().ToArray();

    private static SupervisorInstrument? FutureInstrument(OFutureContract row)
    {
        var id = MarketReadService.InstrumentId(row);
        var marker = id.LastIndexOf('@');
        if (marker < 0 || MarketTime.FutureZone(row.ExchangeCode.Trim().ToUpperInvariant()) is null) return null;
        return new(id, "OFuture", row.Symbol, row.Name, row.ExchangeCode.Trim().ToUpperInvariant(), id[(marker + 1)..]);
    }

    public async Task<SupervisorQuote> ReadQuoteAsync(SupervisorInstrument instrument, int intervalMinutes, CancellationToken token)
    {
        var epoch = RequireEpoch();
        var stock = instrument.Market == "Stock";
        var zone = stock ? MarketTime.Seoul : MarketTime.FutureZone(instrument.Exchange)
            ?? throw new InvalidOperationException("거래소 시간대를 식별할 수 없습니다.");
        var bars = await BarsAsync(instrument, intervalMinutes, stock, zone, epoch, token).ConfigureAwait(false);
        return stock
            ? await StockQuoteAsync(instrument, bars, epoch, token).ConfigureAwait(false)
            : await FutureQuoteAsync(instrument, bars, zone, epoch, token).ConfigureAwait(false);
    }

    private Task<SupervisorBar[]> BarsAsync(SupervisorInstrument instrument, int minutes, bool stock,
        TimeZoneInfo zone, long epoch, CancellationToken token)
    {
        var code = stock ? "t8412" : "o3103";
        var count = minutes.ToString(CultureInfo.InvariantCulture);
        return OnceAsync(code, epoch, q =>
        {
            if (stock)
                XingTrInput.Set(q, "t8412InBlock", ("shcode", instrument.Symbol), ("ncnt", count), ("qrycnt", "60"),
                    ("nday", "0"), ("sdate", ""), ("stime", ""), ("edate", "99999999"), ("etime", ""),
                    ("cts_date", ""), ("cts_time", ""), ("comp_yn", "N"), ("krx_mmk_gubun", "K"));
            else
                XingTrInput.Set(q, "o3103InBlock", ("shcode", instrument.Symbol), ("ncnt", count),
                    ("readcnt", "60"), ("cts_date", ""), ("cts_time", ""));
        }, q =>
        {
            if (Text(q, code + "OutBlock", "shcode") != instrument.Symbol)
                throw new InvalidOperationException("분봉 조회 종목이 일치하지 않습니다.");
            var now = clock.GetUtcNow();
            var block = code + "OutBlock1";
            return Enumerable.Range(0, q.GetBlockCount(block)).Select(i =>
            {
                var opened = LocalAt(Text(q, block, "date", i), Text(q, block, "time", i), zone);
                var closed = opened?.AddMinutes(minutes);
                return closed is { } at && at <= now
                    ? new SupervisorBar(at, Decimal(q, block, "open", i), Decimal(q, block, "high", i),
                        Decimal(q, block, "low", i), Decimal(q, block, "close", i),
                        Integer(q, block, stock ? "jdiff_vol" : "volume", i)) : null;
            }).OfType<SupervisorBar>().Where(bar => bar.High >= bar.Low && bar.Close > 0 && bar.Volume > 0)
                .DistinctBy(bar => bar.ClosedAt).OrderBy(bar => bar.ClosedAt).ToArray();
        }, token);
    }

    private async Task<SupervisorQuote> StockQuoteAsync(SupervisorInstrument instrument, SupervisorBar[] bars,
        long epoch, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token).ConfigureAwait(false);
        var fund = await db.Stocks.AsNoTracking().AnyAsync(row => row.shcode == instrument.Symbol && row.etfgubun == "1", token)
            .ConfigureAwait(false);
        return await OnceAsync("t1101", epoch, q => XingTrInput.Set(q, "t1101InBlock", ("shcode", instrument.Symbol)), q =>
        {
            const string block = "t1101OutBlock";
            if (Text(q, block, "shcode") != instrument.Symbol) throw new InvalidOperationException("호가 조회 종목이 일치하지 않습니다.");
            var now = clock.GetUtcNow();
            var local = TimeZoneInfo.ConvertTime(now, MarketTime.Seoul);
            var price = Decimal(q, block, "price");
            var floor = Decimal(q, block, "dnlmtprice");
            var ceiling = Decimal(q, block, "uplmtprice");
            var at = KoreaTime(KoreaDay(now), Text(q, block, "hotime"));
            var book = Decimal(q, block, "bidho1") > 0 && Decimal(q, block, "offerho1") > 0;
            var sessionOpen = local.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) &&
                local.Hour >= 9 && local.TimeOfDay < TimeSpan.FromHours(15.5);
            return new SupervisorQuote(instrument, at ?? DateTimeOffset.MinValue, price, SupervisorOrderRules.StockTick(price, fund),
                "KRW", floor, ceiling, bars)
            { Tradable = at is not null && sessionOpen && book && floor > 0 && price >= floor && price <= ceiling, IsFund = fund };
        }, token).ConfigureAwait(false);
    }

    private Task<SupervisorQuote> FutureQuoteAsync(SupervisorInstrument instrument, SupervisorBar[] bars,
        TimeZoneInfo zone, long epoch, CancellationToken token) =>
        OnceAsync("o3105", epoch, q => XingTrInput.Set(q, "o3105InBlock", ("symbol", instrument.Symbol)), q =>
        {
            const string block = "o3105OutBlock";
            string Field(string name) => Text(q, block, name);
            var contract = FormattableString.Invariant($"{Integer(q, block, "LstngYr"):D4}-{Integer(q, block, "LstngM"):D2}");
            if (Field("Symbol") != instrument.Symbol || Field("ExchCd").ToUpperInvariant() != instrument.Exchange ||
                instrument.ContractMonth != contract)
                throw new InvalidOperationException("시세 조회의 해외선물 거래소·계약월이 일치하지 않습니다.");
            var now = clock.GetUtcNow();
            var opened = LocalAt(Field("OvsStrDay"), Field("OvsStrTm"), zone);
            var closed = LocalAt(Field("OvsEndDay"), Field("OvsEndTm"), zone);
            var at = LocalAt(Field("OvsDate"), Field("TrdTm"), zone);
            var lastDay = ParseDay(Field("MtrtDt"));
            var expiry = ParseDay(Field("FnlDlDt"));
            var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).Date);
            return new SupervisorQuote(instrument, at ?? DateTimeOffset.MinValue, Decimal(q, block, "TrdP"),
                Decimal(q, block, "UntPrc"), Field("CrncyCd").ToUpperInvariant(), 0, 0, bars)
            {
                Tradable = at is not null && opened <= now && now < closed && day < lastDay && day < expiry,
                EntryMargin = Math.Max(Decimal(q, block, "OpngMgn"), Decimal(q, block, "MntncMgn"))
            };
        }, token);

    public async Task<SupervisorDispatch> SubmitAsync(SupervisorAccountState account, SupervisorQuote quote,
        SupervisorScriptOrder order, Func<bool> stillCurrent, CancellationToken token)
    {
        var instrument = quote.Instrument;
        var password = Password(account.Account);
        var attempted = false;
        bool Current() => stillCurrent() && Epoch == account.Epoch;
        void Mark() => attempted = true;
        if (instrument.Market == "Stock")
        {
            var request = new CSPAT00600InBlock1
            {
                AcntNo = account.Account.Number, InptPwd = password, IsuNo = instrument.Symbol, OrdQty = order.Quantity,
                OrdPrc = (double)order.LimitPrice, BnsTpCode = order.Side == SupervisorOrderSide.Buy ? "2" : "1",
                OrdprcPtnCode = "00", MgntrnCode = "000", OrdCndiTpCode = "0"
            };
            var task = await Application.Current.Dispatcher.InvokeAsync(
                () => stocks.PlaceReviewedOrderAsync(request, Current, Mark, token), System.Windows.Threading.DispatcherPriority.Normal, token).Task.ConfigureAwait(false);
            var receipt = await task.ConfigureAwait(false);
            return new(attempted, receipt.OutBlock2?.OrdNo is > 0 and var number
                ? number.ToString(CultureInfo.InvariantCulture) : null);
        }

        await using var db = await factory.CreateDbContextAsync(token).ConfigureAwait(false);
        var row = await db.OFutureContracts.AsNoTracking().SingleOrDefaultAsync(value => value.Symbol == instrument.Symbol, token)
            .ConfigureAwait(false);
        if (row is null || FutureInstrument(row)?.Id != instrument.Id || row.CurrencyCode != quote.Currency ||
            string.IsNullOrWhiteSpace(row.ProductCode) || instrument.ContractMonth is null)
            return new(false, null);
        var requestFuture = new OFutureOrderRequest
        {
            OrderDate = DateKey(account.TradeDay), AccountNumber = account.Account.Number, Password = password,
            Symbol = instrument.Symbol, ExchangeCode = instrument.Exchange, CurrencyCode = quote.Currency,
            ProductCode = row.ProductCode, ProductTypeCode = "1", MaturityYearMonth = instrument.ContractMonth.Replace("-", ""),
            OrderTypeCode = "1", OrderPatternCode = "2", BuySellCode = order.Side == SupervisorOrderSide.Buy ? "2" : "1",
            Price = (double)order.LimitPrice, Quantity = order.Quantity
        };
        var dispatch = await Application.Current.Dispatcher.InvokeAsync(
            () => futures.PlaceGuardedOrderAsync(requestFuture, Current, Mark, token), System.Windows.Threading.DispatcherPriority.Normal, token).Task.ConfigureAwait(false);
        var result = await dispatch.ConfigureAwait(false);
        return new(attempted, long.TryParse(result.OrderNumber, out var id) && id > 0 ? id.ToString(CultureInfo.InvariantCulture) : null);
    }

    private static DateTimeOffset? LocalAt(string date, string time, TimeZoneInfo zone) =>
        time.Length >= 6 && MarketTime.TryTime(date, time[..6], out var local) && MarketTime.TryUtc(local, zone, out var utc) ? utc : null;

    private static bool IsQueryFailure(Exception ex, CancellationToken token) => !token.IsCancellationRequested &&
        ex is InvalidOperationException or TimeoutException or OperationCanceledException;
}
