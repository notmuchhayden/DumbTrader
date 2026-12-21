namespace DumbTrader.Services;

internal static class StockAnalysisPolicy
{
    // These quotas control research coverage only. No bucket authorizes an order.
    internal static SupervisorCandidate[] Diversify(IEnumerable<SupervisorCandidate> source)
    {
        var rows = source.DistinctBy(c => c.Instrument.Id)
            .OrderByDescending(c => c.TradingValue ?? c.LastPrice * c.Volume / 1_000_000m ?? 0)
            .ThenByDescending(c => c.Volume).ThenBy(c => c.Instrument.Id, StringComparer.Ordinal).ToArray();
        var ordinary = rows.Where(c => c.ChangePercent is null or < 15).ToArray();
        var groups = ordinary.Where(c => c.ChangePercent.HasValue && c.LastPrice > 0)
            .ToLookup(c => MarketRegimeAnalyzer.EvaluateFromQuoteOnly("Stock", c).Regime);
        var picks = new Dictionary<string, SupervisorCandidate>(StringComparer.Ordinal);
        void Take(IEnumerable<SupervisorCandidate> pool, int quota)
        {
            foreach (var c in pool)
            {
                if (picks.Count >= 30) break;
                if (picks.TryAdd(c.Instrument.Id, c) && --quota == 0) break;
            }
        }

        Take(ordinary.Where(c => c.Instrument.IsEtf), 2);
        Take(groups["Pullback"], 5);
        Take(groups["TrendUp"], 6);
        Take(groups["Range"].Where(c => c.DayHigh > c.DayLow), 4);
        Take(ordinary.Where(c => c.VolumeSurgePercent > 0).OrderByDescending(c => c.VolumeSurgePercent), 5);
        Take(rows.Where(c => c.ChangePercent >= 15), 2);
        Take(ordinary, 30);
        return picks.Values.ToArray();
    }

    internal static HashSet<string> Revisit(IEnumerable<SupervisorPlan> plans, DateTimeOffset now,
        IReadOnlyCollection<SupervisorCandidate> candidates)
    {
        var present = candidates.Select(c => c.Instrument.Id).ToHashSet(StringComparer.Ordinal);
        return plans.Where(p => p.IssuedAt <= now && p.ExpiresAt > now.AddMinutes(-5) &&
                present.Contains(p.Selection.InstrumentId) && (p.Armed || p.NeedsBarRefresh || p.Selection.Recheck != null))
            .OrderByDescending(p => p.Armed).ThenByDescending(p => p.Selection.Recheck != null)
            .ThenBy(p => p.ExpiresAt).ThenBy(p => p.Selection.InstrumentId, StringComparer.Ordinal)
            .Select(p => p.Selection.InstrumentId).Take(4).ToHashSet(StringComparer.Ordinal);
    }

    // Only candidate discovery and new orders stop at the closing auction.
    // Positions, cancellations and risk checks run on their independent execution loop.
    internal static bool ScanAllowed(DateTimeOffset now,TradingSession[] calendar,bool warm = true)
    {
        var day = MarketTime.KoreaDay(now);
        var today = calendar.Where(s=>MarketTime.KoreaDay(s.StartUtc)==day && s.ReceivedUtc<=now)
            .OrderBy(s=>s.StartUtc).ToArray();
        if (today.Length == 0)
        {
            if (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) return false;
            var start = MarketTime.KoreaStart(day).AddHours(9);
            return now >= start.AddMinutes(warm ? -30 : 0) && now < start.AddMinutes(380);
        }
        if (warm && PreOpen(now,today) != null) return true;
        return today.Any(s=>s.StartUtc<=now && now < (s == today[^1] ? s.EndUtc.AddMinutes(-10) : s.EndUtc));
    }

    internal static DateTimeOffset? PreOpen(DateTimeOffset now, TradingSession[] sessions)
    {
        var day = MarketTime.KoreaDay(now);
        var today = sessions.Where(s => MarketTime.KoreaDay(s.StartUtc) == day).ToArray();
        if (today.Length == 0 && day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) return null;
        var open = today.Length == 0 ? MarketTime.KoreaStart(day).AddHours(9)
            : today.Where(s => s.EndUtc > s.StartUtc).Min(s => (DateTimeOffset?)s.StartUtc);
        return now >= open?.AddMinutes(-30) && now < open ? open : null;
    }

    internal static SupervisorInstrument[] WarmTargets(IEnumerable<SupervisorInstrument> instruments,
        SupervisorAccountState state, IEnumerable<SupervisorPlan> previous, SupervisorCandidate[] selected)
    {
        var stocks = instruments.Where(i => i.Market == "Stock").ToArray();
        var prior = previous.Where(p => p.AccountKey == state.Account.Key && p.Selection.Direction == "buy")
            .OrderByDescending(p => p.IssuedAt).Select(p => p.Selection.InstrumentId).Distinct().Take(10);
        var available = stocks.ToDictionary(i => i.Id);
        return stocks.Where(i => state.Positions.ContainsKey(i.Symbol) ||
                state.Orders.Any(o => o.Symbol == i.Symbol && o.Remaining > 0))
            .Concat(prior.Where(available.ContainsKey).Select(id => available[id]))
            .Concat(selected.Select(c => c.Instrument).Where(i => available.ContainsKey(i.Id)))
            .Concat(stocks.Where(i => i.IsEtf && i.Symbol is "069500" or "229200"))
            .DistinctBy(i => i.Id).Take(30).ToArray();
    }

    // The last eligible 10:00 closed bar may be evaluated up to the next five-minute close.
    internal static DateTimeOffset OpeningEnd(DateTimeOffset at) =>
        MarketTime.KoreaStart(MarketTime.KoreaDay(at)).AddHours(10).AddMinutes(5);

    internal static bool OpeningExpired(DateTimeOffset at) => at >= OpeningEnd(at);

    internal static DateTimeOffset Expiry(string market, TradingProfile profile, SupervisorSelection pick,
        DateTimeOffset began, DateTimeOffset defaultExpiry)
    {
        if (market != "Stock" || pick.Direction != "buy" || profile.Horizon == "Scalp") return defaultExpiry;
        var start = MarketTime.KoreaStart(MarketTime.KoreaDay(began)).AddHours(9);
        if (began < start) return began;
        var end = pick.StrategyId == "opening-breakout" ? OpeningEnd(began) :
            profile.Horizon == "Day" ? MarketTime.KoreaStart(MarketTime.KoreaDay(began)).AddHours(15).AddMinutes(10)
            : defaultExpiry;
        return end < defaultExpiry ? end : defaultExpiry;
    }

    internal static DateTimeOffset NextScan(string market, DateTimeOffset last)
    {
        var next = last.AddMinutes(5);
        if (market != "Stock") return next;
        var open = MarketTime.KoreaStart(MarketTime.KoreaDay(last)).AddHours(9);
        if (last < open && next > open) return open;
        var cutoff = OpeningEnd(last);
        return last < cutoff && next > cutoff ? cutoff : next;
    }
}
