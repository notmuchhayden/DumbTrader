using System.IO;
using DumbTrader.Services;

internal static class PerformanceFilterChecks
{
    internal static void Run(string folder)
    {
        var path = Path.Combine(folder, "filter.db");
        var store = new ResearchStore(path);
        var day = new DateOnly(2026, 1, 5);
        var now = new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);
        var spec = new FilterStudy(Guid.NewGuid(), new("TEST", "USD", .25, 5, 500), "UTC", "낮은 스프레드 검증",
            day, day.AddDays(4), day.AddDays(8), day.AddDays(12), day.AddDays(15), [1, 2], 1, 1, 2, 1, 10000, new(1, .5), now.AddMonths(-3));
        store.RegisterFilter(spec);
        var ticks = new List<StudyTick>();
        var books = new List<PerformanceBook>();
        var samples = new List<MarketSample>();
        for (var n = 0; n <= 15; n++)
        {
            var at = new DateTimeOffset(day.AddDays(n).ToDateTime(new TimeOnly(10, 0)), TimeSpan.Zero);
            for (var m = 0; m <= 23; m++)
            {
                var price = m < 20 ? 100 : m == 20 ? 101 : m == 21 ? 102 : n % 2 == 0 ? 104 : 99;
                var t = new StudyTick(at.AddMinutes(m), at.AddMinutes(m), price, m + 1, $"{n}/{m}");
                ticks.Add(t); samples.Add(new("OFuture", "TEST", t, null));
            }
            var atSignal = at.AddMinutes(20);
            if (n != 1)
            {
                var b = new PerformanceBook("OFuture", "TEST", atSignal.AddSeconds(n == 2 ? -6 : -1), [100], [n % 2 == 0 ? 100.25 : 101], [100], [100]);
                books.Add(b); samples.Add(new("OFuture", "TEST", null, b));
            }
            var future = new PerformanceBook("OFuture", "TEST", atSignal.AddMilliseconds(50), [100], [100], [1], [1]);
            books.Add(future); samples.Add(new("OFuture", "TEST", null, future));
        }
        store.SaveMarketObservations(samples);
        store.SaveMarketObservations(samples);
        bool Blocked(Action a) { try { a(); return false; } catch (InvalidOperationException) { return true; } }
        Check(Blocked(() => store.RegisterFilter(spec with { Id = Guid.NewGuid() })), "overlapping final interval is rejected");
        Check(Blocked(() => store.RegisterFilter(spec with { Instrument = spec.Instrument with { Symbol = "PAST" },
            Registered = now, Id = Guid.NewGuid() })), "post hoc registration cannot produce a forward candidate");
        Check(Blocked(() => store.EvaluateFilter(spec.Id, now.AddMonths(-2))), "sealed final interval cannot run early");
        var dayAfter = new DateTimeOffset(spec.End.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        store.SaveMarketObservations([], [new("OFuture", "TEST", dayAfter, dayAfter, 3)]);
        var report = store.EvaluateFilter(spec.Id, now);
        Check(report.LostObservations == 0, "missing quotes after the final local calendar day cannot taint the sealed period");
        var first = report.Traces[0].Signal;
        Check(report.Observations == ticks.Count && report.Traces.Length == 16, "duplicate market deliveries count once");
        Check(first.Feature == 1 && first.Entry == 102 && first.Exit == 104 && first.Net == 33 && first.Stress == 26,
            "one contract, next observable entry, both cost legs and doubled fees");
        Check(report.Traces[1].Signal.Feature is null && !report.Traces[1].Allowed &&
              report.Traces[2].Signal.Feature is null && !report.Traces[2].Allowed, "missing/stale books are never a zero spread");
        Check(store.BookAt("OFuture", "TEST", first.At)?.ObservedAt == first.At.AddSeconds(-1), "as-of lookup never reads later best quotes");
        var saved = new ResearchStore(path).EvaluateFilter(spec.Id, now.AddDays(2));
        Check(ResearchJson.Write(saved) == ResearchJson.Write(report) && saved.Attempts.Length == 2, "frozen result and rejected thresholds survive restart");
        var futureChanged = ticks.Select(t => t.Time > first.At ? t with { Price = t.Price + 33 } : t).ToArray();
        var comparison = FilterAnalysis.Evaluate(spec, futureChanged, books, now);
        Check(comparison.Traces[0].Signal.Feature == first.Feature && comparison.Traces[0].Signal.At == first.At, "future prices cannot revise existing observation");
        VerifyObservationCoverage(spec, ticks, books, now);
        var (stock, stockReport) = FilterExample.Create();
        Check(stockReport.Splits.Length == 4 && stockReport.Traces.Any(t => !t.Allowed) && stockReport.Traces.Any(t => t.Allowed) &&
              stockReport.Traces.All(t => t.Signal.EntryAt > t.Signal.At) && stockReport.Splits.All(s => s.Lower.HasValue), "relative-volume reference, split and day bootstrap");
        var sTicks = new List<StudyTick>();
        for (var d = 0; d < 2; d++)
        {
            var at = new DateTimeOffset(day.AddDays(d).ToDateTime(new TimeOnly(9, 0)), TimeSpan.FromHours(9));
            for (var m = 0; m < 9; m++)
                sTicks.Add(new(at.AddMinutes(m), at.AddMinutes(m), m < 5 ? 100 : 101 + m, (d + 1) * (m + 1) * 100, $"{d}/{m}"));
        }
        var volume = FilterAnalysis.Evaluate(stock with { Start = day, HistoryDays = 1 }, sTicks, [], now);
        Check(volume.Traces[0].Signal.Feature is null && volume.Traces[1].Signal.Feature == 2, "same-clock cumulative volume uses only prior sessions");
        Check(volume.Threshold is null && volume.Traces.All(t => !t.Allowed), "no arbitrary forward threshold when training has insufficient trades");
        var gapSpec = spec with { Id = Guid.NewGuid(), Instrument = spec.Instrument with { Symbol = "GAP" } };
        store.RegisterFilter(gapSpec);
        store.SaveMarketObservations([], [new("OFuture", "GAP", first.At, first.At, 4)]);
        var gapResult = store.EvaluateFilter(gapSpec.Id, now);
        Check(gapResult.Status == "자료 부족" && gapResult.LostObservations == 4, "recorded feed loss prevents candidate qualification");
        var lateBreakout = sTicks.Where(t => t.Time.Minute != 5).ToArray();
        Check(FilterAnalysis.Evaluate(stock with { Start = day, HistoryDays = 1 }, lateBreakout, [], now)
            .Traces[0].Signal.At.Minute == 6, "completed opening range still applies after a quiet 09:05 minute");
        var observedSpec = spec with { Id = Guid.NewGuid(), Instrument = spec.Instrument with { Symbol = "FEED" } };
        store.RegisterFilter(observedSpec);
        using (var recorder = new PerformanceMarketRecorder(store, new LoggingService()))
        {
            recorder.Watch([observedSpec.Instrument], [observedSpec.Instrument]);
            foreach (var book in books) recorder.RecordBook(book with { Symbol = "FEED" });
            foreach (var t in ticks)
                recorder.RecordTrade(new("OFuture", "FEED", t.Time, t.Received, t.Price, 1, t.Key, CumulativeVolume: t.Volume));
        }
        var observed = store.EvaluateFilter(observedSpec.Id, now);
        Check(observed.Observations == ticks.Count && observed.Traces[0].Signal.Feature == first.Feature,
            "market recorder flushes samples and quotes for registered research subscriptions at shutdown");
        Console.WriteLine("Filter checks passed (as-of, holdout, costs, volume, four splits, day bootstrap, recorder and restart).");
    }

    private static void VerifyObservationCoverage(FilterStudy spec, IReadOnlyList<StudyTick> ticks,
        IReadOnlyList<PerformanceBook> books, DateTimeOffset now)
    {
        var full = spec with { MinimumCoverage = .5, MinimumWeekdayCoverage = .8, Thresholds = [1, 4] };
        var incompleteWeek = ticks.Where(t => DateOnly.FromDateTime(t.Time.Date) < spec.End.AddDays(-1) ||
            DateOnly.FromDateTime(t.Time.Date) == spec.End && t.Time.Minute == 0).ToArray();
        var final = FilterAnalysis.Evaluate(full, incompleteWeek, books, now).Splits[^1];
        Check(final.CoveredWeekdays == 0 && final.CalendarWeekdays == 2 && final.Status == "자료 부족",
            "a fully absent weekday and a one-tick weekday cannot qualify a final interval");
        var baseline = FilterAnalysis.Evaluate(full, ticks, books, now);
        var last = baseline.Traces[^1].Signal;
        foreach (var cutoff in new[] { 21, 22 })
        {
            var delayed = ticks.Select(t => DateOnly.FromDateTime(t.Time.Date) == spec.End && t.Time.Minute >= cutoff
                ? t with { Time = t.Time.AddHours(2), Received = t.Received.AddHours(2) } : t).ToArray();
            var result = FilterAnalysis.Evaluate(full, delayed, books, now);
            var missed = result.Traces[^1].Signal;
            Check(last.ExitAt.HasValue && missed.ObservationGap is not null && missed.Net is null &&
                result.Splits[^1] is { Status: "자료 부족", ExecutionGaps: 1 } && (cutoff == 21) == (missed.EntryAt is null),
                "post-outage ticks cannot fill an entry or close a timed holding after hours of missing tape");
        }
        var resumed = ticks.Concat([ticks[^1] with { Time = ticks[^1].Time.AddMinutes(10),
            Received = ticks[^1].Received.AddMinutes(10), Key = "resume", Volume = 99 }]).ToArray();
        var marks = FilterAnalysis.Evaluate(full with { HoldMinutes = 12 }, resumed, books, now).Traces[^1].Signal;
        Check(marks.EntryAt.HasValue && marks.ObservationGap?.Contains("보유 중") == true && marks.Net is null,
            "a timely final tick cannot mask a long gap in held-position marks");
    }

    private static void Check(bool ok, string message)
    { if (!ok) throw new InvalidOperationException(message); }
}
