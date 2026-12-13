using System.Text.Json;
using DumbTrader.Models;
using Microsoft.EntityFrameworkCore;

namespace DumbTrader.Services;

internal sealed partial class MarketDataStore
{
    // Bound the number of deserialized rows per series. One parameter contains
    // the approved IDs, so this also works for universes larger than SQLite's
    // host parameter limit.
    internal async Task<Dictionary<(string Target,int Minutes),List<MarketBar>>> RegimeBarsAsync(
        string environment,SeriesKey[] targets,DateTimeOffset asOf,CancellationToken token)
    {
        Dictionary<(string,int),List<MarketBar>> output=[];
        await using var db=await factory.CreateDbContextAsync(token).ConfigureAwait(false);
        await db.Database.OpenConnectionAsync(token).ConfigureAwait(false);
        using var cmd=Command(db,"""
            SELECT Target,Minutes,Payload FROM (
              SELECT s.Target,s.Minutes,b.Payload,
                     row_number() OVER (PARTITION BY s.Id ORDER BY b.EventUtc DESC) AS rn
              FROM json_each($p1) AS requested
              JOIN MarketSeries s ON s.Environment=$p0 AND s.Metric='bars'
                AND s.Target=json_extract(requested.value,'$.Target')
                AND s.Minutes=json_extract(requested.value,'$.Minutes')
                AND s.Spec=json_extract(requested.value,'$.Spec')
              JOIN MarketBars b ON s.Id=b.SeriesId
              WHERE b.EndUtc<=$p2 AND b.ReceivedUtc<=$p2 AND b.Revision=(
                  SELECT max(c.Revision) FROM MarketBars c WHERE c.SeriesId=s.Id AND c.EventUtc=b.EventUtc
                    AND c.EndUtc<=$p2 AND c.ReceivedUtc<=$p2))
            WHERE rn<=60 ORDER BY Target,Minutes,rn DESC
            """,environment,JsonSerializer.Serialize(targets),asOf.UtcTicks);
        using var reader=cmd.ExecuteReader();
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            if (JsonSerializer.Deserialize<MarketBar>(reader.GetString(2)) is not { Valid:true, DateOnly:false } b)
                continue;
            var key=(reader.GetString(0),reader.GetInt32(1));
            if (!output.TryGetValue(key,out var bars)) output[key]=bars=[];
            bars.Add(b);
        }
        return output;
    }
}

internal sealed partial class MarketDataService
{
    internal async Task<Dictionary<string,(string Interval,SupervisorBar[] Bars)>> RegimeAsync(string market,
        IReadOnlyCollection<SupervisorInstrument> instruments,DateTimeOffset at,CancellationToken token)
    {
        var env=EnvironmentId;
        var epoch=Epoch;
        var targets=instruments.Where(i=>i.Market==market && MarketSessionResolver.Valid(i))
            .GroupBy(i=>i.Symbol,StringComparer.OrdinalIgnoreCase)
            .Where(g=>g.Select(i=>BarsKey(env,new(i,1))).Distinct().Count()==1).Select(g=>g.First()).ToArray();
        var mode=Mode(market,"AI");
        var original=market=="OFuture" && mode==MarketMode.Enabled ? new Dictionary<string,(string Interval,SupervisorBar[] Bars)>() :
            await reader.LoadCachedBarsAsync(market,targets,at,token,
            verifyContracts:mode==MarketMode.Enabled).ConfigureAwait(false);
        if (mode==MarketMode.Legacy || targets.Length==0) return original;
        var width=market=="Stock" ? 5 : 10;
        var keys=targets.SelectMany(item=>new[]{BarsKey(env,new(item,width)),BarsKey(env,new(item,1440))}).ToArray();
        try
        {
            var stored=await store.RegimeBarsAsync(env,keys,at,token)
                .ConfigureAwait(false);
            if (Epoch!=epoch || EnvironmentId!=env) throw new OperationCanceledException(token);
            foreach (var item in targets)
            {
                original.TryGetValue(item.Symbol,out var before);
                foreach (var minutes in new[]{width,1440})
                {
                    var label=minutes==1440 ? "1d" : minutes+"m";
                    var legacy=before.Interval==label ? before.Bars : [];
                    var rows=stored.GetValueOrDefault((item.Id,minutes)) ?? [];
                    var merged=rows.Select(b=>b.ToSupervisor()).Concat(legacy).DistinctBy(b=>b.ClosedAt)
                        .OrderBy(b=>b.ClosedAt).TakeLast(60).ToArray();
                    if (merged.Length < (minutes==5 ? 8 : 5)) continue;
                    if (mode==MarketMode.Compare)
                    {
                        Interlocked.Increment(ref _compared);
                        if (!merged.SequenceEqual(legacy)) Interlocked.Increment(ref _different);
                    }
                    else original[item.Symbol]=(label,merged);
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or JsonException)
        {
            System.Diagnostics.Trace.TraceWarning("시장 국면 보관 자료 조회 실패 {0}",ex.GetType().Name);
        }
        return original;
    }
}
