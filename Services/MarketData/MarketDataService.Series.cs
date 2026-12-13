namespace DumbTrader.Services;

internal sealed partial class MarketDataService
{
    internal static SeriesKey MetricKey(string environment, SeriesQuery q)
    {
        var market = q.Metric is "시장 지수" or "시장 상승 비율" or "외국인" or "기관" or "개인" or "차익" or "비차익";
        var target = market ? "Market/" + q.Item.Exchange : q.Item.Id;
        if (q.Metric == "업종 대비 강도") target += "/" + (q.Sector ?? "primary");
        return new(environment,target,q.Metric,q.Minutes);
    }

    internal async Task<MonitoringVolume[]> ReadProfileAsync(SupervisorInstrument item,int minutes,
        MarketReadContext ctx,CancellationToken token)
    {
        var key = new SeriesKey(EnvironmentId,item.Id,"가격대별 거래량",minutes);
        var rows = await store.ReadAsync<MonitoringVolume[]>(key,MarketTable.MarketObservations,ctx,1,token)
            .ConfigureAwait(false);
        return key.Environment == EnvironmentId && rows.Length > 0 ? rows[0].Value : [];
    }

    public async Task<MarketDataResult<MarketPoint>> GetSeriesAsync(SeriesQuery q, MarketReadContext ctx, CancellationToken token)
    {
        ctx.Check();
        if (q.Metric is "가격대별 거래량" or "종목 수급" || !MarketSessionResolver.Valid(q.Item) || q.Count is < 1 or > 10000 ||
            q.Minutes is not (1 or 5 or 10 or 1440))
            return new([],MarketStatus.Unavailable,"DB","InvalidRequest");
        var key = MetricKey(EnvironmentId,q);
        var rows = await store.ReadAsync<MarketPoint>(key, MarketTable.MarketObservations,ctx,q.Count,token)
            .ConfigureAwait(false);
        if (key.Environment != EnvironmentId) throw new OperationCanceledException(token);
        var points = rows.Select(r => r.Value with { Revision = r.Revision }).ToArray();
        return new(points, points.Length == 0 ? MarketStatus.Empty :
            points.Length < q.Count ? MarketStatus.Partial : MarketStatus.Complete, "DB",
            points.Length == 0 ? "NotCollected" : points.Length < q.Count ? "InsufficientSamples" : null,
            Freshness:MarketFreshness.Historical) { LastEventUtc = points.LastOrDefault()?.AtUtc };
    }

    public async Task<MarketDataResult<MonitoringDepth>> GetOrderBookAsync(SupervisorInstrument item,
        MarketReadContext ctx, CancellationToken token)
    {
        ctx.Check();
        if (!MarketSessionResolver.Valid(item)) return new([],MarketStatus.Unavailable,"none","UnverifiedContract");
        if (ctx.AllowsRemote && tape?.Read(item,1).Book is { } live && live.IsFresh(ctx.AsOfUtc))
            return new([live],MarketStatus.Complete,"feed",Freshness:MarketFreshness.Live) { LastEventUtc = live.AtUtc };
        var env = EnvironmentId;
        var rows = await store.ReadAsync<MonitoringDepth>(new(env,item.Id,"depth",0),
            MarketTable.MarketDepthSnapshots,ctx,1,token).ConfigureAwait(false);
        if (env != EnvironmentId) throw new OperationCanceledException(token);
        if (rows.Length == 0) return new([],MarketStatus.Empty,"DB","NotCollected");
        return new([rows[0].Value],MarketStatus.Partial,"DB","HistoricalOnly", Freshness:MarketFreshness.Historical)
            { LastEventUtc = rows[0].Value.AtUtc };
    }

    public async Task<MarketDataResult<MarketPoint>> GetQuotesAsync(SupervisorInstrument item,
        MarketReadContext ctx, CancellationToken token)
    {
        ctx.Check();
        if (!MarketSessionResolver.Valid(item)) return new([],MarketStatus.Unavailable,"none","UnverifiedContract");
        if (ctx.AllowsRemote && tape?.Read(item,1).Latest is { } last &&
            last.AtUtc <= ctx.AsOfUtc && last.ReceivedAtUtc <= ctx.AsOfUtc &&
            last.AtUtc >= ctx.AsOfUtc.AddSeconds(-5) && last.ReceivedAtUtc >= ctx.AsOfUtc.AddSeconds(-5))
            return new([new(last.AtUtc,last.Close,last.ReceivedAtUtc,"feed",item.Currency ?? "")],
                MarketStatus.Complete,"feed",Freshness:MarketFreshness.Live) { LastEventUtc = last.AtUtc };
        var bars = await GetBarsAsync(new(item,1,1),ctx with { Purpose = MarketUse.LocalOnly },token).ConfigureAwait(false);
        return new(bars.Items.Select(b => new MarketPoint(b.ClosedUtc,b.Close,b.ReceivedUtc,b.Source,item.Currency ?? "")).ToArray(),
            bars.Items.Length == 0 ? MarketStatus.Empty : MarketStatus.Partial,bars.Source,"HistoricalOnly",
            Freshness:MarketFreshness.Historical) { LastEventUtc = bars.LastEventUtc };
    }

    internal async Task RecordResearchAsync(SupervisorInstrument item, MonitoringResearchSnapshot r, string? sector,
        Func<bool> current, CancellationToken token)
    {
        if (!CollectionEnabled || Mode(item) == MarketMode.Legacy || r.InstrumentId != item.Id || !current()) return;
        var env = EnvironmentId;
        var minutes = r.IntervalMinutes;
        var samples = new List<StoredSample>();
        void Add(string name, MonitoringPoint[] points, string tr, string unit, bool receiptOnly = false)
        {
            var key = MetricKey(env,new(item,name,minutes, Sector:sector));
            var receipt = r.Sources.LastOrDefault(s => s.TrCode == tr)?.ReceivedAtUtc;
            foreach (var p in points)
            {
                if ((p.ReceivedAtUtc ?? receipt) is not { } at || p.AtUtc > at) continue;
                samples.Add(MarketDataStore.Point(key,new(p.AtUtc,p.Value,at,tr,unit,receiptOnly)));
            }
        }
        if (minutes!=1440) Add("시장 지수",r.Index,"t8409","pt");
        Add("시장 상승 비율",r.Breadth,"t1511","%",true);
        Add("업종 대비 강도",r.RelativeStrength,"t1516","%p",true);
        if (minutes!=1440) Add("프로그램",r.Program,"t1637","raw");
        Add("외국인",r.InvestorForeign,"t1664","raw");
        Add("기관",r.InvestorInstitution,"t1664","raw");
        Add("개인",r.InvestorIndividual,"t1664","raw");
        Add("차익",r.Arbitrage,"t1664","raw");
        Add("비차익",r.NonArbitrage,"t1664","raw");
        Add("순체결 비율 · 조회",r.TradeFlow,"t1302","%");
        Add("체결강도 · 조회",r.TradeStrength,"t1302","%");
        var code = item.Market == "Stock" ? minutes == 1440 ? "t8410" : "t8412" : minutes == 1440 ? "o3108" : "o3103";
        if (Mode(item)==MarketMode.Compare && r.Sources.LastOrDefault(s => s.TrCode == code)?.ReceivedAtUtc is { } received)
        {
            var key = BarsKey(env,new(item,minutes));
            foreach (var b in r.Bars)
                if (MarketSessionResolver.Convert(item,minutes,b,code,received) is { } bar)
                    samples.Add(MarketDataStore.Bar(key,bar));
        }
        TradingSession? trading = null;
        if (r.SessionOpenedUtc is { } start && r.SessionClosedUtc is { } end && end > start &&
            LocalMarketReader.Zone(item) is { } zone && r.Sources.LastOrDefault(s => s.TrCode == "o3105")?.ReceivedAtUtc is { } seen)
            trading = new(env + "/" + item.Id, MarketTime.DateKey(TimeZoneInfo.ConvertTime(end,zone).Date),start,end,"o3105",seen);
        if (samples.Count != 0 || trading != null)
            await SaveAsync(samples,() => current() && env == EnvironmentId,token,trading).ConfigureAwait(false);
    }
}
