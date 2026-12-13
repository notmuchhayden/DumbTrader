using System.Globalization;
using DumbTrader.Models;

namespace DumbTrader.Services;

internal sealed partial class MarketDataService
{
    // Materialize once before running the strategy. A simulation never schedules
    // backfill and cannot incorporate a correction received during the run.
    internal async Task<MarketBar[]> SimulationBarsAsync(SupervisorInstrument item,int interval,CancellationToken token)
    {
        if (!MarketSessionResolver.Valid(item)) throw new InvalidOperationException("시뮬레이션 대상과 거래소·월물을 확인하세요.");
        var env=EnvironmentId;
        var epoch=Epoch;
        var at=clock.GetUtcNow();
        var ctx=new MarketReadContext(MarketUse.LocalOnly,at,at,Authorized:()=>EnvironmentId==env && epoch==Epoch);
        var q=new BarQuery(item,interval,250000);
        var sessions=await SessionsAsync(item,at,token).ConfigureAwait(false);
        var rows=await reader.LoadAsync(store,BarsKey(env,q),q,ctx,sessions,token,simulation:true).ConfigureAwait(false);
        ctx.Check();
        return rows;
    }

    internal void CompareSimulation(SupervisorInstrument item,int interval,bool same)
    {
        Interlocked.Increment(ref _compared);
        if (same) return;
        Interlocked.Increment(ref _different);
        System.Diagnostics.Trace.TraceInformation("시뮬레이션 입력 차이 {0} · {1}분",item.Id,interval);
    }

    internal async Task<List<StockChartData>> SimulationDaysAsync(StockInfo stock,List<StockChartData> legacy,
        MarketMode mode,CancellationToken token)
    {
        var id=MarketReadService.InstrumentId(stock);
        var item=new SupervisorInstrument(id,"Stock",stock.shcode,stock.hname,id.Split('/')[1],null);
        var rows=await SimulationBarsAsync(item,1440,token).ConfigureAwait(false);
        var days=legacy.ToDictionary(b=>b.date);
        foreach (var b in rows.Where(StockPrices))
        {
            var open=TimeZoneInfo.ConvertTime(b.OpenUtc,MarketTime.Seoul);
            var close=TimeZoneInfo.ConvertTime(b.ClosedUtc,MarketTime.Seoul);
            if (open.Date!=close.Date) continue;
            var day=open.ToString("yyyyMMdd",CultureInfo.InvariantCulture);
            days.TryGetValue(day,out var old);
            if (old?.ReceivedAtUtc is { } seen && MarketReadState.AsUtc(seen)>b.ReceivedUtc) continue;
            bool equal=old!=null && old.open==b.Open && old.high==b.High && old.low==b.Low &&
                old.close==b.Close && old.jdiff_vol==b.Volume;
            var row=new StockChartData();
            if (equal)
            {
                row.jongchk=old!.jongchk;
                row.rate=old.rate;
                row.pricechk=old.pricechk;
                row.ratevalue=old.ratevalue;
            }
            row.shcode=stock.shcode;
            row.date=day;
            row.SessionOpen=open.ToString("HHmmss",CultureInfo.InvariantCulture);
            row.SessionClose=close.ToString("HHmmss",CultureInfo.InvariantCulture);
            row.open=(long)b.Open;
            row.high=(long)b.High;
            row.low=(long)b.Low;
            row.close=(long)b.Close;
            row.jdiff_vol=b.Volume;
            row.ReceivedAtUtc=b.ReceivedUtc?.UtcDateTime;
            row.value=b.Turnover ?? (equal ? old!.value : 0);
            row.sign=b.ChangeSign ?? (equal ? old!.sign : "");
            days[day]=row;
        }
        var merged=days.Values.OrderBy(x=>x.date,StringComparer.Ordinal).ToList();
        if (mode==MarketMode.Enabled) return merged;
        static object Values(StockChartData x) => new { x.date,x.open,x.high,x.low,x.close,x.jdiff_vol,
            x.value,x.sign,OpenTime=x.SessionOpen ?? "090000",CloseTime=x.SessionClose ?? "153000" };
        CompareSimulation(item,1440,legacy.Select(Values).SequenceEqual(merged.Select(Values)));
        return legacy;
    }
}
