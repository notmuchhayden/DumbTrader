using System.Threading.Channels;
using System.Windows;
using System.Windows.Threading;
using DumbTrader.Models;

namespace DumbTrader.Services;

internal sealed class StrategyOperationRuntime(ResearchStore store, StrategyOperationEngine engine, MarketReadService market,
    MarketReadState state, StockDataService stockData, StockRealDataService stockFeed, OFutureRealDataService futureFeed,
    TimeProvider clock, LoggingService log) : IDisposable
{
    private const string Owner = "strategy-operation";
    private readonly CancellationTokenSource _stop = new();
    private readonly Channel<OperationTrade> _queue = Channel.CreateBounded<OperationTrade>(new BoundedChannelOptions(512)
    {
        SingleReader = true, FullMode = BoundedChannelFullMode.Wait
    });
    private readonly Dictionary<string, (DateOnly Day, DateTimeOffset Retry)> _stockRequests = new();
    private readonly Dictionary<(string Market, string Symbol), StrategyInstrument> _subscribed = new();
    private IReadOnlyDictionary<(string Market, string Symbol), Guid[]> _orders =
        new Dictionary<(string Market, string Symbol), Guid[]>();
    private Dispatcher? _dispatcher;
    private Task? _loop;
    private long _dropped;
    private long _totalDropped;
    private long _lastPollTicks;
    private bool _disposed;
    private long _subscriptionEpoch = -1;

    internal bool Connected => state.Connected;
    internal long DroppedTrades => Interlocked.Read(ref _totalDropped);
    internal DateTimeOffset? LastPollUtc => Interlocked.Read(ref _lastPollTicks) is var ticks && ticks > 0
        ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;

    internal void Start()
    {
        if (_loop is not null || _disposed) return;
        _dispatcher = Application.Current.Dispatcher;
        state.TradeObserved += OnTrade;
        _loop = Task.WhenAll(Task.Run(PollAsync), Task.Run(FillAsync));
    }

    private void OnTrade(OperationTrade trade)
    {
        if (Volatile.Read(ref _orders).ContainsKey((trade.Market, trade.Symbol)) && !_queue.Writer.TryWrite(trade))
        {
            Interlocked.Increment(ref _dropped);
            Interlocked.Increment(ref _totalDropped);
        }
    }

    private async Task PollAsync()
    {
        var token = _stop.Token;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
        try
        {
            do
            {
                try { await RefreshAsync(token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                catch (Exception ex) { log.Log($"전략 운용 갱신 실패: {ex.Message}"); }
            } while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task RefreshAsync(CancellationToken token)
    {
        var runs = store.Runs(activeOnly: true);
        var instruments = runs.Select(run => run.Definition.Target.Instrument)
            .DistinctBy(item => (item.Market, item.Symbol)).ToArray();
        await _dispatcher!.InvokeAsync(() => SyncSubscriptions(instruments), DispatcherPriority.Background, token).Task.ConfigureAwait(false);
        engine.RemoveInactive(runs.Select(run => run.Definition.Id).ToHashSet());
        var now = clock.GetUtcNow();
        foreach (var run in runs) engine.Expire(run, now);
        if (state.Connected)
        {
            await Parallel.ForEachAsync(runs.GroupBy(run => run.Definition.Target),
                new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = token },
                async (group, cancel) =>
                {
                    try
                    {
                        var bars = await market.ReadOperationBarsAsync(group.Key, clock.GetUtcNow(), cancel).ConfigureAwait(false);
                        if (group.Key.Instrument.Market == "Stock" && bars.LastOrDefault() is { } latest)
                            _stockCloses[group.Key.Instrument.Symbol] = latest.Bar.ClosesAtUtc;
                        foreach (var run in group)
                        {
                            if (!state.Connected) break;
                            try { await engine.EvaluateAsync(run, bars, cancel).ConfigureAwait(false); }
                            catch (Exception ex) when (ex is not OperationCanceledException || !cancel.IsCancellationRequested)
                            {
                                RecordError(run, "STRATEGY_EVALUATION", ex);
                            }
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !cancel.IsCancellationRequested)
                    {
                        foreach (var run in group) RecordError(run, ex is MarketReadException known ? known.Code : "MARKET_READ", ex);
                    }
                }).ConfigureAwait(false);
        }
        UpdateOrders();
        Interlocked.Exchange(ref _lastPollTicks, clock.GetUtcNow().UtcTicks);
        var dropped = Interlocked.Exchange(ref _dropped, 0);
        if (dropped > 0)
        {
            log.Log($"모의 원장 체결 처리 지연으로 시세 {dropped}건을 건너뛰었습니다.");
            foreach (var run in store.Runs(activeOnly: true).Where(run => run.Checkpoint.Order is not null))
                RecordError(run, "FEED_OVERLOAD", new InvalidOperationException($"체결 처리 지연으로 시세 {dropped}건 누락"));
        }
    }

    private void RecordError(StrategyRun run, string code, Exception error)
    {
        var current = store.Run(run.Definition.Id);
        if (current is null || current.Checkpoint.State == "stopped") return;
        var now = clock.GetUtcNow();
        var key = $"runtime/{code}/{now.ToUnixTimeSeconds() / 300}";
        if (store.HasOperationEvent(run.Definition.Id, key)) return;
        var detail = error.Message.Length > 240 ? error.Message[..240] : error.Message;
        store.CommitRun(current, current.Checkpoint with { Detail = detail, Gaps = current.Checkpoint.Gaps + 1 },
            [new(Guid.NewGuid(), key, "runtime", now, null, null, code, Detail: detail)]);
    }

    private void SyncSubscriptions(StrategyInstrument[] wanted)
    {
        if (!state.Connected) return;
        var epoch = state.ConnectionEpoch;
        var refresh = _subscriptionEpoch != epoch;
        var lookup = wanted.ToDictionary(item => (item.Market, item.Symbol));
        foreach (var key in _subscribed.Keys.Where(key => !lookup.ContainsKey(key)).ToArray())
        {
            var instrument = _subscribed[key];
            if (instrument.Market == "Stock")
                stockFeed.UnsubscribeStockRealData(instrument.Symbol, Board(instrument), Owner);
            else futureFeed.UnsubscribeTrade(instrument.Symbol, Owner);
            _subscribed.Remove(key);
        }
        foreach (var (key, instrument) in lookup)
        {
            if (refresh || !_subscribed.ContainsKey(key))
            {
                if (instrument.Market == "Stock")
                    stockFeed.SubscribeStockRealData(instrument.Symbol, Board(instrument), Owner, refresh);
                else futureFeed.SubscribeTrade(instrument.Symbol, Owner, refresh);
                _subscribed[key] = instrument;
            }
            if (instrument.Market == "Stock") RequestStockClose(instrument.Symbol, clock.GetUtcNow());
        }
        _subscriptionEpoch = epoch;
    }

    private void RequestStockClose(string symbol, DateTimeOffset now)
    {
        var korea = TimeZoneInfo.ConvertTime(now, MarketTime.Seoul);
        var day = DateOnly.FromDateTime(korea.Date);
        if (korea.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday || korea.TimeOfDay < new TimeSpan(15, 35, 0) ||
            korea.TimeOfDay > new TimeSpan(20, 30, 0)) return;
        if (_stockRequests.TryGetValue(symbol, out var prior) && prior.Day == day && prior.Retry > now) return;
        if (_stockCloses.TryGetValue(symbol, out var lastClose) && DailyResearchMemory.KoreaDay(lastClose) == day) return;
        var valid = stockData.RequestStockChartData(symbol, korea.Date.AddDays(-7), korea.Date);
        _stockRequests[symbol] = (day, now.AddMinutes(valid ? 15 : 1));
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _stockCloses = new();

    private void UpdateOrders() => Volatile.Write(ref _orders, store.Runs(activeOnly: true)
        .Where(run => run.Checkpoint.Order is not null).GroupBy(run => (run.Definition.Target.Instrument.Market, run.Definition.Target.Instrument.Symbol))
        .ToDictionary(group => group.Key, group => group.Select(run => run.Definition.Id).ToArray()));

    private async Task FillAsync()
    {
        var token = _stop.Token;
        try
        {
            await foreach (var trade in _queue.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                if (!state.Connected || !Volatile.Read(ref _orders).TryGetValue((trade.Market, trade.Symbol), out var ids)) continue;
                try
                {
                    foreach (var id in ids)
                    {
                        for (var attempt = 0; attempt < 3; attempt++)
                        {
                            if (store.Run(id) is not { } run || engine.ProcessTrade(run, trade)) break;
                        }
                    }
                }
                catch (Exception ex) { log.Log($"모의 체결 처리 실패: {ex.Message}"); }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private static MarketType Board(StrategyInstrument instrument) => instrument.Kosdaq ? MarketType.KOSDAQ : MarketType.KOSPI;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        state.TradeObserved -= OnTrade;
        _queue.Writer.TryComplete();
        _stop.Cancel();
        try { _loop?.GetAwaiter().GetResult(); }
        finally { _stop.Dispose(); }
    }
}
