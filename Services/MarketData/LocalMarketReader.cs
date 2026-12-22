using System.Globalization;
using DumbTrader.Models;
using Microsoft.EntityFrameworkCore;

namespace DumbTrader.Services;

internal sealed partial class LocalMarketReader(IDbContextFactory<DumbTraderDbContext> factory)
{
    internal async Task<MarketBar[]> LoadAsync(MarketDataStore store, SeriesKey key, BarQuery q,
        MarketReadContext ctx, TradingSession[] sessions, CancellationToken token, bool simulation=false)
    {
        var count = q.LastSessions ?? q.Count;
        var stored = await store.ReadAsync<MarketBar>(key, MarketTable.MarketBars, ctx, count, token, q.Range);
        void CheckSize(int length)
        {
            if (simulation && length>=250000)
                throw new InvalidOperationException("시뮬레이션 이력이 25만 건 이상입니다. 일부만 사용하지 않도록 중단했습니다.");
        }
        bool Eligible(MarketBar b) => b.Valid && (!simulation || !b.DateOnly && b.Source!="feed" &&
            b.ReceivedUtc>=b.ClosedUtc);
        CheckSize(stored.Length);
        var bars = stored.Select(row => row.Value with { Revision = row.Revision }).Where(Eligible).ToList();
        if (q.Minutes is 3 or 5 or 10 or 15)
        {
            var raw = await store.ReadAsync<MarketBar>(key with { Minutes=1 },MarketTable.MarketBars,ctx,
                // The most recent closed minutes can belong to a still-open bucket.
                Math.Min(250000,count*q.Minutes + q.Minutes-1),token,q.Range).ConfigureAwait(false);
            CheckSize(raw.Length);
            var width = TimeSpan.FromMinutes(q.Minutes).Ticks;
            // Align to the exchange segment. Never bridge a scheduled break, even
            // if there happen to be consecutive rows on both sides of the boundary.
            long? Bucket(MarketBar bar)
            {
                var start = bar.OpenUtc.UtcTicks;
                var segment = sessions.FirstOrDefault(s=>s.StartUtc<=bar.OpenUtc && s.EndUtc>=bar.ClosedUtc);
                if (segment != null)
                {
                    var aligned = start - (start - segment.StartUtc.UtcTicks) % width;
                    return aligned + width <= segment.EndUtc.UtcTicks ? aligned : null;
                }
                if (sessions.Length>0 && (q.Item.Market=="Stock"
                    ? sessions.Any(s=>MarketTime.KoreaDay(s.StartUtc)==MarketTime.KoreaDay(bar.OpenUtc))
                    : sessions.Any(s=>s.StartUtc<=bar.OpenUtc) && sessions.Any(s=>s.EndUtc>=bar.ClosedUtc)))
                    return null;
                return start - start%width;
            }
            foreach (var bucket in raw.Select(r=>r.Value).Where(Eligible).GroupBy(Bucket))
            {
                var start = bucket.First();
                var end = bucket.Last();
                if (bucket.Key == null || bucket.Count()!=q.Minutes || start.OpenUtc.UtcTicks!=bucket.Key ||
                    bucket.Where((b,i)=>b.DateOnly || b.OpenUtc!=start.OpenUtc.AddMinutes(i) ||
                        b.ClosedUtc!=start.OpenUtc.AddMinutes(i+1)).Any()) continue;
                var volume = bucket.Sum(b=>(decimal)b.Volume);
                if (volume > long.MaxValue) continue;
                bars.Add(new(start.OpenUtc,end.ClosedUtc,start.Open,bucket.Max(b=>b.High),bucket.Min(b=>b.Low),
                    end.Close,(long)volume,"aggregate/1m",bucket.All(b=>b.ReceivedUtc.HasValue) ?
                    bucket.Max(b=>b.ReceivedUtc) : null));
            }
        }
        if (simulation) CheckSize(bars.DistinctBy(b=>b.OpenUtc).Count());
        // Legacy stock bars have no reliable receipt clock. They can never establish replay evidence.
        // A current master cannot prove which expiry an old symbol-only row belonged to.
        // Filter before TakeLast so an unverified legacy minute cannot displace a
        // confirmed 1m aggregate or an older, fully observed five-minute bucket.
        if (q.Minutes is 3 or 15 || ctx.Purpose == MarketUse.LiveAnalysis && q.Minutes is 1 or 5 or 10)
            return bars.Where(b=>!b.DateOnly && b.ReceivedUtc.HasValue).DistinctBy(b=>b.OpenUtc)
                .OrderBy(b=>b.OpenUtc).TakeLast(count).ToArray();
        if (q.Item.Market=="OFuture" || ctx.KnownAtUtc != null || ctx.Purpose == MarketUse.Replay)
            return bars.DistinctBy(b=>b.OpenUtc).OrderBy(b=>b.OpenUtc).TakeLast(count).ToArray();
        var zone = Zone(q.Item)!;
        if (q.Range is { } range && q.Minutes != 1440)
        {
            var from = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(range.FromUtc,zone).Date);
            var to = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(range.ToUtc.AddTicks(-1),zone).Date);
            var old = await LegacyMinutesAsync(q.Item,q.Minutes,from,to,ctx.AsOfUtc,token,requireContract:true).ConfigureAwait(false);
            bars.AddRange(old.Select(b => new MarketBar(b.ClosedAt.AddMinutes(-q.Minutes),b.ClosedAt,
                b.Open,b.High,b.Low,b.Close,b.Volume,"legacy")).Where(b => b.OpenUtc >= range.FromUtc && b.OpenUtc < range.ToUtc));
        }
        else
        {
            var old = await MonitoringHistory.ReadAsync(factory,q.Item,q.Minutes,ctx.AsOfUtc,token,
                Math.Min(1000,count),q.Range).ConfigureAwait(false);
            foreach (var row in old)
            {
                var b = MarketSessionResolver.Convert(q.Item,q.Minutes,row,"legacy",null,
                    false);
                if (b != null && (q.Range is not { } r || b.OpenUtc >= r.FromUtc && b.OpenUtc < r.ToUtc))
                    bars.Add(b);
            }
        }
        return bars.DistinctBy(b => b.OpenUtc).OrderBy(b => b.OpenUtc).TakeLast(count).ToArray();
    }
    internal async Task<bool> VerifiedFutureAsync(SupervisorInstrument item,CancellationToken token)
    {
        await using var db=await factory.CreateDbContextAsync(token).ConfigureAwait(false);
        var master=await db.OFutureMasterContracts.AsNoTracking()
            .FirstOrDefaultAsync(c=>c.Symbol==item.Symbol,token).ConfigureAwait(false);
        var contract=master?.ToContract() ?? await db.OFutureContracts.AsNoTracking()
            .FirstOrDefaultAsync(c=>c.Symbol==item.Symbol,token).ConfigureAwait(false);
        return contract!=null && MarketReadService.InstrumentId(contract)==item.Id &&
            (item.MasterTick<=0 || contract.TickSize>0 && (decimal)contract.TickSize==item.MasterTick) &&
            (item.TickValue<=0 || contract.TickValue>0 && (decimal)contract.TickValue==item.TickValue) &&
            (string.IsNullOrEmpty(item.Currency) || item.Currency==contract.CurrencyCode) &&
            (string.IsNullOrEmpty(item.BaseProductCode) || item.BaseProductCode==contract.BaseProductCode);
    }

    internal static TimeZoneInfo? Zone(SupervisorInstrument i) => i.Market == "Stock" ? MarketTime.Seoul : MarketTime.FutureZone(i.Exchange);
    // Feed buckets are start-labelled. Broker timestamps are normalized only at ingress.
    internal static bool HongKong(string id) => id.StartsWith("OFuture/HKEX/",StringComparison.Ordinal) ||
        id.StartsWith("OFuture/HKFE/",StringComparison.Ordinal);
    internal static DateTimeOffset? BrokerClose(string code, string day, string time, int minutes, TimeZoneInfo zone, string instrumentId)
    {
        if (code=="o3103" && HongKong(instrumentId))
            return MonitoringResearch.Time(day,time.PadRight(6,'0'),zone);
        if (code != "t8412") return CloseAt(day,time,minutes,zone);
        var close = MonitoringResearch.Time(day,time.PadRight(6,'0'),zone);
        if (close is not { } at) return null;
        var local = TimeZoneInfo.ConvertTime(at,MarketTime.Seoul).TimeOfDay;
        return local >= TimeSpan.FromMinutes(540+minutes) && local <= TimeSpan.FromMinutes(930)
            ? at : null;
    }

    internal static DateTimeOffset? CloseAt(string day, string time, int minutes, TimeZoneInfo zone) => MarketTime.TryTime(day, time.PadRight(6, '0'), out var local) && MarketTime.TryUtc(local, zone, out var open) ? open.AddMinutes(minutes) : null;
    internal async Task<SupervisorBar[]> LegacyMinutesAsync(SupervisorInstrument i, int interval, DateOnly from, DateOnly to, DateTimeOffset available, CancellationToken token, bool requireContract = false)
    {
        var zone = Zone(i);
        if (zone is null || interval is not (1 or 5 or 10))
            return[];
        var first = from.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var last = to.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        await using var db = await factory.CreateDbContextAsync(token).ConfigureAwait(false);
        if (i.Market == "OFuture")
        {
            var master = await db.OFutureMasterContracts.AsNoTracking().FirstOrDefaultAsync(c=>c.Symbol==i.Symbol,token)
                .ConfigureAwait(false);
            var contract = master?.ToContract() ?? await db.OFutureContracts.AsNoTracking()
                .FirstOrDefaultAsync(c=>c.Symbol==i.Symbol,token).ConfigureAwait(false);
            // Standalone legacy replay files predate the contracts table. The live service
            // requires a match, and even legacy replay must reject a conflicting master.
            if (contract == null ? requireContract : MarketReadService.InstrumentId(contract) != i.Id) return [];
        }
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
