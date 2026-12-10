using System.Globalization;
using DumbTrader.Models;
using Microsoft.EntityFrameworkCore;

namespace DumbTrader.Services;
internal sealed partial class SupervisorResearchData(IDbContextFactory<DumbTraderDbContext> factory, XingQueryExecutor? archive = null)
{
    internal static TimeZoneInfo? Zone(SupervisorInstrument i) => i.Market == "Stock" ? MarketTime.Seoul : MarketTime.FutureZone(i.Exchange);
    internal static DateTimeOffset? CloseAt(string day, string time, int minutes, TimeZoneInfo zone) => MarketTime.TryTime(day, time.PadRight(6, '0'), out var local) && MarketTime.TryUtc(local, zone, out var open) ? open.AddMinutes(minutes) : null;
    internal async Task<SupervisorBar[]> BarsAsync(SupervisorInstrument i, int interval, DateOnly from, DateOnly to, DateTimeOffset available, CancellationToken token)
    {
        var zone = Zone(i);
        if (zone is null || interval is not (1 or 5 or 10))
            return[];
        var first = from.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var last = to.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        await using var db = await factory.CreateDbContextAsync(token).ConfigureAwait(false);
        var bars = new List<SupervisorBar>();
        void Add(string date, string time, int width, decimal open, decimal high, decimal low, decimal close, long volume)
        {
            if (CloseAt(date, time, width, zone)is { } at && at <= available && low > 0 && low <= Math.Min(open, close) && high >= Math.Max(open, close) && volume >= 0)
                bars.Add(new(at, open, high, low, close, volume));
        }

        if (i.Market == "Stock")
        {
            var rows = await db.StockMinuteBars.AsNoTracking().Where(b => b.Symbol == i.Symbol && string.Compare(b.TradeDate, first) >= 0 && string.Compare(b.TradeDate, last) <= 0).ToArrayAsync(token);
            foreach (var b in rows)
                Add(b.TradeDate, b.TradeTime, 1, b.Open, b.High, b.Low, b.Close, b.Volume);
        }
        else
        {
            var query = db.OFutureMinuteBars.AsNoTracking().Where(b => b.Symbol == i.Symbol && b.ReceivedAtUtc <= available.UtcDateTime && string.Compare(b.TradeDate, first) >= 0 && string.Compare(b.TradeDate, last) <= 0);
            var rows = await query.Where(b => b.IntervalMinutes == interval || b.IntervalMinutes == 1).ToArrayAsync(token);
            foreach (var b in rows.Where(b => b.IntervalMinutes == 1))
                Add(b.TradeDate, b.TradeTime, 1, (decimal)b.Open, (decimal)b.High, (decimal)b.Low, (decimal)b.Close, b.Volume);
            var aggregated = Aggregate(bars, interval);
            bars.Clear();
            foreach (var b in rows.Where(b => b.IntervalMinutes == interval))
                Add(b.TradeDate, b.TradeTime, interval, (decimal)b.Open, (decimal)b.High, (decimal)b.Low, (decimal)b.Close, b.Volume);
            return bars.Concat(aggregated).DistinctBy(b => b.ClosedAt).OrderBy(b => b.ClosedAt).ToArray();
        }

        return Aggregate(bars, interval);
    }

    private static SupervisorBar[] Aggregate(IEnumerable<SupervisorBar> minutes, int interval)
    {
        var span = TimeSpan.FromMinutes(interval).Ticks;
        return minutes.OrderBy(b => b.ClosedAt).DistinctBy(b => b.ClosedAt).GroupBy(b => (b.ClosedAt.UtcTicks - 1) / span).Where(g => g.Count() == interval).Select(g => new SupervisorBar(g.Last().ClosedAt, g.First().Open, g.Max(b => b.High), g.Min(b => b.Low), g.Last().Close, g.Sum(b => b.Volume))).ToArray();
    }
}

internal sealed record ResearchReading(SupervisorInstrument Instrument, SupervisorBar[] Bars, decimal? Bid, decimal? Ask, decimal Tick, DateTimeOffset? BookAt, DateTimeOffset? Received, string Source, string? BrokerTime, string? Issue)
{
    internal decimal? Spread => Tick > 0 && Bid is> 0 && Ask >= Bid ? (Ask - Bid) / Tick : null;

    internal static object Compare(ResearchReading[] rows, DateTimeOffset now, int interval)
    {
        var common = rows.Select(r => r.Bars.Select(b => b.ClosedAt).ToHashSet()).Aggregate((a, b) =>
        {
            a.IntersectWith(b);
            return a;
        });
        DateTimeOffset? at = common.Count == 0 ? null : common.Max();
        var books = rows.Where(r => r.BookAt.HasValue).Select(r => r.BookAt!.Value).ToArray();
        var skew = books.Length == rows.Length ? (books.Max() - books.Min()).TotalSeconds : (double? )null;
        return new
        {
            IntervalMinutes = interval,
            AvailableAt = now,
            CommonBarClosedAt = at,
            BookSkewSeconds = skew,
            ComparableBooks = skew is <= 5 && rows.All(r => r.Spread.HasValue && r.BookAt <= now && now - r.BookAt <= TimeSpan.FromSeconds(5)),
            Rows = rows.Select(r => new { r.Instrument.Id, r.Instrument.Exchange, r.Instrument.ContractMonth, r.Tick, r.Bid, r.Ask, SpreadTicks = r.Spread, r.BookAt, r.Received, r.BrokerTime, r.Source, r.Issue, Bar = r.Bars.LastOrDefault(b => b.ClosedAt == at), ReturnPercent = r.Bars.LastOrDefault(b => b.ClosedAt == at)is { Open: > 0 } b ? (decimal? )((b.Close / b.Open - 1) * 100) : null, VolumeUnit = r.Instrument.Market == "Stock" ? "주" : "계약" })
        };
    }
}
