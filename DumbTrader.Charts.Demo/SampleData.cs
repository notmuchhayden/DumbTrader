namespace DumbTrader.Charts.Demo;

internal static class SampleData
{
    public static ChartData Create(int count, bool compare = true, bool alternate = false)
    {
        var instrument = alternate
            ? new ChartInstrument("DEMO02", "한강글로벌에너지인프라 우선주", "코스닥", "일봉", "원", 2)
            : new ChartInstrument("DEMO01", "한빛전자", "코스피", "일봉", "원");
        var bars = new ChartBar[count];
        var observations = new List<BenchmarkClose>(count);
        var day = new DateOnly(2026, 11, 27);
        var previous = 0d;
        var random = new Random(20261129);
        var dates = new DateOnly[count];
        for (var i = count - 1; i >= 0; i--)
        {
            dates[i] = day;
            do day = day.AddDays(-1); while (Closed(day));
        }
        for (var i = 0; i < count; i++)
        {
            day = dates[i];
            var phase = i + 420 - count;
            var combined = Math.Sin(phase * 0.049) * 7_400 + Math.Sin(phase * 0.119) * 3_300;
            var close = 66_000 + 42_000 * Math.Tanh(phase / 1100.0) + combined + random.Next(-850, 851);
            if (alternate) close = (close - 79_000) / 100;
            close = Math.Round(close, instrument.PriceDecimals);
            var open = i == 0 ? close : previous;
            var wick = (alternate ? 0.01 : 1) * random.Next(180, 1000);
            var volume = count == 1 ? 0 : 3_800_000 + random.NextInt64(12_500_000) +
                (i % 38 == 9 ? 125_000_000 : 0);
            bars[i] = new(BarKey.Daily(day), open, Math.Max(open, close) + (count == 1 ? 0 : wick),
                Math.Min(open, close) - (count == 1 ? 0 : wick), close, volume);
            // Missing benchmark observations produce visible gaps.
            if (i % 39 is not (17 or 18))
                observations.Add(new(day, 3200 + 500 * Math.Tanh(phase / 1400.0) + 155 * Math.Sin(phase * 0.034)));
            previous = close;
        }
        var markers = count > 100
            ? new[]
            {
                new ChartMarker(bars[^48].Key, bars[^48].Low, ChartMarkerKind.BuySignal, "샘플 매수 신호"),
                new ChartMarker(bars[^46].Key, bars[^46].Close, ChartMarkerKind.Entry, "샘플 진입 체결"),
                new ChartMarker(bars[^31].Key, bars[^31].High, ChartMarkerKind.SellSignal, "샘플 매도 신호"),
                new ChartMarker(bars[^30].Key, bars[^30].Close, ChartMarkerKind.Exit, "샘플 청산 체결")
            } : [];
        return new ChartData(instrument, bars, PriceAdjustment.Unadjusted,
            compare ? new ChartBenchmark("코스피 지수(샘플)", observations, PriceAdjustment.Unadjusted) : null,
            count == 0 || alternate ? [] : [new("시가총액(샘플)", "12조 4,500억 원", new DateOnly(2026, 11, 26))], markers);
    }

    internal static ChartBar Revise(ChartBar bar, int revision)
    {
        var change = Math.Max(Math.Abs(bar.Close) * 0.007, 0.05) * (revision % 2 == 0 ? -1 : 1);
        var close = bar.Close + change;
        return bar with { Close = close, High = Math.Max(bar.High, close), Low = Math.Min(bar.Low, close), Volume = bar.Volume + 130_000 };
    }

    public static ChartBar Append(ChartBar bar)
    {
        var day = bar.Key.TradingDay;
        do day = day.AddDays(1); while (Closed(day));
        var close = bar.Close + Math.Max(Math.Abs(bar.Close) * 0.006, 0.02);
        var wick = Math.Max(Math.Abs(bar.Close) * 0.004, 0.02);
        return new(BarKey.Daily(day), bar.Close, close + wick, bar.Close - wick, close, 12_600_000);
    }

    private static bool Closed(DateOnly date) =>
        date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ||
        (date.Month, date.Day) is (1, 1) or (3, 1) or (5, 5) or (8, 15) or (10, 3) or (10, 9) or (12, 25);
}
