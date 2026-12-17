using System.Threading.Channels;
using DumbTrader.Models;

namespace DumbTrader.Services;

internal sealed partial class MarketDataService : IDisposable
{
    private sealed record ObservationBatch(SeriesKey Key, long? Epoch, MonitoringCandle? Candle,
        MonitoringDepth? Depth, DateTimeOffset? Started, MarketBar[]? Confirmed = null,
        MonitoringVolume[]? Profile = null);
    private readonly Channel<ObservationBatch> _observations = Channel.CreateBounded<ObservationBatch>(256);
    private readonly object _collectorGate = new();
    private readonly Dictionary<(SeriesKey,long?),(DateTimeOffset? LastBar, DateTimeOffset? Depth)> _collected = [];
    private readonly CancellationTokenSource _stop = new();
    private Task? _consumer;
    private Task? _import;
    private long _lost;

    internal void StartImport()
    {
        lock (_collectorGate)
            _import ??= Task.Run(async () =>
            {
                try
                {
                    await store.ImportAsync(clock.GetUtcNow(),_stop.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
                catch (Exception e)
                {
                    Interlocked.Increment(ref _writeErrors);
                    System.Diagnostics.Trace.TraceWarning("시장 이력 이관 중단 {0}",e.GetType().Name);
                }
            });
    }

    // A DB hit must reproduce the exact batch validated in this connection.
    // Display history, imports and previous sessions alone cannot authorize reuse.
    private sealed record ConfirmedWindow(long Epoch, DateTimeOffset At, int Count, byte[] Digest);
    private readonly Dictionary<SeriesKey, ConfirmedWindow> _windows = [];

    private static byte[] DigestBars(SupervisorBar[] bars) =>
        System.Security.Cryptography.SHA256.HashData(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(bars));

    internal async Task<SupervisorBar[]?> RecentConfirmedAsync(SupervisorInstrument item, int minutes,
        long epoch, CancellationToken token)
    {
        if (!CollectionEnabled || Mode(item,"LIVE") == MarketMode.Legacy || Epoch != epoch) return null;
        var key = BarsKey(EnvironmentId, new(item, minutes));
        ConfirmedWindow? window;
        lock (_collectorGate) _windows.TryGetValue(key, out window);
        if (window == null || window.Epoch != epoch) return null;
        bool Fresh(DateTimeOffset now) => now >= window.At && now - window.At < TimeSpan.FromSeconds(30) &&
            now.UtcTicks / TimeSpan.TicksPerMinute == window.At.UtcTicks / TimeSpan.TicksPerMinute;
        var at = clock.GetUtcNow();
        if (!Fresh(at)) return null;
        var result = await GetBarsAsync(new(item, minutes, window.Count), new(MarketUse.LocalOnly, at), token)
            .ConfigureAwait(false);
        if (result.Items.Length != window.Count || result.Items.Any(b => b.DateOnly || b.ReceivedUtc == null ||
            b.ReceivedUtc > at || b.Source != (item.Market == "Stock" ? "t8412" : "o3103"))) return null;
        var bars = result.Items.Select(b => b.ToSupervisor()).ToArray();
        if (!DigestBars(bars).SequenceEqual(window.Digest) || Epoch != epoch || EnvironmentId != key.Environment ||
            !Fresh(clock.GetUtcNow())) return null;
        lock (_collectorGate) return ReferenceEquals(_windows.GetValueOrDefault(key), window) ? bars : null;
    }

    internal SupervisorBar[] ValidateLiveBars(SupervisorInstrument item,int minutes,long epoch,
        SupervisorBar[] bars,DateTimeOffset received)
    {
        var mode=Mode(item,"LIVE");
        if (mode==MarketMode.Legacy) return bars;
        if (Epoch!=epoch) throw new OperationCanceledException("시장 조회 세션 변경");
        lock (_collectorGate) _windows.Remove(BarsKey(EnvironmentId, new(item, minutes)));
        var valid=MarketSessionResolver.Valid(item) && minutes is 1 or 5 or 10;
        var rows=valid ? bars.Select(b=>MarketSessionResolver.Convert(item,minutes,
            new(b.ClosedAt,b.Open,b.High,b.Low,b.Close,b.Volume),item.Market=="Stock" ? "t8412" : "o3103",received))
            .OfType<MarketBar>().DistinctBy(b=>b.OpenUtc).OrderBy(b=>b.OpenUtc).ToArray() : [];
        var normalized=rows.Select(b=>b.ToSupervisor()).ToArray();
        Interlocked.Increment(ref _compared);
        if (!valid || !bars.SequenceEqual(normalized))
        {
            Interlocked.Increment(ref _different);
            System.Diagnostics.Trace.TraceWarning("현재 봉 검증 불일치 {0} · {1}분",item.Id,minutes);
            if (mode==MarketMode.Enabled) throw new InvalidOperationException("현재 봉 검증 실패");
            return bars;
        }
        if (CollectionEnabled && rows.Length>0)
        {
            QueueConfirmed(item,minutes,epoch,rows);
            var key = BarsKey(EnvironmentId, new(item, minutes));
            var window = new ConfirmedWindow(epoch, received, normalized.Length, DigestBars(normalized));
            lock (_collectorGate)
            {
                if (_windows.Count >= 256) _windows.Remove(_windows.Keys.First());
                _windows[key] = window;
            }
        }
        return mode==MarketMode.Enabled ? normalized : bars;
    }

    private void QueueConfirmed(SupervisorInstrument item,int minutes,long epoch,MarketBar[] rows,string? environment=null)
    {
        lock (_collectorGate)
        {
            if (_stop.IsCancellationRequested) return;
            _consumer ??= Task.Run(ConsumeAsync);
            if (!_observations.Writer.TryWrite(new(BarsKey(environment ?? EnvironmentId,new(item,minutes)),epoch,null,null,null,rows)))
                Interlocked.Add(ref _lost,rows.Length);
        }
    }

    internal void Observe(SupervisorInstrument item,int minutes,MonitoringSnapshot snapshot)
    {
        if (!CollectionEnabled || minutes == 1440 || Mode(item) == MarketMode.Legacy || !MarketSessionResolver.Valid(item)) return;
        var epoch = Epoch;
        var key = BarsKey(EnvironmentId,new(item,minutes));
        var candle = snapshot.Candles.LastOrDefault(x=>x.Complete);
        var depth = snapshot.Book;
        lock (_collectorGate)
        {
            if (_stop.IsCancellationRequested || _observations.Reader.Completion.IsCompleted) return;
            _collected.TryGetValue((key,epoch),out var last);
            if (candle?.AtUtc <= last.LastBar) candle = null;
            if (depth?.ReceivedAtUtc < last.Depth?.AddSeconds(30)) depth = null;
            if (candle == null && depth == null) return;
            _consumer ??= Task.Run(ConsumeAsync);
            if (!_observations.Writer.TryWrite(new(key,epoch,candle,depth,snapshot.StartedUtc,
                Profile:candle!=null && snapshot.Profile.Length>0 ? snapshot.Profile.Take(32).ToArray() : null)))
            {
                Interlocked.Increment(ref _lost);
                return;
            }
            if (_collected.Count >= 512) _collected.Remove(_collected.Keys.First());
            _collected[(key,epoch)] = (candle?.AtUtc ?? last.LastBar, depth?.ReceivedAtUtc ?? last.Depth);
        }
    }

    private async Task ConsumeAsync()
    {
        var token = _stop.Token;
        try
        {
            while (await _observations.Reader.WaitToReadAsync(token).ConfigureAwait(false))
            {
                var buffer = new List<ObservationBatch>();
                while (buffer.Count < 64 && _observations.Reader.TryRead(out var batch)) buffer.Add(batch);
                foreach (var group in buffer.GroupBy(b=>(b.Key.Environment,b.Epoch)))
                {
                    bool Current() => group.Key.Environment == EnvironmentId && group.Key.Epoch == Epoch;
                    if (!Current()) continue;
                    List<StoredSample> samples = [];
                    foreach (var b in group)
                    {
                        if (b.Confirmed != null)
                            samples.AddRange(b.Confirmed.Select(row=>MarketDataStore.Bar(b.Key,row)));
                        if (b.Depth != null)
                            samples.Add(MarketDataStore.Depth(new(b.Key.Environment,b.Key.Target,"depth",0),b.Depth));
                        if (b.Candle is not { } c) continue;
                        if (b.Profile != null)
                        {
                            var received = clock.GetUtcNow();
                            var payload = System.Text.Json.JsonSerializer.Serialize(b.Profile);
                            samples.Add(new(new(b.Key.Environment,b.Key.Target,"가격대별 거래량",b.Key.Minutes),
                                MarketTable.MarketObservations,received.UtcTicks,received.UtcTicks,received.UtcTicks,
                                payload,$"feed/{b.Started:O}",payload));
                        }
                        void Add(string name,decimal? value,string unit)
                        {
                            if (value.HasValue)
                                samples.Add(MarketDataStore.Point(new(b.Key.Environment,b.Key.Target,name,b.Key.Minutes),
                                    new(c.AtUtc,value.Value,c.ReceivedAtUtc,$"feed/{b.Started:O}",unit)));
                        }
                        Add("CVD",c.Cvd,"계약");
                        Add("순체결 비율",c.FlowPercent,"%");
                        Add("VWAP",c.Vwap,"price");
                    }
                    try
                    {
                        if (!await SaveAsync(samples,Current,token).ConfigureAwait(false))
                            Interlocked.Add(ref _lost,samples.Count);
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
                    catch (Exception e) when (!token.IsCancellationRequested)
                    {
                        Interlocked.Add(ref _lost,samples.Count);
                        System.Diagnostics.Trace.TraceWarning("관측 저장 실패 {0}",e.GetType().Name);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    public void Dispose()
    {
        _observations.Writer.TryComplete();
        _consumer?.Wait(TimeSpan.FromSeconds(2));
        _stop.Cancel();
        _import?.Wait(TimeSpan.FromSeconds(1));
    }
}
