namespace DumbTrader.Services;

internal static class MarketSessionResolver
{
    internal static bool Valid(SupervisorInstrument item) => item.Market switch
    {
        "Stock" => item.ContractMonth == null && item.Id == $"Stock/{item.Exchange}/{item.Symbol}",
        "OFuture" => !string.IsNullOrEmpty(item.ContractMonth) &&
            item.Id == $"OFuture/{item.Exchange}/{item.Symbol}@{item.ContractMonth}" &&
            MarketTime.FutureZone(item.Exchange) != null,
        _ => false
    };

    internal static MarketRange? Dates(SupervisorInstrument item, DateOnly first, DateOnly last)
    {
        var zone = SupervisorResearchData.Zone(item);
        if (zone == null || first > last || last == DateOnly.MaxValue ||
            !MarketTime.TryUtc(first.ToDateTime(TimeOnly.MinValue), zone, out var from) ||
            !MarketTime.TryUtc(last.AddDays(1).ToDateTime(TimeOnly.MinValue), zone, out var to)) return null;
        return new(from, to);
    }

    // Weekdays are candidate trading dates only. An absent weekday is not proof of a holiday.
    internal static DateTimeOffset? LastClose(BarQuery query, DateTimeOffset at, TradingSession[] sessions)
    {
        var session = sessions.Where(s => s.EndUtc>s.StartUtc &&
            (query.Minutes==1440 ? s.EndUtc<=at : s.StartUtc.AddMinutes(query.Minutes)<=at))
            .MaxBy(s => s.StartUtc);
        if (query.Item.Market == "Stock")
        {
            session = null;
            var day = MarketTime.KoreaDay(at);
            for (int i=0; i<370; i++,day=day.AddDays(-1))
            {
                var segments = sessions.Where(s=>MarketTime.KoreaDay(s.StartUtc)==day).ToArray();
                if (segments.Length==0)
                {
                    if (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) continue;
                    var start = MarketTime.KoreaStart(day).AddHours(9);
                    segments = [new(query.Item.Id,day.ToString("yyyyMMdd"),start,start.AddHours(6.5),"normal",at)];
                }
                var segment = segments.Where(s=>s.EndUtc>s.StartUtc &&
                    (query.Minutes==1440 ? s.EndUtc<=at : s.StartUtc.AddMinutes(query.Minutes)<=at))
                    .MaxBy(s=>s.StartUtc);
                if (segment == null) continue;
                session=segment;
                break;
            }
        }
        if (session == null) return null;
        if (at >= session.EndUtc) return session.EndUtc;
        return session.StartUtc.AddMinutes(Math.Floor((at-session.StartUtc).TotalMinutes / query.Minutes) * query.Minutes);
    }

    internal static MarketBar? Convert(SupervisorInstrument item, int minutes, MonitoringBar bar,
        string source, DateTimeOffset? received, bool dateOnly = false)
    {
        if (bar.Volume < 0 || bar.Volume > long.MaxValue || decimal.Truncate(bar.Volume) != bar.Volume ||
            received < bar.AtUtc || item.Market == "Stock" && bar.Low <= 0) return null;
        var open = bar.AtUtc.AddMinutes(-minutes);
        if (minutes == 1440)
        {
            var zone = SupervisorResearchData.Zone(item);
            if (zone == null || !MarketTime.TryUtc(TimeZoneInfo.ConvertTime(bar.AtUtc, zone).Date, zone, out open))
                return null;
            if (item.Market == "Stock") open = open.AddHours(9);
        }
        MarketBar result = new(open, bar.AtUtc, bar.Open, bar.High, bar.Low, bar.Close,
            (long)bar.Volume, source, received, DateOnly: dateOnly);
        return result.Valid ? result : null;
    }
}

internal static class CoveragePlanner
{
    internal static MarketRange[] Merge(IEnumerable<MarketRange> spans)
    {
        List<MarketRange> result = [];
        foreach (var r in spans.OrderBy(r => r.FromUtc))
        {
            if (result.Count == 0 || r.FromUtc > result[^1].ToUtc) result.Add(r);
            else if (r.ToUtc > result[^1].ToUtc) result[^1] = new(result[^1].FromUtc, r.ToUtc);
        }
        return result.ToArray();
    }

    internal static MarketDataResult<MarketBar> Assess(BarQuery q, MarketReadContext ctx, MarketBar[] bars,
        TradingSession[] sessions, string source)
    {
        var at = ctx.AsOfUtc;
        var expected = MarketSessionResolver.LastClose(q, at, sessions);
        var last = bars.LastOrDefault()?.ClosedUtc;
        // In a confirmed regular KRX session the final ten minutes are a call auction.
        // Do not invent continuous bars there, or discard an actual closing print.
        bool Auction(TradingSession row) => q.Item.Market=="Stock" && q.Minutes is 1 or 3 or 5 or 10 or 15 &&
            row.Source.StartsWith("calendar/open/",StringComparison.Ordinal) &&
            row.EndUtc == MarketTime.KoreaStart(MarketTime.KoreaDay(row.StartUtc)).AddMinutes(930) &&
            row.StartUtc < row.EndUtc.AddMinutes(-10);
        if (expected is { } close && sessions.Any(s=>Auction(s) && close>s.EndUtc.AddMinutes(-10) && close<=s.EndUtc))
        {
            var continuous = MarketTime.KoreaStart(MarketTime.KoreaDay(close)).AddMinutes(920);
            expected = last > continuous && last <= close ? last : continuous;
        }
        var covered = Merge(bars.Select(b => new MarketRange(b.OpenUtc, b.ClosedUtc)));
        List<MarketRange> gaps = [];
        var count = q.LastSessions ?? q.Count;
        var range = q.Range;
        var left = range?.FromUtc ?? bars.FirstOrDefault()?.OpenUtc;
        var right = range?.ToUtc ?? expected ?? last;
        if (right > at) right = at;
        if (left is { } from && right is { } to && from < to)
        {
            // Only test within sessions. Breaks and overnight boundaries are not missing bars.
            var windows = sessions.Where(s => s.EndUtc > from && s.StartUtc < to)
                .Select(s => new MarketRange(s.StartUtc, Auction(s) ? s.EndUtc.AddMinutes(-10) : s.EndUtc)).ToList();
            if (q.Item.Market == "Stock")
            {
                for (var day = MarketTime.KoreaDay(from); day <= MarketTime.KoreaDay(to); day = day.AddDays(1))
                {
                    if (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ||
                        sessions.Any(s => MarketTime.KoreaDay(s.StartUtc) == day)) continue;
                    var start = MarketTime.KoreaStart(day).AddHours(9);
                    windows.Add(new(start, start.AddHours(6.5)));
                }
            }
            foreach (var window in windows)
            {
                var cursor = window.FromUtc < from ? from : window.FromUtc;
                var end = window.ToUtc > to ? to : window.ToUtc;
                if (cursor >= end) continue;
                if (q.Minutes == 1440)
                {
                    if (end == window.ToUtc && !bars.Any(b => b.ClosedUtc >= end && b.OpenUtc <= cursor))
                        gaps.Add(new(cursor, end));
                    continue;
                }
                var step = TimeSpan.FromMinutes(q.Minutes).Ticks;
                end = end.AddTicks(-((end - window.FromUtc).Ticks % step));
                foreach (var span in covered)
                {
                    if (span.ToUtc <= cursor) continue;
                    if (span.FromUtc >= end) break;
                    if (span.FromUtc > cursor) gaps.Add(new(cursor, span.FromUtc));
                    cursor = span.ToUtc;
                    if (cursor >= end) break;
                }
                if (cursor < end) gaps.Add(new(cursor, end));
            }
        }
        var unknown = q.Item.Market == "OFuture" && (expected is null || sessions.Length == 0 ||
            bars.Any(b=>b.DateOnly) || sessions.Max(s=>s.EndUtc)<at && range==null ||
            range is { } requested && (sessions.Min(s=>s.StartUtc)>requested.FromUtc ||
                sessions.Max(s=>s.EndUtc)<(requested.ToUtc<at ? requested.ToUtc : at)));
        var reason = bars.Length == 0 ? "NotCollected" : gaps.Count > 0 ? "MissingRange" :
            range == null && bars.Length < count ? "InsufficientSamples" :
            unknown ? "UnknownSession" : range == null && last < expected ? "Stale" : null;
        return new(bars, bars.Length == 0 ? MarketStatus.Empty :
            reason == null ? MarketStatus.Complete : MarketStatus.Partial, source, reason, Merge(gaps),
            unknown ? MarketFreshness.Unknown : last.HasValue && last == expected ?
            MarketFreshness.LastSession : MarketFreshness.Historical)
        {
            RequestedRange = range, CoveredRanges = covered, LastEventUtc = last,
            SessionId = sessions.FirstOrDefault(s => last > s.StartUtc && last <= s.EndUtc)?.TradingDay
        };
    }
}
