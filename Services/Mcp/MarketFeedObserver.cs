using System.Collections.Specialized;
using DumbTrader.Models;

namespace DumbTrader.Services;

// Owns the UI/COM subscriptions. Pipe workers see only copies in MarketReadState.
internal sealed class MarketFeedObserver : IDisposable
{
    private readonly MarketReadState _state;
    private readonly IXASessionService _session;
    private readonly StrategyService _strategies;
    private readonly StockRealDataService _stocks;
    private readonly OFutureRealDataService _futures;
    private bool _disposed;

    public MarketFeedObserver(MarketReadState state, IXASessionService session, StrategyService strategies,
        StockRealDataService stocks, OFutureRealDataService futures)
    {
        _state = state;
        _session = session;
        _strategies = strategies;
        _stocks = stocks;
        _futures = futures;
        _state.Connected = _session.IsConnected;
        RefreshWatchlist(null, null);
        _strategies.StrategyStocks.CollectionChanged += RefreshWatchlist;
        _session.AddLoginEventHandler(OnLogin);
        _session.AddLogoutEventHandler(OnDisconnected);
        _session.AddDisconnectEventHandler(OnDisconnected);
        _stocks.RealDataUpdated += OnStock;
        _futures.RealDataUpdated += OnFuture;
    }

    private void OnLogin(string code, string message) => _state.Connected = code == "0000";
    private void OnDisconnected() => _state.Connected = false;
    private void OnStock(object? sender, RealS3_K3_Data trade) => _state.ObserveStockTrade(trade);
    private void OnFuture(object? sender, OFutureRealData trade) => _state.ObserveFutureTrade(trade);

    private void RefreshWatchlist(object? sender, NotifyCollectionChangedEventArgs? args) =>
        _state.SetStockWatchlist(_strategies.StrategyStocks.Select(row => row.Stock.shcode));

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _state.Connected = false;
        _strategies.StrategyStocks.CollectionChanged -= RefreshWatchlist;
        _session.RemoveLoginEventHandler(OnLogin);
        _session.RemoveLogoutEventHandler(OnDisconnected);
        _session.RemoveDisconnectEventHandler(OnDisconnected);
        _stocks.RealDataUpdated -= OnStock;
        _futures.RealDataUpdated -= OnFuture;
    }
}
