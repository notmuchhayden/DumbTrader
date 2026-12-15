using System.Globalization;
using System.Text.Json;

namespace DumbTrader.Services;

// Legacy protocol is kept only for clients explicitly running without the semantic tool set.
internal sealed class MarketResearchTools(BrokerQueryCatalog broker, MarketDataService? service)
{
    internal MarketDataService? Service => service;
    internal Task<BrokerQueryResult> SectorAsync(string instrument,Func<bool> reserve,
        Func<bool> current,CancellationToken token) =>
        ReadAsync("stock.sector",new(instrument,null,null,null),reserve,token,current);
    internal const string Actions = """
        "get_market_bars","get_data_availability","get_market_snapshot","get_market_index","get_sector_strength","get_investor_flow","get_program_trading","get_orderbook","get_trade_flow","get_instrument_info","get_technical_indicators","get_market_correlation"
        """;
    internal const string Guide = """
        시장 자료 도구 v1. 후보의 InstrumentId를 지정해 필요한 자료만 요청한다. 자료가 부족하거나 시각이 불명확하면 판단을 보류한다. 과거 자료는 실시간 진입 자격이 없다.
        get_* 조회는 InstrumentId에 candidates[].id 전체를 그대로 복사한다. get_orderbook은 한 종목씩 조회하고 Ids나 Query에 종목을 넣지 않는다. 후보의 orderBook에서 매수·매도와 수신 경과를 먼저 확인한다. 수신 시각과 거래소 기준 시각을 구분한다. 조회 오류 시 toolResults의 validIds에서 올바른 ID를 골라 다시 요청한다.
        get_market_bars, get_data_availability, get_technical_indicators(종가 평균·등락률), get_market_correlation(Ids에 비교할 후보 하나)은 Category=1/5/10/1d, Query=최근 봉 수(2~120), 또는 StartDate와 EndDate(거래소 현지 yyyy-MM-dd, 최대 31일). 기간과 개수를 섞지 않는다.
        get_market_snapshot은 최근 체결, get_orderbook은 호가, get_instrument_info는 계약 명세 또는 Category=sector/nav/alert(국내). get_investor_flow는 국내 종목 순매수(두 날짜 필요) 또는 Category=외국인/기관/개인(시장 원자료). get_market_index, get_sector_strength, get_program_trading, get_trade_flow는 저장된 1분 관측이다. 단위 미확인 값으로 계산하지 않는다.
        """;
    internal long? Epoch => broker.SessionEpoch;
    internal object Search(string keyword,string market,string? item) => broker.Search(keyword,market,item);
    internal object Describe(string id) => broker.Describe(id);
    internal Task<BrokerQueryResult> ReadAsync(string id, BrokerQueryInput input, Func<bool> reserve,
        CancellationToken token, Func<bool> current, string? version = null) =>
        broker.RunAsync(id,version ?? BrokerQueryCatalog.Version,input,reserve,token,current);

    internal async Task<SupervisorEvidence> ExecuteAsync(string action, string evidenceId, SupervisorInstrument item,
        SupervisorInstrument? peer, string? category, string? query, string? start, string? end, MarketReadContext ctx,
        CancellationToken token)
    {
        if (service == null || !ctx.AllowsRemote || ctx.Reserve == null || ctx.Authorized == null)
            throw new InvalidOperationException("시장 조사 권한 없음");
        ctx.Check();
        token.ThrowIfCancellationRequested();
        using var trace = new MarketRequestTrace(ctx.Purpose);
        var stock = item.Market == "Stock";
        SupervisorEvidence Evidence(object payload, DateTimeOffset? at, MonitoringObservation[]? observations = null,
            DateTimeOffset? received = null)
        {
            ctx.Check();
            var json = JsonSerializer.Serialize(payload,JsonSerializerOptions.Web);
            return new(evidenceId,action + " · " + item.Id,null,at,received ?? ctx.AsOfUtc,json)
                { InstrumentId=item.Id, SupportsEntry=false, Observations=observations ?? [] };
        }
        if (action is "get_market_bars" or "get_data_availability" or "get_technical_indicators" or "get_market_correlation")
        {
            int minutes = category switch { "1d" => 1440, "1" or null => 1, "5" => 5, "10" => 10,
                _ => throw new InvalidOperationException("지원하지 않는 봉 주기") };
            int count = 20;
            MarketRange? range = null;
            if (start != null || end != null)
            {
                if (query != null || !DateOnly.TryParseExact(start,"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var first) ||
                    !DateOnly.TryParseExact(end,"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var last) ||
                    last.DayNumber-first.DayNumber > 30 || MarketSessionResolver.Dates(item,first,last) is not { } dates ||
                    dates.FromUtc > ctx.AsOfUtc) throw new InvalidOperationException("거래소 기준 조회 기간 오류");
                range = dates;
                count = 45000;
            }
            else if (query != null && (!int.TryParse(query,out count) || count is < 2 or > 120))
                throw new InvalidOperationException("봉 개수는 2~120");
            BarQuery barQuery = range==null && minutes==1440
                ? new(item,minutes,count,LastSessions:count) : new(item,minutes,count,range);
            if (action == "get_data_availability")
                return Evidence(await service.GetAvailabilityAsync(barQuery,ctx,token),null);
            var result = await service.GetBarsAsync(barQuery,ctx,token).ConfigureAwait(false);
            var rows = result.Items;
            var sample = rows.TakeLast(12).ToArray();
            var obs = new List<MonitoringObservation>();
            foreach (var b in sample.Where(b=>b.ReceivedUtc.HasValue && !b.DateOnly))
            {
                void Field(string name, decimal value,string unit) => obs.Add(new("",b.Source,"Bar",name,unit,
                    value,b.ClosedUtc,b.ReceivedUtc!.Value,minutes,$"과거 봉 · 버전 {b.Revision}"));
                var unit = stock ? "원" : item.Currency ?? "호가 단위";
                Field("open",b.Open,unit); Field("high",b.High,unit); Field("low",b.Low,unit);
                Field("close",b.Close,unit); Field("volume",b.Volume,stock ? "주" : "계약");
            }
            object? calculation = null;
            if (action == "get_market_correlation")
            {
                if (peer == null || peer.Id == item.Id) throw new InvalidOperationException("비교 대상 필요");
                var other = await service.GetBarsAsync(barQuery with { Item=peer },ctx,token).ConfigureAwait(false);
                calculation = new { peer=peer.Id, status=other.Status.ToString(), other.Reason,
                    correlation = result.Status==MarketStatus.Complete && other.Status==MarketStatus.Complete
                        ? MarketIndicatorService.Correlation(rows,other.Items) : null };
            }
            if (action == "get_technical_indicators" && result.Status == MarketStatus.Complete && rows.Length >= 2)
                calculation = new { mean=rows.Average(b=>b.Close), changePercent=rows[0].Close == 0 ?
                    (decimal?)null : 100 * (rows[^1].Close/rows[0].Close - 1), version=1 };
            return Evidence(new { status=result.Status.ToString(), result.Reason,result.Source,result.Persisted,
                freshness=result.Freshness.ToString(), minutes,count=rows.Length,first=rows.FirstOrDefault()?.ClosedUtc,
                last=result.LastEventUtc, gaps=result.MissingRanges?.Take(5), sample, calculation },
                result.LastEventUtc,obs.ToArray(),rows.Max(b=>b.ReceivedUtc));
        }
        if (action == "get_market_snapshot")
        {
            var snapshot = await service.GetQuotesAsync(item,ctx,token);
            return Evidence(new { snapshot.Items,snapshot.Reason,freshness=snapshot.Freshness.ToString() },snapshot.LastEventUtc);
        }
        var metric = action switch
        {
            "get_market_index" when stock => "시장 지수",
            "get_sector_strength" when stock => "업종 대비 강도",
            "get_investor_flow" when stock && category is "기관" or "외국인" or "개인" => category,
            "get_program_trading" when stock => "프로그램",
            "get_trade_flow" => stock ? "순체결 비율 · 조회" : "CVD",
            _ => null
        };
        if (metric != null)
        {
            var series = await service.GetSeriesAsync(new(item,metric,1,20),ctx,token);
            var valid = series.Items.Where(x=>x.Unit!="raw").ToArray();
            return Evidence(new { metric, status=series.Status.ToString(),series.Reason,items=valid,
                unverifiedUnits=valid.Length!=series.Items.Length },valid.LastOrDefault()?.AtUtc,
                valid.Where(x=>x.ReceivedUtc!=null).Select(x=>new MonitoringObservation("",x.Source,metric,metric,
                    x.Unit,x.Value,x.ReceiptOnly ? null : x.AtUtc,x.ReceivedUtc!.Value,1,"저장 자료")).ToArray(),valid.LastOrDefault()?.ReceivedUtc);
        }
        if (action=="get_investor_flow" && stock && category==null)
        {
            var history=await service.GetInvestorDaysAsync(item,start,end,ctx,token).ConfigureAwait(false);
            var sample=history.Items.TakeLast(20).ToArray();
            return Evidence(new { status=history.Status.ToString(), history.Reason,history.Source,history.Persisted,
                scope="종목",unit="주",count=history.Items.Length,items=sample },null,
                sample.SelectMany(day=>new[]
                {
                    new MonitoringObservation("","t1702","수급","foreignNet","주",day.ForeignNet,null,
                        day.ReceivedAtUtc,1440,"거래일 기준"){TradingDay=day.TradingDay},
                    new MonitoringObservation("","t1702","수급","institutionNet","주",day.InstitutionNet,null,
                        day.ReceivedAtUtc,1440,"거래일 기준"){TradingDay=day.TradingDay}
                }).ToArray(),sample.LastOrDefault()?.ReceivedAtUtc);
        }
        if (action=="get_orderbook")
        {
            var book = await service.GetOrderBookAsync(item,ctx,token);
            if (book.Freshness==MarketFreshness.Live || !service.BackfillEnabled ||
                await service.IsClosedAsync(item,ctx.AsOfUtc,token).ConfigureAwait(false))
            {
                var depth = book.Items.LastOrDefault();
                return Evidence(new { book.Items,book.Status,book.Source,book.Reason,freshness=book.Freshness.ToString() },
                    book.LastEventUtc,received:depth?.ReceivedAtUtc) with
                {
                    Book = new(depth?.BidPrices.FirstOrDefault(), depth?.AskPrices.FirstOrDefault(),
                        depth?.AtUtc, depth?.ReceivedAtUtc, book.Source, $"{book.Status} · {book.Freshness} {book.Reason}")
                        { Historical = book.Freshness != MarketFreshness.Live }
                };
            }
        }
        var id = action switch
        {
            "get_instrument_info" when !stock => "future.contract_info",
            "get_instrument_info" when category=="nav" && item.IsEtf => "stock.etf_nav",
            "get_instrument_info" when category=="alert" => "stock.market_alert",
            "get_instrument_info" when category is null or "sector" => "stock.sector",
            "get_orderbook" => stock ? "stock.order_book" : "future.order_book",
            _ => null
        };
        if (id==null || !service.BackfillEnabled)
            return Evidence(new { status="Unavailable",reason=id==null ? "UnsupportedMetric" : "LocalOnly" },null);
        var input = new BrokerQueryInput(item.Id,start,end,id=="stock.market_alert" ? query : null);
        var data = await ReadAsync(id,input,ctx.Reserve,token,ctx.Authorized).ConfigureAwait(false);
        var queryEvidence = Evidence(new { data.Status,data.MissingReason,data.AsOfUtc,data.ReceivedAtUtc,data.Source,
            data.HasMore, rows=data.Rows.Take(12) },data.AsOfUtc,MonitoringDecisionObservations.Query(data,item,category),data.ReceivedAtUtc);
        if (action != "get_orderbook") return queryEvidence;
        return queryEvidence with { Book = SupervisorBook.FromQuery(data) };
    }
}

internal static class MarketIndicatorService
{
    internal static double? Correlation(MarketBar[] a, MarketBar[] b)
    {
        var common = a.Join(b,x=>x.ClosedUtc,x=>x.ClosedUtc,(l,r)=>(l.Close, Other:r.Close)).ToArray();
        var pairs = common.Zip(common.Skip(1)).Where(x=>x.First.Close>0 && x.First.Other>0)
            .Select(x=>(X:(double)(x.Second.Close / x.First.Close - 1),Y:(double)(x.Second.Other / x.First.Other - 1))).ToArray();
        if (pairs.Length < 3) return null;
        double mx=pairs.Average(x=>x.X), my=pairs.Average(x=>x.Y);
        var denom = Math.Sqrt(pairs.Sum(x=>Math.Pow(x.X-mx,2))*pairs.Sum(x=>Math.Pow(x.Y-my,2)));
        return denom == 0 ? null : pairs.Sum(x=>(x.X-mx)*(x.Y-my))/denom;
    }
}
