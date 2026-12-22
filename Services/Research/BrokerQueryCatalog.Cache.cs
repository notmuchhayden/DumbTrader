namespace DumbTrader.Services;

internal sealed partial class BrokerQueryCatalog
{
    private const int MaxCacheEntries = 128;
    private const int MaxPendingReads = 12;
    private sealed record CacheKey(long Epoch, string Id, string Version, BrokerQueryInput Input, bool PreloadFive = false);
    private sealed record Consumer(Func<bool> Reserve, Func<bool>? Authorize, CancellationToken Token)
    {
        internal bool IsActive => !Token.IsCancellationRequested && (Authorize?.Invoke() ?? true);
    }

    private sealed class PendingRead
    {
        internal readonly Guid Owner = MarketRequestTrace.Current?.Id ?? Guid.NewGuid();
        internal readonly CancellationTokenSource Stop = new();
        internal readonly List<Consumer> Consumers = [];
        internal Task<BrokerQueryResult> Task = null!;
        internal bool Finished;
    }

    private readonly object _cacheGate = new();
    private readonly Dictionary<CacheKey, BrokerQueryResult> _cache = [];
    private readonly Dictionary<CacheKey, PendingRead> _pending = [];

    private Task<BrokerQueryResult> ReadCachedAsync(CacheKey key, int freshSeconds, Func<bool> reserve, Func<bool>? authorize,
        CancellationToken token, Func<Func<bool>, Func<bool>, CancellationToken, Task<BrokerQueryResult>> fetch,
        bool cacheOnly)
    {
        var consumer = new Consumer(reserve, authorize, token);
        CheckAccess(key, consumer);
        void TraceChart(string action, Guid? owner = null)
        {
            var code = key.Id switch
            {
                "stock.daily_bars" => "t8410", "monitor.o3108" => "o3108",
                "stock.minute_bars" => "t8412", "future.minute_bars" => "o3103", _ => null
            };
            if (code != null) executor.TrafficLog?.Chart(code, action, owner,
                int.TryParse(key.Input.Category, out var minutes) ? minutes : 1440);
        }
        lock (_cacheGate)
        {
            foreach (var old in _cache.Keys.Where(old => old.Epoch != key.Epoch).ToArray()) _cache.Remove(old);
            // A 220-row preload also satisfies an identical ordinary 1m query.
            if (MarketRequestTrace.Current?.Purpose == MarketUse.LiveAnalysis && !key.PreloadFive && key.Id is "stock.minute_bars" or "future.minute_bars" && key.Input.Category == "1")
            {
                var pair = key with { PreloadFive = true };
                if (_pending.ContainsKey(pair) || _cache.TryGetValue(pair,out var prior) &&
                    Age(prior.ReceivedAtUtc) <= freshSeconds) key = pair;
            }
            _cache.TryGetValue(key, out var existing);
            if (existing is not null && Age(existing.ReceivedAtUtc) <= freshSeconds)
            {
                TraceChart("cache_hit");
                return Task.FromResult(FromCache(existing));
            }

            if (!_pending.TryGetValue(key, out var pending))
            {
                // Do not queue a broker job for a cache miss once this reader has no sends left.
                if (cacheOnly) throw new XingQueryException("budget_exhausted", MonitoringBudget.ExhaustedMessage);
                if (_pending.Count >= MaxPendingReads)
                    throw new XingQueryException("busy", "증권사 조회 대기열이 가득 찼습니다.");
                pending = new();
                pending.Consumers.Add(consumer);
                _pending.Add(key, pending);
                pending.Task = Task.Run(() => FetchSharedAsync(key, pending, freshSeconds, existing, fetch), CancellationToken.None);
            }
            else
            {
                pending.Consumers.Add(consumer);
                TraceChart("catalog_join", pending.Owner);
            }
            return WaitForReadAsync(key, pending, consumer);
        }
    }

    private async Task<BrokerQueryResult> FetchSharedAsync(CacheKey key, PendingRead pending, int freshSeconds,
        BrokerQueryResult? existing, Func<Func<bool>, Func<bool>, CancellationToken, Task<BrokerQueryResult>> fetch)
    {
        Consumer[] Consumers()
        {
            lock (_cacheGate) return pending.Consumers.ToArray();
        }
        bool Authorized() => executor.SessionEpoch == key.Epoch && Consumers().Any(consumer => consumer.IsActive);
        bool Reserve() => executor.SessionEpoch == key.Epoch &&
            ResearchQueryBudget.ReserveAny(Consumers().Where(c => c.IsActive).Select(c => c.Reserve));
        try
        {
            var result = await fetch(Reserve, Authorized, pending.Stop.Token).ConfigureAwait(false);
            if (executor.SessionEpoch != key.Epoch) throw Disconnected();
            if (result.ReceivedAtUtc is not null && (result.Status is "ok" or "no_data" || result.MoreHistoryOnly))
            {
                lock (_cacheGate)
                {
                    if (_pending.TryGetValue(key, out var current) && current == pending)
                    {
                        if (!_cache.ContainsKey(key) && _cache.Count >= MaxCacheEntries)
                            _cache.Remove(_cache.MinBy(pair => pair.Value.ReceivedAtUtc).Key);
                        _cache[key] = result;
                    }
                }
            }
            return result;
        }
        catch (XingQueryException error) when (existing is { Status: "ok" } && Authorized() &&
            IsTransient(error.Code) && Age(existing.ReceivedAtUtc) <= Math.Max(60, 3 * freshSeconds))
        {
            return FromCache(existing) with { Status = "stale", MissingReason = error.Code,
                TimeoutDetail = error.Code == "timeout" ? error.Message : null };
        }
        finally
        {
            lock (_cacheGate)
            {
                if (_pending.TryGetValue(key, out var current) && current == pending) _pending.Remove(key);
                pending.Finished = true;
                if (pending.Consumers.Count != 0) pending.Stop.Dispose();
            }
        }
    }

    private async Task<BrokerQueryResult> WaitForReadAsync(CacheKey key, PendingRead pending, Consumer consumer)
    {
        try
        {
            var result = await pending.Task.WaitAsync(consumer.Token).ConfigureAwait(false);
            CheckAccess(key, consumer);
            return result;
        }
        finally
        {
            bool cancel = false;
            lock (_cacheGate)
            {
                pending.Consumers.Remove(consumer);
                if (!pending.Finished && pending.Consumers.Count == 0)
                {
                    if (_pending.TryGetValue(key, out var current) && current == pending) _pending.Remove(key);
                    cancel = true;
                }
            }
            // Cancellation can synchronously call back into authorization and the dispatcher.
            if (cancel)
            {
                try { await pending.Stop.CancelAsync().ConfigureAwait(false); }
                finally
                {
                    _ = pending.Task.ContinueWith(_ => pending.Stop.Dispose(), CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                }
            }
        }
    }

    private void CheckAccess(CacheKey key, Consumer consumer)
    {
        consumer.Token.ThrowIfCancellationRequested();
        if (!consumer.IsActive) throw new XingQueryException("not_entitled", "증권사 조회 권한 또는 사용 설정이 변경되었습니다.");
        if (executor.SessionEpoch != key.Epoch) throw Disconnected();
    }

    private double? Age(DateTimeOffset? instant) =>
        instant is { } value ? Math.Max(0, (clock.GetUtcNow() - value).TotalSeconds) : null;

    private BrokerQueryResult Stamp(BrokerQueryResult result) =>
        result with { DataAgeSeconds = Age(result.AsOfUtc), ReceivedAgeSeconds = Age(result.ReceivedAtUtc) };

    private BrokerQueryResult FromCache(BrokerQueryResult result) => Stamp(result with { Source = "xing_cache" });

    private static bool IsTransient(string code) => code is "busy" or "timeout" or "rate_limited";
    private static XingQueryException Disconnected() => new("broker_offline", "조회 중 Xing 세션이 변경되었습니다.");
}
