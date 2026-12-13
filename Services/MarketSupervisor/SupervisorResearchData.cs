using System.Globalization;
using DumbTrader.Models;
using Microsoft.EntityFrameworkCore;

namespace DumbTrader.Services;
internal sealed partial class SupervisorResearchData(IDbContextFactory<DumbTraderDbContext> factory, XingQueryExecutor? archive = null, MarketDataService? marketData = null)
{
    internal static TimeZoneInfo? Zone(SupervisorInstrument item) => LocalMarketReader.Zone(item);
    internal Task FreezeAsync(string id, string payload, DateTimeOffset at, CancellationToken token) =>
        marketData?.Store.FreezeAsync(id,payload,at,token) ?? Task.CompletedTask;
    internal static DateTimeOffset? CloseAt(string day, string time, int minutes, TimeZoneInfo zone) =>
        LocalMarketReader.CloseAt(day, time, minutes, zone);

    internal async Task<SupervisorBar[]> BarsAsync(SupervisorInstrument item, int interval, DateOnly from, DateOnly to,
        DateTimeOffset available, CancellationToken token)
    {
        if (marketData == null || marketData.Mode(item,"LAB") != MarketMode.Enabled)
            return await new LocalMarketReader(factory).LegacyMinutesAsync(item, interval, from, to, available, token);
        if (MarketSessionResolver.Dates(item, from, to) is not { } range) return [];
        var result = await marketData.GetBarsAsync(new(item, interval, 250000, range),
            new(MarketUse.LocalOnly, available), token).ConfigureAwait(false);
        return result.Items.Select(b => b.ToSupervisor()).ToArray();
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
