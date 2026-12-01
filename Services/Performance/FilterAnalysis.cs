namespace DumbTrader.Services;

internal static class FilterAnalysis
{
    private sealed record Point(StudyTick Tick, int Second);
    private readonly record struct VolumeAt(int Second, long Volume);
    private static readonly string[] Names = ["학습", "전진 1", "전진 2", "최종"];

    internal static FilterReport Evaluate(FilterStudy spec, IReadOnlyList<StudyTick> tape,
        IReadOnlyList<PerformanceBook> quotes, DateTimeOffset now)
    {
        var books = quotes.Where(b => b.Market == spec.Instrument.Market && b.Symbol == spec.Instrument.Symbol && b.Usable)
            .OrderBy(b => b.ObservedAt).ToArray();
        return EvaluateOrdered(spec, tape.OrderBy(t => t.Received).ThenBy(t => t.Time).ThenBy(t => t.Volume).DistinctBy(t => t.Key),
            at => { var i = LastAtOrBefore(books.Length, j => books[j].ObservedAt <= at); return i < 0 ? null : books[i]; }, now);
    }

    internal static FilterReport EvaluateOrdered(FilterStudy spec, IEnumerable<StudyTick> tape,
        Func<DateTimeOffset, PerformanceBook?> bookAt, DateTimeOffset now)
    {
        spec.Validate();
        var zone = TimeZoneInfo.FindSystemTimeZoneById(spec.Zone);
        var stock = spec.Instrument.Market == "Stock";
        var datesObserved = new List<DateOnly>();
        var history = new Queue<VolumeAt[]>();
        var signals = new List<FilterSignal>();
        var points = new List<Point>();
        int count = 0;
        DateOnly? activeDay = null;
        void FinishDay(DateOnly day)
        {
            var index = day >= spec.Start ? FindSignal(stock, points) : null;
            var complete = day >= spec.Start && SignalWindowObserved(stock, points, index, spec.MaximumSignalGapMinutes);
            if (complete) datesObserved.Add(day);
            if (index is { } found)
            {
                var p = points[found];
                var (value, reason) = stock ? RelativeVolume(p, history, spec.HistoryDays)
                    : Spread(p.Tick.Received, bookAt(p.Tick.Received), spec.Instrument.TickSize);
                if (complete) signals.Add(Outcome(spec, day, points, found, value, reason));
                else signals.Add(new FilterSignal(day, p.Tick.Received, p.Tick.Price, null, "원신호 이전 관측 공백",
                    null, null, null, null, null, null) { ObservationGap = "원신호 이전 관측 공백" });
            }
            if (stock)
            {
                history.Enqueue(points.GroupBy(p => p.Second).Select(g => new VolumeAt(g.Key, g.Last().Tick.Volume)).ToArray());
                if (history.Count > spec.HistoryDays) history.Dequeue();
            }
            points.Clear();
        }
        DateTimeOffset lastExchangeTime = DateTimeOffset.MinValue;
        foreach (var t in tape)
        {
            if (t.Time < lastExchangeTime || t.Received < t.Time || t.Received > now || t.Received - t.Time > TimeSpan.FromSeconds(5) ||
                !double.IsFinite(t.Price) || stock && (t.Price <= 0 || t.Volume <= 0)) continue;
            var local = TimeZoneInfo.ConvertTime(t.Time, zone);
            var day = DateOnly.FromDateTime(local.Date);
            if (day > spec.End) continue;
            var second = (int)local.TimeOfDay.TotalSeconds;
            if (stock && (second < 32400 || second > 55800)) continue;
            if (activeDay is { } previous && previous != day) FinishDay(previous);
            activeDay = day;
            if (stock && points.Count > 0 && points[^1].Tick.Volume >= t.Volume) continue;
            points.Add(new(t, second));
            count++;
            lastExchangeTime = t.Time;
        }
        if (activeDay is { } last) FinishDay(last);
        bool Allows(FilterSignal s, double threshold) => s.Feature is { } f && (stock ? f >= threshold : f <= threshold);
        int Segment(DateOnly date) => date < spec.Forward ? 0 : date < spec.SecondForward ? 1 : date < spec.Final ? 2 : 3;
        var weekdayCounts = new int[4];
        for (var n = spec.Start.DayNumber; n <= spec.End.DayNumber; n++)
        {
            var date = DateOnly.FromDayNumber(n);
            if (IsWeekday(date)) weekdayCounts[Segment(date)]++;
        }
        var coveredWeekdays = new int[4];
        foreach (var day in datesObserved.Where(IsWeekday)) coveredWeekdays[Segment(day)]++;
        bool EnoughWeekdays(int segment) => weekdayCounts[segment] > 0 &&
            coveredWeekdays[segment] >= spec.MinimumWeekdayCoverage * weekdayCounts[segment];
        var training = signals.Where(x => Segment(x.Day) == 0).ToArray();
        var attempts = spec.Thresholds.Select(th =>
        {
            var accepted = training.Where(t => Allows(t, th) && t.Net.HasValue).ToArray();
            return new FilterAttempt(th, accepted.Sum(x => x.Net!.Value), accepted.Length, "학습 탈락");
        }).ToArray();
        var completeTraining = EnoughWeekdays(0) && training.Length > 0 &&
            training.Count(t => t.Feature.HasValue) >= spec.MinimumCoverage * training.Length &&
            training.All(t => t.ObservationGap is null);
        var chosen = completeTraining ? attempts.Where(a => a.Trades >= spec.MinTrades).OrderByDescending(a => a.TrainingNet)
            .ThenBy(a => a.Threshold).FirstOrDefault() : null;
        var threshold = chosen?.Threshold;
        attempts = attempts.Select(a => a with
        {
            Status = !completeTraining ? "학습 관측 부족" : a.Trades < spec.MinTrades ? "표본 부족" :
            a.Threshold == threshold ? "학습 선택" : "학습 탈락"
        }).ToArray();
        var traces = signals.Select(s => new FilterTrace(s, Names[Segment(s.Day)], threshold, threshold is { } selected && Allows(s, selected))).ToArray();
        var splits = Names.Select((name, n) =>
        {
            var dates = datesObserved.Where(d => d >= spec.Start && Segment(d) == n).ToArray();
            var rows = traces.Where(t => t.Split == name).ToArray();
            var accepted = rows.Where(t => t.Allowed).ToArray();
            var baseline = Metrics(rows, rows, dates, spec.InitialCapital);
            var filtered = Metrics(rows, accepted, dates, spec.InitialCapital);
            var completed = accepted.Where(t => t.Signal.Net.HasValue).ToArray();
            var dayPnls = completed.GroupBy(t => t.Signal.Day).Select(g => Math.Abs(g.Sum(x => x.Signal.Net!.Value))).ToArray();
            var share = dayPnls.Sum() > 0 ? dayPnls.Max() / dayPnls.Sum() : 0;
            var ci = Bootstrap(rows, dates);
            var coverage = rows.Length == 0 ? 0 : (double)rows.Count(t => t.Signal.Feature.HasValue) / rows.Length;
            var gaps = rows.Count(t => t.Signal.ObservationGap is not null);
            var insufficient = chosen is null || filtered.Trades < spec.MinTrades || dates.Length < spec.MinTrades ||
                share > spec.MaxDayShare || coverage < spec.MinimumCoverage || !EnoughWeekdays(n) || gaps > 0 ||
                rows.Any(t => t.Signal.EntryAt.HasValue && !t.Signal.ExitAt.HasValue);
            var status = insufficient ? "자료 부족" : filtered.StressNet > 0 && filtered.Net > baseline.Net && ci.Lower > 0 ? "통과" : "탈락";
            return new FilterSplit(name, baseline, filtered, ci.Lower, ci.Upper, share, dates.Length, status)
            {
                FeatureCoverage = coverage, CoveredWeekdays = coveredWeekdays[n], CalendarWeekdays = weekdayCounts[n], ExecutionGaps = gaps,
                CoverageReason = $"평일 관측 {coveredWeekdays[n]}/{weekdayCounts[n]}일 (최소 {spec.MinimumWeekdayCoverage:P0}, 휴장 포함) · 신호/체결 관측 공백 {gaps}건"
            };
        }).ToArray();
        var forward = splits.Skip(1).ToArray();
        var status = forward.Any(s => s.Status == "자료 부족") ? "자료 부족" :
            forward.All(s => s.Status == "통과") ? "후속 모의운용 후보" : "탈락";
        return new(spec.Id, status, threshold, attempts, splits, traces, now, count);
    }

    private static bool IsWeekday(DateOnly day) => day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);

    private static bool SignalWindowObserved(bool stock, List<Point> points, int? signal, int maximumGapMinutes)
    {
        if (points.Count == 0) return false;
        var end = signal ?? points.Count - 1;
        var priorMinute = -1;
        var consecutive = 0;
        var referenceObserved = false;
        var maximumGap = TimeSpan.FromMinutes(maximumGapMinutes);
        for (var i = 0; i <= end; i++)
        {
            if (i > 0 && points[i].Tick.Time - points[i - 1].Tick.Time > maximumGap) return false;
            var minute = points[i].Second / 60;
            if (minute == priorMinute) continue;
            consecutive = minute == priorMinute + 1 ? consecutive + 1 : 1;
            priorMinute = minute;
            if (stock ? minute == 544 && consecutive >= 5 : consecutive >= 20) referenceObserved = true;
        }
        // A morning-only stock capture cannot certify an idle day. Futures lack a universal local market close.
        return referenceObserved && (signal.HasValue || !stock || points[^1].Second >= 55800 - maximumGapMinutes * 60);
    }

    // One long opportunity per exchange calendar day. A minute without observations breaks the reference range.
    private static int? FindSignal(bool stock, List<Point> points)
    {
        var highs = new Queue<(int Minute, double High)>();
        var minute = -1;
        var high = double.NegativeInfinity;
        double opening = double.NegativeInfinity;
        for (var i = 0; i < points.Count; i++)
        {
            var p = points[i];
            var next = p.Second / 60;
            if (minute != next)
            {
                if (minute >= 0) highs.Enqueue((minute, high));
                while (highs.Count > (stock ? 5 : 20)) highs.Dequeue();
                if (stock && minute == 544 && highs.Count == 5 && highs.Peek().Minute == 540)
                    opening = highs.Max(x => x.High);
                minute = next;
                high = double.NegativeInfinity;
            }
            high = Math.Max(high, p.Tick.Price);
            if (stock && next >= 545 && double.IsFinite(opening) && p.Tick.Price > opening ||
                !stock && highs.Count == 20 && highs.Peek().Minute == next - 20 && p.Tick.Price > highs.Max(x => x.High))
                return i;
        }
        return null;
    }

    private static (double?, string) RelativeVolume(Point now, Queue<VolumeAt[]> history, int count)
    {
        if (history.Count != count) return (null, $"이전 거래일 {history.Count}/{count}일");
        double total = 0;
        foreach (var day in history)
        {
            var i = LastAtOrBefore(day.Length, j => day[j].Second <= now.Second);
            if (i < 0 || now.Second - day[i].Second > 60 || day[i].Volume <= 0)
                return (null, "과거 같은 시각의 60초 이내 관측이 없음");
            total += day[i].Volume;
        }
        return (now.Tick.Volume / (total / count), $"당일 누적 {now.Tick.Volume:N0} · 과거 {count}일 같은 시각 평균 {total / count:N0}");
    }

    private static (double?, string) Spread(DateTimeOffset at, PerformanceBook? b, double tick)
    {
        if (b is null || !b.Usable || b.ObservedAt > at || at - b.ObservedAt > TimeSpan.FromSeconds(5)) return (null, "신호 이전 5초 이내 호가 없음");
        return ((b.Asks[0] - b.Bids[0]) / tick, $"매수 {b.Bids[0]:G} · 매도 {b.Asks[0]:G} · 틱 {tick:G} · {b.ObservedAt:HH:mm:ss.fff} UTC");
    }

    private static int LastAtOrBefore(int count, Func<int, bool> usable)
    {
        var lo = 0;
        var hi = count;
        while (lo < hi)
        {
            var mid = lo + (hi - lo) / 2;
            if (usable(mid)) lo = mid + 1;
            else hi = mid;
        }
        return lo - 1;
    }

    private static FilterSignal Outcome(FilterStudy s, DateOnly day, List<Point> points, int index, double? feature, string reason)
    {
        var signal = points[index].Tick;
        var result = new FilterSignal(day, signal.Received, signal.Price, feature, reason, null, null, null, null, null, null);
        var maximumGap = TimeSpan.FromMinutes(s.MaximumExecutionGapMinutes);
        FilterSignal Missing(string message) => result with { Evidence = $"{reason} · {message}", ObservationGap = message };
        var entryIndex = points.FindIndex(index + 1, p => p.Tick.Time > signal.Received);
        if (entryIndex < 0 || points[entryIndex].Tick.Time - signal.Received > maximumGap)
            return Missing($"신호 후 {s.MaximumExecutionGapMinutes}분 이내 진입 틱 없음");
        var entry = points[entryIndex].Tick;
        var inst = s.Instrument;
        var multiplier = inst.Market == "Stock" ? 1 : inst.TickValue / inst.TickSize;
        var entryCosts = DumbTrader.Models.FeeTerm.At(s.FeeTerms, inst, entry.Time)?.Fees ?? s.Costs;
        var entryFee = StrategyLedger.CostPerUnit(inst, entryCosts, entry.Price, 1);
        if ((inst.Market == "Stock" ? entry.Price : inst.Margin) + entryFee > s.InitialCapital) return result;
        var exitIndex = points.FindIndex(entryIndex + 1, p => p.Tick.Time >= entry.Received.AddMinutes(s.HoldMinutes));
        result = result with { EntryAt = entry.Received, Entry = entry.Price };
        if (exitIndex < 0 || points[exitIndex].Tick.Time - entry.Received.AddMinutes(s.HoldMinutes) > maximumGap)
            return Missing($"청산 예정 시각 후 {s.MaximumExecutionGapMinutes}분 이내 체결 틱 없음");
        var exit = points[exitIndex].Tick;
        var exitCosts = DumbTrader.Models.FeeTerm.At(s.FeeTerms, inst, exit.Time)?.Fees ?? s.Costs;
        var fees = entryFee + StrategyLedger.CostPerUnit(inst, exitCosts, exit.Price, -1);
        var gross = (exit.Price - entry.Price) * multiplier;
        var marks = new List<double> { 0 };
        for (var i = entryIndex; i <= exitIndex; i++)
        {
            if (i > entryIndex && points[i].Tick.Time - points[i - 1].Tick.Time > maximumGap)
                return Missing($"보유 중 {s.MaximumExecutionGapMinutes}분 초과 관측 공백");
            var mark = i == exitIndex ? gross - fees : (points[i].Tick.Price - entry.Price) * multiplier - entryFee;
            if (mark == marks[^1]) continue;
            if (marks.Count >= 2 && Math.Sign(mark - marks[^1]) == Math.Sign(marks[^1] - marks[^2])) marks[^1] = mark;
            else marks.Add(mark);
        }
        return result with { ExitAt = exit.Received, Exit = exit.Price, Net = gross - fees, Stress = gross - 2 * fees, Marks = marks.ToArray() };
    }

    private static StudyMetrics Metrics(FilterTrace[] all, FilterTrace[] selected, DateOnly[] days, double capital)
    {
        var trades = selected.Select(t => t.Signal).Where(s => s.Net.HasValue).ToArray();
        var net = trades.Select(s => s.Net!.Value).ToArray();
        var equity = capital;
        var peak = capital;
        double dd = 0;
        foreach (var s in trades)
        {
            foreach (var mark in s.Marks ?? [s.Net!.Value])
            {
                peak = Math.Max(peak, equity + mark);
                dd = Math.Max(dd, (peak - equity - mark) / peak);
            }
            equity += s.Net!.Value;
        }
        var daily = trades.GroupBy(s => s.Day).ToDictionary(g => g.Key, g => g.Sum(t => t.Net!.Value));
        return new(net.Length, all.Length, selected.Length, all.Length == 0 ? 0 : (double)selected.Length / all.Length,
            net.Length == 0 ? 0 : (double)net.Count(v => v > 0) / net.Length, net.Where(v => v > 0).DefaultIfEmpty().Average(),
            net.Where(v => v < 0).DefaultIfEmpty().Average(), net.DefaultIfEmpty().Average(), net.Sum(), dd,
            days.Select(d => daily.GetValueOrDefault(d)).DefaultIfEmpty().Min(), days.Count(d => !daily.ContainsKey(d)), trades.Sum(t => t.Stress!.Value));
    }

    // Paired net difference per original completed opportunity; sample full trading days including inactive days.
    private static (double? Lower, double? Upper) Bootstrap(FilterTrace[] rows, DateOnly[] days)
    {
        var grouped = rows.Where(t => t.Signal.Net.HasValue).ToLookup(t => t.Signal.Day);
        if (days.Length < 2 || grouped.Count < 2) return (null, null);
        var blocks = days.Select(d => (Delta: grouped[d].Sum(t => t.Allowed ? 0 : -t.Signal.Net!.Value), Count: grouped[d].Count())).ToArray();
        var results = new List<double>();
        var rng = new Random(971203);
        for (var r = 0; r < 1000; r++)
        {
            double sum = 0;
            var count = 0;
            for (var j = 0; j < blocks.Length; j++) { var b = blocks[rng.Next(blocks.Length)]; sum += b.Delta; count += b.Count; }
            if (count > 0) results.Add(sum / count);
        }
        results.Sort();
        return results.Count == 0 ? (null, null) : (results[(int)((results.Count - 1) * .025)], results[(int)((results.Count - 1) * .975)]);
    }
}
