using System.Globalization;

namespace DumbTrader.Services;

internal sealed partial class BrokerQueryCatalog
{
    // Monitor-only projections share the catalog cache and session epoch. Do not expose
    // them as callable instrument tools: an index, sector or theme is not a security.
    internal sealed record MonitorRequest(string Code, string Scope,
        (string Field, string Value)[] Inputs, string[] Fields, int FreshSeconds,
        bool NumberedOutput = true, string[]? Header = null, string[]? Cursor = null)
    {
        internal string Input => Code + "InBlock";
        internal string Output => Code + "OutBlock" + (NumberedOutput ? "1" : "");
        internal string HeaderBlock => Code + "OutBlock";

        internal string CheckSchema()
        {
            var schema = XingTrResource.Load(Code);
            bool Contains(string name, bool input, IEnumerable<string> fields) =>
                schema.Blocks.Any(block => block.Name == name && block.Input == input &&
                    fields.All(field => block.Fields.Any(f => f.Name == field)));
            if (!XingTrInventory.MatchesInstalled(schema, Code + ".res") ||
                !Contains(Input, true, Inputs.Select(pair => pair.Field).Concat(Cursor ?? [])) ||
                !Contains(Output, false, Fields) || (Header is not null && !Contains(HeaderBlock, false, Header)))
                throw new XingQueryException("unavailable", $"{Code} 리소스 정의 불일치");
            return schema.ContentHash;
        }

        internal static MonitorRequest Create(string code, string target, int interval, DateOnly? today = null)
        {
            var market = target switch { "KOSPI" => "1", "KOSDAQ" => "2", _ => null };
            string Symbol() => ParseInstrument(target, "Stock").Symbol;
            return code switch
            {
                "t8424" when target == "KRX" => new(code, "Market/KRX", [("gubun1", "")],
                    ["upcode", "hname"], 21600, false),
                "t1511" when IndexCode(target) => new(code, "Index/KRX/" + target, [("upcode", target)],
                    ["hname", "pricejisu", "diffjisu", "highjo", "lowjo", "unchgjo", "uprate"], 120, false),
                "t8409" when IndexCode(target) && interval is 1 or 5 or 10 => new(code, "Index/KRX/" + target,
                    [("shcode", target), ("ncnt", interval.ToString(CultureInfo.InvariantCulture)), ("qrycnt", "40"),
                     ("nday", "0"), ("sdate", ""), ("stime", ""), ("edate", "99999999"), ("etime", ""), ("comp_yn", "N")],
                    ["date", "time", "close"], 120, Header: ["shcode", "cts_date", "cts_time"], Cursor: ["cts_date", "cts_time"]),
                "t1516" when IndexCode(target) => new(code, "Sector/KRX/" + target, [("upcode", target), ("gubun", "")],
                    ["shcode", "diff", "frgsvolume", "orgsvolume", "value"], 300, Header: ["shcode", "jdiff"], Cursor: ["shcode"]),
                "t1664" when market != null => new(code, "Market/KRX/" + target,
                    [("mgubun", market), ("vagubun", "2"), ("bdgubun", "1"), ("cnt", "120"), ("exchgubun", "K")],
                    ["dt", "tjj08", "tjj17", "tjj18", "cha", "bicha", "totcha"], 120),
                "t1637" => new(code, target, [("gubun1", "1"), ("gubun2", "0"), ("shcode", Symbol()),
                    ("date", ""), ("time", ""), ("exchgubun", "K")],
                    ["shcode", "date", "time", "svalue", "svolume"], 120, Header: ["cts_idx"], Cursor: ["cts_idx"]),
                "t1102" => new(code, target, [("shcode", Symbol()), ("exchgubun", "K")],
                    ["shcode", "volume", "jvolume", "info2", "info3", "info4", "janginfo", "shterm_text", "low_lqdt_gu"], 60, false),
                "t1302" when interval is 1 or 5 or 10 => new(code, target, [("shcode", Symbol()),
                    ("gubun", interval switch { 1 => "1", 5 => "3", _ => "4" }), ("time", ""), ("cnt", "40"), ("exchgubun", "K")],
                    ["chetime", "close", "msvolumetm", "mdvolumetm", "chdegree"], 120),
                "t1475" => new(code, target, [("shcode", Symbol()), ("vptype", "0"), ("datacnt", "20"),
                    ("date", "0"), ("time", "0"), ("rankcnt", "0"), ("gubun", "0")],
                    ["datetime", "todayvp", "ma5vp", "ma20vp"], 600),
                "t1485" when IndexCode(target) => new(code, "Auction/KRX/index/" + target,
                    [("upcode", target), ("gubun", "0")], ["chetime", "jisu", "diff"], 15),
                "t1486" => new(code, target, [("shcode", Symbol()), ("cts_time", ""), ("cnt", "20"),
                    ("exchgubun", "K")], ["chetime", "price", "cvolume", "exchname"], 15, Header: ["ex_shcode"]),
                "t1488" when market != null => new(code, "Auction/KRX/" + target,
                    [("gubun", market), ("sign", "1"), ("jgubun", "0"), ("jongchk", "0"), ("idx", "0"),
                     ("volume", "0"), ("yesprice", "0"), ("yeeprice", "0"), ("yevolume", "0")],
                    ["shcode", "hname", "diff"], 15),
                "t1489" when market != null => new(code, "Auction/KRX/" + target,
                    [("gubun", market), ("jgubun", "0"), ("jongchk", "0"), ("idx", "0"),
                     ("yesprice", "0"), ("yeeprice", "0"), ("yevolume", "0")],
                    ["shcode", "hname", "volume"], 15),
                "t1926" => new(code, target, [("shcode", Symbol())], ["mmdate", "yjrate", "djrate"], 3600, false),
                "t1927" when today is { } shortDay => new(code, target,
                    [("shcode", Symbol()), ("sdate", shortDay.AddDays(-30).ToString("yyyyMMdd", CultureInfo.InvariantCulture)),
                     ("edate", shortDay.AddDays(-1).ToString("yyyyMMdd", CultureInfo.InvariantCulture))],
                    ["date", "gm_per"], 3600, Header: ["date"], Cursor: ["date"]),
                "t1941" when today is { } loanDay => new(code, target,
                    [("shcode", Symbol()), ("sdate", loanDay.AddDays(-30).ToString("yyyyMMdd", CultureInfo.InvariantCulture)),
                     ("edate", loanDay.AddDays(-1).ToString("yyyyMMdd", CultureInfo.InvariantCulture))],
                    ["shcode", "date", "tovolume", "tovoldif"], 3600),
                "t1404" when market != null => new(code, "Market/KRX/" + target, [("gubun", market), ("jongchk", "1")],
                    ["shcode", "date", "edate"], 600, Header: ["cts_shcode"], Cursor: ["cts_shcode"]),
                "t1410" when market != null => new(code, "Market/KRX/" + target, [("gubun", market), ("jong_gbn", "0")],
                    ["shcode"], 600, Header: ["cts_shcode"], Cursor: ["cts_shcode"]),
                "t1532" => new(code, target, [("shcode", Symbol())], ["tmcode", "tmname", "avgdiff"], 600, false),
                "t1537" when target.Length == 4 && target.All(char.IsAsciiLetterOrDigit) =>
                    new(code, "Theme/KRX/" + target, [("tmcode", target)], ["shcode", "diff"], 600, Header: ["tmname", "tmcnt"]),
                "o3108" when target.Contains('@') && today is { } end =>
                    new(code, target, [("shcode", ParseInstrument(target, "OFuture").Symbol), ("gubun", "0"),
                        ("qrycnt", "40"), ("sdate", end.AddDays(-60).ToString("yyyyMMdd", CultureInfo.InvariantCulture)),
                        ("edate", end.ToString("yyyyMMdd", CultureInfo.InvariantCulture))],
                        ["date", "open", "high", "low", "close", "volume"], 300,
                        Header: ["shcode", "mk_etime", "cts_date"], Cursor: ["cts_date"]),
                _ => throw Invalid("지원하지 않는 시장·업종·테마 또는 종목 조회입니다.")
            };
        }

        internal static bool IndexCode(string code) => code.Length == 3 && code.All(char.IsAsciiDigit);

        internal static bool ValidCursor(string key, string value) => key switch
        {
            "shcode" or "cts_shcode" => value.Length == 6 && value.All(char.IsAsciiLetterOrDigit),
            "cts_idx" => value.Length is > 0 and <= 4 && value.All(char.IsAsciiDigit) && value.Any(c => c != '0'),
            "date" or "cts_date" => DateOnly.TryParseExact(value, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _),
            "cts_time" => value.Length is >= 6 and <= 10 && value.All(char.IsAsciiDigit) &&
                TimeOnly.TryParseExact(value[..6], "HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out _),
            _ => false
        };
    }

    internal Task<BrokerQueryResult> ReadMonitoringAsync(string code, string target, int interval,
        Func<bool> reservePage, Func<bool> current, CancellationToken token, bool cacheOnly = false)
    {
        if (executor.SessionEpoch is not { } epoch) throw Disconnected();
        var request = MonitorRequest.Create(code, target, interval, MarketTime.KoreaDay(clock.GetUtcNow()));
        var id = "monitor." + code;
        var hash = request.CheckSchema();
        var input = new BrokerQueryInput(request.Scope, request.Inputs.FirstOrDefault(p => p.Field == "sdate").Value,
            request.Inputs.FirstOrDefault(p => p.Field == "edate").Value,
            code is "t8409" or "t1302" ? interval.ToString(CultureInfo.InvariantCulture) : null);
        return ReadCachedAsync(new(epoch, id, hash, input), request.FreshSeconds, reservePage, current, token,
            (reserve, authorize, lifetime) => FetchMonitoringAsync(request, hash, reserve, authorize, lifetime), cacheOnly);
    }

    private async Task<BrokerQueryResult> FetchMonitoringAsync(MonitorRequest request, string version,
        Func<bool> reserve, Func<bool> authorize, CancellationToken token)
    {
        var code = request.Code;
        var projection = new Dictionary<string, string[]> { [request.Output] = request.Fields };
        if (request.Header != null) projection[request.HeaderBlock] = request.Header;
        var rows = new List<Dictionary<string, object?>>();
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        var continuation = (request.Cursor ?? []).ToDictionary(field => field, field => field == "cts_idx" ? "0" : "");
        var pages = 0;
        bool partial = false;
        DateTimeOffset? received = null;
        string? reason = null;
        try
        {
            await executor.ReadAsync(code, (query, _) =>
            {
                if (!authorize()) throw Disconnected();
                XingTrInput.Set(query, request.Input, request.Inputs);
                foreach (var pair in continuation) query.SetFieldData(request.Input, pair.Key, 0, pair.Value);
                if (!reserve()) throw new XingQueryException("budget_exhausted", "모니터링 보충 조회 한도 도달");
            }, query => new XingTrResponse(code, query, fields: projection, maxRows: 512), response =>
            {
                string Header(string name) => response.GetFieldData(request.HeaderBlock, name, 0).Trim();
                var count = response.GetBlockCount(request.Output);
                received = response.ReceivedAtUtc;
                pages++;
                if (count > 0 && code == "t8409" && Header("shcode") != request.Scope.Split('/')[2])
                    throw new XingQueryException("response_error", "업종 차트 코드 불일치");
                if (count > 0 && code == "o3108" && Header("shcode") != ParseInstrument(request.Scope, "OFuture").Symbol)
                    throw new XingQueryException("response_error", "계약 코드 불일치");
                if (count > 0 && code == "t1486" &&
                    !Header("ex_shcode").EndsWith(request.Scope.Split('/')[2], StringComparison.Ordinal))
                    throw new XingQueryException("response_error", "예상체결 종목 코드 미확인");
                for (var row = 0; row < count; row++)
                {
                    var record = new Dictionary<string, object?>(StringComparer.Ordinal);
                    foreach (var field in request.Fields)
                    {
                        var raw = response.GetFieldData(request.Output, field, row).Trim();
                        record[field] = raw.Length is > 0 and <= 64 && !raw.Any(char.IsControl) ? raw : null;
                    }
                    if (code is "t1102" or "t1637" or "t1941" && !Equals(record["shcode"], request.Scope.Split('/')[2]))
                        throw new XingQueryException("response_error", "종목 코드 불일치");
                    if (!record.Values.Any(v => v != null)) continue;
                    if (code == "t1516") record["jdiff"] = Header("jdiff");
                    if (code == "t1537") record["tmcnt"] = Header("tmcnt");
                    if (code == "o3108") record["mk_etime"] = Header("mk_etime");
                    record["receivedAtUtc"] = (DateTimeOffset)response.ReceivedAtUtc;
                    rows.Add(record);
                }
                partial = response.Truncated || response.IsNext;
                if (!response.IsNext || response.Truncated || count == 0 || request.Cursor == null ||
                    pages >= 3 || code is "t8409" or "o3108" && rows.Count >= 40 || code == "t1637" && rows.Count >= 120) return false;
                foreach (var name in request.Cursor)
                {
                    var key = Header(name);
                    if (!MonitorRequest.ValidCursor(name, key)) return false;
                    continuation[name] = key;
                }
                return cursors.Add(string.Join("/", continuation.Values));
            }, token, XingRequestPriority.Research, paged: request.Cursor != null, lifetime: TimeSpan.FromSeconds(25))
                .ConfigureAwait(false);
        }
        catch (XingQueryException ex) when (received.HasValue && !token.IsCancellationRequested &&
            (IsTransient(ex.Code) || ex.Code == "budget_exhausted"))
        {
            partial = true;
            reason = ex.Code;
        }
        return Stamp(new(partial ? "partial" : rows.Count == 0 ? "no_data" : "ok", "monitor." + code, code,
            request.Scope, version, null, received, rows, partial, MissingReason: reason ?? (partial ? "page_limit" : null)));
    }
}
