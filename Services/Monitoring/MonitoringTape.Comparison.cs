namespace DumbTrader.Services;

internal sealed partial class MonitoringTape
{
    internal MonitoringComparison Compare(SupervisorInstrument first, SupervisorInstrument second,
        DateTimeOffset? cutoffUtc = null)
    {
        lock (_gate)
        {
            var now = cutoffUtc ?? _clock.GetUtcNow();
            var unavailable = new MonitoringComparison(null, null, null, 0, null);
            if (!_connected || first.Market != "OFuture" || second.Market != "OFuture" ||
                first.Id == second.Id || !Current(first) || !Current(second)) return unavailable;

            var a = Read(first, 5, now);
            var b = Read(second, 5, now);
            var correlations = Correlations(a, b, out var count);
            var comparison = unavailable with { Correlation = correlations.LastOrDefault()?.Value, Samples = count };

            // The live summary must never fall back to a past spread when the latest
            // quotes are out of sync. Historical pairs remain on the chart.
            if (!SameSpecification(first, second) || string.CompareOrdinal(first.ContractMonth, second.ContractMonth) >= 0 ||
                a.Book is not { } near || b.Book is not { } far ||
                !near.IsFresh(now) || !far.IsFresh(now) || near.AtUtc != far.AtUtc)
                return comparison;
            decimal? share = null;
            if (a.TotalVolume is { } q1 && b.TotalVolume is { } q2 && q1 + q2 > 0 &&
                a.Latest?.AtUtc == near.AtUtc && b.Latest?.AtUtc == far.AtUtc)
                share = 100m * q2 / (q1 + q2);
            return comparison with
            {
                CalendarSpread = Spread(near, far),
                FarVolumePercent = share,
                AtUtc = near.AtUtc
            };

            bool Current(SupervisorInstrument item) => _series.TryGetValue(Key(item), out var s) &&
                s.Matches(item) && s.Active && s.SessionKnownAt <= now && now >= s.OpenedUtc && now < s.ClosedUtc;
        }
    }

    private static bool SameSpecification(SupervisorInstrument a, SupervisorInstrument b) =>
        a.Market == "OFuture" && b.Market == "OFuture" && a.Exchange == b.Exchange &&
        !string.IsNullOrWhiteSpace(a.BaseProductCode) && a.BaseProductCode == b.BaseProductCode &&
        a.MasterTick > 0 && a.MasterTick == b.MasterTick && a.TickValue > 0 && a.TickValue == b.TickValue &&
        !string.IsNullOrWhiteSpace(a.Currency) && a.Currency == b.Currency &&
        a.ContractMonth != null && b.ContractMonth != null && a.ContractMonth != b.ContractMonth;

    private static decimal Spread(MonitoringDepth near, MonitoringDepth far) =>
        (far.AskPrices[0] + far.BidPrices[0] - near.AskPrices[0] - near.BidPrices[0]) / 2m;

    internal static MonitoringMetric[] Spreads(SupervisorInstrument item, SupervisorInstrument other,
        MonitoringSnapshot first, MonitoringSnapshot? second)
    {
        if (second == null || !SameSpecification(item, other)) return [];
        var (near, far) = string.CompareOrdinal(item.ContractMonth, other.ContractMonth) < 0
            ? (first, second) : (second, first);
        // OVH timestamps have second resolution. Choose the last reading on each side.
        static Dictionary<DateTimeOffset, MonitoringDepth> Books(MonitoringSnapshot snapshot) =>
            snapshot.Books.Where(b => b.AtUtc >= snapshot.OpenedUtc && b.AtUtc < snapshot.ClosedUtc)
                .GroupBy(b => b.AtUtc!.Value).Select(x => x.Last()).Where(b => b.IsFresh(b.ReceivedAtUtc))
                .ToDictionary(b => b.AtUtc!.Value);
        var peers = Books(far);
        return Books(near).Where(p => peers.ContainsKey(p.Key)).OrderBy(p => p.Key).Select(p =>
        {
            var f = peers[p.Key];
            return new MonitoringMetric(p.Key, Later(p.Value.ReceivedAtUtc, f.ReceivedAtUtc), Spread(p.Value, f));
        }).ToArray();
    }

    private static DateTimeOffset Later(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    // A fully closed bucket in one verified contract session. A partial first
    // interval and a maintenance break cannot become model or comparison inputs.
    private static bool Eligible(MonitoringSnapshot snapshot, MonitoringCandle candle, int minutes)
    {
        if (!candle.Complete || candle.Close <= 0) return false;
        var start = new DateTimeOffset(Bucket(candle.AtUtc, minutes) * minutes * TimeSpan.TicksPerMinute, TimeSpan.Zero);
        return start >= snapshot.OpenedUtc && start.AddMinutes(minutes) <= snapshot.ClosedUtc;
    }

    private static (MonitoringCandle A, MonitoringCandle B)[] Pairs(MonitoringSnapshot first,
        MonitoringSnapshot? second, int minutes, bool correlation)
    {
        if (second == null || minutes is not (1 or 5 or 10)) return [];
        var a = correlation ? first.FiveMinuteCandles : first.Candles;
        var b = correlation ? second.FiveMinuteCandles : second.Candles;
        var pairs = a.Where(c => Eligible(first, c, minutes)).Join(
            b.Where(c => Eligible(second, c, minutes)), c => Bucket(c.AtUtc, minutes),
            c => Bucket(c.AtUtc, minutes), (x, y) => (A: x, B: y)).ToArray();
        if (pairs.Length < 2) return [];
        var start = pairs.Length - 1;
        while (start > 0 && Bucket(pairs[start].A.AtUtc, minutes) == Bucket(pairs[start - 1].A.AtUtc, minutes) + 1)
            start--;
        return pairs[start..];
    }

    internal static MonitoringMetric[] PairReturns(MonitoringSnapshot first, MonitoringSnapshot? second, int minutes)
    {
        var pairs = Pairs(first, second, minutes, false);
        if (pairs.Length < 2) return [];
        return pairs.Select(p => new MonitoringMetric(Later(p.A.AtUtc, p.B.AtUtc),
            Later(p.A.ReceivedAtUtc, p.B.ReceivedAtUtc), 100 * (p.A.Close / pairs[0].A.Close - 1),
            100 * (p.B.Close / pairs[0].B.Close - 1))).ToArray();
    }

    internal static MonitoringMetric[] Correlations(MonitoringSnapshot first, MonitoringSnapshot? second, out int samples)
    {
        var pairs = Pairs(first, second, 5, true);
        var returns = pairs.Zip(pairs.Skip(1), (a, b) => (X: (double)(b.A.Close / a.A.Close - 1),
            Y: (double)(b.B.Close / a.B.Close - 1))).ToArray();
        samples = Math.Min(30, returns.Length);
        var result = new List<MonitoringMetric>();
        for (var end = 5; end <= returns.Length; end++)
        {
            int start = Math.Max(0, end - 30);
            double x = 0, y = 0, xx = 0, yy = 0, xy = 0;
            for (int k = start; k < end; k++)
            {
                var dx = returns[k].X - x;
                var dy = returns[k].Y - y;
                x += dx / (k - start + 1);
                y += dy / (k - start + 1);
                xx += dx * (returns[k].X - x);
                yy += dy * (returns[k].Y - y);
                xy += dx * (returns[k].Y - y);
            }
            if (xx <= 0 || yy <= 0)
            {
                // Do not display a prior result as the current value after variance disappears.
                if (end == returns.Length) return [];
                continue;
            }
            var p = pairs[end];
            result.Add(new(Later(p.A.AtUtc, p.B.AtUtc), Later(p.A.ReceivedAtUtc, p.B.ReceivedAtUtc),
                (decimal)Math.Clamp(xy / Math.Sqrt(xx * yy), -1d, 1d), Samples: end - start));
        }
        return result.ToArray();
    }

    // These local morning windows describe activity, not exchange trading days.
    // They are disjoint even across daylight saving changes. The exchange session
    // above remains authoritative for closed periods and contract boundaries.
    private static readonly TimeZoneInfo[] Regions =
    [
        MarketTime.Seoul,
        TimeZoneInfo.FindSystemTimeZoneById("Europe/London"),
        TimeZoneInfo.FindSystemTimeZoneById("America/New_York")
    ];

    internal static MonitoringMetric[] Volatility(MonitoringSnapshot snapshot, int minutes, out string regions)
    {
        var points = new List<MonitoringMetric>();
        var candles = snapshot.Candles;
        double sum = 0;
        double?[] windows = new double?[Regions.Length];
        for (int i = 1; i < candles.Length; i++)
        {
            var a = candles[i - 1];
            var b = candles[i];
            if (!Eligible(snapshot, a, minutes) || !Eligible(snapshot, b, minutes) ||
                Bucket(b.AtUtc, minutes) != Bucket(a.AtUtc, minutes) + 1) continue;
            var change = Math.Log((double)(b.Close / a.Close));
            sum += change * change;
            points.Add(new(b.AtUtc, b.ReceivedAtUtc, (decimal)(100 * Math.Sqrt(sum))));
            for (int j = 0; j < Regions.Length; j++)
            {
                var from = TimeZoneInfo.ConvertTime(a.AtUtc, Regions[j]);
                var to = TimeZoneInfo.ConvertTime(b.AtUtc, Regions[j]);
                if (from.Hour >= 9 && to.Hour < 12 && from.Date == to.Date)
                    windows[j] = windows[j].GetValueOrDefault() + change * change;
            }
        }
        regions = "현지 09~12시 서울·런던·뉴욕  " + string.Join(" / ",
            windows.Select(x => x.HasValue ? (100 * Math.Sqrt(x.Value)).ToString("0.###") : "—"));
        return points.ToArray();
    }
}
