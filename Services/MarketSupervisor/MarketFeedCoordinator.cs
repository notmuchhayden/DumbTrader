using System.Collections.Concurrent;
using System.Globalization;
using System.Windows;
using DumbTrader.Models;

namespace DumbTrader.Services;

internal sealed class MarketFeedCoordinator : IDisposable
{
    private const string OwnerName = "supervisor";

    private sealed record LiveTick(decimal Price, decimal BestBid, decimal BestAsk, DateTimeOffset ObservedAt);
    private sealed record SeededSeries(SupervisorQuote BaseQuote, DateTimeOffset SeededAtUtc, List<SupervisorBar> Bars);

    private readonly StockRealDataService? _stockFeed;
    private readonly OFutureRealDataService? _futureFeed;
    private readonly StockMinuteBarStore? _stockMinuteStore;
    private readonly TimeProvider _clock;
    private readonly object _subscriptionGate = new();
    private readonly Dictionary<string, SupervisorInstrument> _subscribed = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string Market, string Symbol), LiveTick> _latestTicks = new();
    private readonly ConcurrentDictionary<(string InstrumentId, int Interval), SeededSeries> _series = new();
    private readonly ConcurrentDictionary<(string Market, string Symbol, int Interval), long> _lastBucketNotified = new();
    private readonly ConcurrentDictionary<(string Symbol, string Date, string Time), StockMinuteBar> _pendingStockBars = new();
    private DateTimeOffset _nextStockFlushUtc = DateTimeOffset.MinValue;
    private int _flushingStockBars;
    private bool _disposed;

    public event Action<string, string, decimal, DateTimeOffset>? LiveTickObserved;
    public event Action<string, string, int>? BarCompleted;

    public MarketFeedCoordinator(
        StockRealDataService? stockFeed = null,
        OFutureRealDataService? futureFeed = null,
        StockMinuteBarStore? stockMinuteStore = null,
        TimeProvider? clock = null)
    {
        _stockFeed = stockFeed;
        _futureFeed = futureFeed;
        _stockMinuteStore = stockMinuteStore;
        _clock = clock ?? TimeProvider.System;

        if (_stockFeed is not null)
            _stockFeed.RealDataUpdated += OnStockRealData;
        if (_futureFeed is not null)
        {
            _futureFeed.RealDataUpdated += OnFutureRealData;
            _futureFeed.OrderBookUpdated += OnFutureOrderBook;
        }
    }

    public void SyncActiveInstruments(IEnumerable<SupervisorInstrument> activeInstruments)
    {
        if (_disposed || (_stockFeed is null && _futureFeed is null)) return;

        SupervisorInstrument[] toAdd;
        SupervisorInstrument[] toRemove;
        lock (_subscriptionGate)
        {
            var desired = activeInstruments
                .GroupBy(i => i.Id, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

            toAdd = desired.Values.Where(i => !_subscribed.ContainsKey(i.Id)).ToArray();
            toRemove = _subscribed.Values.Where(i => !desired.ContainsKey(i.Id)).ToArray();

            foreach (var item in toRemove) _subscribed.Remove(item.Id);
            foreach (var item in toAdd) _subscribed[item.Id] = item;
        }

        if (toAdd.Length == 0 && toRemove.Length == 0) return;

        void ApplyOnUi()
        {
            foreach (var item in toRemove)
            {
                try
                {
                    if (item.Market == "Stock" && _stockFeed is not null)
                    {
                        var marketType = item.Exchange == "KOSDAQ" ? MarketType.KOSDAQ : MarketType.KOSPI;
                        _stockFeed.UnsubscribeStockRealData(item.Symbol, marketType, OwnerName);
                    }
                    else if (item.Market == "OFuture" && _futureFeed is not null)
                    {
                        _futureFeed.UnsubscribeTrade(item.Symbol, OwnerName);
                        _futureFeed.UnsubscribeOrderBook(item.Symbol, OwnerName);
                    }
                }
                catch { }
            }

            foreach (var item in toAdd)
            {
                try
                {
                    if (item.Market == "Stock" && _stockFeed is not null)
                    {
                        var marketType = item.Exchange == "KOSDAQ" ? MarketType.KOSDAQ : MarketType.KOSPI;
                        _stockFeed.SubscribeStockRealData(item.Symbol, marketType, OwnerName);
                    }
                    else if (item.Market == "OFuture" && _futureFeed is not null)
                    {
                        _futureFeed.SubscribeTrade(item.Symbol, OwnerName);
                        _futureFeed.SubscribeOrderBook(item.Symbol, OwnerName);
                    }
                }
                catch { }
            }
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
            ApplyOnUi();
        else
            _ = dispatcher.BeginInvoke(ApplyOnUi);
    }

    public decimal? LatestPrice(string market, string symbol) =>
        _latestTicks.TryGetValue((market, symbol.ToUpperInvariant()), out var tick) && tick.Price > 0
            ? tick.Price
            : null;

    public void SeedQuote(SupervisorQuote quote, int intervalMinutes)
    {
        var copy = quote.Bars.OrderBy(b => b.ClosedAt).TakeLast(100).ToList();
        _series[(quote.Instrument.Id, intervalMinutes)] = new SeededSeries(quote, _clock.GetUtcNow(), copy);
        if (quote.LastPrice > 0)
        {
            _latestTicks[(quote.Instrument.Market, quote.Instrument.Symbol.ToUpperInvariant())] = new LiveTick(
                quote.LastPrice,
                quote.BestBid > 0 ? quote.BestBid : quote.LastPrice,
                quote.BestAsk > 0 ? quote.BestAsk : quote.LastPrice,
                quote.ObservedAt > DateTimeOffset.MinValue ? quote.ObservedAt : _clock.GetUtcNow());
        }
    }

    public bool TryBuildLiveQuote(SupervisorInstrument instrument, int intervalMinutes, DateTimeOffset now, out SupervisorQuote quote)
    {
        quote = default!;
        if (!_series.TryGetValue((instrument.Id, intervalMinutes), out var seeded))
            return false;
        if (now - seeded.SeededAtUtc > TimeSpan.FromSeconds(55))
            return false;
        if (!_latestTicks.TryGetValue((instrument.Market, instrument.Symbol.ToUpperInvariant()), out var tick))
            return false;
        if (now - tick.ObservedAt > TimeSpan.FromSeconds(45) || tick.Price <= 0)
            return false;

        SupervisorBar[] barsSnapshot;
        lock (seeded.Bars)
            barsSnapshot = EnsureCompletedBar(seeded.Bars, tick.Price, intervalMinutes, now, seeded.BaseQuote.Tradable);

        var tickSize = instrument.Market == "Stock"
            ? SupervisorOrderRules.StockTick(tick.Price, seeded.BaseQuote.IsFund)
            : seeded.BaseQuote.TickSize;

        quote = seeded.BaseQuote with
        {
            ObservedAt = tick.ObservedAt,
            LastPrice = tick.Price,
            TickSize = tickSize,
            BestBid = tick.BestBid > 0 ? tick.BestBid : tick.Price,
            BestAsk = tick.BestAsk > 0 ? tick.BestAsk : tick.Price,
            Bars = barsSnapshot
        };
        return true;
    }

    public static SupervisorQuote EnsureRecentCompletedBar(SupervisorQuote quote, int intervalMinutes, DateTimeOffset now)
    {
        if (!quote.Tradable || quote.Bars.Length == 0 || intervalMinutes <= 0)
            return quote;
        var list = quote.Bars.ToList();
        var updated = EnsureCompletedBar(list, quote.LastPrice, intervalMinutes, now, quote.Tradable);
        return updated.Length == quote.Bars.Length ? quote : quote with { Bars = updated };
    }

    private static SupervisorBar[] EnsureCompletedBar(List<SupervisorBar> bars, decimal fallbackPrice, int intervalMinutes,
        DateTimeOffset now, bool tradable)
    {
        if (!tradable || bars.Count == 0 || intervalMinutes <= 0)
            return bars.ToArray();

        var last = bars[^1];
        var span = TimeSpan.FromMinutes(intervalMinutes);
        var elapsed = now - last.ClosedAt;
        // 거래가 일시적으로 없는 종목에서 최대 3개 구간 이내 공백은 직전 종가 보합봉(거래량 0)으로 연결해 평가 교착 방지
        if (elapsed >= span && elapsed <= TimeSpan.FromMinutes(intervalMinutes * 3 + 5))
        {
            var carryPrice = last.Close > 0 ? last.Close : fallbackPrice;
            var nextClose = last.ClosedAt + span;
            while (nextClose <= now && bars.Count < 120)
            {
                bars.Add(new SupervisorBar(nextClose, carryPrice, carryPrice, carryPrice, carryPrice, 0));
                nextClose += span;
            }
            while (bars.Count > 100)
                bars.RemoveAt(0);
        }
        return bars.ToArray();
    }

    private void OnStockRealData(object? sender, RealS3_K3_Data data)
    {
        if (_disposed || string.IsNullOrWhiteSpace(data.shcode) || data.price <= 0) return;
        var symbol = data.shcode.Trim().ToUpperInvariant();
        var now = _clock.GetUtcNow();
        var price = (decimal)data.price;
        var bid = data.bidho > 0 ? (decimal)data.bidho : price;
        var ask = data.offerho > 0 ? (decimal)data.offerho : price;
        _latestTicks[("Stock", symbol)] = new LiveTick(price, bid, ask, now);

        RecordStockMinuteTick(symbol, data, now);
        NotifyIntervalsIfClosed("Stock", symbol, price, data.cvolume > 0 ? data.cvolume : 0, now);
        LiveTickObserved?.Invoke("Stock", symbol, price, now);
    }

    private void OnFutureRealData(object? sender, OFutureRealData data)
    {
        if (_disposed || string.IsNullOrWhiteSpace(data.Symbol) || data.Price <= 0 || !double.IsFinite(data.Price)) return;
        var symbol = data.Symbol.Trim().ToUpperInvariant();
        var now = _clock.GetUtcNow();
        var price = (decimal)data.Price;
        var previous = _latestTicks.GetValueOrDefault(("OFuture", symbol));
        _latestTicks[("OFuture", symbol)] = new LiveTick(
            price,
            previous?.BestBid is > 0 and var b ? b : price,
            previous?.BestAsk is > 0 and var a ? a : price,
            now);

        NotifyIntervalsIfClosed("OFuture", symbol, price, Math.Max(0, data.TradeQuantity), now);
        LiveTickObserved?.Invoke("OFuture", symbol, price, now);
    }

    private void OnFutureOrderBook(object? sender, OFutureOrderBook book)
    {
        if (_disposed || string.IsNullOrWhiteSpace(book.Symbol)) return;
        var symbol = book.Symbol.Trim().ToUpperInvariant();
        var bid = book.BidPrices.Length > 0 && book.BidPrices[0] > 0 ? (decimal)book.BidPrices[0] : 0m;
        var ask = book.AskPrices.Length > 0 && book.AskPrices[0] > 0 ? (decimal)book.AskPrices[0] : 0m;
        if (bid <= 0 && ask <= 0) return;
        var now = _clock.GetUtcNow();
        _latestTicks.AddOrUpdate(("OFuture", symbol),
            _ => new LiveTick(bid > 0 ? bid : ask, bid, ask, now),
            (_, existing) => existing with
            {
                BestBid = bid > 0 ? bid : existing.BestBid,
                BestAsk = ask > 0 ? ask : existing.BestAsk,
                ObservedAt = now
            });
    }

    private void NotifyIntervalsIfClosed(string market, string symbol, decimal price, long tradeVol, DateTimeOffset now)
    {
        foreach (var interval in new[] { 1, 5, 10 })
        {
            var spanTicks = TimeSpan.FromMinutes(interval).Ticks;
            var bucketCloseTicks = now.UtcTicks / spanTicks * spanTicks;
            var key = (market, symbol, interval);
            var prev = _lastBucketNotified.GetOrAdd(key, bucketCloseTicks);
            if (bucketCloseTicks > prev && _lastBucketNotified.TryUpdate(key, bucketCloseTicks, prev))
            {
                AppendCompletedLiveBar(market, symbol, interval, new DateTimeOffset(bucketCloseTicks, TimeSpan.Zero), price, tradeVol);
                BarCompleted?.Invoke(market, symbol, interval);
            }
        }
    }

    private void AppendCompletedLiveBar(string market, string symbol, int interval, DateTimeOffset closedAtUtc, decimal price, long volume)
    {
        foreach (var (seriesKey, seeded) in _series)
        {
            if (seriesKey.Interval != interval) continue;
            if (!string.Equals(seeded.BaseQuote.Instrument.Market, market, StringComparison.Ordinal) ||
                !string.Equals(seeded.BaseQuote.Instrument.Symbol, symbol, StringComparison.OrdinalIgnoreCase))
                continue;

            lock (seeded.Bars)
            {
                if (seeded.Bars.Count == 0 || seeded.Bars[^1].ClosedAt < closedAtUtc)
                {
                    var open = seeded.Bars.Count > 0 ? seeded.Bars[^1].Close : price;
                    seeded.Bars.Add(new SupervisorBar(
                        closedAtUtc,
                        open,
                        Math.Max(open, price),
                        Math.Min(open, price),
                        price,
                        volume));
                    if (seeded.Bars.Count > 100)
                        seeded.Bars.RemoveAt(0);
                }
            }
        }
    }

    private void RecordStockMinuteTick(string symbol, RealS3_K3_Data data, DateTimeOffset now)
    {
        if (_stockMinuteStore is null || data.chetime.Length < 4) return;
        var marketLocal = TimeZoneInfo.ConvertTime(now, MarketTime.Seoul);
        var dateKey = marketLocal.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var timeKey = data.chetime[..4];
        var key = (symbol, dateKey, timeKey);
        var vol = Math.Max(0, data.cvolume);

        _pendingStockBars.AddOrUpdate(key,
            _ => new StockMinuteBar(symbol, dateKey, timeKey, data.price, data.price, data.price, data.price, vol, false),
            (_, existing) => new StockMinuteBar(
                symbol,
                dateKey,
                timeKey,
                existing.Open,
                Math.Max(existing.High, data.price),
                Math.Min(existing.Low, data.price),
                data.price,
                existing.Volume + vol,
                existing.IsServer));

        if (now < _nextStockFlushUtc || Interlocked.CompareExchange(ref _flushingStockBars, 1, 0) != 0)
            return;

        _nextStockFlushUtc = now.AddSeconds(10);
        _ = Task.Run(async () =>
        {
            try
            {
                var batch = new List<StockMinuteBar>();
                foreach (var pendingKey in _pendingStockBars.Keys.ToArray())
                    if (_pendingStockBars.TryRemove(pendingKey, out var bar))
                        batch.Add(bar);
                if (batch.Count > 0)
                    await _stockMinuteStore.SaveAsync(batch, marketLocal.Date, prune: false).ConfigureAwait(false);
            }
            catch { }
            finally { Interlocked.Exchange(ref _flushingStockBars, 0); }
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_stockFeed is not null)
            _stockFeed.RealDataUpdated -= OnStockRealData;
        if (_futureFeed is not null)
        {
            _futureFeed.RealDataUpdated -= OnFutureRealData;
            _futureFeed.OrderBookUpdated -= OnFutureOrderBook;
        }
        SyncActiveInstruments([]);
    }
}
