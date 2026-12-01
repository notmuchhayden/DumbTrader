using DumbTrader.Models;

namespace DumbTrader.Services;

internal sealed record DepthSession(string Session, int Samples, double AverageSpread, string One, string Five, string Ten);

internal sealed partial class ResearchStore
{
    internal DepthSession[] DepthSessions(StrategyInstrument instrument)
    {
        if (instrument.TickSize <= 0 || instrument.TickValue <= 0) return [];
        using var db = Open();
        using var cmd = Command(db, null, """
            SELECT Body FROM PerformanceBooks WHERE Market=$m AND Symbol=$s
            AND Seen >= (SELECT MAX(Seen) FROM PerformanceBooks WHERE Market=$m AND Symbol=$s) - $range
            ORDER BY Seen
            """, ("$m", instrument.Market), ("$s", instrument.Symbol), ("$range", TimeSpan.FromDays(2).Ticks));
        using var rows = cmd.ExecuteReader();
        var bands = new Dictionary<string, DepthAverage>();
        while (rows.Read())
        {
            var book = ResearchJson.Read<PerformanceBook>(rows.GetString(0));
            if (!book.Usable) continue;
            var local = TimeZoneInfo.ConvertTime(book.ObservedAt, MarketTime.Seoul);
            var session = local.Hour switch { >= 9 and < 16 => "09–16", >= 16 and < 23 => "16–23", _ => "23–09" };
            var date = local.Hour < 9 ? local.Date.AddDays(-1) : local.Date;
            var label = $"{date:MM.dd}   {session}";
            if (!bands.TryGetValue(label, out var value)) bands[label] = value = new();
            value.Count++;
            value.Spread += (book.Asks[0] - book.Bids[0]) / instrument.TickSize;
            for (int i = 0; i < DepthAverage.Sizes.Length; i++)
            {
                var size = DepthAverage.Sizes[i];
                var bid = BarExecution.DepthPrice(book, false, size);
                var ask = BarExecution.DepthPrice(book, true, size);
                if (bid is null || ask is null) continue;
                value.Valid[i]++;
                value.Cost[i] += size * (ask.Value - bid.Value) * instrument.TickValue / instrument.TickSize;
            }
        }
        return bands.Reverse().Select(pair =>
        {
            var x = pair.Value;
            string Cost(int i) => x.Valid[i] == 0 ? "잔량 부족" : $"{x.Cost[i] / x.Valid[i]:N2} ({x.Valid[i]:N0})";
            return new DepthSession(pair.Key, x.Count, x.Spread / x.Count, Cost(0), Cost(1), Cost(2));
        }).ToArray();
    }

    private sealed class DepthAverage
    {
        internal static readonly int[] Sizes = [1,5,10];
        internal int Count;
        internal double Spread;
        internal int[] Valid = new int[Sizes.Length];
        internal double[] Cost = new double[Sizes.Length];
    }
}
