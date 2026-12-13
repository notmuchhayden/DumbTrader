using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Data.Sqlite;

namespace DumbTrader.Services;

internal sealed partial class MarketDataStore
{
    internal sealed record UnverifiedContract(string Source,long Id,string Symbol,string Day,string Time,int Minutes,string Payload);
    internal async Task FreezeAsync(string id, string payload, DateTimeOffset at, CancellationToken token)
    {
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
        await _write.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await using var db = await factory.CreateDbContextAsync(token).ConfigureAwait(false);
            await db.Database.OpenConnectionAsync(token).ConfigureAwait(false);
            using var command = Command(db,"""
                INSERT OR IGNORE INTO MarketDataSets VALUES($p0,$p1,$p2,$p3);
                SELECT Digest FROM MarketDataSets WHERE Id=$p0
                """,id,at.UtcTicks,payload,digest);
            if (!Equals(command.ExecuteScalar(),digest)) throw new InvalidOperationException("고정 평가 자료가 기존 버전과 다릅니다.");
        }
        finally { _write.Release(); }
    }

    // Legacy tables do not identify the broker environment. Import to an isolated
    // namespace for reconciliation only. Never attach today's month to a historic future.
    private static readonly (string Table,string Sql)[] Imports =
    [
        ("StockMinuteBars","SELECT rowid,Symbol,TradeDate,TradeTime,1,Open,High,Low,Close,Volume,NULL FROM StockMinuteBars"),
        ("StockChartDatas","SELECT rowid,shcode,date,coalesce(SessionClose,'153000'),1440,open,high,low,close,jdiff_vol,ReceivedAtUtc FROM StockChartDatas"),
        ("OFutureMinuteBars","SELECT rowid,Symbol,TradeDate,TradeTime,IntervalMinutes,Open,High,Low,Close,Volume,ReceivedAtUtc FROM OFutureMinuteBars"),
        ("OFutureDailyBars","SELECT rowid,Symbol,TradeDate,'',1440,Open,High,Low,Close,Volume,ReceivedAtUtc FROM OFutureDailyBars")
    ];

    internal async Task<int> ImportAsync(DateTimeOffset now, CancellationToken token, int maxBatches = int.MaxValue)
    {
        int batches=0, imported=0;
        foreach (var (name,sql) in Imports)
        {
            while (batches < maxBatches)
            {
                long last=0;
                List<StoredSample> rows = [];
                List<UnverifiedContract> unverified = [];
                await using (var db = await factory.CreateDbContextAsync(token).ConfigureAwait(false))
                {
                    await db.Database.OpenConnectionAsync(token).ConfigureAwait(false);
                    using var cmd = Command(db,sql+" WHERE rowid > COALESCE((SELECT LastKey FROM MarketImport WHERE Source=$p0),0) ORDER BY rowid LIMIT 256",name);
                    using var r = cmd.ExecuteReader();
                    while (r.Read())
                    {
                        token.ThrowIfCancellationRequested();
                        last = r.GetInt64(0);
                        if (r.IsDBNull(1) || r.IsDBNull(2) || r.IsDBNull(3)) continue;
                        var symbol=r.GetString(1);
                        var day=r.GetString(2);
                        var time=r.GetString(3);
                        var width=r.GetInt32(4);
                        var stock=name.StartsWith("Stock",StringComparison.Ordinal);
                        if (width is not (1 or 5 or 10 or 1440) || string.IsNullOrWhiteSpace(symbol)) continue;
                        if (!stock)
                        {
                            // Keep the trade clock as reported. The original tables have
                            // no historical month or time zone to justify a UTC conversion.
                            var fields = Enumerable.Range(5,6).Select(i=>r.IsDBNull(i) ? null : r.GetValue(i)).ToArray();
                            unverified.Add(new(name,last,symbol,day,time,width,System.Text.Json.JsonSerializer.Serialize(fields)));
                            continue;
                        }
                        if (!MarketTime.TryTime(day,time.PadRight(6,'0'),out var local) ||
                            !MarketTime.TryUtc(local,MarketTime.Seoul,out var at) ||
                            local.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) continue;
                        var open = width == 1440 ? MarketTime.KoreaStart(MarketTime.KoreaDay(at)).AddHours(9) : at;
                        var end = width == 1440 ? at : at.AddMinutes(width);
                        DateTimeOffset? received = r.IsDBNull(10) ? null : MarketReadState.AsUtc(r.GetDateTime(10));
                        if (end > now || received > now || received < end || r.GetInt64(7)<=0) continue;
                        var bar=new MarketBar(open,end,r.GetInt64(5),r.GetInt64(6),r.GetInt64(7),r.GetInt64(8),
                            r.GetInt64(9),"legacy",received);
                        if (bar.Valid) rows.Add(Bar(new("legacy","Stock/unknown/"+symbol,"bars",width,"unverified"),bar));
                    }
                }
                if (last==0) break;
                await SaveAsync(rows,now,token,checkpoint:(name,last),unverified:unverified).ConfigureAwait(false);
                batches++;
                imported+=rows.Count+unverified.Count;
            }
        }
        return imported;
    }
}
