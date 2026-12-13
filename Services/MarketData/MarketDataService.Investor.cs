using System.Globalization;

namespace DumbTrader.Services;

// Dated instrument flow and undated market totals are different series.
internal sealed record InvestorDay(string TradingDay,decimal ForeignNet,decimal InstitutionNet,
    decimal Close,DateTimeOffset ReceivedAtUtc);

internal sealed partial class MarketDataService
{
    public async Task<MarketDataResult<InvestorDay>> GetInvestorDaysAsync(SupervisorInstrument item,
        string? start,string? end,MarketReadContext ctx,CancellationToken token)
    {
        ctx.Check();
        if (!MarketSessionResolver.Valid(item) || item.Market!="Stock" ||
            !DateOnly.TryParseExact(start,"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var from) ||
            !DateOnly.TryParseExact(end,"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var to) ||
            to<from || to.DayNumber-from.DayNumber>365 || to>MarketTime.KoreaDay(ctx.AsOfUtc))
            return new([],MarketStatus.Unavailable,"none","InvalidRequest");
        var epoch=Epoch;
        var key=new SeriesKey(EnvironmentId,item.Id,"종목 수급",1440,"shares/krx/v1");
        var range=new MarketRange(MarketTime.KoreaStart(from),MarketTime.KoreaStart(to.AddDays(1)));
        var stored=await store.ReadAsync<InvestorDay>(key,MarketTable.MarketObservations,ctx,366,token,range)
            .ConfigureAwait(false);
        var days=stored.ToDictionary(x=>x.Value.TradingDay,x=>x.Value);
        string Date(DateOnly d)=>d.ToString("yyyyMMdd",CultureInfo.InvariantCulture);
        var sessions=await SessionsAsync(item,ctx.KnownAtUtc ?? clock.GetUtcNow(),token).ConfigureAwait(false);
        DateTimeOffset? Close(DateOnly day)
        {
            var known=sessions.Where(s=>s.TradingDay==Date(day)).ToArray();
            if (known.Length==0) return day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ?
                null : MarketTime.KoreaStart(day).AddHours(15.5);
            return known.Where(s=>s.StartUtc<s.EndUtc).MaxBy(s=>s.EndUtc)?.EndUtc;
        }
        var expected=Enumerable.Range(0,to.DayNumber-from.DayNumber+1).Select(n=>from.AddDays(n))
            .Where(day=>Close(day)<=ctx.AsOfUtc).ToArray();
        var earliest=MarketTime.KoreaDay(clock.GetUtcNow()).AddDays(-31);
        var missing=expected.Where(day=>!days.ContainsKey(Date(day)) && day>=earliest).ToArray();
        var reason=(string?)null;
        var persisted=true;
        var source="DB";
        bool Current()=>Epoch==epoch && EnvironmentId==key.Environment &&
            !ctx.Lifetime.IsCancellationRequested && (ctx.Authorized?.Invoke() ?? true);
        if (missing.Length>0 && ctx.AllowsRemote && BackfillEnabled && Mode(item,"AI")==MarketMode.Enabled &&
            catalog!=null && epoch!=null && ctx.Reserve!=null)
        {
            try
            {
                using var trace=new MarketRequestTrace(ctx.Purpose);
                var input=new BrokerQueryInput(item.Id,missing[0].ToString("yyyy-MM-dd",CultureInfo.InvariantCulture),
                    missing[^1].ToString("yyyy-MM-dd",CultureInfo.InvariantCulture),null);
                var response=await catalog.RunAsync("stock.investor_flow",BrokerQueryCatalog.Version,input,ctx.Reserve,
                    token,Current).ConfigureAwait(false);
                List<StoredSample> rows=[];
                if (response.Status is "ok" or "partial" && response.ReceivedAtUtc is { } received)
                {
                    foreach (var row in response.Rows)
                    {
                        if (row.GetValueOrDefault("tradeDate") is not string date ||
                            !DateOnly.TryParseExact(date,"yyyyMMdd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var day) ||
                            !missing.Contains(day) || row.GetValueOrDefault("foreignNet") is not decimal foreign ||
                            row.GetValueOrDefault("institutionNet") is not decimal institution ||
                            row.GetValueOrDefault("close") is not decimal close || close<=0) continue;
                        if (Close(day) is not { } boundary || boundary>received) continue;
                        var value = new InvestorDay(date,foreign,institution,close,received);
                        var json=System.Text.Json.JsonSerializer.Serialize(value);
                        rows.Add(new(key,MarketTable.MarketObservations,boundary.UtcTicks,boundary.UtcTicks,
                            received.UtcTicks,json,"t1702",FormattableString.Invariant($"{date}/{foreign}/{institution}/{close}")));
                        days[date]=value;
                    }
                }
                if (rows.Count!=0)
                {
                    source=stored.Length==0 ? "Xing" : "Mixed";
                    persisted=await SaveAsync(rows,Current,token).ConfigureAwait(false);
                }
                if (response.Status!="ok") reason=response.MissingReason ?? "PartialPage";
            }
            catch (XingQueryException ex) { reason=ex.Code; }
        }
        if (!Current()) throw new OperationCanceledException(token);
        var absent=expected.Where(day=>!days.ContainsKey(Date(day))).ToArray();
        return new(days.Values.OrderBy(v=>v.TradingDay,StringComparer.Ordinal).ToArray(),
            days.Count==0 ? MarketStatus.Empty : absent.Length==0 && reason==null ? MarketStatus.Complete : MarketStatus.Partial,
            source,reason ?? (absent.Length>0 ? "UnknownTradingDayOrMissing" : null),
            absent.Select(day=>new MarketRange(MarketTime.KoreaStart(day),MarketTime.KoreaStart(day.AddDays(1)))).ToArray(),
            MarketFreshness.Historical,persisted) { RequestedRange=range };
    }
}
