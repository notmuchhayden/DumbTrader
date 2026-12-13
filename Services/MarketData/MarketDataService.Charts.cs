using System.Globalization;
using DumbTrader.Models;
using Microsoft.EntityFrameworkCore;

namespace DumbTrader.Services;

// The adapters add missing history to the existing charts. Their richer response
// objects (adjustment fields, session metadata etc.) stay intact on duplicate keys.
internal sealed partial class MarketDataService
{
    private async Task<MarketBar[]> ChartRowsAsync(SupervisorInstrument item,int minutes,
        DateTime start,DateTime end,CancellationToken token)
    {
        if (Mode(item,"CHART") == MarketMode.Legacy || !MarketSessionResolver.Valid(item) ||
            MarketSessionResolver.Dates(item,DateOnly.FromDateTime(start),DateOnly.FromDateTime(end)) is not { } range)
            return [];
        var env = EnvironmentId;
        var epoch = Epoch;
        var key = BarsKey(env,new(item,minutes));
        var context = new MarketReadContext(MarketUse.LocalOnly,clock.GetUtcNow(),
            Authorized:()=>env==EnvironmentId && epoch==Epoch);
        try
        {
            var rows = await store.ReadAsync<MarketBar>(key,MarketTable.MarketBars,context,
                minutes==1440 ? 10000 : 100000,token,range).ConfigureAwait(false);
            context.Check();
            return rows.Select(r=>r.Value).Where(b=>b.Valid && !b.DateOnly && b.Source!="feed").ToArray();
        }
        catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or System.Text.Json.JsonException)
        {
            System.Diagnostics.Trace.TraceWarning("차트 이력 조회 실패 {0}",e.GetType().Name);
            return [];
        }
    }

}

internal sealed partial class LocalMarketReader
{
    internal async Task<SupervisorInstrument?> StockItemAsync(string symbol,CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token).ConfigureAwait(false);
        var stock = await db.Stocks.AsNoTracking().FirstOrDefaultAsync(x=>x.shcode==symbol,token).ConfigureAwait(false);
        if (stock == null) return null;
        var id = MarketReadService.InstrumentId(stock);
        return new(id,"Stock",symbol,stock.hname,id.Split('/')[1],null);
    }

}

internal sealed partial class MarketDataService
{
    private static bool StockPrices(MarketBar b) =>
        b.Low>0 && b.High<=long.MaxValue && b.Open==decimal.Truncate(b.Open) && b.High==decimal.Truncate(b.High) &&
        b.Low==decimal.Truncate(b.Low) && b.Close==decimal.Truncate(b.Close);

    internal async Task<List<StockChartData>> StockChartAsync(string symbol,List<StockChartData> original,
        DateTime first,DateTime last,CancellationToken token)
    {
        if (Mode("Stock","CHART")==MarketMode.Legacy ||
            await reader.StockItemAsync(symbol,token).ConfigureAwait(false) is not { } item) return original;
        var rows = await ChartRowsAsync(item,1440,first,last,token).ConfigureAwait(false);
        var extra = rows.Where(StockPrices).Select(b=>new StockChartData
        {
            shcode=symbol, date=MarketTime.KoreaDay(b.OpenUtc).ToString("yyyyMMdd",CultureInfo.InvariantCulture),
            open=(long)b.Open,high=(long)b.High,low=(long)b.Low,close=(long)b.Close,jdiff_vol=b.Volume,
            ReceivedAtUtc=b.ReceivedUtc?.UtcDateTime
        });
        var merged = original.Concat(extra).DistinctBy(b=>b.date).OrderBy(b=>b.date).ToList();
        static object Day(StockChartData b) => new { b.date,b.open,b.high,b.low,b.close,b.jdiff_vol };
        return UseChart(item,()=>original.Select(Day).SequenceEqual(extra.Select(Day))) ? merged : original;
    }

    internal async Task<IReadOnlyList<StockMinuteBar>> StockMinutesAsync(string symbol,
        IReadOnlyList<StockMinuteBar> original,DateTime day,CancellationToken token)
    {
        if (Mode("Stock","CHART")==MarketMode.Legacy ||
            await reader.StockItemAsync(symbol,token).ConfigureAwait(false) is not { } item) return original;
        var rows = await ChartRowsAsync(item,1,day.AddDays(-7),day,token).ConfigureAwait(false);
        var extra = rows.Where(StockPrices).Select(b=>
        {
            var time=TimeZoneInfo.ConvertTime(b.OpenUtc,MarketTime.Seoul);
            return new StockMinuteBar(symbol,time.ToString("yyyyMMdd",CultureInfo.InvariantCulture),
                time.ToString("HHmm",CultureInfo.InvariantCulture),(long)b.Open,(long)b.High,(long)b.Low,(long)b.Close,b.Volume,true);
        });
        var merged=original.Concat(extra).DistinctBy(b=>(b.TradeDate,b.TradeTime))
            .OrderBy(b=>b.TradeDate).ThenBy(b=>b.TradeTime).ToArray();
        static object Minute(StockMinuteBar b) => new { b.TradeDate,b.TradeTime,b.Open,b.High,b.Low,b.Close,b.Volume };
        return UseChart(item,()=>original.Select(Minute).SequenceEqual(extra.Select(Minute))) ? merged : original;
    }

    internal async Task<(OFutureDailyBar[] Daily,OFutureMinuteBar[] Minutes)> FutureChartAsync(
        SupervisorInstrument item,DateTime first,DateTime last,CancellationToken token)
    {
        if (item.Market!="OFuture" || MarketTime.FutureZone(item.Exchange) is not { } zone) return ([],[]);
        var daily=await ChartRowsAsync(item,1440,first,last,token).ConfigureAwait(false);
        var minutes=new List<OFutureMinuteBar>();
        foreach (var interval in new[]{1,10})
        {
            var rows=await ChartRowsAsync(item,interval,first,last,token).ConfigureAwait(false);
            foreach (var b in rows)
            {
                var local=TimeZoneInfo.ConvertTime(b.OpenUtc,zone);
                minutes.Add(new() { Symbol=item.Symbol,IntervalMinutes=interval,
                    TradeDate=local.ToString("yyyyMMdd",CultureInfo.InvariantCulture),
                    TradeTime=local.ToString("HHmmss",CultureInfo.InvariantCulture),Open=(double)b.Open,
                    High=(double)b.High,Low=(double)b.Low,Close=(double)b.Close,Volume=b.Volume,
                    ReceivedAtUtc=b.ReceivedUtc?.UtcDateTime ?? default });
            }
        }
        return (daily.Select(b=>new OFutureDailyBar { Symbol=item.Symbol,
            TradeDate=TimeZoneInfo.ConvertTime(b.OpenUtc,zone).ToString("yyyyMMdd",CultureInfo.InvariantCulture),
            Open=(double)b.Open,High=(double)b.High,Low=(double)b.Low,Close=(double)b.Close,Volume=b.Volume,
            ReceivedAtUtc=b.ReceivedUtc?.UtcDateTime ?? default }).ToArray(),minutes.ToArray());
    }

    internal bool UseFutureChart(SupervisorInstrument item,IReadOnlyList<OFutureDailyBar> oldDays,
        IReadOnlyList<OFutureMinuteBar> oldOne,IReadOnlyList<OFutureMinuteBar> oldTen,
        (OFutureDailyBar[] Daily,OFutureMinuteBar[] Minutes) archive)
    {
        static object Day(OFutureDailyBar b) => new { b.TradeDate,b.Open,b.High,b.Low,b.Close,b.Volume };
        static object Minute(OFutureMinuteBar b) => new { b.IntervalMinutes,b.TradeDate,b.TradeTime,b.Open,b.High,b.Low,b.Close,b.Volume };
        return UseChart(item,()=>oldDays.Select(Day).SequenceEqual(archive.Daily.Select(Day)) &&
            oldOne.Concat(oldTen).Select(Minute).SequenceEqual(archive.Minutes.Select(Minute)));
    }

    private bool UseChart(SupervisorInstrument item,Func<bool> matches)
    {
        var mode=Mode(item,"CHART");
        if (mode==MarketMode.Compare)
        {
            Interlocked.Increment(ref _compared);
            if (!matches()) Interlocked.Increment(ref _different);
        }
        return mode==MarketMode.Enabled;
    }
}
