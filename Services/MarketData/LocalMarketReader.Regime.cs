using System.Globalization;
using DumbTrader.Models;
using Microsoft.EntityFrameworkCore;

namespace DumbTrader.Services;

internal sealed partial class LocalMarketReader
{
    internal async Task<Dictionary<string, (string Interval, SupervisorBar[] Bars)>> LoadCachedBarsAsync(
        string market,
        IReadOnlyCollection<SupervisorInstrument> instruments, DateTimeOffset now,
        CancellationToken token,bool verifyContracts = false)
    {
        var targets = instruments.GroupBy(i=>i.Symbol,StringComparer.OrdinalIgnoreCase)
            .Where(g=>g.Select(x=>x.Id).Distinct().Count()==1)
            .ToDictionary(g=>g.Key,g=>g.First(),StringComparer.OrdinalIgnoreCase);
        var symbols = targets.Keys.ToArray();
        var output = new Dictionary<string, (string Interval, SupervisorBar[] Bars)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            await using var db = await factory.CreateDbContextAsync(token).ConfigureAwait(false);
            if (market == "Stock")
            {
                var recentDateCutoff = now.UtcDateTime.AddDays(-5).ToString("yyyyMMdd", CultureInfo.InvariantCulture);
                var minuteRows = await db.StockMinuteBars.AsNoTracking()
                    .Where(b => symbols.Contains(b.Symbol) && string.Compare(b.TradeDate, recentDateCutoff) >= 0)
                    .OrderBy(b => b.Symbol).ThenBy(b => b.TradeDate).ThenBy(b => b.TradeTime)
                    .ToListAsync(token).ConfigureAwait(false);

                foreach (var group in minuteRows.GroupBy(b => b.Symbol, StringComparer.OrdinalIgnoreCase))
                {
                    var aggregated = AggregateStockFiveMinuteBars(group,now);
                    if (aggregated.Length >= 8)
                        output[group.Key] = ("5m", aggregated);
                }

                var missingDaily = symbols.Where(s => !output.ContainsKey(s)).ToArray();
                if (missingDaily.Length > 0)
                {
                    var dailyCutoff = now.UtcDateTime.AddDays(-120).ToString("yyyyMMdd", CultureInfo.InvariantCulture);
                    var dailyRows = await db.StockChartDatas.AsNoTracking()
                        .Where(b => missingDaily.Contains(b.shcode) && string.Compare(b.date, dailyCutoff) >= 0)
                        .OrderBy(b => b.shcode).ThenBy(b => b.date)
                        .ToListAsync(token).ConfigureAwait(false);

                    foreach (var group in dailyRows.GroupBy(b => b.shcode, StringComparer.OrdinalIgnoreCase))
                    {
                        var bars = group
                            .Where(r => r.close > 0 && r.high >= r.low &&
                                MonitoringResearch.Time(r.date,r.SessionClose ?? "153000",MarketTime.Seoul) is { } close &&
                                close <= now && (r.ReceivedAtUtc is { } seen ? seen >= close.UtcDateTime && seen <= now.UtcDateTime :
                                    MarketTime.KoreaDay(close) < MarketTime.KoreaDay(now)))
                            .TakeLast(60)
                            .Select(r =>
                            {
                                MarketTime.TryTime(r.date, r.SessionClose ?? "153000", out var local);
                                MarketTime.TryUtc(local, MarketTime.Seoul, out var utc);
                                return new SupervisorBar(utc, r.open, r.high, r.low, r.close, r.jdiff_vol);
                            })
                            .ToArray();
                        if (bars.Length >= 5)
                            output[group.Key] = ("1d", bars);
                    }
                }
            }
            else if (market == "OFuture")
            {
                if (verifyContracts)
                {
                    var master=await db.OFutureMasterContracts.AsNoTracking().Where(c=>symbols.Contains(c.Symbol))
                        .ToListAsync(token).ConfigureAwait(false);
                    var watch=await db.OFutureContracts.AsNoTracking().Where(c=>symbols.Contains(c.Symbol))
                        .ToListAsync(token).ConfigureAwait(false);
                    symbols=master.Select(c=>c.ToContract()).Concat(watch).DistinctBy(c=>c.Symbol)
                        .Where(c=>targets.TryGetValue(c.Symbol,out var item) && MarketReadService.InstrumentId(c)==item.Id)
                        .Select(c=>c.Symbol).ToArray();
                }
                var recentCutoff = now.UtcDateTime.AddDays(-7).ToString("yyyyMMdd", CultureInfo.InvariantCulture);
                var tenMinRows = await db.OFutureMinuteBars.AsNoTracking()
                    .Where(b => b.ReceivedAtUtc<=now.UtcDateTime && symbols.Contains(b.Symbol) && b.IntervalMinutes == 10 && string.Compare(b.TradeDate, recentCutoff) >= 0)
                    .OrderBy(b => b.Symbol).ThenBy(b => b.TradeDate).ThenBy(b => b.TradeTime)
                    .ToListAsync(token).ConfigureAwait(false);

                foreach (var group in tenMinRows.GroupBy(b => b.Symbol, StringComparer.OrdinalIgnoreCase))
                {
                    if (Zone(targets[group.Key]) is not { } zone) continue;
                    var bars = group
                        .Where(r => r.Close > 0 && r.High >= r.Low)
                        .Where(r => CloseAt(r.TradeDate,r.TradeTime,10,zone) is { } at &&
                            at <= now && r.ReceivedAtUtc >= at.UtcDateTime)
                        .TakeLast(60)
                        .Select(r => new SupervisorBar(
                            CloseAt(r.TradeDate,r.TradeTime,10,zone)!.Value,
                            (decimal)r.Open, (decimal)r.High, (decimal)r.Low, (decimal)r.Close, r.Volume))
                        .ToArray();
                    if (bars.Length >= 5)
                        output[group.Key] = ("10m", bars);
                }

                // Old daily rows carry a trading date only. Do not manufacture a
                // closing instant for the new analyst. A dated service bar can fill it.
                if (verifyContracts) return output;
                var missingDaily = symbols.Where(s => !output.ContainsKey(s)).ToArray();
                if (missingDaily.Length > 0)
                {
                    var dailyCutoff = now.UtcDateTime.AddDays(-120).ToString("yyyyMMdd", CultureInfo.InvariantCulture);
                    var dailyRows = await db.OFutureDailyBars.AsNoTracking()
                        .Where(b => b.ReceivedAtUtc<=now.UtcDateTime && b.SourceTrCode=="o3108" && b.QueryType=="0" &&
                            missingDaily.Contains(b.Symbol) && string.Compare(b.TradeDate, dailyCutoff) >= 0)
                        .OrderBy(b => b.Symbol).ThenBy(b => b.TradeDate)
                        .ToListAsync(token).ConfigureAwait(false);

                    foreach (var group in dailyRows.GroupBy(b => b.Symbol, StringComparer.OrdinalIgnoreCase))
                    {
                        if (Zone(targets[group.Key]) is not { } zone) continue;
                        var bars = group
                            .Where(r => r.Close > 0 && r.High >= r.Low)
                            .Where(r => MonitoringResearch.Time(r.TradeDate,"235959",zone) is { } at &&
                                r.ReceivedAtUtc >= at.UtcDateTime)
                            .TakeLast(60)
                            .Select(r => new SupervisorBar(
                                MonitoringResearch.Time(r.TradeDate,"235959",zone)!.Value,
                                (decimal)r.Open, (decimal)r.High, (decimal)r.Low, (decimal)r.Close, r.Volume))
                            .ToArray();
                        if (bars.Length >= 5)
                            output[group.Key] = ("1d", bars);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch
        {
            // 캐시 미준비 시 당일 시세 기반 국면 판정으로 폴백
        }

        return output;
    }

    private static SupervisorBar[] AggregateStockFiveMinuteBars(IEnumerable<StockMinuteBar> bars, DateTimeOffset now)
    {
        return bars
            .Where(b => b.Close > 0 && b.High >= b.Low && b.TradeTime.Length >= 4)
            .GroupBy(b =>
            {
                var hour = int.TryParse(b.TradeTime[..2], out var h) ? h : 9;
                var min = int.TryParse(b.TradeTime.Substring(2, 2), out var m) ? m : 0;
                var bucket = min / 5 * 5;
                return $"{b.TradeDate}{hour:D2}{bucket:D2}";
            }, StringComparer.Ordinal)
            .Where(g => g.Count()==5 && g.Select(b=>b.TradeTime[..4]).Distinct().Count()==5)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .TakeLast(60)
            .Select(g =>
            {
                var items = g.ToArray();
                MarketTime.TryTime(g.Key[..8], g.Key.Substring(8, 4) + "00", out var local);
                MarketTime.TryUtc(local.AddMinutes(5), MarketTime.Seoul, out var closedUtc);
                return new SupervisorBar(
                    closedUtc,
                    items[0].Open,
                    items.Max(x => x.High),
                    items.Min(x => x.Low),
                    items[^1].Close,
                    items.Sum(x => x.Volume));
            })
            .Where(b=>b.ClosedAt<=now).ToArray();
    }
}
