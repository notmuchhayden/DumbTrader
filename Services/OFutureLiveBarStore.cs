using System.Collections.Concurrent;
using DumbTrader.Models;

namespace DumbTrader.Services;

// The OVC feed has one cache writer regardless of the selected WPF tab.
public sealed class OFutureLiveBarStore : IDisposable
{
    private readonly OFutureRealDataService _feed;
    private readonly OFutureChartStoreService _store;
    private readonly LoggingService _log;
    private readonly OFutureMinuteBarAggregator _aggregator = new();
    private readonly ConcurrentDictionary<(string Symbol, int Interval, string Date, string Time), OFutureMinuteBar> _bars = new();
    private readonly ConcurrentDictionary<string, OFutureRealData> _trades = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private bool _disposed;
    public event Action<OFutureMinuteChartData[], DateTime>? BatchStored;

    public OFutureLiveBarStore(OFutureRealDataService feed, OFutureChartStoreService store, LoggingService log)
    {
        _feed = feed;
        _store = store;
        _log = log;
        _feed.RealDataUpdated += OnTrade;
        _loop = Task.Run(FlushLoopAsync);
    }

    private void OnTrade(object? sender, OFutureRealData trade)
    {
        foreach (var bar in _aggregator.Add(trade)) _bars[Key(bar)] = bar;
        _trades[trade.Symbol] = trade;
    }

    private static (string, int, string, string) Key(OFutureMinuteBar bar) =>
        (bar.Symbol, bar.IntervalMinutes, bar.TradeDate, bar.TradeTime);

    private async Task FlushLoopAsync()
    {
        using var tick = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await tick.WaitForNextTickAsync(_stop.Token).ConfigureAwait(false))
            {
                _aggregator.Prune();
                await FlushAsync().ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        await FlushAsync().ConfigureAwait(false);
    }

    private async Task FlushAsync()
    {
        var pending = new List<OFutureMinuteBar>();
        foreach (var key in _bars.Keys)
            if (_bars.TryRemove(key, out var bar)) pending.Add(bar);

        OFutureMinuteChartData[] committed = [];
        if (pending.Count > 0)
        {
            try
            {
                await _store.UpsertMinuteBarsAsync(pending).ConfigureAwait(false);
                committed = pending.Select(bar => new OFutureMinuteChartData
                {
                    Symbol = bar.Symbol, IntervalMinutes = bar.IntervalMinutes, Date = bar.TradeDate, Time = bar.TradeTime,
                    Open = bar.Open, High = bar.High, Low = bar.Low, Close = bar.Close, Volume = bar.Volume
                }).ToArray();
            }
            catch (Exception ex)
            {
                foreach (var bar in pending) _bars.TryAdd(Key(bar), bar);
                _log.Log($"해외선물 실시간 분봉 저장 실패: {ex.Message}");
            }
        }

        var tradeStored = false;
        foreach (var key in _trades.Keys)
        {
            if (!_trades.TryRemove(key, out var trade)) continue;
            try
            {
                await _store.UpsertLatestTradeAsync(new()
                {
                    Symbol = trade.Symbol, OverseasDate = trade.OverseasDate, KoreaDate = trade.KoreaDate,
                    TradeTime = trade.TradeTime, KoreaTradeTime = trade.KoreaTradeTime, Price = trade.Price,
                    Change = trade.Change, ChangeSign = trade.ChangeSign, ChangeRate = trade.ChangeRate,
                    Open = trade.Open, High = trade.High, Low = trade.Low, TradeQuantity = trade.TradeQuantity,
                    TotalQuantity = trade.TotalQuantity, TradeDirection = trade.TradeDirection,
                    SellTradeQuantity = trade.SellTradeQuantity, BuyTradeQuantity = trade.BuyTradeQuantity,
                    ReceivedAtUtc = trade.ReceivedAtUtc
                }).ConfigureAwait(false);
                tradeStored = true;
            }
            catch (Exception ex)
            {
                _trades.TryAdd(key, trade);
                _log.Log($"해외선물 OVC 스냅샷 저장 실패: {key}, {ex.Message}");
            }
        }
        if (committed.Length > 0 || tradeStored) BatchStored?.Invoke(committed, DateTime.UtcNow);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _feed.RealDataUpdated -= OnTrade;
        _stop.Cancel();
        try { _loop.GetAwaiter().GetResult(); }
        finally { _stop.Dispose(); }
    }
}
