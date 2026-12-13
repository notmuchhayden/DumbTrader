using Microsoft.EntityFrameworkCore;

namespace DumbTrader.Services;

// Display-only history. Older rows do not establish when the analyst first saw a price.
internal static class MonitoringHistory
{
    internal static async Task<MonitoringBar[]> ReadAsync(IDbContextFactory<DumbTraderDbContext> factory,
        SupervisorInstrument item, int minutes, DateTimeOffset now, CancellationToken token, int limit = 90,
        MarketRange? range = null)
    {
        token.ThrowIfCancellationRequested();
        if (minutes is not (1 or 5 or 10 or 1440) || item.Market is not ("Stock" or "OFuture") ||
            string.IsNullOrWhiteSpace(item.Symbol) || SupervisorResearchData.Zone(item) is not { } zone) return [];

        await using var db = await factory.CreateDbContextAsync(token).ConfigureAwait(false);
        var stock = item.Market == "Stock";
        if (stock)
        {
            var master = await db.Stocks.AsNoTracking().FirstOrDefaultAsync(s => s.shcode == item.Symbol, token)
                .ConfigureAwait(false);
            if (master == null || item.ContractMonth != null || item.Id != $"Stock/{item.Exchange}/{item.Symbol}" ||
                MarketReadService.InstrumentId(master) != item.Id) return [];
        }
        else
        {
            // The bar tables are keyed by symbol only. Never cross a contract rollover.
            var master = await db.OFutureMasterContracts.AsNoTracking().FirstOrDefaultAsync(c => c.Symbol == item.Symbol, token)
                .ConfigureAwait(false);
            var contract = master?.ToContract() ?? await db.OFutureContracts.AsNoTracking()
                .FirstOrDefaultAsync(c => c.Symbol == item.Symbol, token).ConfigureAwait(false);
            if (contract == null || item.ContractMonth == null ||
                item.Id != $"OFuture/{item.Exchange}/{item.Symbol}@{item.ContractMonth}" ||
                MarketReadService.InstrumentId(contract) != item.Id) return [];
        }

        var local = TimeZoneInfo.ConvertTime(now, zone).Date;
        var today = MarketTime.DateKey(local);
        if (minutes != 1440)
        {
            // Anchor the short read at the latest stored trading date, even after a long closure.
            var dates = stock
                ? db.StockMinuteBars.Where(b => b.Symbol == item.Symbol).Select(b => b.TradeDate)
                : db.OFutureMinuteBars.Where(b => b.Symbol == item.Symbol && (b.IntervalMinutes == 1 ||
                    b.IntervalMinutes == minutes) && b.ReceivedAtUtc <= now.UtcDateTime).Select(b => b.TradeDate);
            var last = await dates.Where(d => string.Compare(d, today) <= 0).MaxAsync(token).ConfigureAwait(false);
            if (OFutureChartCachePolicy.ParseDate(last) is not { } date) return [];
            var end = DateOnly.FromDateTime(date);
            var bars = await new LocalMarketReader(factory).LegacyMinutesAsync(item, minutes, end.AddDays(-6), end, now, token)
                .ConfigureAwait(false);
            return bars.Where(b =>
            {
                var at = TimeZoneInfo.ConvertTime(b.ClosedAt, zone);
                return at.Second == 0 && at.Minute % minutes == 0 && (!stock ||
                    at.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) &&
                    at.TimeOfDay > TimeSpan.FromHours(9) && at.TimeOfDay <= TimeSpan.FromHours(15.5));
            }).TakeLast(limit).Select(b => new MonitoringBar(b.ClosedAt, b.Open, b.High, b.Low, b.Close, b.Volume)).ToArray();
        }

        var daily = new List<MonitoringBar>();
        var upper = range is { } r ? MarketTime.DateKey(TimeZoneInfo.ConvertTime(r.ToUtc.AddTicks(-1),zone).Date) : today;
        if (stock)
        {
            var rows = await db.StockChartDatas.AsNoTracking()
                .Where(b => b.shcode == item.Symbol && string.Compare(b.date, today) <= 0)
                .Where(b => string.Compare(b.date, upper) <= 0)
                .OrderByDescending(b => b.date).Take(limit + 1).ToArrayAsync(token).ConfigureAwait(false);
            foreach (var b in rows)
            {
                var time = string.IsNullOrWhiteSpace(b.SessionClose) ? "153000" : b.SessionClose;
                if (MonitoringResearch.Time(b.date, time, zone) is not { } at || at > now ||
                    at.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday || b.low <= 0 ||
                    (b.ReceivedAtUtc is { } received ? received < at.UtcDateTime || received > now.UtcDateTime : b.date == today))
                    continue;
                daily.Add(new(at, b.open, b.high, b.low, b.close, b.jdiff_vol));
            }
        }
        else
        {
            var rows = await db.OFutureDailyBars.AsNoTracking()
                .Where(b => b.Symbol == item.Symbol && b.SourceTrCode == "o3108" && b.QueryType == "0" &&
                    string.Compare(b.TradeDate, today) < 0 && b.ReceivedAtUtc <= now.UtcDateTime)
                .Where(b => string.Compare(b.TradeDate, upper) <= 0)
                .OrderByDescending(b => b.TradeDate).Take(limit + 1).ToArrayAsync(token).ConfigureAwait(false);
            foreach (var b in rows)
            {
                // o3108's stored daily row lacks a close clock. Use the local date boundary only
                // for rows received after that date ended, never the download time as the trade time.
                if (MonitoringResearch.Time(b.TradeDate, "235959", zone) is not { } at ||
                    b.ReceivedAtUtc < at.UtcDateTime || !double.IsFinite(b.Open) || !double.IsFinite(b.Close) ||
                    !double.IsFinite(b.High) || !double.IsFinite(b.Low)) continue;
                daily.Add(new(at, (decimal)b.Open, (decimal)b.High, (decimal)b.Low, (decimal)b.Close, b.Volume));
            }
        }
        return daily.Where(b => b.Volume >= 0 && b.Low <= Math.Min(b.Open, b.Close) &&
            b.High >= Math.Max(b.Open, b.Close)).Take(limit).Reverse().ToArray();
    }
}
