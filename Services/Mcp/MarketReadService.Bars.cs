using Microsoft.EntityFrameworkCore;
using System.Globalization;
using DumbTrader.StrategyWorker;
using Microsoft.Data.Sqlite;

namespace DumbTrader.Services;

public sealed partial class MarketReadService
{
    internal async Task<OperationCandle[]> ReadOperationBarsAsync(RunTarget target, DateTimeOffset asOf,
        CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token).ConfigureAwait(false);
        db.Database.SetCommandTimeout(3);
        await db.Database.OpenConnectionAsync(token).ConfigureAwait(false);
        await using var read = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
        await db.Database.UseTransactionAsync(read, token).ConfigureAwait(false);
        var instrument = await ResolveAsync(db, target.InstrumentId, token).ConfigureAwait(false);
        if (instrument.Symbol != target.Instrument.Symbol || instrument.Market != target.Instrument.Market ||
            !instrument.ReadableIntervals.Contains(target.Interval))
            throw new MarketReadException("TARGET_CHANGED", "전략의 거래소·계약·봉 주기를 확인하세요.");
        var start = target.Interval switch
        {
            "1d" => asOf.AddDays(-220), "10m" => asOf.AddDays(-3), _ => asOf.AddHours(-12)
        };
        var result = await ReadBarsAsync(db, instrument, target.Interval, start, asOf, asOf, token).ConfigureAwait(false);
        return result.Bars.TakeLast(WorkerProtocol.MaximumHistory + 12).Select(bar => new OperationCandle(
            new WorkerBar(bar.OpenUtc, bar.CloseUtc, bar.Open, bar.High, bar.Low, bar.Close, bar.Volume), bar.ReceivedAtUtc)).ToArray();
    }

    private static async Task<BarsResult> ReadBarsAsync(DumbTraderDbContext db, Instrument instrument,
        string interval, DateTimeOffset from, DateTimeOffset to, DateTimeOffset asOf, CancellationToken token)
    {
        var stock = instrument.Market == "Stock";
        var zone = stock ? MarketTime.Seoul : MarketTime.FutureZone(instrument.Exchange);
        if (zone is null) throw new MarketReadException("UNKNOWN_EXCHANGE_TIME_ZONE", "The exchange timestamp mapping is unavailable.");
        var minutes = interval == "10m" ? 10 : 1;
        var minDate = MarketTime.DateKey(TimeZoneInfo.ConvertTime(from, zone).Date);
        var maxDate = MarketTime.DateKey(TimeZoneInfo.ConvertTime(asOf < to ? asOf : to, zone).Date);
        var symbol = instrument.Symbol;
        var eligible = new List<Bar>();
        var invalid = 0;
        var unconfirmed = 0;
        var symbolTradeUtc = (DateTimeOffset?)null;
        var source = stock ? "Xing/t8410" : minutes == 10 ? "Xing/OVC+o3103/aggregate10m" : "Xing/OVC+o3103";

        if (stock)
        {
            var rows = await db.StockChartDatas.AsNoTracking().Where(row => row.shcode == symbol &&
                    string.Compare(row.date, minDate) >= 0 && string.Compare(row.date, maxDate) <= 0)
                .Select(row => new { row.date, row.open, row.high, row.low, row.close, row.jdiff_vol,
                    row.ReceivedAtUtc, row.SessionOpen, row.SessionClose })
                .ToListAsync(token).ConfigureAwait(false);
            var koreanDate = TimeZoneInfo.ConvertTime(asOf, zone).Date;
            foreach (var row in rows)
            {
                if (!MarketTime.TryTime(row.date, row.SessionOpen ?? "090000", out var localOpen)
                    || !MarketTime.TryTime(row.date, row.SessionClose ?? "153000", out var localClose)
                    || !MarketTime.TryUtc(localOpen, zone, out var open) || !MarketTime.TryUtc(localClose, zone, out var close)
                    || close <= open)
                {
                    invalid++;
                    continue;
                }
                if (open < from || open >= to) continue;
                DateTimeOffset? received = row.ReceivedAtUtc is { } utc ? MarketReadState.AsUtc(utc) : null;
                // Rows from older installations have no observation timestamp. Only expose prior dates,
                // and label them as reconstructed. Current-day bars need session close and a real receipt.
                if (close > asOf || (received is null ? localOpen.Date >= koreanDate : received < close || received > asOf))
                {
                    unconfirmed++;
                    continue;
                }
                Add(row.date, localOpen, open, close, row.open, row.high, row.low, row.close, row.jdiff_vol, received, source);
            }
        }
        else
        {
            var trade = await db.OFutureLatestTradeSnapshots.AsNoTracking().Where(row => row.Symbol == symbol)
                .Select(row => new { row.KoreaDate, row.KoreaTradeTime, row.OverseasDate, row.TradeTime, row.ReceivedAtUtc })
                .SingleOrDefaultAsync(token).ConfigureAwait(false);
            if (trade is not null && MarketReadState.AsUtc(trade.ReceivedAtUtc) <= asOf)
            {
                var actual = MarketReadState.KoreaTradeTime(trade.KoreaDate, trade.KoreaTradeTime);
                if (MarketTime.TryTime(trade.OverseasDate, trade.TradeTime, out var localTrade)
                    && MarketTime.TryUtc(localTrade, zone, out var mapped) && actual is { } paired)
                {
                    if ((mapped - paired).Duration() > TimeSpan.FromMinutes(1))
                        throw new MarketReadException("EXCHANGE_TIME_ZONE_MISMATCH",
                            "The stored overseas time differs from the timestamp paired with the Korea-time feed.");
                    if (paired <= asOf) symbolTradeUtc = paired;
                }
            }

            var utcAsOf = asOf.UtcDateTime;
            var watermarkDate = MarketTime.DateKey(TimeZoneInfo.ConvertTime(asOf, zone).Date);
            var latest = await db.OFutureMinuteBars.AsNoTracking().Where(row => row.Symbol == symbol &&
                    (row.IntervalMinutes == minutes || row.IntervalMinutes == 1) &&
                    row.ReceivedAtUtc > DateTime.MinValue && row.ReceivedAtUtc <= utcAsOf &&
                    string.Compare(row.TradeDate, watermarkDate) <= 0)
                .OrderByDescending(row => row.TradeDate).ThenByDescending(row => row.TradeTime)
                .Select(row => new { row.TradeDate, row.TradeTime })
                .FirstOrDefaultAsync(token).ConfigureAwait(false);
            if (latest is not null && MarketTime.TryTime(latest.TradeDate, latest.TradeTime, out var localLatest)
                && MarketTime.TryUtc(localLatest, zone, out var utcLatest) && utcLatest <= asOf && utcLatest > (symbolTradeUtc ?? DateTimeOffset.MinValue))
                symbolTradeUtc = utcLatest;

            var rows = await db.OFutureMinuteBars.AsNoTracking().Where(row => row.Symbol == symbol
                    && row.IntervalMinutes == minutes && string.Compare(row.TradeDate, minDate) >= 0
                    && string.Compare(row.TradeDate, maxDate) <= 0)
                .Select(row => new RawBar(row.TradeDate, row.TradeTime, row.Open, row.High, row.Low, row.Close,
                    row.Volume, row.ReceivedAtUtc, source)).ToListAsync(token).ConfigureAwait(false);
            if (minutes == 10)
            {
                var stored = rows.Select(row => (row.Date, row.Time)).ToHashSet();
                var oneMinute = await db.OFutureMinuteBars.AsNoTracking().Where(row => row.Symbol == symbol
                    && row.IntervalMinutes == 1 && string.Compare(row.TradeDate, minDate) >= 0
                    && string.Compare(row.TradeDate, maxDate) <= 0).ToListAsync(token).ConfigureAwait(false);
                foreach (var row in OFutureMinuteBarAggregator.AggregateTenMinuteBars(oneMinute))
                    if (!stored.Contains((row.TradeDate, row.TradeTime)))
                        rows.Add(new(row.TradeDate, row.TradeTime, row.Open, row.High, row.Low, row.Close,
                            row.Volume, row.ReceivedAtUtc, "Xing/OVC+o3103/read_time_aggregate10m"));
            }
            foreach (var row in rows)
            {
                if (!MarketTime.TryTime(row.Date, row.Time, out var local) || local.Second != 0 || local.Minute % minutes != 0
                    || !MarketTime.TryUtc(local, zone, out var open) || !MarketTime.TryUtc(local.AddMinutes(minutes), zone, out var close)
                    || close - open != TimeSpan.FromMinutes(minutes))
                {
                    invalid++;
                    continue;
                }
                if (open < from || open >= to) continue;
                var received = row.ReceivedAtUtc is { } timestamp && timestamp != default
                    ? MarketReadState.AsUtc(timestamp) : (DateTimeOffset?)null;
                if (received is null || received > asOf || close > asOf || (received < close && !(symbolTradeUtc >= close)))
                {
                    unconfirmed++;
                    continue;
                }
                Add(row.Date, local, open, close, row.Open, row.High, row.Low, row.Close, row.Volume, received, row.Source);
            }
        }

        var bars = eligible.OrderBy(bar => bar.OpenUtc).ToArray();
        var gaps = new List<Gap>();
        var missing = 0;
        if (!stock)
        {
            var step = TimeSpan.FromMinutes(minutes);
            for (var index = 1; index < bars.Length; index++)
            {
                var previous = bars[index - 1];
                var current = bars[index];
                // With no authoritative exchange calendar, only report internal same-date gaps.
                // Breaks and trading halts can appear here, so the quality status labels them as unclassified.
                if (current.TradingDate != previous.TradingDate || previous.CloseUtc >= current.OpenUtc) continue;
                missing += (int)((current.OpenUtc - previous.CloseUtc) / step);
                if (gaps.Count < 128) gaps.Add(new(previous.CloseUtc, current.OpenUtc));
            }
        }
        var status = bars.Length == 0 ? "empty" : missing > 0 ? "unclassified_gaps" :
            invalid + unconfirmed > 0 ? "filtered" : "no_internal_gaps_detected";
        var quality = new BarQuality(status, gaps.ToArray(), missing, unconfirmed, invalid,
            bars.Any(bar => bar.ReceivedAtUtc is null) ? "includes_reconstructed_legacy_rows" : "current_revision_with_receipt_cutoff",
            stock ? "stored_trade_date_and_session_when_available" : "stored_local_date_without_exchange_session_calendar");
        var sources = bars.Select(bar => bar.Source).Distinct(StringComparer.Ordinal).ToArray();
        return new(bars, quality, zone.Id, from, to, asOf, sources.Length == 1 ? sources[0] : sources.Length == 0 ? source : "mixed");

        void Add(string date, DateTime local, DateTimeOffset openUtc, DateTimeOffset closeUtc,
            double open, double high, double low, double close, long volume, DateTimeOffset? received, string barSource)
        {
            if (!double.IsFinite(open) || !double.IsFinite(high) || !double.IsFinite(low) || !double.IsFinite(close)
                || high < Math.Max(open, close) || low > Math.Min(open, close) || volume < 0)
            {
                invalid++;
                return;
            }
            eligible.Add(new($"{date[..4]}-{date.Substring(4, 2)}-{date[6..]}",
                local.ToString("HH:mm:ss", CultureInfo.InvariantCulture), openUtc, closeUtc,
                open, high, low, close, volume, received, barSource));
        }
    }
}
