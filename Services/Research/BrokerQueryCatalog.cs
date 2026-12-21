using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace DumbTrader.Services;

internal sealed record BrokerQueryColumn(string Field, string Name, string Unit, bool Number = false);
internal sealed record BrokerQueryBinding(string Field, string Source, string? Value = null);

internal sealed record BrokerQueryDefinition(string Id, string Code, string Title, string SearchTerms, string Input,
    string Output, BrokerQueryColumn[] Columns, string[] Parameters, BrokerQueryBinding[] Bindings, string Constraints,
    string? SymbolField = null, string? ContinuationBlock = null, string Market = "Stock", int FreshSeconds = 15,
    string? SymbolHeader = null, bool Compressed = false, bool ContractDetails = false);

internal sealed record BrokerQueryResult(string Status, string QueryId, string TrCode, string InstrumentId,
    string CatalogVersion, DateTimeOffset? AsOfUtc, DateTimeOffset? ReceivedAtUtc,
    IReadOnlyList<Dictionary<string, object?>> Rows, bool HasMore, string? EvidenceId = null,
    string Source = "xing", double? DataAgeSeconds = null, string? MissingReason = null, double? ReceivedAgeSeconds = null)
{
    internal (string Start,string End)? StockHours { get; init; }
    internal bool MoreHistoryOnly { get; init; }
    internal string? TimeoutDetail { get; init; }
}

internal sealed record BrokerQueryInput(string InstrumentId, string? StartDate, string? EndDate, string? Category);

internal sealed partial class BrokerQueryCatalog(XingQueryExecutor executor, TimeProvider clock)
{
    // The output projection is explicit. Resource discovery alone cannot authorize a broker operation.
    private static readonly BrokerQueryDefinition[] Definitions =
    [
        new("stock.sector","t3320","기업 업종 분류","업종 동종 종목 업종명 sector industry","t3320InBlock","t3320OutBlock",
            [new("upgubunnm","sector","name")],["instrumentId"],[new("gicode","prefixedSymbol")],
            "기업 기본정보 조회 시점의 업종 대분류",SymbolField:"gicode",SymbolHeader:"t3320OutBlock1",FreshSeconds:3600),
        new("stock.investor_flow", "t1702", "종목별 외국인·기관 순매수", "수급 투자자 순매수 외국인 외인 기관 investor flow",
            "t1702InBlock", "t1702OutBlock1",
            [new("date", "tradeDate", "YYYYMMDD"), new("tjj0016", "foreignNet", "주", true),
             new("tjj0018", "institutionNet", "주", true), new("close", "close", "KRW", true)],
            ["instrumentId", "startDate", "endDate"],
            [new("shcode", "symbol"), new("fromdt", "startDate"), new("todt", "endDate"),
             new("volvalgb", "constant", "1"), new("msmdgb", "constant", "0"), new("gubun", "constant", "0"), new("exchgubun", "constant", "K")],
            "한국 날짜 YYYY-MM-DD, 최근 31일 이내 구간, KRX 일별 순매수 수량", FreshSeconds: 120),
        new("stock.etf_nav", "t1901", "ETF 현재가와 NAV", "ETF NAV 괴리 순자산 price",
            "t1901InBlock", "t1901OutBlock",
            [new("shcode", "symbol", "code"), new("hname", "name", "text"), new("price", "price", "KRW", true),
             new("nav", "nav", "KRW", true), new("navdiff", "navChangePercent", "%", true)], ["instrumentId"],
            [new("shcode", "symbol"), new("exchgubun", "constant", "K")], "후보에 포함된 국내 ETF의 표준 종목 ID, KRX 현재값",
            SymbolField: "shcode"),
        new("stock.market_alert", "t1405", "투자경고·매매정지·정리매매 목록에서 종목 확인", "투자경고 매매정지 정리매매 경고 halt alert",
            "t1405InBlock", "t1405OutBlock1",
            [new("shcode", "symbol", "code"), new("hname", "name", "text"),
             new("date", "designationDate", "YYYYMMDD"), new("edate", "releaseDate", "YYYYMMDD")],
            ["instrumentId", "category"], [new("gubun", "exchangeGroup"), new("jongchk", "category")],
            "category는 warning(투자경고), halt(매매정지), liquidation(정리매매) 중 하나. 일부 페이지만 확인했으면 목록 부재를 확정할 수 없음",
            SymbolField: "shcode", ContinuationBlock: "t1405OutBlock", FreshSeconds: 30),
        new("stock.order_book", "t1101", "국내주식 현재가와 최우선 호가", "현재가 호가 매도호가 매수호가 스프레드 quote order book",
            "t1101InBlock", "t1101OutBlock",
            [new("shcode", "symbol", "code"), new("price", "price", "KRW", true), new("offerho1", "bestAsk", "KRW", true),
             new("bidho1", "bestBid", "KRW", true), new("hotime", "quoteTimeKorea", "broker time")],
            ["instrumentId"], [new("shcode", "symbol")], "국내주식 단일 종목의 최우선 호가", SymbolField: "shcode", FreshSeconds: 5),
        new("stock.daily_bars", "t8410", "국내주식 수정주가 일봉", "일봉 가격 거래량 추세 과거 가격 historical daily bars",
            "t8410InBlock", "t8410OutBlock1",
            [new("date", "tradeDate", "YYYYMMDD"), new("open", "open", "KRW", true), new("high", "high", "KRW", true),
             new("low", "low", "KRW", true), new("close", "close", "KRW", true), new("jdiff_vol", "volume", "주", true)],
            ["instrumentId", "startDate", "endDate"],
            [new("shcode", "symbol"), new("gubun", "constant", "2"), new("qrycnt", "constant", "32"),
             new("sdate", "startDate"), new("edate", "endDate"), new("cts_date", "constant", ""),
             new("comp_yn", "constant", "Y"), new("sujung", "constant", "Y")],
            "한국 날짜 YYYY-MM-DD, 최근 31일 이내 구간. 당일 행은 장중 미확정 값일 수 있음",
            SymbolField: "shcode", FreshSeconds: 60, SymbolHeader: "t8410OutBlock", Compressed: true),
        new("future.order_book", "o3106", "해외선물 최우선 호가·잔량", "해외선물 호가 스프레드 잔량 futures spread order book",
            "o3106InBlock", "o3106OutBlock", [new("symbol", "symbol", "code"), new("price", "price", "quote units", true),
             new("offerho1", "bestAsk", "quote units", true), new("bidho1", "bestBid", "quote units", true),
             new("offerrem1", "askSize", "contracts", true), new("bidrem1", "bidSize", "contracts", true),
             new("hotime", "quoteTime", "broker HHmmss")], ["instrumentId"], [new("symbol","symbol")],
            "마스터에서 거래소와 계약월을 확인한 표준 계약 ID. 호가 수신 시각은 hotime 원문과 구분.",
            SymbolField: "symbol", Market: "OFuture", FreshSeconds: 5),
        new("future.contract_info", "o3105", "해외선물 계약 명세와 최근 체결", "선물 계약월 만기 호가단위 통화 recent futures contract",
            "o3105InBlock", "o3105OutBlock",
            [new("Symbol", "symbol", "code"), new("ExchCd", "exchange", "exchange code"), new("CrncyCd", "currency", "ISO currency"),
             new("MtrtDt", "lastTradableDate", "YYYYMMDD"), new("UntPrc", "tickSize", "quote units", true),
             new("TrdP", "lastTradePrice", "currency", true), new("KorDate", "tradeDateKorea", "YYYYMMDD"),
             new("RcvTm", "tradeTimeKorea", "HHmmss"), new("LstngYr", "contractYear", "year", true),
             new("LstngM", "contractMonth", "month", true), new("BscGdsCd", "baseProduct", "code"),
             new("MnChgAmt", "tickValue", "currency", true), new("FnlDlDt", "lastTradingDate", "YYYYMMDD"),
             new("ApplDate", "appliedDate", "YYYYMMDD"), new("OpngMgn", "openingMargin", "currency", true),
             new("MntncMgn", "maintenanceMargin", "currency", true),
             new("OvsStrDay", "sessionStartDate", "YYYYMMDD"), new("OvsStrTm", "sessionStartTime", "HHmmss"),
             new("OvsEndDay", "sessionEndDate", "YYYYMMDD"), new("OvsEndTm", "sessionEndTime", "HHmmss"),
             new("OvsDate", "tradeDateLocal", "YYYYMMDD"), new("TrdTm", "tradeTimeLocal", "HHmmss")],
            ["instrumentId"], [new("symbol", "symbol")],
            "해외선물 표준 계약 ID로 조회. 통화는 currency 필드를 사용", SymbolField: "Symbol", Market: "OFuture", FreshSeconds: 10,
            ContractDetails: true),
        new("stock.minute_bars", "t8412", "국내주식 장중 분봉", "분봉 장중 단기 추세 돌파 변동성 minute bars intraday",
            "t8412InBlock", "t8412OutBlock1",
            [new("date", "tradeDate", "YYYYMMDD"), new("time", "tradeTime", "HHmmss"),
             new("open", "open", "KRW", true), new("high", "high", "KRW", true),
             new("low", "low", "KRW", true), new("close", "close", "KRW", true),
             new("jdiff_vol", "volume", "주", true)],
            ["instrumentId"],
            [new("shcode", "symbol"), new("ncnt", "minuteInterval"), new("qrycnt", "constant", "40"),
             new("nday", "constant", "0"), new("sdate", "constant", ""), new("stime", "constant", ""),
             new("edate", "constant", "99999999"), new("etime", "constant", ""),
             new("cts_date", "constant", ""), new("cts_time", "constant", ""),
             new("comp_yn", "constant", "N"), new("krx_mmk_gubun", "constant", "K")],
            "국내주식 최근 40개 분봉. 선택적으로 category에 1, 5, 10(기본 5분)을 지정 가능",
            SymbolField: "shcode", FreshSeconds: 20, SymbolHeader: "t8412OutBlock"),
        new("future.minute_bars", "o3103", "해외선물 장중 분봉", "해외선물 분봉 장중 추세 돌파 변동성 futures minute bars intraday",
            "o3103InBlock", "o3103OutBlock1",
            [new("date", "tradeDate", "YYYYMMDD"), new("time", "tradeTime", "HHmmss"),
             new("open", "open", "currency", true), new("high", "high", "currency", true),
             new("low", "low", "currency", true), new("close", "close", "currency", true),
             new("volume", "volume", "contracts", true)],
            ["instrumentId"],
            [new("shcode", "symbol"), new("ncnt", "minuteInterval"), new("readcnt", "constant", "40"),
             new("cts_date", "constant", ""), new("cts_time", "constant", "")],
            "해외선물 최근 40개 분봉(현지 거래소 시각). 선택적으로 category에 1, 5, 10(기본 5분)을 지정 가능",
            SymbolField: "shcode", Market: "OFuture", FreshSeconds: 20, SymbolHeader: "o3103OutBlock")
    ];

    internal static string Version
    {
        get
        {
            var installed = Definitions.Where(IsInstalled)
                .Select(definition => new { definition, XingTrResource.Load(definition.Code).ContentHash });
            var digest = SHA256.HashData(Encoding.UTF8.GetBytes(ResearchJson.Write(installed)));
            return Convert.ToHexString(digest)[..12];
        }
    }

    internal long? SessionEpoch => executor.SessionEpoch;

    internal object Search(string keyword, string? market = null, string? instrumentId = null)
    {
        if (market is not (null or "Stock" or "OFuture")) throw Invalid("지원하는 시장은 Stock 또는 OFuture입니다.");
        if (instrumentId is not null)
        {
            var targetMarket = instrumentId.Split('/')[0];
            ParseInstrument(instrumentId, targetMarket);
            if (market is not null && market != targetMarket) throw Invalid("종목 ID가 지정한 시장과 일치하지 않습니다.");
            market = targetMarket;
        }
        return Definitions.Where(item => (market is null || item.Market == market) && IsInstalled(item))
        .Select(item => new { Item = item, Score = Score(item, keyword) })
        .Where(row => row.Score > 0).OrderByDescending(row => row.Score).Take(5)
        .Select(row => new { queryId = row.Item.Id, trCode = row.Item.Code, row.Item.Title, row.Item.Market, available = executor.HasSession,
            unavailableReason = executor.HasSession ? null : "broker_offline" }).ToArray();
    }

    private static int Score(BrokerQueryDefinition definition, string keyword)
    {
        var terms = keyword.Split([' ', '/', ',', '·'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (terms.Length == 0) return 1;
        return terms.Sum(term => definition.Code.Equals(term, StringComparison.OrdinalIgnoreCase) ? 10 :
            definition.SearchTerms.Contains(term, StringComparison.OrdinalIgnoreCase) ? 2 :
            definition.Title.Contains(term, StringComparison.OrdinalIgnoreCase) ? 1 : 0);
    }

    internal object Describe(string id)
    {
        var definition = Find(id);
        return new
        {
            queryId = definition.Id, catalogVersion = Version, trCode = definition.Code, definition.Title,
            market = definition.Market, definition.Parameters, output = definition.Columns, definition.Constraints, available = executor.HasSession,
            arguments = definition.Parameters.ToDictionary(name => name, name => name switch
            {
                "category" => new { type = "string", required = true, allowedValues = new[] { "warning", "halt", "liquidation" } },
                _ => new { type = "string", required = true, allowedValues = Array.Empty<string>() }
            }),
            unavailableReason = executor.HasSession ? null : "broker_offline", cacheSeconds = definition.FreshSeconds,
            brokerContinuation = definition.ContinuationBlock is not null,
            timing = "AsOfUtc는 브로커 데이터 기준 시각이며 ReceivedAtUtc는 앱의 수신 시각입니다. 기준 시각을 확인할 수 없으면 null입니다."
        };
    }

    internal Task<BrokerQueryResult> RunAsync(string id, string version, BrokerQueryInput input,
        Func<bool> reservePage, CancellationToken token, Func<bool>? canSend = null,
        Func<BrokerQueryResult, long, CancellationToken, Task<bool>>? beforeNextPage = null, bool cacheOnly = false,
        bool preloadFive = false)
    {
        if (version != Version) throw new XingQueryException("catalog_changed", "조회 정의 버전이 변경되었습니다.");
        if (executor.SessionEpoch is not { } epoch) throw new XingQueryException("broker_offline", "Xing에 로그인한 뒤 조회하세요.");
        var definition = Find(id);
        var (symbol, exchange) = ParseInstrument(input.InstrumentId, definition.Market);
        var fields = InputFields(definition, input, symbol, exchange);
        var contractMonth = definition.Market == "OFuture" ? input.InstrumentId.Split('@').ElementAtOrDefault(1) : null;
        var normalized = input with { InstrumentId = $"{definition.Market}/{exchange}/{symbol}" +
            (contractMonth is null ? "" : "@" + contractMonth) };
        if (definition.Code is "t8412" or "o3103")
        {
            // Equivalent interval aliases must join the same pending request.
            normalized = normalized with { Category = fields.Single(f => f.Field == "ncnt").Value };
            if (preloadFive && normalized.Category == "1")
            {
                // 21 complete 5m bars, up to four trailing minutes and one forming minute.
                var countField = definition.Code == "t8412" ? "qrycnt" : "readcnt";
                fields[Array.FindIndex(fields, f => f.Field == countField)] = (countField, "110");
            }
        }
        if (!cacheOnly && definition.ContinuationBlock is not null && beforeNextPage is not null)
            return FetchAsync(definition, version, input, symbol, exchange, fields, reservePage,
                () => executor.SessionEpoch == epoch && (canSend?.Invoke() ?? true), token,
                (result, deadline) => beforeNextPage(result, epoch, deadline));
        return ReadCachedAsync(new(epoch, id, version, normalized, preloadFive), definition.FreshSeconds, reservePage, canSend, token,
            (reserve, authorize, lifetime) => FetchAsync(definition, version, normalized, symbol, exchange, fields, reserve, authorize, lifetime), cacheOnly);
    }

    private async Task<BrokerQueryResult> FetchAsync(BrokerQueryDefinition definition, string version, BrokerQueryInput input,
        string symbol, string exchange, (string Field, string Value)[] fields, Func<bool> reservePage, Func<bool> canSend,
        CancellationToken token, Func<BrokerQueryResult, CancellationToken, Task<bool>>? beforeNextPage = null)
    {
        var projection = new Dictionary<string, string[]> { [definition.Output] = definition.Columns.Select(col => col.Field).ToArray() };
        if (definition.ContinuationBlock is { } header) projection.Add(header, ["cts_shcode"]);
        if (definition.SymbolHeader is { } symbolHeader) projection.Add(symbolHeader, [definition.SymbolField!]);

        (string Start,string End)? stockHours = null;
        if (definition.Code == "t8412") projection["t8412OutBlock"] = ["shcode","s_time","e_time"];
        var rows = new List<Dictionary<string, object?>>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var contractMonth = definition.ContractDetails ? input.InstrumentId.Split('@').ElementAtOrDefault(1) : null;
        string continuation = "";
        bool partial = false, moreHistory = false;
        int pageCount = 0;
        DateTimeOffset? received = null;
        DateTimeOffset? asOf = null;
        string? interruption = null;
        BrokerQueryResult Result() => Stamp(new(partial ? "partial" : rows.Count == 0 ? "no_data" : "ok",
            definition.Id, definition.Code, input.InstrumentId, version, asOf, received, rows.ToArray(), partial,
            MissingReason: partial ? interruption ?? "broker_page_or_row_limit" : rows.Count == 0 ? "no_matching_rows" : null)
            { StockHours = stockHours, MoreHistoryOnly = moreHistory && interruption == null });
        try
        {
            await executor.ReadAsync(definition.Code, (query, _) =>
                {
                    if (!canSend()) throw new XingQueryException("not_entitled", "증권사 조회 권한 또는 사용 설정이 변경되었습니다.");
                    XingTrInput.Set(query, definition.Input, fields);
                    if (definition.ContinuationBlock is not null)
                        query.SetFieldData(definition.Input, "cts_shcode", 0, continuation);
                    if (!reservePage()) throw new XingQueryException("budget_exhausted", "이 작업의 증권사 조회 예산을 사용했습니다.");
                }, query => new XingTrResponse(definition.Code, query, definition.Compressed ? definition.Output : null,
                    fields: projection, maxRows: 256, clock: clock), response =>
                {
                    pageCount++;
                    received = response.ReceivedAtUtc;
                    bool MatchesSymbol(string echoed)
                    {
                        var value=echoed.Trim();
                        return value.Equals(symbol,StringComparison.OrdinalIgnoreCase) ||
                            definition.Id=="stock.sector" && value.Equals("A"+symbol,StringComparison.OrdinalIgnoreCase);
                    }
                    if (definition.SymbolHeader is { } identityBlock &&
                        response.GetBlockCount(definition.Output) != 0 &&
                        !MatchesSymbol(response.GetFieldData(identityBlock, definition.SymbolField!, 0)))
                        throw new XingQueryException("response_error", "응답의 종목이 요청과 일치하지 않습니다.");
                    if (definition.Code == "t8412" && response.GetBlockCount(definition.Output) > 0)
                        stockHours = (response.GetFieldData("t8412OutBlock","s_time",0).Trim(),
                            response.GetFieldData("t8412OutBlock","e_time",0).Trim());
                    for (var row = 0; row < response.GetBlockCount(definition.Output); row++)
                    {
                        string Read(string field) => response.GetFieldData(definition.Output, field, row).Trim();
                        if (definition.SymbolHeader is null && definition.SymbolField is { } symbolField &&
                            !Read(symbolField).Equals(symbol, StringComparison.OrdinalIgnoreCase))
                        {
                            if (definition.ContinuationBlock is null && Read(symbolField).Length > 0)
                                throw new XingQueryException("response_error", "응답의 종목이 요청과 일치하지 않습니다.");
                            continue;
                        }
                        if (definition.ContractDetails && exchange != "UNKNOWN" &&
                            !Read("ExchCd").Equals(exchange, StringComparison.OrdinalIgnoreCase))
                            throw Invalid("응답의 거래소가 요청 계약 ID와 일치하지 않습니다.");
                        if (contractMonth is { } month &&
                            !string.Equals(MarketReadService.FormatContractMonth(Read("LstngYr"), Read("LstngM")), month, StringComparison.Ordinal))
                            throw Invalid("응답의 계약월이 요청 계약 ID와 일치하지 않습니다.");
                        var rowData = new Dictionary<string, object?>(StringComparer.Ordinal);
                        foreach (var column in definition.Columns)
                        {
                            var raw = Read(column.Field);
                            if (definition.ContractDetails && column.Field == "LstngM" &&
                                MarketReadService.TryParseContractMonthNumber(raw, out var monthNumber))
                                raw = monthNumber.ToString(CultureInfo.InvariantCulture);
                            rowData.Add(column.Name, raw.Length == 0 ? null : column.Number
                                ? decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var number) ? number : null
                                : raw[..Math.Min(raw.Length, 100)]);
                        }
                        if (rowData.Values.Any(value => value is not null)) rows.Add(rowData);
                        if (definition.ContractDetails && MarketTime.TryTime(Read("KorDate"), Read("RcvTm"), out var time)
                            && MarketTime.TryUtc(time, MarketTime.Seoul, out var utc) && utc <= received)
                            asOf = utc;
                    }
                    moreHistory = response.IsNext && !response.Truncated && definition.Code is "t8412" or "o3103";
                    partial = response.Truncated || response.IsNext;
                    if (definition.ContinuationBlock is null || pageCount >= 2 || !response.IsNext || rows.Count != 0 || response.Truncated
                        || response.GetBlockCount(definition.Output) == 0) return false;
                    continuation = response.GetFieldData(definition.ContinuationBlock, "cts_shcode", 0).Trim();
                    return continuation.Length == 6 && continuation.All(char.IsAsciiLetterOrDigit) && keys.Add(continuation);
                }, token, definition.Id is "stock.order_book" or "future.order_book" && MarketRequestTrace.Current?.Purpose is MarketUse.LiveAnalysis or MarketUse.Research
                    ? XingRequestPriority.AnalysisQuote : XingRequestPriority.Research, paged: definition.ContinuationBlock is not null,
                lifetime: TimeSpan.FromSeconds(25), beforeNextPage: beforeNextPage is null ? null :
                    deadline => beforeNextPage(Result(), deadline)).ConfigureAwait(false);
        }
        catch (XingQueryException error) when (received.HasValue && !token.IsCancellationRequested &&
            (IsTransient(error.Code) || error.Code == "budget_exhausted"))
        {
            partial = true;
            interruption = error.Code;
        }

        // A positive listing can be used with partial coverage. A missing row in a partial listing cannot establish absence.
        return Result();
    }

    private (string Field, string Value)[] InputFields(BrokerQueryDefinition definition, BrokerQueryInput input, string symbol, string exchange)
    {
        var arguments = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["symbol"] = symbol, ["prefixedSymbol"] = "A" + symbol, ["exchangeGroup"] = exchange switch { "KOSPI" => "1", "KOSDAQ" => "2", _ => "0" }
        };
        if (definition.Parameters.Contains("startDate"))
        {
            var today = MarketTime.KoreaDay(clock.GetUtcNow());
            if (!DateOnly.TryParseExact(input.StartDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start)
                || !DateOnly.TryParseExact(input.EndDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end)
                || start > end || end > today || start < today.AddDays(-31))
                throw Invalid("최근 31일 이내의 시작일과 종료일이 필요합니다.");
            arguments.Add("startDate", start.ToString("yyyyMMdd", CultureInfo.InvariantCulture));
            arguments.Add("endDate", end.ToString("yyyyMMdd", CultureInfo.InvariantCulture));
        }
        else if (input.StartDate is not null || input.EndDate is not null) throw Invalid("이 조회는 날짜를 받지 않습니다.");
        if (definition.Parameters.Contains("category"))
            arguments.Add("category", input.Category switch
            {
                "warning" => "1", "halt" => "2", "liquidation" => "3", _ => throw Invalid("지원하는 목록 종류를 선택하세요.")
            });
        else if (definition.Bindings.Any(b => b.Source == "minuteInterval"))
            arguments.Add("minuteInterval", input.Category switch
            {
                null or "" or "5" or "5m" => "5",
                "1" or "1m" => "1",
                "10" or "10m" => "10",
                "15" or "15m" => "15",
                "30" or "30m" => "30",
                _ => throw Invalid("분봉 주기는 1, 5, 10, 15, 30 중 하나여야 합니다.")
            });
        else if (input.Category is not null) throw Invalid("이 조회는 목록 종류를 받지 않습니다.");
        return definition.Bindings.Select(binding => (binding.Field,
            binding.Source == "constant" ? binding.Value! : arguments[binding.Source])).ToArray();
    }

    private static (string Symbol, string Exchange) ParseInstrument(string instrumentId, string market)
    {
        var parts = instrumentId.Split('/');
        if (parts.Length != 3 || parts[0] != market) throw Invalid("조회가 지원하는 표준 종목 ID가 필요합니다.");
        if (market == "OFuture")
        {
            var contract = parts[2].Split('@');
            if (parts[1].Length is < 2 or > 10 || !parts[1].All(char.IsAsciiLetterOrDigit) ||
                contract.Length > 2 || contract[0].Length is < 1 or > 8 || !contract[0].All(char.IsAsciiLetterOrDigit) ||
                contract.Length == 2 && !DateOnly.TryParseExact(contract[1] + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                throw Invalid("해외선물 표준 계약 ID가 필요합니다.");
            return (contract[0].ToUpperInvariant(), parts[1].ToUpperInvariant());
        }
        if (market != "Stock" || parts[1] is not ("KOSPI" or "KOSDAQ" or "KRX") ||
            parts[2].Length != 6 || !parts[2].All(char.IsAsciiLetterOrDigit)) throw Invalid("지원하는 국내 종목 ID가 필요합니다.");
        return (parts[2].ToUpperInvariant(), parts[1]);
    }

    private static bool IsInstalled(BrokerQueryDefinition item)
    {
        try
        {
            var schema = XingTrResource.Load(item.Code);
            return XingTrInventory.MatchesInstalled(schema, item.Code + ".res") &&
                schema.Blocks.Any(block => block.Input && block.Name == item.Input &&
                    item.Bindings.All(binding => block.Fields.Any(field => field.Name == binding.Field) ||
                        XingTrInput.LegacyMinuteField(block.Name,binding.Field,schema)) &&
                    (item.ContinuationBlock is null || block.Fields.Any(field => field.Name == "cts_shcode"))) &&
                schema.Blocks.Any(block => !block.Input && block.Name == item.Output &&
                    item.Columns.All(column => block.Fields.Any(field => field.Name == column.Field))) &&
                (item.SymbolHeader is null || schema.Blocks.Any(block => !block.Input && block.Name == item.SymbolHeader
                    && block.Fields.Any(field => field.Name == item.SymbolField))) &&
                (item.ContinuationBlock is null || schema.Blocks.Any(block => !block.Input && block.Name == item.ContinuationBlock
                    && block.Fields.Any(field => field.Name == "cts_shcode")));
        }
        catch (Exception error) when (error is System.IO.IOException or System.IO.InvalidDataException or UnauthorizedAccessException) { return false; }
    }

    private static BrokerQueryDefinition Find(string id) => Definitions.FirstOrDefault(item => item.Id == id && IsInstalled(item))
        ?? throw new XingQueryException("unavailable", "사용 가능한 조회 정의를 찾지 못했습니다.");

    private static XingQueryException Invalid(string message) => new("invalid_arguments", message);
}
