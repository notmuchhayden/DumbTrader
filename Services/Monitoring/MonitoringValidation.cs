namespace DumbTrader.Services;

// These are retrospective diagnostics, not trade results or forecasts. A replay cannot
// certify prospective paper performance, even when both chronological checks succeed.
internal sealed record MonitoringValidationReport(string InstrumentId, int Minutes, int Interval, string Unit,
    int Samples, int Days, int WithBook, int AiEntries, int AiCorrect, MonitoringScores Holdout, MonitoringScores Forward)
{
    internal bool ReplayPassed => Holdout.Passed && Forward.Passed;
    internal string Summary
    {
        get
        {
            var check = Samples == 0 ? "연속 체결 이력 부족" :
                ReplayPassed ? "재생 기준 통과 · 후속 모의 관측 필요" : "예측 검증 중";
            var entries = AiEntries > 0 ? $"발표 후 첫 종가 기준 진입 방향 일치 {AiCorrect}/{AiEntries}건" : "진입 방향 표본 없음";
            return $"{Minutes}분 · {check} · {Interval}분봉 {Samples}건 / {Days}거래일 · 호가 {WithBook}건" +
                $" · {entries}\n" +
                $"보류 {Holdout.Describe(Unit)}  |  후속 재생 {Forward.Describe(Unit)}";
        }
    }
}

internal static partial class MonitoringValidation
{
    private sealed record Observation(DateTimeOffset Start, DateTimeOffset End, DateTimeOffset Segment,
        DateTimeOffset Session, MonitoringCandle Bar, decimal? Depth);
    private sealed record Sample(DateTimeOffset Day, int Phase, int Momentum, bool HighVolume, int Flow,
        int? Depth, double Change, double Volatility);

    internal static MonitoringValidationReport[] Evaluate(IEnumerable<MonitoringDecision> history,
        Func<string, string?> loadSnapshot)
    {
        var results = new List<MonitoringValidationReport>();
        var groups = history.DistinctBy(d => d.DecisionId)
            .Where(d => d.Market is "Stock" or "OFuture" && d.StartedAtUtc <= d.DataCutoffUtc &&
                d.DataCutoffUtc <= d.PublishedAtUtc && d.PublishedAtUtc < d.ExpiresAtUtc)
            .GroupBy(d => (d.Market, d.Instrument.Exchange, d.InstrumentId, d.Instrument.Symbol,
                d.ContractMonth, d.Instrument.MasterTick));
        foreach (var group in groups)
        {
            var decisions = group.OrderBy(x => x.DataCutoffUtc).ToArray();
            var future = group.Key.Market == "OFuture";
            var observed = new Dictionary<(int Interval, DateTimeOffset End), Observation>();
            foreach (var decision in decisions)
            {
                var json = loadSnapshot(decision.DecisionId);
                if (json == null) continue;
                var frame = MonitoringData.Replay(decision, json);
                // TR bars lack per-trade receipt timestamps and are unsuitable for this experiment.
                if (frame.Minutes is not (1 or 5 or 10) || frame.Tape.StartedUtc == null) continue;
                if (future && (group.Key.MasterTick <= 0 || string.IsNullOrEmpty(group.Key.ContractMonth) ||
                    MarketTime.FutureZone(group.Key.Exchange) == null)) continue;
                Collect(frame, future, decision.DataCutoffUtc, observed);
            }

            foreach (var horizon in new[] { 5, 30 })
            {
                // Use the finest cadence with a contiguous path; never count overlapping views twice.
                var windows = observed.Values.GroupBy(o => (int)(o.End - o.Start).TotalMinutes)
                    .Where(g => horizon % g.Key == 0).OrderBy(g => g.Key)
                    .Select(g => (Step: g.Key, Paths: Paths(g.OrderBy(o => o.End).ToArray(), horizon / g.Key).ToArray()))
                    .FirstOrDefault(x => x.Paths.Any(p => p.Previous != null));
                var step = windows.Step == 0 ? 1 : windows.Step;
                var paths = windows.Paths ?? [];
                var samples = Features(paths, historyTick: future ? group.Key.MasterTick : 0).ToArray();
                var (holdout, forward) = Validate(samples);
                var entries = 0;
                var correct = 0;
                foreach (var d in decisions.Where(d => d.Holding == "보유 없음" &&
                    (d.Direction == "buy" || d.Direction == "short" && future)))
                {
                    // Never score a watch, hold or ambiguous exit as a direction. Use only the
                    // first recorded close after publication; never skip a gap to get a label.
                    var path = paths.FirstOrDefault(p => p.First.Bar.AtUtc > d.PublishedAtUtc &&
                        (p.First.Start <= d.PublishedAtUtc || p.Previous is { } prev &&
                            prev.Start <= d.PublishedAtUtc && prev.Bar.AtUtc <= d.PublishedAtUtc));
                    if (path.First == null || path.First.Bar.ReceivedAtUtc >= d.ExpiresAtUtc) continue;
                    entries++;
                    if (Math.Sign(path.Last.Bar.Close - path.First.Bar.Close) == (d.Direction == "buy" ? 1 : -1))
                        correct++;
                }
                results.Add(new(group.Key.InstrumentId, horizon, step, future ? "틱" : "%p",
                    samples.Length, samples.Select(x => x.Day).Distinct().Count(), samples.Count(x => x.Depth.HasValue),
                    entries, correct, holdout, forward));
            }
        }
        return results.ToArray();
    }

    private static void Collect(MonitoringFrame frame, bool future, DateTimeOffset cutoff,
        Dictionary<(int Interval, DateTimeOffset End), Observation> observed)
    {
        var tape = frame.Tape;
        var segment = tape.StartedUtc!.Value;
        var step = TimeSpan.FromMinutes(frame.Minutes);
        foreach (var bar in tape.Candles)
        {
            if (!bar.Complete || bar.Volume <= 0 || bar.Close <= 0 || bar.ReceivedAtUtc < bar.AtUtc) continue;
            var start = new DateTimeOffset(bar.AtUtc.UtcTicks / step.Ticks * step.Ticks, TimeSpan.Zero);
            var end = start + step;
            if (segment > start || end > cutoff || bar.ReceivedAtUtc > end) continue;
            DateTimeOffset session;
            if (future)
            {
                if (tape.OpenedUtc is not { } opened || tape.ClosedUtc is not { } closed ||
                    start < opened || end > closed) continue;
                session = opened;
            }
            else
            {
                var day = MarketTime.KoreaDay(start);
                session = MarketTime.KoreaStart(day).ToUniversalTime().AddHours(9);
                if (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday || start < session ||
                    end > session.AddHours(6.5)) continue;
            }
            var key = (frame.Minutes, end);
            if (observed.ContainsKey(key)) continue; // First version only; never backfill a later correction.
            var book = tape.BookAt(end);
            decimal? depth = book != null && book.IsFresh(end) && book.AtUtc >= start ? book.ImbalancePercent : null;
            observed[key] = new(start, end, segment, session, bar, depth);
        }
    }

    private static IEnumerable<(Observation? Previous, Observation First, Observation Last, double Volatility)>
        Paths(Observation[] rows, int length)
    {
        static bool Adjacent(Observation a, Observation b) =>
            a.Session == b.Session && a.Segment == b.Segment && a.End == b.Start;
        for (var i = 0; i + length < rows.Length; i++)
        {
            double variance = 0;
            var last = i;
            while (last < i + length && Adjacent(rows[last], rows[last + 1]))
            {
                var r = Math.Log((double)(rows[last + 1].Bar.Close / rows[last].Bar.Close));
                variance += r * r;
                last++;
            }
            if (last == i + length)
                yield return (i > 0 && Adjacent(rows[i - 1], rows[i]) ? rows[i - 1] : null,
                    rows[i], rows[last], 100 * Math.Sqrt(variance));
        }
    }

    private static IEnumerable<Sample> Features(
        IEnumerable<(Observation? Previous, Observation First, Observation Last, double Volatility)> paths,
        decimal historyTick)
    {
        foreach (var (previous, first, last, volatility) in paths)
        {
            if (previous == null) continue;
            var now = first.Bar;
            var prev = previous.Bar;
            decimal? flow = historyTick > 0 ? now.Cvd - prev.Cvd : now.FlowPercent;
            if (!flow.HasValue) continue;
            var change = historyTick > 0 ? (last.Bar.Close - now.Close) / historyTick :
                100 * (last.Bar.Close / now.Close - 1);
            yield return new(first.Session, (int)(first.Start - first.Session).TotalHours / 2,
                Math.Sign(now.Close - prev.Close), now.Volume > prev.Volume,
                Math.Sign(flow.Value), first.Depth.HasValue ? Math.Sign(first.Depth.Value) : null,
                (double)change, volatility);
        }
    }
}
