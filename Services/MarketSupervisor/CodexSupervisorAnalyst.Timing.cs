using System.Collections.Concurrent;

namespace DumbTrader.Services;

internal sealed partial class CodexSupervisorAnalyst
{
    // HKEX equity index futures only. Currency futures trade through lunch.
    internal static bool IndexBreak(SupervisorInstrument item, DateTimeOffset now)
    {
        if (item.Exchange is not ("HKEX" or "HKFE")) return false;
        var local = now.ToOffset(TimeSpan.FromHours(8));
        if (local.Hour != 12) return false;
        var symbol = item.Symbol.ToUpperInvariant();
        var product = symbol.Length > 3 && "FGHJKMNQUVXZ".Contains(symbol[^3]) &&
            char.IsAsciiDigit(symbol[^2]) && char.IsAsciiDigit(symbol[^1]) ? symbol[..^3] : item.BaseProductCode;
        return product is "HSI" or "MHI" or "HMH" or "HCEI" or "HHI" or "HMCE" or "MCH" or "HTI";
    }

    internal static string[][] AnalysisGroups(IEnumerable<string> ids, SupervisorAccountState account,
        SupervisorUniverse universe, IReadOnlyDictionary<string, SupervisorCandidate> movers, bool regular)
    {
        var ordered = ids.ToArray();
        if (!regular) return ordered.Chunk(6).DefaultIfEmpty([]).ToArray();
        var pending = account.Orders.Where(o => o.Remaining > 0).Select(o => o.Symbol).ToHashSet();
        ordered = ordered.OrderByDescending(id => universe.Instruments.TryGetValue(id, out var item) &&
                (account.Positions.ContainsKey(item.Symbol) || pending.Contains(item.Symbol)))
            .ThenByDescending(id => movers.GetValueOrDefault(id)?.TradingValue ?? 0)
            .ThenByDescending(id => movers.GetValueOrDefault(id)?.Volume ?? 0)
            .ThenByDescending(id => movers.GetValueOrDefault(id)?.VolumeSurgePercent ?? 0).ToArray();
        // Keep the first pair fast. Balance the remaining calls across the five workers.
        var remaining = Math.Max(0,ordered.Length-2);
        var size = Math.Clamp((remaining+4)/5, 3, 5);
        return [ordered.Take(2).ToArray(), .. ordered.Skip(2).Chunk(size)];
    }

    internal sealed record BarSnapshot(int Minutes, int Count, DateTimeOffset ClosedAt, decimal? High,
        decimal? Low, decimal Close, long Volume, decimal? Average20, bool Complete, int LiveCount)
    {
        internal int TodayCount { get; init; }
        internal int Consecutive { get; init; }
        internal decimal? BreakoutHigh10 { get; init; }
        internal decimal? VolumeRatio10 { get; init; }
        internal bool ShortReady => Minutes==1 && Consecutive>=11;
        internal bool UsableAt(DateTimeOffset at) =>
            (Complete || ShortReady) && ClosedAt <= at && at - ClosedAt <= TimeSpan.FromMinutes(Minutes + 1);
    }

    internal static int RecentMinutes(MarketBar[] bars,DateTimeOffset? expected)
    {
        if (expected==null) return 0;
        int count=0;
        for (int i=bars.Length-1;i>=0;i--)
        {
            var b=bars[i];
            if (!b.Valid || b.DateOnly || b.Volume<=0 || b.ReceivedUtc==null ||
                b.ClosedUtc!=expected.Value.AddMinutes(-count) || b.OpenUtc!=b.ClosedUtc.AddMinutes(-1)) break;
            count++;
        }
        return count;
    }

    internal static bool LiveWindowComplete(MarketBar[] bars, int minutes, DateTimeOffset? expected)
    {
        if (bars.Length != 21 || bars[^1].ClosedUtc != expected) return false;
        for (int i=0; i<bars.Length; i++)
            if (!bars[i].Valid || bars[i].DateOnly ||
                bars[i].ClosedUtc-bars[i].OpenUtc != TimeSpan.FromMinutes(minutes) ||
                i > 0 && bars[i-1].ClosedUtc != bars[i].OpenUtc) return false;
        return true;
    }

    internal static bool FutureLiveWindow(BarQuery query, MarketBar[] bars, DateTimeOffset at, TradingSession[] sessions)
    {
        // A live bucket uses wall-clock boundaries. Do not bridge a lunch break,
        // an unverified session or a different exchange alignment.
        var expected = MarketSessionResolver.LastClose(query,at,sessions);
        return LiveWindowComplete(bars,query.Minutes,expected) &&
            sessions.Any(s=>s.ReceivedUtc<=at && s.StartUtc<=bars[0].OpenUtc && s.EndUtc>=at &&
                (bars[0].OpenUtc-s.StartUtc).Ticks%TimeSpan.FromMinutes(query.Minutes).Ticks==0);
    }

    // Spend at most one planned chart request per symbol in each pass. A full
    // minute page can supply all intervals. Sparse contracts may need native bars.
    internal static int RepairInterval(BarSnapshot[] windows, DateTimeOffset now, bool future, bool supplement,
        bool minuteDeferred=false, Func<int,bool>? deferred=null)
    {
        bool Ready(int width) => windows.Any(b=>b.Minutes==width && b.UsableAt(now));
        var recentMinute = windows.Any(b=>b.Minutes==1 && b.ClosedAt<=now && now-b.ClosedAt<TimeSpan.FromMinutes(1));
        if (!Ready(1) && !minuteDeferred && !(supplement && recentMinute)) return 1;
        bool Needed(int width)=>!Ready(width) && deferred?.Invoke(width)!=true;
        if (future && Needed(10)) return 10;
        if (Needed(5)) return 5;
        return Needed(10) ? 10 : 0;
    }

    internal async Task<Dictionary<string, BarSnapshot[]>> PrepareBarsAsync(SupervisorInstrument[] items, long epoch,
        Func<bool> current, Func<bool> reserve, CancellationToken token, DateTimeOffset? warmUntil = null, bool fiveOnly = false, bool supplement = false)
    {
        if (_tools.Service is not { } service || items.Length == 0) return [];
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var timeout = TimeSpan.FromSeconds(3);
        budget.CancelAfter(timeout);
        var snapshots = new ConcurrentDictionary<(string Id, int Minutes), BarSnapshot>();
        var sends = new ResearchQueryBudget("AI 분봉 사전 수집", ResearchQueryBudget.PrefetchLimit, reserve);
        async ValueTask Read((SupervisorInstrument Item, int Minutes) target, bool remote, CancellationToken ct,
            Guid? pairId = null)
        {
            var (item, minutes) = target;
            var now = clock.GetUtcNow();
            bool Allowed()
            {
                if (!current()) return false;
                var at = clock.GetUtcNow();
                return item.Market != "Stock" || StockAnalysisPolicy.ScanAllowed(at,service.StockCalendar(at));
            }
            if (remote && !Allowed()) return;
            try
            {
                if (remote && warmUntil!=null && minutes==1 &&
                    await service.RepairPreviousStockAsync(item,now,Allowed,sends.Reserve,ct).ConfigureAwait(false))
                {
                    remote=false;
                    now=clock.GetUtcNow();
                }
                var result = await service.GetBarsAsync(new(item, minutes, 21) { MinutePairId = pairId },
                    new(remote ? MarketUse.LiveAnalysis : MarketUse.LocalOnly, now, KnownAtUtc: remote ? null : now, Reserve: sends.Reserve,
                        Authorized: remote ? Allowed : current, Lifetime: ct), ct).ConfigureAwait(false);
                var live = feed?.AnalysisBars(item, minutes, epoch, now) ?? [];
                var bars = result.Items.Where(b => b.Valid && !b.DateOnly && b.ClosedUtc <= now &&
                    b.ReceivedUtc <= clock.GetUtcNow())
                    .Concat(live.Select(b => new MarketBar(b.ClosedAt.AddMinutes(-minutes), b.ClosedAt, b.Open,
                        b.High, b.Low, b.Close, b.Volume, "live-analysis", now)))
                    .DistinctBy(b => b.ClosedUtc).OrderBy(b => b.ClosedUtc).TakeLast(21).ToArray();
                if (bars.LastOrDefault() is not { } last) return;
                var prior = bars[..^1];
                var liveCount = bars.Count(b => b.Source == "live-analysis");
                var complete = liveCount == 0 ? result.Status == MarketStatus.Complete && bars.Length == 21 :
                    item.Market == "Stock" ?
                        LiveWindowComplete(bars,minutes,await service.LastCloseAsync(new(item,minutes,21),now,ct).ConfigureAwait(false)) :
                        FutureLiveWindow(new(item,minutes,21),bars,now,await service.SessionsAsync(item,now,ct).ConfigureAwait(false));
                var today = item.Market=="Stock" ?
                    bars.Where(b=>MarketTime.KoreaDay(b.OpenUtc)==MarketTime.KoreaDay(now)).ToArray() : [];
                var recent = minutes==1 && today.Length>0
                    ? RecentMinutes(today,await service.LastCloseAsync(new(item,1,11),now,ct).ConfigureAwait(false)) : 0;
                var lastTen = prior.TakeLast(10).ToArray();
                snapshots[(item.Id, minutes)] = new(minutes, bars.Length, last.ClosedUtc, prior.Max(b => (decimal?)b.High),
                    prior.Min(b => (decimal?)b.Low), last.Close, last.Volume,
                    bars.Length >= 20 ? bars.TakeLast(20).Average(b => b.Close) : null,
                    complete,liveCount)
                {
                    TodayCount=today.Length,Consecutive=recent,
                    BreakoutHigh10=recent>=11 ? lastTen.Max(b=>b.High) : null,
                    VolumeRatio10=recent>=11 ? last.Volume/lastTen.Average(b=>(decimal)b.Volume) : null
                };
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && IsToolFailure(ex))
            {
                System.Diagnostics.Trace.TraceWarning("사전 분봉 조회 실패 {0} {1}", item.Id, ex.Message);
            }
        }
        var targets = items.DistinctBy(i => i.Id)
            .SelectMany(i => (fiveOnly ? new[]{5} : new[]{1,5,10,3}).Select(minutes=>(Item:i, Minutes:minutes))).ToArray();
        try
        {
            var parallel = new ParallelOptions { MaxDegreeOfParallelism = fiveOnly || supplement ? 1 : 4, CancellationToken = budget.Token };
            await Parallel.ForEachAsync(targets, parallel, (p, ct) => Read(p, false, ct)).ConfigureAwait(false);
            if (service.BackfillEnabled && scheduler != null)
            {
                static string BarCode(SupervisorInstrument item) => item.Market == "Stock" ? "t8412" : "o3103";
                var missing = new List<(SupervisorInstrument Item, int Minutes)>(ResearchQueryBudget.PrefetchLimit);
                foreach (var item in items.DistinctBy(i=>i.Id))
                {
                    var windows = snapshots.Where(p=>p.Key.Id==item.Id).Select(p=>p.Value).ToArray();
                    var now = clock.GetUtcNow();
                    var width = fiveOnly ? (windows.Any(b=>b.UsableAt(now)) ? 0 : 5) :
                        warmUntil.HasValue ? new[]{1,5}.FirstOrDefault(w=>!windows.Any(b=>b.Minutes==w && b.Complete)) :
                        service.RepairWidth(item,windows,now,supplement);
                    if (width==0) continue;
                    var code = BarCode(item);
                    var ahead = missing.Count(p => BarCode(p.Item) == code);
                    var estimate = scheduler.BarPreparationBudget(code, ahead, timer.Elapsed);
                    if (estimate == TimeSpan.Zero) continue;
                    if (estimate > timeout) timeout = estimate;
                    missing.Add((item,width));
                    if (missing.Count == ResearchQueryBudget.PrefetchLimit) break;
                }
                if (timeout > TimeSpan.FromSeconds(3))
                {
                    var remaining = timeout - timer.Elapsed;
                    if (remaining <= TimeSpan.Zero) budget.Cancel();
                    else budget.CancelAfter(remaining);
                }
                var remoteOptions = new ParallelOptions { MaxDegreeOfParallelism=supplement ? 1 : 2, CancellationToken=budget.Token };
                await Parallel.ForEachAsync(missing, remoteOptions, async (target, ct) =>
                {
                    if (warmUntil is { } open && clock.GetUtcNow() >= open) return;
                    Guid? pairId = target.Minutes==1 ? Guid.NewGuid() : null;
                    await Read(target,true,ct,pairId).ConfigureAwait(false);
                    if (pairId!=null)
                        foreach (var width in new[]{5,10,3})
                            await Read((target.Item,width),false,ct,pairId).ConfigureAwait(false);
                }).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested && !token.IsCancellationRequested) { }
        token.ThrowIfCancellationRequested();
        // Count every requested symbol exactly once per preparation, including
        // local hits, live aggregation and symbols left out by the time/TR budget.
        if (scheduler?.TrafficLog is { } log)
            foreach (var target in targets)
            {
                var item = target.Item;
                snapshots.TryGetValue((item.Id,target.Minutes),out var window);
                log.Chart(item.Market=="Stock" ? "t8412" : "o3103","analysis_window",minutes:target.Minutes,
                    rows:window?.Count ?? 0,coverage:window==null ? "Unavailable" :
                        window.Complete ? "Complete" : window.ShortReady ? "ShortReady" : "Partial",
                    preparation:fiveOnly || supplement ? "supplement" : warmUntil!=null ? "warmup" : "regular",
                    consecutive:target.Minutes==1 && item.Market=="Stock" ? window?.Consecutive : null);
            }
        return snapshots.GroupBy(p => p.Key.Id).ToDictionary(g => g.Key, g => g.Select(p => p.Value)
            .OrderBy(b => b.Minutes).ToArray());
    }
}
