using System.Collections.Concurrent;

namespace DumbTrader.Services;

public sealed record ObservedSignal(Guid Id, string Market, string Symbol, DateTimeOffset ObservedAtUtc,
    string Mode, string Action, long Quantity, string StrategyVersion);

public sealed class MarketReadState
{
    internal sealed record TradeObservation(DateTimeOffset ReceivedAtUtc, DateTimeOffset? TradeAtUtc);
    private readonly ConcurrentDictionary<string, TradeObservation> _trades = new();
    private HashSet<string> _stockWatchlist = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _futureWatchlist = new(StringComparer.OrdinalIgnoreCase);
    internal event Action<string>? WatchlistChanged;
    private int _connected;
    private long _connectionEpoch;
    private readonly object _signalsGate = new();
    private readonly Queue<ObservedSignal> _signals = new();
    private readonly DateTimeOffset _startedAtUtc;
    private readonly TimeProvider _clock;
    private DateTimeOffset _discardedThroughUtc;
    internal event Action<OperationTrade>? TradeObserved;

    public MarketReadState(TimeProvider clock)
    {
        _clock = clock;
        _startedAtUtc = clock.GetUtcNow();
    }

    public bool Connected
    {
        get => Volatile.Read(ref _connected) != 0;
        set
        {
            var connected = value ? 1 : 0;
            if (Interlocked.Exchange(ref _connected, connected) != connected)
                Interlocked.Increment(ref _connectionEpoch);
        }
    }
    internal long ConnectionEpoch => Interlocked.Read(ref _connectionEpoch);

    public void SetStockWatchlist(IEnumerable<string> symbols) =>
        SetWatchlist("Stock", ref _stockWatchlist, symbols);

    internal void SetFutureWatchlist(IEnumerable<string> symbols) =>
        SetWatchlist("OFuture", ref _futureWatchlist, symbols);

    private void SetWatchlist(string market, ref HashSet<string> target, IEnumerable<string> symbols)
    {
        var next = symbols.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!Interlocked.Exchange(ref target, next).SetEquals(next))
            WatchlistChanged?.Invoke(market);
    }

    internal bool IsManual(string market, string symbol) => market switch
    {
        "Stock" => StockWatchlist.Contains(symbol.Trim()),
        "OFuture" => Volatile.Read(ref _futureWatchlist).Contains(symbol.Trim()),
        _ => false
    };

    public IReadOnlySet<string> StockWatchlist => Volatile.Read(ref _stockWatchlist);

    internal TradeObservation? LastTrade(string market, string symbol) =>
        _trades.GetValueOrDefault(market + "/" + symbol);

    public DateTimeOffset? LatestTrade(string market) => _trades
        .Where(item => item.Key.StartsWith(market + "/", StringComparison.Ordinal))
        .Select(item => (DateTimeOffset?)item.Value.ReceivedAtUtc).Max();

    public void ObserveTrade(string market, string symbol, DateTimeOffset receivedAtUtc, DateTimeOffset? tradeAtUtc = null)
    {
        if (symbol.Length > 0)
            _trades.AddOrUpdate(market + "/" + symbol, new TradeObservation(receivedAtUtc, tradeAtUtc),
                (_, previous) => receivedAtUtc >= previous.ReceivedAtUtc ? new(receivedAtUtc, tradeAtUtc) : previous);
    }

    public void ObserveFutureTrade(Models.OFutureRealData trade)
    {
        var received = AsUtc(trade.ReceivedAtUtc);
        var time = KoreaTradeTime(trade.KoreaDate, trade.KoreaTradeTime);
        ObserveTrade("OFuture", trade.Symbol, received, time);
        PublishTrade("OFuture", trade.Symbol, time, received, trade.Price, trade.TradeQuantity, trade.TotalQuantity,
            trade.OverseasDate, trade.TradeTime);
    }

    public void ObserveStockTrade(Models.RealS3_K3_Data trade)
    {
        var received = _clock.GetUtcNow();
        var localDate = TimeZoneInfo.ConvertTime(received, MarketTime.Seoul).Date;
        var time = KoreaTradeTime(MarketTime.DateKey(localDate), trade.chetime);
        ObserveTrade("Stock", trade.shcode, received, time);
        PublishTrade("Stock", trade.shcode, time, received, trade.price, trade.cvolume, trade.volume);
    }

    private void PublishTrade(string market, string symbol, DateTimeOffset? time, DateTimeOffset received,
        double price, long size, long cumulative, string? exchangeDate = null, string? exchangeTime = null)
    {
        var handler = TradeObserved;
        if (handler is null || !Connected || symbol.Length == 0 || time is null ||
            size <= 0 || cumulative < size || !double.IsFinite(price)) return;
        var key = FormattableString.Invariant($"{market}/{symbol}/{time.Value.UtcTicks}/{cumulative}/{size}/{price:R}");
        handler(new(market, symbol, time.Value, received, price, size, key, exchangeDate, exchangeTime, cumulative));
    }

    public void RecordSignal(string market, string symbol, string mode, string action, long quantity,
        string sourceHash, DateTimeOffset observedAtUtc, Guid? originId = null)
    {
        if (action is not ("BUY" or "SELL") || string.IsNullOrEmpty(sourceHash)) return;
        var signal = new ObservedSignal(originId ?? Guid.NewGuid(), market, symbol, observedAtUtc, mode, action, quantity, sourceHash);
        lock (_signalsGate)
        {
            _signals.Enqueue(signal);
            if (_signals.Count > 5000)
            {
                var old = _signals.Dequeue();
                if (old.ObservedAtUtc > _discardedThroughUtc) _discardedThroughUtc = old.ObservedAtUtc;
            }
        }
    }

    public (DateTimeOffset CoverageStart, ObservedSignal[] Signals) ReadSignals(string market, string symbol,
        string mode, DateTimeOffset from, DateTimeOffset to, int limit)
    {
        lock (_signalsGate)
        {
            var start = _discardedThroughUtc >= _startedAtUtc ? _discardedThroughUtc.AddTicks(1) : _startedAtUtc;
            var rows = _signals.Where(row => row.Market == market && row.Symbol == symbol && row.Mode == mode
                    && row.ObservedAtUtc >= from && row.ObservedAtUtc < to && row.ObservedAtUtc >= start)
                .OrderByDescending(row => row.ObservedAtUtc).Take(limit + 1).ToArray();
            return (start, rows);
        }
    }

    internal static DateTimeOffset AsUtc(DateTime date) => new(DateTime.SpecifyKind(date, DateTimeKind.Utc));
    internal static DateTimeOffset? KoreaTradeTime(string date, string time) =>
        MarketTime.TryTime(date, time, out var local) && MarketTime.TryUtc(local, MarketTime.Seoul, out var utc) ? utc : null;
}
