using System.Collections.Specialized;
using DumbTrader.Models;

namespace DumbTrader.Services;

// Owns the UI/COM subscriptions. Pipe workers see only copies in MarketReadState.
internal sealed class MarketFeedObserver : IDisposable
{
    private readonly MarketReadState _state;
    private readonly IXASessionService _session;
    private readonly StrategyService _strategies;
    private readonly OFutureDataService _contracts;
    private readonly StockRealDataService _stocks;
    private readonly OFutureRealDataService _futures;
    private readonly PerformanceMarketRecorder _recorder;
    private readonly TimeProvider _clock;
    private bool _disposed;

    public MarketFeedObserver(MarketReadState state, IXASessionService session, StrategyService strategies, OFutureDataService contracts,
        StockRealDataService stocks, OFutureRealDataService futures, PerformanceMarketRecorder recorder, TimeProvider clock)
    {
        _state = state;
        _session = session;
        _strategies = strategies;
        _contracts = contracts;
        _stocks = stocks;
        _futures = futures;
        _recorder = recorder;
        _clock = clock;
        _state.TradeObserved += recorder.RecordTrade;
        _futures.OrderBookUpdated += OnBook;
        _state.Connected = _session.IsConnected;
        RefreshWatchlist(null, null);
        RefreshContracts(null, EventArgs.Empty);
        _contracts.WatchlistUpdated += RefreshContracts;
        _strategies.StrategyStocks.CollectionChanged += RefreshWatchlist;
        _session.AddLoginEventHandler(OnLogin);
        _session.AddLogoutEventHandler(OnDisconnected);
        _session.AddDisconnectEventHandler(OnDisconnected);
        _stocks.RealDataUpdated += OnStock;
        _futures.RealDataUpdated += OnFuture;
    }

    private void OnLogin(string code, string message) => _state.Connected = code == "0000";
    private void OnDisconnected() => _state.Connected = false;
    private void OnStock(object? sender, RealS3_K3_Data trade)
    {
        if (_state.Connected && trade.bidho > 0 && trade.offerho >= trade.bidho)
            _recorder.RecordBook(new("Stock", trade.shcode, _clock.GetUtcNow(), [trade.bidho], [trade.offerho], [], []));
        _state.ObserveStockTrade(trade);
    }
    private void OnBook(object? sender, OFutureOrderBook book)
    {
        if (_state.Connected) _recorder.RecordBook(new("OFuture",book.Symbol,_clock.GetUtcNow(),
            book.BidPrices,book.AskPrices,book.BidSizes,book.AskSizes));
    }
    private void OnFuture(object? sender, OFutureRealData trade) => _state.ObserveFutureTrade(trade);

    private void RefreshWatchlist(object? sender, NotifyCollectionChangedEventArgs? args) =>
        _state.SetStockWatchlist(_strategies.StrategyStocks.Select(row => row.Stock.shcode));

    private void RefreshContracts(object? sender, EventArgs args) =>
        _state.SetFutureWatchlist(_contracts.Watchlist.Select(row => row.Symbol));

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _state.Connected = false;
        _strategies.StrategyStocks.CollectionChanged -= RefreshWatchlist;
        _contracts.WatchlistUpdated -= RefreshContracts;
        _session.RemoveLoginEventHandler(OnLogin);
        _session.RemoveLogoutEventHandler(OnDisconnected);
        _session.RemoveDisconnectEventHandler(OnDisconnected);
        _stocks.RealDataUpdated -= OnStock;
        _futures.RealDataUpdated -= OnFuture;
        _futures.OrderBookUpdated -= OnBook;
        _state.TradeObserved -= _recorder.RecordTrade;
    }
}
