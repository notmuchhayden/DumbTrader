using DumbTrader.Models;

namespace DumbTrader.Services;

// Capture environment & session at dispatch. Re-reading them only after the
// response can accidentally attribute the previous connection's bars to a new one.
internal sealed record ChartOrigin(string Environment,long Epoch,SupervisorInstrument? Contract);

internal sealed partial class MarketDataService
{
    internal ChartOrigin? CaptureChart(string market,SupervisorInstrument? contract=null)
    {
        if (Epoch is not { } epoch || !CollectionEnabled || Mode(market,"CHART")==MarketMode.Legacy)
            return null;
        if (market=="OFuture" && (contract?.Market!="OFuture" || !MarketSessionResolver.Valid(contract)))
            return null;
        return new(EnvironmentId,epoch,contract);
    }

    private bool CanAccept(ChartOrigin origin) => Epoch==origin.Epoch && EnvironmentId==origin.Environment &&
        CollectionEnabled && !_stop.IsCancellationRequested;

    internal void RecordStockDays(ChartOrigin origin,StockInfo stock,IEnumerable<StockChartData> rows,DateTime received)
    {
        if (!CanAccept(origin) || origin.Contract!=null) return;
        var id=MarketReadService.InstrumentId(stock);
        var item=new SupervisorInstrument(id,"Stock",stock.shcode,stock.hname,id.Split('/')[1],null);
        var seen=MarketReadState.AsUtc(received);
        List<MarketBar> completed=[];
        foreach (var row in rows)
        {
            if (row.shcode!=item.Symbol ||
                MonitoringResearch.Time(row.date,row.SessionOpen ?? "090000",MarketTime.Seoul) is not { } open ||
                MonitoringResearch.Time(row.date,row.SessionClose ?? "153000",MarketTime.Seoul) is not { } close ||
                MarketTime.KoreaDay(close).DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ||
                open>=close || close>seen || row.low<=0) continue;
            var bar=new MarketBar(open,close,row.open,row.high,row.low,row.close,row.jdiff_vol,"t8410",seen)
                { Turnover=row.value, ChangeSign=row.sign };
            if (bar.Valid) completed.Add(bar);
        }
        if (completed.Count>0 && CanAccept(origin))
            QueueConfirmed(item,1440,origin.Epoch,completed.ToArray(),origin.Environment);
    }

    internal void RecordFuturePage(ChartOrigin origin,SupervisorInstrument? current,int interval,DateTime received,
        IEnumerable<(string Symbol,string Day,string Time,double Open,double High,double Low,double Close,long Volume)> rows)
    {
        if (!CanAccept(origin) || origin.Contract is not { } item || current?.Id!=item.Id ||
            current.Currency!=item.Currency || current.MasterTick!=item.MasterTick || current.TickValue!=item.TickValue ||
            current.BaseProductCode!=item.BaseProductCode || interval is not (1 or 5 or 10 or 1440) ||
            MarketTime.FutureZone(item.Exchange) is not { } zone) return;
        var seen=MarketReadState.AsUtc(received);
        List<MarketBar> completed=[];
        foreach (var row in rows)
        {
            if (row.Symbol!=item.Symbol || row.Time.Length!=6 || row.Volume<0 ||
                MonitoringResearch.Time(row.Day,row.Time,zone) is not { } time ||
                !Finite(row.Open) || !Finite(row.High) || !Finite(row.Low) || !Finite(row.Close)) continue;
            var close=interval==1440 || LocalMarketReader.HongKong(item.Id) ? time : time.AddMinutes(interval);
            var value=new MonitoringBar(close,(decimal)row.Open,(decimal)row.High,(decimal)row.Low,
                (decimal)row.Close,row.Volume);
            if (MarketSessionResolver.Convert(item,interval,value,interval==1440 ? "o3108" : "o3103",seen) is { } bar)
                completed.Add(bar);
        }
        if (completed.Count>0 && CanAccept(origin))
            QueueConfirmed(item,interval,origin.Epoch,completed.ToArray(),origin.Environment);
        static bool Finite(double value) => double.IsFinite(value) && Math.Abs(value)<(double)decimal.MaxValue;
    }
}
