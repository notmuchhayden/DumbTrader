using System.Collections.Concurrent;

namespace DumbTrader.Services;

internal sealed partial class MarketDataService
{
    private readonly ConcurrentDictionary<(SeriesKey Key,long? Epoch),DateTimeOffset> _previousRetry = [];
    private readonly ConcurrentDictionary<(SeriesKey Key,long? Epoch),DateTimeOffset> _minuteRetry = [];

    // A normal latest-page request can return just today's 8-13 samples at the open.
    // Target the last confirmed trading date explicitly. Never guess a missing weekday.
    internal static TradingSession? PreviousStockSession(TradingSession[] sessions,DateTimeOffset now)
    {
        var today=MarketTime.KoreaDay(now);
        for (var day=today.AddDays(-1); day>=today.AddDays(-14); day=day.AddDays(-1))
        {
            var rows=sessions.Where(s=>s.ReceivedUtc<=now && MarketTime.KoreaDay(s.StartUtc)==day &&
                s.Source.StartsWith("calendar/",StringComparison.Ordinal)).ToArray();
            var open=rows.Where(s=>s.EndUtc>s.StartUtc && s.Source.StartsWith("calendar/open/")).MaxBy(s=>s.EndUtc);
            if (open!=null) return open;
            if (rows.Length==0 && day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)) break;
        }
        return null;
    }

    private static MarketRange PreviousStockRange(TradingSession prior)
    {
        var start=prior.EndUtc.AddMinutes(-230);
        return new(start<prior.StartUtc ? prior.StartUtc : start,prior.EndUtc);
    }

    // The stock history cursor can point farther back than the requested tail.
    // Only waive the refused next page after validating the merged, saved range.
    internal static bool CoveredPreviousStockRepair(BarQuery query,MarketReadContext context,
        TradingSession[] sessions,MarketDataResult<MarketBar> history,BackfillCoordinator.Batch batch) =>
        batch is { Failure:"budget_exhausted", Persisted:true } &&
        context.Purpose==MarketUse.LiveAnalysis && query is { Item.Market:"Stock", Minutes:1, Range:{ } range } &&
        PreviousStockSession(sessions,context.AsOfUtc) is { } prior && range==PreviousStockRange(prior) &&
        history is { Status:MarketStatus.Complete, MissingRanges.Length:0, Items.Length:>0 } &&
        batch.Bars.Any(b=>b.OpenUtc>=range.FromUtc && b.ClosedUtc<=range.ToUtc) &&
        history.Items.All(b=>b.Valid && !b.DateOnly && b.ReceivedUtc>=b.ClosedUtc &&
            b.OpenUtc>=range.FromUtc && b.ClosedUtc<=range.ToUtc && b.ClosedUtc==b.OpenUtc.AddMinutes(1));

    internal async Task<bool> RepairPreviousStockAsync(SupervisorInstrument item,DateTimeOffset now,
        Func<bool> current,Func<bool> reserve,CancellationToken token)
    {
        if (item.Market!="Stock" || backfill==null || Epoch==null || !BackfillEnabled || !CollectionEnabled ||
            Mode(item,"AI")!=MarketMode.Enabled || !current()) return false;
        var key=(BarsKey(EnvironmentId,new(item,1)),Epoch);
        if (_previousRetry.GetValueOrDefault(key)>now) return false;
        var sessions=await SessionsAsync(item,now,token).ConfigureAwait(false);
        if (PreviousStockSession(sessions,now) is not { } prior) return false;
        var range=PreviousStockRange(prior);
        var query=new BarQuery(item,1,230,range);
        var local=await GetBarsAsync(query,new(MarketUse.LocalOnly,now,KnownAtUtc:now,Lifetime:token),token)
            .ConfigureAwait(false);
        if (local.Status==MarketStatus.Complete || !current()) return false;
        var used=false;
        bool OnePage()
        {
            if (used || !current() || !reserve()) return false;
            return used=true;
        }
        var result=await GetBarsAsync(query,new(MarketUse.LiveAnalysis,now,Reserve:OnePage,
            Authorized:current,Lifetime:token),token).ConfigureAwait(false);
        if (used)
        {
            if (_previousRetry.Count>=512) _previousRetry.TryRemove(_previousRetry.MinBy(p=>p.Value).Key,out _);
            _previousRetry[key]=now.AddMinutes(result.Persisted && result.Status==MarketStatus.Complete ? 60 : 10);
        }
        return used;
    }

    internal bool MinuteDeferred(SupervisorInstrument item,DateTimeOffset now) =>
        _minuteRetry.GetValueOrDefault((BarsKey(EnvironmentId,new(item,1)),Epoch))>now;

    // Once the previous day is handled separately, the rotation can request
    // just the elapsed minutes of today's first page. Analysis still requires
    // its original 21-bar window (or 11 for the isolated short strategy).
    internal static int? OpeningMinuteCount(TradingSession[] sessions,DateTimeOffset now)
    {
        var active=sessions.FirstOrDefault(s=>s.Source.StartsWith("calendar/open/") &&
            s.ReceivedUtc<=now && s.StartUtc<=now && now<s.EndUtc);
        if (active==null) return null;
        var elapsed=(int)(now-active.StartUtc).TotalMinutes;
        return elapsed<39 ? elapsed : null;
    }

    internal int RepairWidth(SupervisorInstrument item,CodexSupervisorAnalyst.BarSnapshot[] windows,
        DateTimeOffset now,bool supplement)
    {
        bool Deferred(int width) => _retry.TryGetValue((BarsKey(EnvironmentId,new(item,width)),Epoch,null,21),
            out var retry) && retry.Until>now;
        return CodexSupervisorAnalyst.RepairInterval(windows,now,item.Market=="OFuture",supplement,
            MinuteDeferred(item,now) || Deferred(1),Deferred);
    }

    // Suppress an immediate retry across 21/39/210-row consumers, not the next closed minute.
    private void TrackMinuteGap(BarQuery query,MarketDataResult<MarketBar> result,DateTimeOffset now)
    {
        if (query.Minutes!=1 || query.Range!=null ||
            result.Reason is not ("MissingRange" or "InsufficientSamples" or "Stale" or "PartialPage" or "NotCollected")) return;
        if (_minuteRetry.Count>=512) _minuteRetry.TryRemove(_minuteRetry.MinBy(p=>p.Value).Key,out _);
        _minuteRetry[(BarsKey(EnvironmentId,query),Epoch)] =
            now.AddTicks(TimeSpan.TicksPerMinute-now.UtcTicks%TimeSpan.TicksPerMinute).AddSeconds(2);
    }
}
