namespace DumbTrader.Services;

internal sealed record MonitoringScores(int Count = 0, int Days = 0, double Historical = 0,
    double Price = 0, double Flow = 0, double Full = 0, double CalibrationError = 0,
    double NoChangeMae = 0, double PriceMae = 0, double FullMae = 0, double VolatilityMae = 0,
    double? ImprovementLower95 = null)
{
    // Prespecified screening thresholds. Passing this screen is never an order signal.
    internal bool Passed => Count >= 50 && Days >= 3 && Full < Historical && Full < Price &&
        FullMae < Math.Min(NoChangeMae, PriceMae) && CalibrationError <= .05 && ImprovementLower95 > 0;

    internal string Describe(string unit) => Count == 0 ? "표본 대기" :
        $"{Count}건 · Brier 가격/체결/+호가 {Price:F3}/{Flow:F3}/{Full:F3} · 보정 오차 {CalibrationError:F3} · MAE {FullMae:F3}{unit}";
}

internal static partial class MonitoringValidation
{
    private readonly record struct Estimate(double Up, double Flat, double Move, double Volatility)
    {
        internal static Estimate Average(IEnumerable<Sample> rows)
        {
            var data = rows.ToArray();
            return new(data.Average(s => s.Change > 0 ? 1d : 0), data.Average(s => s.Change == 0 ? 1d : 0),
                data.Average(s => s.Change), data.Average(s => s.Volatility));
        }

        internal Estimate Blend(Estimate next, double weight) =>
            new(Up + weight * (next.Up - Up), Flat + weight * (next.Flat - Flat),
                Move + weight * (next.Move - Move), Volatility + weight * (next.Volatility - Volatility));

        internal double Loss(Sample actual)
        {
            var up = Up - (actual.Change > 0 ? 1 : 0);
            var flat = Flat - (actual.Change == 0 ? 1 : 0);
            return up * up + flat * flat + (up + flat) * (up + flat);
        }
    }

    // Nested empirical models. Sparse cells shrink towards the less detailed model.
    // Missing depth falls back to flow, never to a fabricated zero imbalance.
    private static Func<Sample, Estimate> Fit<TKey>(Sample[] training, Sample[] calibration,
        Func<Sample, Estimate> baseline, Func<Sample, TKey> key) where TKey : notnull
    {
        var cells = training.GroupBy(key).ToDictionary(g => g.Key, g => (Mean: Estimate.Average(g), Count: g.Count()));
        Estimate Predict(Sample s, double weight)
        {
            var prior = baseline(s);
            return cells.TryGetValue(key(s), out var cell)
                ? prior.Blend(cell.Mean, weight * cell.Count / (8 + cell.Count)) : prior;
        }

        var best = new[] { 0d, .5, 1d }.MinBy(w => calibration.Average(s => Predict(s, w).Loss(s)));
        return s => Predict(s, best);
    }

    private static (MonitoringScores Holdout, MonitoringScores Forward) Validate(Sample[] samples)
    {
        // Freeze training and calibration before scoring. Entire sessions stay together;
        // labels never cross a split because every path was matched inside one session.
        var days = samples.Select(x => x.Day).Distinct().Order().ToArray();
        if (days.Length < 7) return (new(), new());
        var training = samples.Where(s => s.Day < days[4]).ToArray();
        var calibration = samples.Where(s => s.Day >= days[4] && s.Day < days[6]).ToArray();
        var prior = Estimate.Average(training);
        var price = Fit(training, calibration, _ => prior, s => (s.Phase, s.Momentum, s.HighVolume));
        var flow = Fit(training, calibration, price, s => (s.Phase, s.Momentum, s.HighVolume, s.Flow));
        var depth = Fit(training.Where(s => s.Depth.HasValue).ToArray(), calibration, flow,
            s => (s.Phase, s.Momentum, s.HighVolume, s.Flow, s.Depth));

        MonitoringScores Score(Sample[] data)
        {
            if (data.Length == 0) return new();
            var records = data.Select(s => (Actual: s, Price: price(s), Flow: flow(s), Full: depth(s))).ToArray();
            var gains = records.GroupBy(x => x.Actual.Day).Select(g =>
                g.Average(x => x.Price.Loss(x.Actual) - x.Full.Loss(x.Actual))).ToArray();
            var calibrationError = records.GroupBy(x => Math.Min(9, (int)(x.Full.Up * 10)))
                .Sum(g => Math.Abs(g.Sum(x => x.Full.Up - (x.Actual.Change > 0 ? 1 : 0)))) / records.Length;
            return new(records.Length, gains.Length, data.Average(s => prior.Loss(s)),
                records.Average(x => x.Price.Loss(x.Actual)), records.Average(x => x.Flow.Loss(x.Actual)),
                records.Average(x => x.Full.Loss(x.Actual)), calibrationError, data.Average(s => Math.Abs(s.Change)),
                records.Average(x => Math.Abs(x.Actual.Change - x.Price.Move)),
                records.Average(x => Math.Abs(x.Actual.Change - x.Full.Move)),
                records.Average(x => Math.Abs(x.Actual.Volatility - x.Full.Volatility)), LowerBound(gains));
        }

        var holdout = Score(samples.Where(x => x.Day >= days[6] && (days.Length <= 9 || x.Day < days[9])).ToArray());
        var forward = days.Length <= 9 ? new MonitoringScores() : Score(samples.Where(x => x.Day >= days[9]).ToArray());
        return (holdout, forward);
    }

    // Paired date-level bootstrap, not independent draws of overlapping intraday horizons.
    private static double? LowerBound(double[] gains)
    {
        if (gains.Length < 3) return null;
        var rng = new Random(17);
        var means = new double[1000];
        for (var i = 0; i < means.Length; i++)
        {
            for (var j = 0; j < gains.Length; j++) means[i] += gains[rng.Next(gains.Length)];
            means[i] /= gains.Length;
        }
        Array.Sort(means);
        return means[24];
    }
}
