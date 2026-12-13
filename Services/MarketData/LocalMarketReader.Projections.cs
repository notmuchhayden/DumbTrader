using DumbTrader.Models;
using Microsoft.EntityFrameworkCore;

namespace DumbTrader.Services;

// Compatibility projections retain the caller's DbContext, transaction and read-only connection.
// Composing the range into SQL avoids pulling a symbol's full archive into strategy/MCP clients.
internal sealed partial class LocalMarketReader
{
    internal static IQueryable<StockChartData> StockDays(DumbTraderDbContext db,string symbol,
        string? first = null,string? last = null)
    {
        var rows = db.StockChartDatas.AsNoTracking().Where(b=>b.shcode==symbol);
        if (first != null) rows = rows.Where(b=>string.Compare(b.date,first)>=0);
        if (last != null) rows = rows.Where(b=>string.Compare(b.date,last)<=0);
        return rows;
    }

    internal static IQueryable<OFutureDailyBar> FutureDays(DumbTraderDbContext db,string symbol,
        string? first = null,string? last = null)
    {
        var rows = db.OFutureDailyBars.AsNoTracking().Where(b=>b.Symbol==symbol && b.SourceTrCode=="o3108" && b.QueryType=="0");
        if (first != null) rows = rows.Where(b=>string.Compare(b.TradeDate,first)>=0);
        if (last != null) rows = rows.Where(b=>string.Compare(b.TradeDate,last)<=0);
        return rows;
    }

    internal static IQueryable<OFutureMinuteBar> FutureMinutes(DumbTraderDbContext db,string symbol,int minutes,
        string? first = null,string? last = null)
    {
        var rows = db.OFutureMinuteBars.AsNoTracking().Where(b=>b.Symbol==symbol && b.IntervalMinutes==minutes);
        if (first != null) rows = rows.Where(b=>string.Compare(b.TradeDate,first)>=0);
        if (last != null) rows = rows.Where(b=>string.Compare(b.TradeDate,last)<=0);
        return rows;
    }
}
