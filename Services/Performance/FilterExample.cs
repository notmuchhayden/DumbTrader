using DumbTrader.Models;

namespace DumbTrader.Services;

internal static class FilterExample
{
    // Deliberately artificial prices and volumes. Runs entirely in memory.
    internal static (FilterStudy Study, FilterReport Report) Create()
    {
        var start = new DateOnly(2026, 1, 5);
        var spec = new FilterStudy(Guid.NewGuid(), new StrategyInstrument("예시 주식", "KRW", 1, 1, 0, "Stock"), MarketTime.Seoul.Id,
            "동시간 상대 거래량과 돌파 후 손익의 관계", start.AddDays(8), start.AddDays(25), start.AddDays(40),
            start.AddDays(55), start.AddDays(70), [.85, 1, 1.15], 3, 2, 3, .7, 100000, new(.1, .1), DateTimeOffset.UnixEpoch);
        var ticks = new List<StudyTick>();
        for (var n = 0; n <= 70; n++)
        {
            var day = start.AddDays(n);
            if (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) continue;
            var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(9, 0)), TimeSpan.FromHours(9)).ToUniversalTime();
            var strong = n % 3 != 0;
            long lot = strong ? 160 : 70;
            for (var m = 0; m < 10; m++)
            {
                var price = m < 5 ? 100 + (m % 2) : m == 5 ? 103 : m == 6 ? 104 : 104 + (m - 6) * (strong ? 2 : -3) + (n % 5 - 2);
                ticks.Add(new(at.AddMinutes(m), at.AddMinutes(m).AddMilliseconds(50), price, lot * (m + 1), $"{n}/{m}"));
            }
        }
        return (spec, FilterAnalysis.Evaluate(spec, ticks, [], new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero)));
    }
}
