using System.Collections.Concurrent;
using System.Globalization;
using System.Windows;
using DumbTrader.Models;

namespace DumbTrader.Services;

internal sealed partial class MarketFeedCoordinator : IDisposable
{
    private const string OwnerName = "supervisor";

    private sealed record LiveTick(decimal Price, DateTimeOffset ObservedAt);
    private readonly ConcurrentDictionary<string, StockDepth> _entryDepth = new();
    internal StockDepth? LatestEntryDepth(string symbol,long epoch) =>
        _entryDepth.TryGetValue(symbol,out var depth) && depth.Epoch == epoch ? depth : null;

    private sealed record Book(decimal Bid, decimal Ask, DateTimeOffset At);
    private sealed class Bucket
    {
        internal long? Epoch;
        internal readonly Queue<SupervisorBar> Closed = new();
        internal SupervisorBar? Bar;
        internal bool CompleteFromStart;
        internal DateTimeOffset FirstAt;
        internal DateTimeOffset LastAt;
    }
    private sealed class SeededSeries(SupervisorQuote initial)
    {
        public SupervisorQuote BaseQuote = initial;
        public DateTimeOffset SeededAtUtc;
        public List<SupervisorBar> Bars { get; } = [];
        public Dictionary<DateTimeOffset, SupervisorBar> Provisional { get; } = [];
    }
    private long _barsChecked, _barsCorrected;
    internal (long Checked, long Corrected) BarChecks => (Interlocked.Read(ref _barsChecked), Interlocked.Read(ref _barsCorrected));

    private readonly StockRealDataService? _stockFeed;
    private readonly OFutureRealDataService? _futureFeed;
    private readonly StockMinuteBarStore? _stockMinuteStore;
    private readonly TimeProvider _clock;
    private readonly PerformanceMarketRecorder? _recorder;
    private readonly ConcurrentDictionary<string,(SupervisorInstrument Item,DateTimeOffset Until)> _interest=new();
    internal void ObserveResearch(IEnumerable<SupervisorInstrument> items,DateTimeOffset until)
    {
        foreach(var item in items.Where(Eligible))_interest.AddOrUpdate(item.Id,(item,until),(_,prior)=>prior.Until>=until?prior:(item,until));
    }
    private sealed class FutureReception(DateTimeOffset started)
    {
        public readonly DateTimeOffset Started = started;
        public volatile string Trade = "등록 대기", Book = "등록 대기";
        public long Trades, Books, LastTrade, LastBook;
    }
    private readonly ConcurrentDictionary<string, FutureReception> _reception = new(StringComparer.OrdinalIgnoreCase);

    internal string FutureDiagnostics(string symbol, DateTimeOffset now)
    {
        if (!_reception.TryGetValue(symbol, out var state))
            return _futureFeed is null ? "OVC·OVH 실시간 서비스 없음" : "OVC·OVH 분석 구독 미등록";
        string Age(long ticks) => ticks == 0 ? "미수신" :
            $"최근 {Math.Max(0, (now.UtcTicks - ticks) / (double)TimeSpan.TicksPerSecond):F1}초 전";
        return $"구독 경과 {Math.Max(0, (now - state.Started).TotalSeconds):F1}초 · " +
            $"OVC 체결 {state.Trade} {Interlocked.Read(ref state.Trades)}건 ({Age(Interlocked.Read(ref state.LastTrade))}) · " +
            $"OVH 호가 {state.Book} {Interlocked.Read(ref state.Books)}건 ({Age(Interlocked.Read(ref state.LastBook))})";
    }

    private readonly ConcurrentDictionary<string,(SupervisorInstrument Item,DateTimeOffset Until)> _analysisInterest = new();
    private readonly ConcurrentDictionary<(string Market, string Symbol), (long? Epoch, SupervisorBook Book)> _analysisBooks = new();
    private readonly XingQueryExecutor? _executor;
    private readonly MarketReadState? _watchlists;
    private bool Eligible(SupervisorInstrument item) =>
        !item.IsWatchlist && _watchlists?.IsManual(item.Market, item.Symbol) != true;

    internal void RefreshWatchlists()
    {
        SyncActiveInstruments(null);
    }

    private SupervisorInstrument[] _active = [];
    internal void ClearResearch()
    {
        _interest.Clear();
        _analysisInterest.Clear();
        lock (_subscriptionGate) _decisions = new();
        Explore([],[]);
        // Keep current-session market data when only the analysis settings change.
    }

    internal void RetainProtected()
    {
        SupervisorInstrument[] remaining;
        lock (_subscriptionGate) remaining = _active.Where(i => _protectedIds.Contains(i.Id)).ToArray();
        SyncActiveInstruments(remaining);
    }

    internal void RetainMarkets(IReadOnlySet<string> markets)
    {
        SupervisorInstrument[] remaining;
        lock (_subscriptionGate) remaining = _active.Where(i => markets.Contains(i.Market)).ToArray();
        SyncActiveInstruments(remaining);
    }

    internal bool FreshMinute(SupervisorInstrument item,long epoch,DateTimeOffset now)
    {
        if (item.Market!="Stock") return false;
        var closed=AnalysisBars(item,1,epoch,now);
        return closed.Length>=11 && now-closed[^1].ClosedAt<TimeSpan.FromMinutes(1) &&
            closed.TakeLast(11).Select((b,i)=>b.Volume>0 && b.ClosedAt==closed[^1].ClosedAt.AddMinutes(i-10)).All(ok=>ok);
    }

    internal SupervisorInstrument[] AnalysisTargets(string market) =>
        _analysisInterest.Values.Where(v => v.Item.Market == market && Eligible(v.Item) && v.Until > _clock.GetUtcNow())
            .Select(v => v.Item).ToArray();

    internal void TrackAnalysis(IEnumerable<SupervisorInstrument> items, DateTimeOffset until)
    {
        foreach (var item in items.Where(Eligible))
            _analysisInterest.AddOrUpdate(item.Id, (item, until), (_, old) => old.Until >= until ? old : (item, until));
        SyncActiveInstruments(null);
    }

    internal SupervisorBook? AnalysisBook(SupervisorInstrument item, long epoch) =>
        _analysisBooks.TryGetValue((item.Market, item.Symbol.ToUpperInvariant()), out var entry) &&
        (_executor is null || entry.Epoch == epoch) ? entry.Book : null;

    internal event Action? AnalysisBookChanged;

    internal void RecordAnalysisBook(string market, string symbol, decimal bid, decimal ask,
        DateTimeOffset? at, DateTimeOffset received, string source)
    {
        var book = new SupervisorBook(bid, ask, at, received, source, source == "시세 조회" ? "기존 시세" : "실시간 수신");
        var next = (_executor?.SessionEpoch, book);
        _analysisBooks.AddOrUpdate((market, symbol), next, (_, old) =>
            old.Epoch == next.Item1 && (old.Book.ReceivedUtc > received ||
                source == "시세 조회" && old.Book.Status == "실시간 수신" && old.Book.Recent(received) ||
                old.Book.AsOfUtc > at && old.Book.ReceivedUtc >= received.AddSeconds(-5)) ? old : next);
        AnalysisBookChanged?.Invoke();
    }
    private readonly object _subscriptionGate = new();
    private readonly Dictionary<string, SupervisorInstrument> _subscribed = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SupervisorInstrument> _registered = new(StringComparer.Ordinal);
    private SupervisorInstrument[] _previews = [];
    internal void SyncPreviews(SupervisorInstrument[] items)
    {
        lock (_subscriptionGate)
        {
            if (_previews.SequenceEqual(items)) return;
            _previews = items;
        }
        SyncActiveInstruments(null);
    }

    internal HashSet<string> RegisteredIds(string market)
    {
        lock (_subscriptionGate) return _registered.Values.Where(i => i.Market == market)
            .Select(i => i.Id).ToHashSet();
    }

    internal bool HasFeed(string market) => market == "Stock" ? _stockFeed != null : _futureFeed != null;
    private readonly ConcurrentDictionary<(string Market, string Symbol), LiveTick> _latestTicks = new();
    private readonly ConcurrentDictionary<(string InstrumentId, int Interval), SeededSeries> _series = new();
    private readonly ConcurrentDictionary<(string Market, string Symbol), Book> _books = new();
    // Receipt time on its own is insufficient to pass an AI spread recheck.
    private readonly ConcurrentDictionary<(string Market, string Symbol), Book> _reviewBooks = new();
    private readonly ConcurrentDictionary<string, string> _futureExchanges = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _futureTimes = new();
    private readonly ConcurrentDictionary<(string Market, string Symbol, int Interval), Bucket> _buckets = new();
    private readonly ConcurrentDictionary<(string Symbol, string Date, string Time), StockMinuteBar> _pendingStockBars = new();
    private DateTimeOffset _nextStockFlushUtc = DateTimeOffset.MinValue;
    private int _flushingStockBars;
    private bool _disposed;

    internal event Action<FeedSample>? Sample;
    internal event Action<bool>? RegistrationsChanged;
    public event Action<string, string, decimal, DateTimeOffset>? LiveTickObserved;
    public event Action<string, string, int, SupervisorBar>? BarCompleted;

    internal (decimal Bid, decimal Ask, DateTimeOffset At)? LatestBook(string market, string symbol) =>
        _books.TryGetValue((market, symbol), out var book) ? (book.Bid, book.Ask, book.At) : null;

    internal (decimal Bid, decimal Ask, DateTimeOffset At)? RecheckBook(string market, string symbol) =>
        _reviewBooks.TryGetValue((market, symbol), out var book) ? (book.Bid, book.Ask, book.At) : null;

    public MarketFeedCoordinator(
        StockRealDataService? stockFeed = null,
        OFutureRealDataService? futureFeed = null,
        StockMinuteBarStore? stockMinuteStore = null,
        TimeProvider? clock = null, PerformanceMarketRecorder? recorder = null, XingQueryExecutor? executor = null,
        MarketReadState? watchlists = null)
    {
        _recorder=recorder;
        _executor = executor;
        _watchlists = watchlists;
        _stockFeed = stockFeed;
        _futureFeed = futureFeed;
        _stockMinuteStore = stockMinuteStore;
        _clock = clock ?? TimeProvider.System;

        if (_stockFeed is not null)
        {
            _stockFeed.RealDataUpdated += OnStockRealData;
            _stockFeed.OrderBookUpdated += OnStockOrderBook;
        }
        if (_futureFeed is not null)
        {
            _futureFeed.RealDataUpdated += OnFutureRealData;
            _futureFeed.OrderBookUpdated += OnFutureOrderBook;
        }
    }

    internal bool IsSelected(SupervisorInstrument item)
    {
        lock (_subscriptionGate) return _subscribed.ContainsKey(item.Id);
    }

    public void SyncActiveInstruments(IEnumerable<SupervisorInstrument>? activeInstruments, HashSet<string>? protectedIds = null,
        FeedDecisions? decisions = null)
    {
        if (_disposed) return;

        lock (_subscriptionGate)
        {
            foreach(var row in _interest.Where(p=>p.Value.Until <= _clock.GetUtcNow() || !Eligible(p.Value.Item)))_interest.TryRemove(row);
            var targets=_interest.Values.Select(v=>v.Item).ToArray();
            _recorder?.WatchResearch(targets);
            _active = (activeInstruments ?? _active).Where(Eligible).ToArray();
            foreach (var row in _analysisInterest.Where(p => p.Value.Until <= _clock.GetUtcNow() || !Eligible(p.Value.Item)))
                _analysisInterest.TryRemove(row);
            if (_stockFeed is null && _futureFeed is null) return;
            if (decisions != null) _decisions = decisions;
            if (protectedIds != null) _protectedIds = protectedIds;
            else if (activeInstruments != null) _protectedIds.IntersectWith(_active.Select(i => i.Id));
            var desired = SelectTargets(_active, _analysisInterest.Values.Select(v => v.Item),
                _scouts.Where(i => _scalpMarkets.Contains(i.Market) && Eligible(i)), targets.Concat(_previews.Where(Eligible)),
                _protectedIds, _rank, _decisions, _limits,_subscribed.Keys.ToHashSet(StringComparer.Ordinal)).Where(i => HasFeed(i.Market))
                .ToDictionary(i => i.Id,StringComparer.Ordinal);
            foreach (var (key,item) in _exploring)
                if (!_scalpMarkets.Contains(item.Market) || !desired.ContainsKey(item.Id))
                {
                    _exploring.TryRemove(key,out _);
                    _liveMovers.TryRemove(item.Id,out _);
                }
            foreach (var item in desired.Values.Where(i => _scalpMarkets.Contains(i.Market)))
                _exploring[(item.Market,item.Symbol)] = item;
            var now = _clock.GetUtcNow();
            _subscribed.Clear();
            foreach (var item in desired.Values)
                if (_failures.GetValueOrDefault(item.Id).Retry <= now) _subscribed[item.Id] = item;
            if (_registered.Count == _subscribed.Count && _registered.Keys.All(_subscribed.ContainsKey)) return;
        }

        void ApplyOnUi()
        {
            // A settings save on the UI thread can overtake queued background changes.
            // Always reconcile the latest selection against registrations actually made.
            SupervisorInstrument[] toRemove, toAdd;
            lock (_subscriptionGate)
            {
                toRemove = _registered.Values.Where(i => !_subscribed.ContainsKey(i.Id)).ToArray();
                toAdd = _subscribed.Values.Where(i => !_registered.ContainsKey(i.Id)).ToArray();
            }
            foreach (var item in toRemove)
            {
                _books.TryRemove((item.Market, item.Symbol), out _);
                if (item.Market == "Stock") _entryDepth.TryRemove(item.Symbol,out _);
                _analysisBooks.TryRemove((item.Market, item.Symbol), out _);
                _reviewBooks.TryRemove((item.Market, item.Symbol), out _);
                if (item.Market == "OFuture")
                {
                    _reception.TryRemove(item.Symbol, out _);
                    if (!_exploring.ContainsKey((item.Market,item.Symbol))) _futureExchanges.TryRemove(item.Symbol, out _);
                    _futureTimes.TryRemove(item.Symbol, out _);
                }
                _latestTicks.TryRemove((item.Market, item.Symbol), out _);
                foreach (var interval in new[] { 1, 3, 5, 10 })
                {
                    _buckets.TryRemove((item.Market, item.Symbol, interval), out _);
                    _series.TryRemove((item.Id, interval), out _);
                }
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
                catch { Interlocked.Increment(ref _failed); }
                lock (_subscriptionGate) _registered.Remove(item.Id);
            }

            foreach (var item in toAdd)
            {
                lock (_subscriptionGate)
                    if (!Eligible(item) || !_subscribed.ContainsKey(item.Id)) continue;
                try
                {
                    if (item.Market == "Stock" && _stockFeed is not null)
                    {
                        var marketType = item.Exchange == "KOSDAQ" ? MarketType.KOSDAQ : MarketType.KOSPI;
                        _stockFeed.SubscribeStockRealData(item.Symbol, marketType, OwnerName);
                    }
                    else if (item.Market == "OFuture" && _futureFeed is not null)
                    {
                        _futureExchanges[item.Symbol] = item.Exchange;
                        var status = _reception[item.Symbol] = new FutureReception(_clock.GetUtcNow());
                        string Subscribe(Func<bool> register)
                        {
                            try { return register() ? "등록" : "거부"; }
                            catch (Exception ex) { return $"실패({ex.GetType().Name})"; }
                        }
                        status.Trade = Subscribe(() => _futureFeed.SubscribeTrade(item.Symbol, OwnerName));
                        status.Book = Subscribe(() => _futureFeed.SubscribeOrderBook(item.Symbol, OwnerName));
                        if (status.Trade != "등록" || status.Book != "등록")
                        {
                            _futureFeed.UnsubscribeTrade(item.Symbol, OwnerName);
                            _futureFeed.UnsubscribeOrderBook(item.Symbol, OwnerName);
                            throw new InvalidOperationException("해외선물 부분 구독");
                        }
                    }
                }
                catch
                {
                    lock (_subscriptionGate)
                    {
                        _subscribed.Remove(item.Id);
                        var attempts = Math.Min(6,_failures.GetValueOrDefault(item.Id).Count+1);
                        _failures[item.Id]=(attempts,_clock.GetUtcNow().AddSeconds((1<<attempts)+Random.Shared.NextDouble()));
                    }
                    Interlocked.Increment(ref _failed);
                    continue;
                }
                lock (_subscriptionGate)
                {
                    _registered[item.Id] = item;
                    _failures.Remove(item.Id);
                }
            }
            if (toRemove.Length != 0 || toAdd.Length != 0)
            {
                bool addedActive;
                lock (_subscriptionGate)
                    addedActive = toAdd.Any(i => _registered.ContainsKey(i.Id) && _active.Any(a => a.Id == i.Id));
                RegistrationsChanged?.Invoke(addedActive);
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
        var series = _series.GetOrAdd((quote.Instrument.Id, intervalMinutes), _ => new SeededSeries(quote));
        lock (series.Bars)
        {
            foreach (var bar in copy)
            {
                if (!series.Provisional.Remove(bar.ClosedAt, out var local)) continue;
                Interlocked.Increment(ref _barsChecked);
                if (local != bar) Interlocked.Increment(ref _barsCorrected);
            }
            var merged = copy.Concat(series.Bars).DistinctBy(b => b.ClosedAt).OrderBy(b => b.ClosedAt).TakeLast(100).ToArray();
            series.Bars.Clear();
            series.Bars.AddRange(merged);
            if (merged.Length > 0)
                foreach (var stale in series.Provisional.Keys.Where(t => t < merged[0].ClosedAt).ToArray()) series.Provisional.Remove(stale);
            series.BaseQuote = quote;
            series.SeededAtUtc = _clock.GetUtcNow();
        }
        var key = (quote.Instrument.Market, quote.Instrument.Symbol.ToUpperInvariant());
        if (quote.LastPrice > 0)
            _latestTicks.AddOrUpdate(key, new LiveTick(quote.LastPrice, quote.ObservedAt),
                (_, old) => old.ObservedAt >= quote.ObservedAt ? old : new(quote.LastPrice, quote.ObservedAt));
        if (quote.BookObservedAt is { } at)
        {
            ObserveBook(key, quote.BestBid, quote.BestAsk, at);
            RecordAnalysisBook(key.Market, key.Item2, quote.BestBid, quote.BestAsk, at, _clock.GetUtcNow(), "시세 조회");
            ObserveReviewBook(key, quote.BestBid, quote.BestAsk, at);
        }
    }

    private void ObserveReviewBook((string Market, string Symbol) key, decimal bid, decimal ask, DateTimeOffset? at)
    {
        if (at is null)
        {
            _reviewBooks.TryRemove(key, out _);
            return;
        }
        var book = new Book(bid, ask, at.Value);
        _reviewBooks.AddOrUpdate(key, book, (_, old) => old.At > at ? old : book);
    }

    private void ObserveBook((string Market, string Symbol) key, decimal bid, decimal ask, DateTimeOffset at)
    {
        var book = new Book(bid, ask, at);
        _books.AddOrUpdate(key, book, (_, old) => old.At > at ? old : book);
    }

    internal SupervisorQuote WithLatestBook(SupervisorQuote quote)
    {
        if (!_books.TryGetValue((quote.Instrument.Market, quote.Instrument.Symbol.ToUpperInvariant()), out var book)) return quote;
        return quote with { BestBid = book.Bid, BestAsk = book.Ask, BookObservedAt = book.At };
    }

    public bool TryBuildLiveQuote(SupervisorInstrument instrument, int intervalMinutes, DateTimeOffset now, out SupervisorQuote quote)
    {
        quote = default!;
        if (!_series.TryGetValue((instrument.Id, intervalMinutes), out var seeded))
            return false;

        if (!_latestTicks.TryGetValue((instrument.Market, instrument.Symbol.ToUpperInvariant()), out var tick))
            return false;
        if (now - tick.ObservedAt > TimeSpan.FromSeconds(45) || tick.Price <= 0)
            return false;

        SupervisorBar[] barsSnapshot;
        SupervisorQuote basis;
        lock (seeded.Bars)
        {
            if (now - seeded.SeededAtUtc > TimeSpan.FromSeconds(55)) return false;
            barsSnapshot = seeded.Bars.ToArray();
            basis = seeded.BaseQuote;
        }

        var tickSize = instrument.Market == "Stock"
            ? SupervisorOrderRules.StockTick(tick.Price, basis.IsFund)
            : basis.TickSize;

        quote = WithLatestBook(basis) with
        {
            ObservedAt = tick.ObservedAt,
            LastPrice = tick.Price,
            TickSize = tickSize,
            Bars = barsSnapshot
        };
        return true;
    }

    private void OnStockRealData(object? sender, RealS3_K3_Data data)
    {
        if (_disposed || string.IsNullOrWhiteSpace(data.shcode) || data.price <= 0) return;
        var symbol = data.shcode.Trim().ToUpperInvariant();
        var now = _clock.GetUtcNow();
        RecordStockMinuteTick(symbol, data, now);
        if (_watchlists?.IsManual("Stock", symbol) == true) return;
        var price = (decimal)data.price;
        var bid = Math.Max(0m, (decimal)data.bidho);
        var ask = Math.Max(0m, (decimal)data.offerho);
        _latestTicks[("Stock", symbol)] = new LiveTick(price, now);
        if (!data.InvalidCounters && MonitoringTape.StockTime(data.chetime,now) is { } eventTime)
            Capture("Stock",symbol,price,(decimal)data.drate,data.volume,eventTime);
        ObserveBook(("Stock", symbol), bid, ask, now);
        if (bid > 0 && ask >= bid)
            RecordAnalysisBook("Stock", symbol, bid, ask, MonitoringTape.StockTime(data.chetime, now), now, "체결 호가");
        ObserveReviewBook(("Stock", symbol), bid, ask, MonitoringTape.StockTime(data.chetime, now));

        Sample?.Invoke(new("Stock", symbol, data.FeedCode, MonitoringTape.StockTime(data.chetime, now),
            now, _clock.GetTimestamp(), price, data.cvolume, data.volume, data.msvolume, data.mdvolume,
            Invalid: data.InvalidCounters, Status: data.status, Direction: data.cgubun));
        if (MarketTime.TryTime(TimeZoneInfo.ConvertTime(now, MarketTime.Seoul).ToString("yyyyMMdd"), data.chetime, out var local) &&
            MarketTime.TryUtc(local, MarketTime.Seoul, out var tradedAt))
            ObserveTrade("Stock", symbol, price, Math.Max(0, data.cvolume), tradedAt);
        LiveTickObserved?.Invoke("Stock", symbol, price, now);
    }

    private void OnStockOrderBook(object? sender, StockRealOrderBookData book)
    {
        if (_disposed || string.IsNullOrWhiteSpace(book.shcode)) return;
        var symbol = book.shcode.Trim().ToUpperInvariant();
        if (_watchlists?.IsManual("Stock", symbol) == true) return;
        var now = _clock.GetUtcNow();
        var at = MonitoringTape.StockTime(book.hotime, now);
        var bid = book.bidho10.FirstOrDefault();
        var ask = book.offerho10.FirstOrDefault();
        if (_executor?.SessionEpoch is { } epoch)
            _entryDepth[symbol] = new(epoch,at,now,bid,ask,book.bidrem10.FirstOrDefault(),
                book.InvalidDepth ? 0 : book.offerrem10.FirstOrDefault());
        Sample?.Invoke(new("Stock", symbol, book.FeedCode, at, now, _clock.GetTimestamp(),
            Bid: bid, Ask: ask, BidSize: book.bidrem10.FirstOrDefault(), AskSize: book.offerrem10.FirstOrDefault(),
            Invalid: book.InvalidDepth, Status: book.Auction));
        RecordAnalysisBook("Stock", symbol, bid, ask, at, now, "H1/HA");
        ObserveReviewBook(("Stock", symbol), bid, ask, at);
    }

    private void OnFutureRealData(object? sender, OFutureRealData data)
    {
        if (_disposed || string.IsNullOrWhiteSpace(data.Symbol) || data.Price <= 0 || !double.IsFinite(data.Price)) return;
        var symbol = data.Symbol.Trim().ToUpperInvariant();
        if (_watchlists?.IsManual("OFuture", symbol) == true) return;
        var now = _clock.GetUtcNow();
        if (_reception.TryGetValue(symbol, out var status))
        {
            Interlocked.Exchange(ref status.LastTrade, now.UtcTicks);
            Interlocked.Increment(ref status.Trades);
        }
        var price = (decimal)data.Price;
        _latestTicks[("OFuture", symbol)] = new LiveTick(price, now);
        if (_futureExchanges.TryGetValue(symbol, out var exchange))
        {
            if (MonitoringTape.FutureTradeTime(data, exchange) is { } at && at <= now)
            {
                _futureTimes[symbol] = at;
                if (UsableScalpCounters(data) && double.IsFinite(data.ChangeRate))
                    Capture("OFuture",symbol,price,(decimal)data.ChangeRate,data.TotalQuantity,at);
            }
            else
                _futureTimes.TryRemove(symbol, out _);
        }
        Sample?.Invoke(new("OFuture", symbol, "OVC",
            _futureTimes.TryGetValue(symbol, out var occurred) ? occurred : null,
            now, _clock.GetTimestamp(), price, data.TradeQuantity, data.TotalQuantity, data.BuyTradeQuantity,
            data.SellTradeQuantity, Invalid: !UsableScalpCounters(data),
            Direction: data.TradeDirection));
        if (MarketTime.TryTime(data.KoreaDate, data.KoreaTradeTime, out var local) &&
            MarketTime.TryUtc(local, MarketTime.Seoul, out var tradedAt))
            ObserveTrade("OFuture", symbol, price, Math.Max(0, data.TradeQuantity), tradedAt);
        LiveTickObserved?.Invoke("OFuture", symbol, price, now);
    }

    internal static bool UsableScalpCounters(OFutureRealData data) => !data.InvalidCounters ||
        data.ValidTradeTotals && data.BuyTradeQuantity == 0 && data.SellTradeQuantity == 0 &&
        data.TradeDirection is "+" or "-";

    private void OnFutureOrderBook(object? sender, OFutureOrderBook book)
    {
        if (_disposed || string.IsNullOrWhiteSpace(book.Symbol)) return;
        var symbol = book.Symbol.Trim().ToUpperInvariant();
        if (_watchlists?.IsManual("OFuture", symbol) == true) return;
        var bid = book.BidPrices.Length > 0 && book.BidPrices[0] > 0 ? (decimal)book.BidPrices[0] : 0m;
        var ask = book.AskPrices.Length > 0 && book.AskPrices[0] > 0 ? (decimal)book.AskPrices[0] : 0m;
        var now = _clock.GetUtcNow();
        if (_reception.TryGetValue(symbol, out var status))
        {
            Interlocked.Exchange(ref status.LastBook, now.UtcTicks);
            Interlocked.Increment(ref status.Books);
        }
        ObserveBook(("OFuture", symbol), bid, ask, now);
        var eventAt = _futureExchanges.TryGetValue(symbol, out var exchange)
            ? MonitoringTape.FutureBookTime(book.Time, _futureTimes.TryGetValue(symbol, out var at) ? at : null, exchange, now)
            : null;
        Sample?.Invoke(new("OFuture", symbol, "OVH", eventAt, now, _clock.GetTimestamp(),
            Bid: bid, Ask: ask, BidSize: book.BidSizes[0], AskSize: book.AskSizes[0], Invalid: book.InvalidDepth)
            { BookClock = eventAt == null ? book.Time : null, Venue = exchange });
        RecordAnalysisBook("OFuture", symbol, bid, ask, eventAt, now, "해외선물 호가");
        ObserveReviewBook(("OFuture", symbol), bid, ask, eventAt);
    }

    internal SupervisorBar[] AnalysisBars(SupervisorInstrument item, int interval, long epoch, DateTimeOffset now)
    {
        if (!_buckets.TryGetValue((item.Market, item.Symbol, interval), out var bucket)) return [];
        lock (bucket)
        {
            if (_executor != null && (bucket.Epoch != epoch || _executor.SessionEpoch != epoch)) return [];
            return bucket.Closed.Where(b => b.ClosedAt <= now && b.ClosedAt > now.AddMinutes(-interval * 21)).ToArray();
        }
    }

    internal void ObserveTrade(string market, string symbol, decimal price, long quantity, DateTimeOffset at)
    {
        foreach (var interval in new[] { 1, 3, 5, 10 })
        {
            var span = TimeSpan.FromMinutes(interval).Ticks;
            var close = new DateTimeOffset((at.UtcTicks / span + 1) * span, TimeSpan.Zero);
            var bucket = _buckets.GetOrAdd((market, symbol, interval), _ => new Bucket());
            SupervisorBar? completed = null;
            lock (bucket)
            {
                var epoch = _executor?.SessionEpoch;
                if (bucket.Epoch != epoch)
                {
                    bucket.Epoch = epoch;
                    bucket.Bar = null;
                    bucket.CompleteFromStart = false;
                    bucket.Closed.Clear();
                }
                var old = bucket.Bar;
                if (old is not null && close < old.ClosedAt) continue;
                if (old?.ClosedAt == close)
                {
                    bucket.Bar = old with { Open = at < bucket.FirstAt ? price : old.Open,
                        High = Math.Max(old.High, price), Low = Math.Min(old.Low, price),
                        Close = at >= bucket.LastAt ? price : old.Close, Volume = old.Volume + quantity };
                    if (at < bucket.FirstAt) bucket.FirstAt = at;
                    if (at > bucket.LastAt) bucket.LastAt = at;
                    continue;
                }
                if (bucket.CompleteFromStart) completed = old;
                if (completed is not null && interval is 1 or 3 or 5 or 10)
                {
                    bucket.Closed.Enqueue(completed);
                    if (bucket.Closed.Count > 21) bucket.Closed.Dequeue();
                }
                bucket.CompleteFromStart = old?.ClosedAt == close.AddMinutes(-interval) || at.UtcTicks % span == 0;
                bucket.FirstAt = bucket.LastAt = at;
                bucket.Bar = new(close, price, price, price, price, quantity);
            }
            if (completed is null) continue;
            foreach (var (key, series) in _series)
            {
                var instrument = series.BaseQuote.Instrument;
                if (key.Interval != interval || instrument.Market != market || instrument.Symbol != symbol) continue;
                lock (series.Bars)
                {
                    if (series.Bars.Count > 0 && series.Bars[^1].ClosedAt >= completed.ClosedAt) continue;
                    series.Bars.Add(completed);
                    series.Provisional[completed.ClosedAt] = completed;
                    if (series.Bars.Count > 100) series.Bars.RemoveAt(0);
                }
            }
            BarCompleted?.Invoke(market, symbol, interval, completed);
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
                var before = dateKey + timeKey;
                var batch = _pendingStockBars.Where(p => string.CompareOrdinal(p.Key.Date + p.Key.Time, before) < 0).ToArray();
                if (batch.Length > 0)
                {
                    await _stockMinuteStore.SaveAsync(batch.Select(p => p.Value), marketLocal.Date, prune: false).ConfigureAwait(false);
                    foreach (var pair in batch) _pendingStockBars.TryRemove(pair);
                }
            }
            catch { }
            finally { Interlocked.Exchange(ref _flushingStockBars, 0); }
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        lock (_subscriptionGate) _previews = [];
        ClearResearch();
        SyncActiveInstruments([]);
        _analysisBooks.Clear();
        _disposed = true;
        if (_stockFeed is not null)
        {
            _stockFeed.RealDataUpdated -= OnStockRealData;
            _stockFeed.OrderBookUpdated -= OnStockOrderBook;
        }
        if (_futureFeed is not null)
        {
            _futureFeed.RealDataUpdated -= OnFutureRealData;
            _futureFeed.OrderBookUpdated -= OnFutureOrderBook;
        }
    }
}
