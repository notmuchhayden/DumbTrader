using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace DumbTrader.Services;

internal sealed partial class MarketDataService(MarketDataStore store, LocalMarketReader reader, TimeProvider clock,
    BrokerQueryCatalog? catalog = null, IXASessionService? session = null, MonitoringTape? tape = null,
    XingTrQuerySchedulerService? scheduler = null, BackfillCoordinator? backfill = null)
    : IMarketDataService
{
    internal MarketDataStore Store => store;
    internal string EnvironmentId => XingBridge.Host(session) ?? "local";
    internal long? Epoch => catalog?.SessionEpoch;
    internal MarketMode Mode(SupervisorInstrument item, string consumer = "MONITOR") =>
        Mode(item.Market, consumer);

    internal MarketMode Mode(string market, string consumer)
    {
        string key = "DUMBTRADER_MARKET_" + market.ToUpperInvariant();
        string? value = Environment.GetEnvironmentVariable(key + "_" + consumer) ??
            Environment.GetEnvironmentVariable(key);
        if (value == null) return consumer is "LIVE" or "SIM" || market=="OFuture" && consumer=="CHART"
            ? MarketMode.Compare : MarketMode.Enabled;
        return Enum.TryParse<MarketMode>(value, true, out var mode) && Enum.IsDefined(mode) ? mode : MarketMode.Legacy;
    }

    private static string Consumer(MarketUse use) => use switch
    {
        MarketUse.Prepare => "LAB",
        MarketUse.Research or MarketUse.LiveAnalysis => "AI",
        _ => "MONITOR"
    };
    internal bool BackfillEnabled => Environment.GetEnvironmentVariable("DUMBTRADER_BACKFILL") != "0";
    internal bool CollectionEnabled => Environment.GetEnvironmentVariable("DUMBTRADER_COLLECT") != "0";
    internal async Task<bool> IsClosedAsync(SupervisorInstrument item,DateTimeOffset now,CancellationToken token)
    {
        var sessions = await SessionsAsync(item,now,token).ConfigureAwait(false);
        if (item.Market=="Stock")
        {
            var day=MarketTime.KoreaDay(now);
            var current=sessions.Where(s=>MarketTime.KoreaDay(s.StartUtc)==day).ToArray();
            if (current.Length>0) return !current.Any(s=>s.StartUtc<=now && s.EndUtc>now);
            return day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ||
                now<MarketTime.KoreaStart(day).AddHours(9) || now>=MarketTime.KoreaStart(day).AddHours(15.5);
        }
        if (MarketTime.FutureZone(item.Exchange) is { } zone)
        {
            var tradingDay = TimeZoneInfo.ConvertTime(now, zone).ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture);
            var calendar = sessions.Where(s => s.Source.StartsWith("calendar/", StringComparison.Ordinal)).ToArray();
            if (calendar.Any(s => s.StartUtc <= now && now < s.EndUtc)) return false;
            if (calendar.Any(s => s.TradingDay == tradingDay)) return true;
        }
        if (MarketCalendar.HongKongBreak(item,now)) return true;
        if (sessions.Any(s=>s.StartUtc<=now && s.EndUtc>now)) return false;
        var previous = sessions.Where(s=>s.EndUtc<=now).MaxBy(s=>s.EndUtc);
        return previous != null && sessions.Any(s=>s.StartUtc>now) && now-previous.EndUtc<=TimeSpan.FromDays(7);
    }
    internal async Task<TimeSpan> RotateMinuteAsync(SupervisorInstrument item,Func<bool> current,CancellationToken token)
    {
        var code = item.Market=="Stock" ? "t8412" : "o3103";
        var pause = TimeSpan.FromSeconds(12);
        if (scheduler==null || !CollectionEnabled || !BackfillEnabled || Mode(item,"AI")!=MarketMode.Enabled ||
            !current() || !scheduler.CanRotate(code)) return pause;
        var now = clock.GetUtcNow();
        if (item.Market=="OFuture" && !(await SessionsAsync(item,now,token).ConfigureAwait(false))
            .Any(s=>s.StartUtc<=now && now<s.EndUtc)) return TimeSpan.FromSeconds(5);
        var used = 0;
        bool Reserve() => current() && Interlocked.Increment(ref used)==1;
        if (item.Market=="Stock" && StockAnalysisPolicy.PreOpen(now,StockCalendar(now))!=null)
        {
            await RepairPreviousStockAsync(item,now,current,Reserve,token).ConfigureAwait(false);
            return TimeSpan.FromSeconds(5);
        }
        // The broker exposes a latest-page query. Repair a recent tail with
        // its ordinary 40-row page, reserving full preloads for deeper gaps.
        var local = await GetBarsAsync(new(item,1,210),new(MarketUse.LocalOnly,now,KnownAtUtc:now,Lifetime:token),token).ConfigureAwait(false);
        if (local.Status==MarketStatus.Complete || !current()) return TimeSpan.FromSeconds(5);
        if (item.Market=="Stock" && local.Items.Count(b=>MarketTime.KoreaDay(b.OpenUtc)==MarketTime.KoreaDay(now))<210 &&
            await RepairPreviousStockAsync(item,now,current,Reserve,token).ConfigureAwait(false))
            return TimeSpan.FromSeconds(5);
        if (MinuteDeferred(item,now)) return TimeSpan.FromSeconds(5);
        var opening=item.Market=="Stock" && backfill!=null ? OpeningMinuteCount(StockCalendar(now),now) : null;
        if (opening==0) return TimeSpan.FromSeconds(5);
        var read = await GetBarsAsync(opening is { } elapsed ? new(item,1,elapsed) :
            TailRepair(local.Items,now) ? new(item,1,39) : new(item,1,210) { MinutePairId=Guid.NewGuid() },
            new(MarketUse.LiveAnalysis,now,Reserve:Reserve,Authorized:current,Lifetime:token),token).ConfigureAwait(false);
        return read.Reason is "busy" or "budget_exhausted" or "ProviderError" || scheduler.ChartPaused
            ? pause : TimeSpan.FromSeconds(5);
    }

    internal static bool TailRepair(MarketBar[] bars,DateTimeOffset now)
    {
        if (bars.Length<170 || bars[^1].ClosedUtc>now || now-bars[^1].ClosedUtc>TimeSpan.FromMinutes(38)) return false;
        // Do not hide an older same-session gap behind a complete latest page.
        for(int i=1;i<bars.Length;i++)
            if (bars[i].OpenUtc!=bars[i-1].ClosedUtc && bars[i].OpenUtc<now.AddMinutes(-38) &&
                MarketTime.KoreaDay(bars[i].OpenUtc)==MarketTime.KoreaDay(bars[i-1].OpenUtc)) return false;
        return true;
    }

    private sealed record RetryWindow(DateTimeOffset Until,int Attempts,string Reason);
    private readonly ConcurrentDictionary<(SeriesKey Key,long? Epoch,MarketRange? Range,int Count),RetryWindow> _retry = [];
    private readonly ConcurrentDictionary<(SeriesKey, int), (long Version, DateTimeOffset Read, MarketBar[] Bars)> _preview = [];
    private readonly Dictionary<MarketUse,MarketReadMetrics> _metrics = Enum.GetValues<MarketUse>().ToDictionary(k=>k,_=>new MarketReadMetrics());
    private long _requests, _memory, _local, _remote, _partial, _writeErrors, _compared, _different;
    internal async Task CompareAsync(SupervisorInstrument item,int minutes,DateTimeOffset at,
        MonitoringBar[] before,CancellationToken token)
    {
        var result = await GetBarsAsync(new(item,minutes),new(MarketUse.LocalOnly,at),token).ConfigureAwait(false);
        Interlocked.Increment(ref _compared);
        if (!before.SequenceEqual(result.Items.Select(b=>b.ToChart())))
        {
            Interlocked.Increment(ref _different);
            System.Diagnostics.Trace.TraceInformation("시장 이력 차이 {0}, {1}분, 기존 {2}, 신규 {3}, {4}",
                item.Id,minutes,before.Length,result.Items.Length,result.Reason);
        }
    }
    internal string Diagnostics => $"조회 {Interlocked.Read(ref _requests):N0} · 메모리 {Interlocked.Read(ref _memory):N0} · " +
        $"DB 충족 {Interlocked.Read(ref _local):N0} · 보충 요청 {Interlocked.Read(ref _remote):N0} · " +
        $"보충 전 부족 {Interlocked.Read(ref _partial):N0} · 저장 실패 {Interlocked.Read(ref _writeErrors):N0} · " +
        $"수집 누락 {Interlocked.Read(ref _lost):N0}\n앱 전체 TR 전송 {scheduler?.Transmissions ?? 0:N0} · " +
        $"대기 {scheduler?.PendingCount ?? 0:N0} · 과거 요청 병합 {backfill?.Joined ?? 0:N0} · 관측 저장 대기 {_observations.Reader.Count:N0}" +
        $"\n기존 자료 대조 {Interlocked.Read(ref _compared):N0} · 차이 {Interlocked.Read(ref _different):N0}" +
        string.Concat(_metrics.Select(pair=>pair.Value.Summary(pair.Key))) + scheduler?.TransmissionReport + _calendarStatus;

    internal static SeriesKey BarsKey(string environment, BarQuery query)
    {
        var item=query.Item;
        var spec=query.Minutes == 1440 ? item.Market=="Stock" ? "adjusted/krx/v1" : "o3108/0/v1" :
            item.Market=="Stock" ? MarketDataStore.StockMinuteSpec : "regular/v1";
        if (item.Market=="OFuture")
        {
            if (query.Minutes!=1440 && LocalMarketReader.HongKong(item.Id)) spec=MarketDataStore.HkMinuteSpec;
            // A contract's multiplier or price grid may change without a change in symbol or expiry.
            // Keep the same suffix for every intraday width so 1m aggregation is always scoped.
            spec+="/"+System.Text.Json.JsonSerializer.Serialize(new[] {
                item.BaseProductCode ?? "",item.Currency,item.MasterTick.ToString("G29",CultureInfo.InvariantCulture),
                item.TickValue.ToString("G29",CultureInfo.InvariantCulture) });
        }
        return new(environment,item.Id,"bars",query.Minutes,spec);
    }

    public async Task<MarketDataResult<MarketBar>> GetBarsAsync(BarQuery query, MarketReadContext context, CancellationToken token)
    {
        context.Check();
        token.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _requests);
        if (!Enum.IsDefined(context.Purpose) || !MarketSessionResolver.Valid(query.Item) || query.Minutes is not (1 or 3 or 5 or 10 or 15 or 1440) ||
            query.Count is < 1 or > 250000 || query.LastSessions is < 1 or > 1000 ||
            query.LastSessions != null && (query.Minutes != 1440 || query.Range != null) ||
            query.Range is { } r && (r.FromUtc >= r.ToUtc || (r.ToUtc - r.FromUtc).TotalDays > 3660))
            return new([], MarketStatus.Unavailable, "none", "InvalidRequest");
        // SQLite's async API may execute synchronously. Never block the UI or COM dispatcher.
        try
        {
            using var trace = new MarketRequestTrace(context.Purpose);
            var result = await Task.Run(() => ResolveAsync(query, context, token), token).ConfigureAwait(false);
            context.Check();
            token.ThrowIfCancellationRequested();
            _metrics[context.Purpose].Record(result);
            if (context.Purpose==MarketUse.LiveAnalysis) TrackMinuteGap(query,result,clock.GetUtcNow());
            if (context.Purpose == MarketUse.LiveAnalysis && query.Minutes is 1 or 5 or 10)
                scheduler?.TrafficLog?.Chart(query.Item.Market == "Stock" ? "t8412" : "o3103",
                    "analysis_result", query.MinutePairId, query.Minutes, rows: result.Items.Length,
                    coverage: result.Reason ?? result.Status.ToString(), gaps: result.MissingRanges);
            if (context.AllowsRemote)
                System.Diagnostics.Trace.TraceInformation("Market {0:N} {1} {2} {3} {4}",trace.Id,trace.Purpose,
                    result.Status,result.Source,result.Reason);
            return result;
        }
        catch (Exception e) when (e is SqliteException or System.Text.Json.JsonException)
        {
            System.Diagnostics.Trace.TraceWarning("Market storage read failed: {0}", e.GetType().Name);
            var error = new MarketDataResult<MarketBar>([],MarketStatus.Unavailable,"DB","StorageError");
            _metrics[context.Purpose].Record(error);
            return error;
        }
    }

    private async Task<MarketDataResult<MarketBar>> ResolveAsync(BarQuery q, MarketReadContext ctx, CancellationToken token)
    {
        var env = EnvironmentId;
        var epoch = Epoch;
        bool Current() => Epoch == epoch && EnvironmentId == env && !ctx.Lifetime.IsCancellationRequested &&
            (ctx.Authorized?.Invoke() ?? true);
        var key = BarsKey(env, q);
        var now = clock.GetUtcNow();
        var count = q.LastSessions ?? q.Count;
        var cacheable = ctx.Purpose == MarketUse.Preview && q.Range == null && ctx.KnownAtUtc == null && count <= 180;
        var sessions = await SessionsAsync(q.Item, ctx.KnownAtUtc ?? now, token).ConfigureAwait(false);
        if (ctx.Purpose==MarketUse.LiveAnalysis && q.Range==null && q.Minutes<1440 &&
            MarketCalendar.HongKongBreak(q.Item,now) && !sessions.Any(s=>s.Source.StartsWith("calendar/open/") &&
                s.StartUtc<=now && now<s.EndUtc))
            return new([],MarketStatus.Unavailable,"calendar","SessionBreak");
        if (q.Item.Market=="OFuture" && q.Minutes is 1 or 5 or 10 && q.Range==null &&
            ctx.Purpose==MarketUse.LiveAnalysis && ctx.KnownAtUtc==null && ctx.AllowsRemote &&
            BackfillEnabled && Mode(q.Item,"AI")==MarketMode.Enabled && catalog!=null && epoch!=null &&
            !sessions.Any(s=>s.StartUtc<=now && now<s.EndUtc) &&
            await reader.VerifiedFutureAsync(q.Item,token).ConfigureAwait(false))
        {
            await RefreshFutureSessionAsync(q.Item,env,epoch.Value,ctx,Current,token).ConfigureAwait(false);
            sessions = await SessionsAsync(q.Item,clock.GetUtcNow(),token).ConfigureAwait(false);
        }
        var version = store.Version;
        MarketBar[] bars;
        string source;
        if (cacheable && _preview.TryGetValue((key,count), out var hit) && version == hit.Version &&
            hit.Read <= ctx.AsOfUtc && ctx.AsOfUtc - hit.Read < TimeSpan.FromSeconds(30))
        {
            bars = hit.Bars;
            source = "Memory";
        }
        else
        {
            bars = await reader.LoadAsync(store, key, q, ctx, sessions, token).ConfigureAwait(false);
            source = "DB";
            if (cacheable && bars.Length > 0)
            {
                if (_preview.Count >= 256 && _preview.ToArray() is { Length: > 0 } entries)
                    _preview.TryRemove(entries.MinBy(e => e.Value.Read).Key, out _);
                _preview[(key,count)] = (version,ctx.AsOfUtc,bars);
            }
        }
        // AI preparation discards bars without a reliable receipt time. Do not let
        // legacy rows satisfy the local check and suppress its remote repair.
        if (ctx.Purpose == MarketUse.LiveAnalysis && q.Minutes is 1 or 5 or 10)
            bars = bars.Where(b => !b.DateOnly && b.ReceivedUtc.HasValue).ToArray();
        var result = CoveragePlanner.Assess(q,ctx,bars,sessions,source);
        ctx.Check();
        if (!Current()) throw new OperationCanceledException("시장 조회 세션 변경", token);
        if (q.Minutes == 5 && scheduler?.TrafficLog is { } log &&
            (ctx.AllowsRemote || ctx.Purpose == MarketUse.LocalOnly))
        {
            var aggregated = bars.Count(b => b.Source == "aggregate/1m");
            if (aggregated > 0 || q.MinutePairId != null || ctx.Purpose == MarketUse.LiveAnalysis)
                log.Chart(q.Item.Market == "Stock" ? "t8412" : "o3103",
                    result.Status == MarketStatus.Complete ? "local_5m" : "partial_5m",
                    q.MinutePairId, 5, aggregated, bars.Length, result.Reason ?? result.Status.ToString(), result.MissingRanges);
        }
        if (result.Status == MarketStatus.Complete)
        {
            if (source == "DB") Interlocked.Increment(ref _local);
            else Interlocked.Increment(ref _memory);
            return result;
        }
        Interlocked.Increment(ref _partial);
        // 3m/15m are local views. Never send an unsupported broker interval.
        if (q.Minutes is 3 or 15 || !ctx.AllowsRemote || !BackfillEnabled || Mode(q.Item,Consumer(ctx.Purpose)) != MarketMode.Enabled) return result;
        if (catalog == null || epoch == null) return result with { Reason = "Offline" };
        if (result.Reason == "UnknownSession" && bars.Length>=count && (result.MissingRanges?.Length ?? 0)==0 &&
            (ctx.Purpose == MarketUse.Prepare || q.Range!=null || bars[^1].ClosedUtc>=now.AddMinutes(-q.Minutes)))
            return result;
        var retryKey = (key,epoch,q.Range,count);
        if (_retry.TryGetValue(retryKey,out var retry) && now < retry.Until)
            return result with { RetryAfterUtc=retry.Until,Reason=retry.Reason };
        if (q.Item.Market=="OFuture" && !await reader.VerifiedFutureAsync(q.Item,token).ConfigureAwait(false))
            return result with { Reason="UnverifiedContract" };
        DateTimeOffset Defer(string reason,int minutes)
        {
            var attempt = retry?.Reason==reason ? Math.Min(retry.Attempts+1,6) : 1;
            var until = reason is "not_entitled" or "contract_mismatch" or "unsupported" or "UnsupportedHistory"
                ? DateTimeOffset.MaxValue : now.AddMinutes(Math.Min(60,minutes*(1<<(attempt-1))));
            // A caller's exhausted allowance is not evidence of a missing chart.
            // Allow a new budget to repair it, but collapse immediate retries.
            if (q.Range == null && q.Minutes is 1 or 5 or 10)
            {
                if (reason is "budget_exhausted" or "busy")
                    until = now.AddSeconds(reason=="busy" ? 20 : 10);
                else if (reason is "Stale" or "InsufficientSamples" or "PartialPage" or "MissingRange")
                {
                    var span = TimeSpan.FromMinutes(q.Minutes).Ticks;
                    until = now.AddTicks(span - now.UtcTicks % span).AddSeconds(2);
                }
            }
            _retry[retryKey]=new(until,attempt,reason);
            return until;
        }
        if (_retry.Count >= 512 && _retry.ToArray() is { Length: > 0 } retries)
            _retry.TryRemove(retries.MinBy(e => e.Value.Until).Key, out _);
        Interlocked.Increment(ref _remote);
        try
        {
            if (backfill != null && q.Minutes != 1440 && (q.Range != null || q.Count > 40 && !IsMinutePreload(q,ctx)))
            {
                var zone = LocalMarketReader.Zone(q.Item)!;
                DateOnly Day(DateTimeOffset at) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at,zone).Date);
                var end = q.Range?.ToUtc.AddTicks(-1) ?? ctx.AsOfUtc;
                var start = q.Range?.FromUtc ?? end.AddDays(-7);
                if (result.MissingRanges is { Length: > 0 } missing && (q.Range != null || bars.Length >= count))
                {
                    start = missing[0].FromUtc;
                    end = missing[^1].ToUtc.AddTicks(-1);
                }
                var batch = await backfill.FillAsync(q.Item,q.Minutes,Day(start),Day(end),epoch.Value,env,Current,
                    () => ctx.Reserve?.Invoke() ?? true,
                    (rows,validSession,stop) => SaveAsync(rows.Select(b=>MarketDataStore.Bar(key,b)),validSession,stop),
                    token).ConfigureAwait(false);
                var valid = batch.Bars.Where(b=>b.ClosedUtc <= ctx.AsOfUtc &&
                    (q.Range is not { } range || b.OpenUtc >= range.FromUtc && b.OpenUtc < range.ToUtc)).ToArray();
                if (!Current()) throw new OperationCanceledException(token);
                var combined = valid.Concat(bars).OrderByDescending(b=>b.ReceivedUtc).DistinctBy(b=>b.OpenUtc)
                    .OrderBy(b=>b.OpenUtc).TakeLast(count).ToArray();
                var history = CoveragePlanner.Assess(q,ctx,combined,sessions,valid.Length==0 ? source : "Mixed");
                if (batch.Failure is { } failure && !CoveredPreviousStockRepair(q,ctx,sessions,history,batch))
                    history = history with { Reason=failure, Status=combined.Length==0 ? MarketStatus.Empty : MarketStatus.Partial };
                if (history.Status != MarketStatus.Complete)
                {
                    history = history with { RetryAfterUtc=Defer(history.Reason ?? "PartialPage",5) };
                }
                return history with { Persisted=batch.Persisted };
            }
            var response = await FetchAsync(q,ctx,result,Current,token).ConfigureAwait(false);
            if (!Current()) throw new OperationCanceledException("시장 조회 세션 변경", token);
            if (response?.ReceivedAtUtc is not { } received || response.Status is not ("ok" or "partial"))
            {
                var reason=response==null ? "UnsupportedHistory" : response.MissingReason ?? response.Status;
                return result with { Reason=reason,RetryAfterUtc=Defer(reason,5) };
            }
            var fresh = MonitoringResearch.Bars(response, LocalMarketReader.Zone(q.Item), q.Minutes)
                .Select(b => MarketSessionResolver.Convert(q.Item,q.Minutes,b,response.TrCode,received))
                .OfType<MarketBar>().Where(b => b.ClosedUtc <= ctx.AsOfUtc &&
                    (q.Range is not { } range || b.OpenUtc >= range.FromUtc && b.OpenUtc < range.ToUtc)).ToArray();
            if (ctx.Purpose == MarketUse.LiveAnalysis && q.Item.Market == "Stock" && q.Minutes == 1 &&
                q.Range == null && response.StockHours is { } hours && (response.Status == "ok" || response.MoreHistoryOnly))
                await ConfirmHoursAsync(hours,received,fresh,token).ConfigureAwait(false);
            var persisted = true;
            if (fresh.Length > 0)
                persisted = await SaveAsync(fresh.Select(b => MarketDataStore.Bar(key,b)), Current, token).ConfigureAwait(false);
            if (q.MinutePairId is { } pairId && q.Minutes == 1)
                scheduler?.TrafficLog?.Chart(response.TrCode, "preload", pairId, 1, rows: fresh.Length,
                    coverage: persisted ? "saved" : "save_failed");
            if (!Current()) throw new OperationCanceledException("시장 조회 세션 변경", token);
            var merged = fresh.Concat(bars).OrderByDescending(b => b.ReceivedUtc).DistinctBy(b => b.OpenUtc)
                .OrderBy(b => b.OpenUtc).TakeLast(count).ToArray();
            var next = CoveragePlanner.Assess(q,ctx,merged,sessions,fresh.Length == 0 ? source : bars.Length > 0 ? "Mixed" : "Xing");
            // A history cursor points to older bars. Never waive a truncation, interruption or coverage gap.
            var coveredPage = response.MoreHistoryOnly && q.Range == null && q.Minutes is > 0 and < 1440 &&
                merged.Length == count && next.Freshness == MarketFreshness.LastSession &&
                fresh.Any(b => b.ClosedUtc == next.LastEventUtc) &&
                merged.All(b => b.ClosedUtc - b.OpenUtc == TimeSpan.FromMinutes(q.Minutes));
            if (next.Status != MarketStatus.Complete || response.Status == "partial" && !coveredPage)
            {
                var until = Defer(next.Reason ?? "PartialPage",q.Minutes == 1440 ? 30 : Math.Min(5,q.Minutes));
                next = next with { RetryAfterUtc = until, Status = merged.Length > 0 ? MarketStatus.Partial : MarketStatus.Empty,
                    Reason = next.Reason ?? "PartialPage" };
            }
            else _retry.TryRemove(retryKey,out _);
            return next with { Persisted = persisted };
        }
        catch (XingQueryException e)
        {
            if (!Current()) throw new OperationCanceledException(token);
            return result with { Reason=e.Code,RetryAfterUtc=Defer(e.Code,1) };
        }
        catch (Exception e) when (e is InvalidOperationException or System.IO.IOException or UnauthorizedAccessException)
        {
            if (!Current()) throw new OperationCanceledException(token);
            System.Diagnostics.Trace.TraceWarning("과거 자료 보충 실패 {0}",e.GetType().Name);
            return result with { Reason="ProviderError", RetryAfterUtc=Defer("ProviderError",5) };
        }
    }

    private static bool IsMinutePreload(BarQuery q,MarketReadContext ctx) =>
        q.MinutePairId!=null && q.Minutes==1 && q.Count is 21 or 210 &&
        q.Range==null && ctx.Purpose==MarketUse.LiveAnalysis;

    private Task<BrokerQueryResult?> FetchAsync(BarQuery q, MarketReadContext ctx,
        MarketDataResult<MarketBar> local, Func<bool> current, CancellationToken token)
    {
        async Task<BrokerQueryResult?> Run()
        {
            bool Reserve() => current() && (ctx.Reserve?.Invoke() ?? true);
            var stock = q.Item.Market == "Stock";
            if (!stock && q.Minutes == 1440)
                return await catalog!.ReadMonitoringAsync("o3108",q.Item.Id,5,Reserve,current,token,cacheOnly:false);
            var daily = q.Minutes == 1440;
            var id = daily ? "stock.daily_bars" : stock ? "stock.minute_bars" : "future.minute_bars";
            var end = MarketTime.KoreaDay(ctx.AsOfUtc);
            if (daily && local.MissingRanges is { Length: > 0 } gaps && local.Items.Length >= (q.LastSessions ?? q.Count))
                end = MarketTime.KoreaDay(gaps[^1].ToUtc);
            var start = end.AddDays(-30);
            var earliest = MarketTime.KoreaDay(clock.GetUtcNow()).AddDays(-31);
            if (start < earliest) start = earliest;
            // Share the same bounded t8410 page across lookbacks. ResolveAsync clips
            // each consumer's rows to its requested range before saving or returning.
            if (daily && q.Range is { } requested && (MarketTime.KoreaDay(requested.FromUtc) > end ||
                MarketTime.KoreaDay(requested.ToUtc.AddTicks(-1)) < start)) return null;
            if (end < MarketTime.KoreaDay(clock.GetUtcNow()).AddDays(-30) && daily) return null;
            var input = new BrokerQueryInput(q.Item.Id, daily ? start.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture) : null,
                daily ? end.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture) : null,
                daily ? null : q.Minutes.ToString(CultureInfo.InvariantCulture));
            return await catalog!.RunAsync(id,BrokerQueryCatalog.Version,input,Reserve,token,current,
                preloadFive: IsMinutePreload(q,ctx)).ConfigureAwait(false);
        }
        return Run();
    }

    internal async Task<bool> SaveAsync(IEnumerable<StoredSample> rows, Func<bool> current, CancellationToken token,
        TradingSession? tradingSession = null)
    {
        try
        {
            await store.SaveAsync(rows,clock.GetUtcNow(),token,current,tradingSession).ConfigureAwait(false);
            return true;
        }
        catch (SqliteException ex)
        {
            Interlocked.Increment(ref _writeErrors);
            System.Diagnostics.Trace.TraceWarning("Market data save failed: {0}", ex.SqliteErrorCode);
            return false;
        }
    }

    public async Task<MarketAvailability> GetAvailabilityAsync(BarQuery query, MarketReadContext context, CancellationToken token)
    {
        context.Check();
        var r = await GetBarsAsync(query,context with { Purpose = MarketUse.LocalOnly },token).ConfigureAwait(false);
        return new(r.Items.Length, r.Items.FirstOrDefault()?.OpenUtc,r.LastEventUtc,r.Reason,r.MissingRanges ?? []);
    }
}
