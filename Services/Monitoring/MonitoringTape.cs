using System.Globalization;
using DumbTrader.Models;

namespace DumbTrader.Services;

// COM subscriptions are owned by the UI. Reads are also used by the background decision
// publisher and never access COM. This is the sole input path for monitor tick volumes.
internal sealed partial class MonitoringTape : IDisposable
{
    private const string Owner = "ai-monitoring";
    private readonly StockRealDataService? _stocks;
    private readonly OFutureRealDataService? _futures;
    private readonly IXASessionService? _session;
    private readonly TimeProvider _clock;
    private readonly MarketFeedCoordinator? _coordinator;
    private readonly object _gate = new();
    private readonly Dictionary<(string Market, string Symbol), Series> _series = [];
    private bool _connected;
    private bool _disposed;

    public MonitoringTape(StockRealDataService? stocks = null, OFutureRealDataService? futures = null,
        IXASessionService? session = null, TimeProvider? clock = null, MarketFeedCoordinator? coordinator = null)
    {
        _coordinator = coordinator;
        _stocks = stocks;
        _futures = futures;
        _session = session;
        _clock = clock ?? TimeProvider.System;
        _connected = session?.IsConnected ?? true;
        session?.AddLoginEventHandler(Login);
        session?.AddLogoutEventHandler(Disconnect);
        session?.AddDisconnectEventHandler(Disconnect);
        if (stocks != null)
        {
            stocks.RealDataUpdated += StockTrade;
            stocks.OrderBookUpdated += StockBook;
        }
        if (futures != null)
        {
            futures.RealDataUpdated += FutureTrade;
            futures.OrderBookUpdated += FutureBook;
        }
    }

    internal void Sync(IEnumerable<SupervisorInstrument> selected)
    {
        lock (_gate)
        {
            if (_disposed) return;
            var wanted = selected.Where(i => i.Market is "Stock" or "OFuture" && !string.IsNullOrWhiteSpace(i.Symbol))
                .DistinctBy(Key).ToDictionary(Key);
            _coordinator?.SyncPreviews(wanted.Values.ToArray());
            foreach (var (key, previous) in _series.ToArray())
            {
                if (wanted.TryGetValue(key, out var next) && previous.Matches(next)) continue;
                _series.Remove(key);
                Release(previous.Item);
            }
            foreach (var (key, item) in wanted)
            {
                if (!_series.TryGetValue(key, out var series))
                    _series.Add(key, series = new(item));
                if (_connected && !series.Active && series.RetryAfter <= _clock.GetUtcNow())
                    Subscribe(series);
            }
        }
    }

    private static (string Market, string Symbol) Key(SupervisorInstrument item) =>
        (item.Market, item.Symbol.ToUpperInvariant());

    private static MarketType Board(SupervisorInstrument item) =>
        item.Exchange == "KOSDAQ" ? MarketType.KOSDAQ : MarketType.KOSPI;

    private void Subscribe(Series series)
    {
        var item = series.Item;
        try
        {
            if (_coordinator?.HasFeed(item.Market) == true)
            {
                // Listen to the shared feed without retaining a separate registration after rotation.
                series.Active = true;
                series.Reconnecting = false;
                return;
            }
            if (item.Market == "Stock")
                _stocks?.SubscribeStockRealData(item.Symbol, Board(item), Owner, series.Reconnecting);
            else if (_futures != null)
            {
                _futures.SubscribeTrade(item.Symbol, Owner, series.Reconnecting);
                _futures.SubscribeOrderBook(item.Symbol, Owner, series.Reconnecting);
            }
            series.Active = true;
            series.Reconnecting = false;
            series.RetryAfter = default;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex.Message);
            Release(item);
            series.RetryAfter = _clock.GetUtcNow().AddSeconds(30);
        }
    }

    private void Release(SupervisorInstrument item)
    {
        if (_coordinator?.HasFeed(item.Market) == true) return;
        // Each feed has its own owner set. Always attempt both releases.
        static void TryRelease(Action action)
        {
            try { action(); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex.Message); }
        }
        if (item.Market == "Stock")
            TryRelease(() => _stocks?.UnsubscribeStockRealData(item.Symbol, Board(item), Owner));
        else
        {
            TryRelease(() => _futures?.UnsubscribeTrade(item.Symbol, Owner));
            TryRelease(() => _futures?.UnsubscribeOrderBook(item.Symbol, Owner));
        }
    }

    internal void Disconnect()
    {
        lock (_gate)
        {
            _connected = false;
            foreach (var series in _series.Values)
            {
                series.Active = false;
                series.Reconnecting = true;
            }
        }
    }

    internal void Login(string code, string message)
    {
        Disconnect();
        if (code != "0000") return;
        lock (_gate)
        {
            _connected = true;
            foreach (var series in _series.Values)
            {
                series.Reset("재연결");
                Subscribe(series);
            }
        }
    }

    internal void SetSession(SupervisorInstrument item, DateTimeOffset openedUtc, DateTimeOffset closedUtc)
    {
        if (item.Market != "OFuture" || openedUtc >= closedUtc) return;
        lock (_gate)
        {
            if (!_series.TryGetValue(Key(item), out var s) || !s.Matches(item) ||
                s.OpenedUtc > openedUtc || s.OpenedUtc == openedUtc && s.ClosedUtc == closedUtc) return;
            if (s.OpenedUtc.HasValue || s.StartedUtc < openedUtc || s.LastTradeAt >= closedUtc)
                s.Reset("세션 변경");
            s.OpenedUtc = openedUtc.ToUniversalTime();
            s.ClosedUtc = closedUtc.ToUniversalTime();
            s.SessionKnownAt = _clock.GetUtcNow();
        }
    }

    internal static DateTimeOffset? StockTime(string time, DateTimeOffset receivedUtc)
    {
        var day = MarketTime.KoreaDay(receivedUtc);
        if (!MarketTime.TryTime(day.ToString("yyyyMMdd", CultureInfo.InvariantCulture), time, out var local) ||
            !Regular(local) || !MarketTime.TryUtc(local, MarketTime.Seoul, out var at) || at > receivedUtc) return null;
        return at;
    }

    private static bool Regular(DateTime local) =>
        local.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) &&
        local.TimeOfDay >= TimeSpan.FromHours(9) && local.TimeOfDay <= TimeSpan.FromHours(15.5);

    internal static DateTimeOffset? FutureTradeTime(OFutureRealData trade, string exchange)
    {
        var zone = MarketTime.FutureZone(exchange);
        if (zone == null || !MarketTime.TryTime(trade.OverseasDate, trade.TradeTime, out var local) ||
            !MarketTime.TryTime(trade.KoreaDate, trade.KoreaTradeTime, out var kst) ||
            !MarketTime.TryUtc(local, zone, out var at) || !MarketTime.TryUtc(kst, MarketTime.Seoul, out var paired) ||
            at != paired) return null;
        return at;
    }

    // OVH provides no date or zone. Accept only an unambiguous match to the exchange or
    // Seoul clock of a contemporaneous, independently cross-checked OVC for this contract.
    internal static DateTimeOffset? FutureBookTime(string hotime, DateTimeOffset? pairedTradeUtc,
        string exchange, DateTimeOffset receivedUtc, DateTimeOffset? subsequentTradeReceipt = null)
    {
        var validatedAt = subsequentTradeReceipt ?? receivedUtc;
        if (validatedAt < receivedUtc || validatedAt-receivedUtc > TimeSpan.FromSeconds(2) ||
            pairedTradeUtc is not { } at || at > validatedAt || at < validatedAt.AddSeconds(-5) ||
            MarketTime.FutureZone(exchange) is not { } zone) return null;
        // The book changes independently of trades. Resolve its own second across midnight.
        // Never stamp an undated or delayed book with the PC's receipt time.
        if (hotime is not { Length: 6 } || !TimeOnly.TryParseExact(hotime, "HHmmss", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var time)) return null;
        DateTimeOffset? Match(TimeZoneInfo clock)
        {
            var local = TimeZoneInfo.ConvertTime(receivedUtc,clock).Date + time.ToTimeSpan();
            if (local > TimeZoneInfo.ConvertTime(receivedUtc,clock).DateTime) local = local.AddDays(-1);
            if (clock.IsAmbiguousTime(local) || !MarketTime.TryUtc(local,clock,out var candidate) ||
                candidate > receivedUtc || validatedAt-candidate > TimeSpan.FromSeconds(2) ||
                (candidate-at).Duration() > TimeSpan.FromSeconds(5)) return null;
            return candidate;
        }
        var exchangeTime = Match(zone);
        var koreaTime = Match(MarketTime.Seoul);
        if (exchangeTime != null && koreaTime != null && exchangeTime != koreaTime) return null;
        return exchangeTime ?? koreaTime;
    }

    internal void StockTrade(object? _, RealS3_K3_Data trade)
    {
        lock (_gate)
        {
            if (!TryActive("Stock", trade.shcode, out var s) ||
                trade.exchname is not ("" or "KRX")) return;
            var now = _clock.GetUtcNow();
            if (StockTime(trade.chetime, now) is not { } at)
            {
                s.Warn(now, "정규장 체결 시각 미확인");
                return;
            }
            s.Trade(at, now, trade.price, trade.cvolume, trade.volume, trade.msvolume, trade.mdvolume, trade.jnilvolume);
        }
    }

    internal void FutureTrade(object? _, OFutureRealData trade)
    {
        lock (_gate)
        {
            if (!TryActive("OFuture", trade.Symbol, out var s)) return;
            var now = _clock.GetUtcNow();
            if (FutureTradeTime(trade, s.Item.Exchange) is not { } at || at > now)
            {
                s.Warn(now, "현지·한국 체결 시각 미확인");
                return;
            }
            if (at < s.OpenedUtc || at >= s.ClosedUtc) return;
            if (trade.InvalidCounters || !ValidPrice(trade.Price))
            {
                s.Warn(now, "체결가·누적량 미확인");
                return;
            }
            s.Trade(at, now, (decimal)trade.Price, trade.TradeQuantity, trade.TotalQuantity,
                trade.BuyTradeQuantity, trade.SellTradeQuantity, 0);
        }
    }

    internal void StockBook(object? _, StockRealOrderBookData book)
    {
        lock (_gate)
        {
            if (!TryActive("Stock", book.shcode, out var s)) return;
            var now = _clock.GetUtcNow();
            if (StockTime(book.hotime, now) is not { } at) return;
            s.Depth(at, now, Array.ConvertAll(book.bidho10, x => (decimal)x), Array.ConvertAll(book.offerho10, x => (decimal)x),
                book.bidrem10, book.offerrem10, book.InvalidDepth);
        }
    }

    private static bool ValidPrice(double value) => value is > 0 and < 1e15;

    internal void FutureBook(object? _, OFutureOrderBook book)
    {
        lock (_gate)
        {
            if (!TryActive("OFuture", book.Symbol, out var s)) return;
            var now = _clock.GetUtcNow();
            if (now < s.OpenedUtc || now >= s.ClosedUtc) return;
            var at = FutureBookTime(book.Time, s.LastTradeAt, s.Item.Exchange, now);
            static decimal Price(double p) => ValidPrice(p) ? (decimal)p : 0;
            s.Depth(at, now, Array.ConvertAll(book.BidPrices, Price), Array.ConvertAll(book.AskPrices, Price),
                book.BidSizes, book.AskSizes, book.InvalidDepth);
        }
    }

    private bool TryActive(string market, string symbol, out Series series) =>
        _series.TryGetValue((market, symbol.ToUpperInvariant()), out series!) && series.Active && _connected;

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            Sync([]);
            _disposed = true;
        }
        _session?.RemoveLoginEventHandler(Login);
        _session?.RemoveLogoutEventHandler(Disconnect);
        _session?.RemoveDisconnectEventHandler(Disconnect);
        if (_stocks != null)
        {
            _stocks.RealDataUpdated -= StockTrade;
            _stocks.OrderBookUpdated -= StockBook;
        }
        if (_futures != null)
        {
            _futures.RealDataUpdated -= FutureTrade;
            _futures.OrderBookUpdated -= FutureBook;
        }
    }
}
