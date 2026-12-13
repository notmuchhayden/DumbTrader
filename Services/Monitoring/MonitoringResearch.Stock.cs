namespace DumbTrader.Services;

internal sealed partial class MonitoringResearch
{
    private static string Normalize(string name) => name.ToUpperInvariant().Replace(" ", "").Replace("FICS", "");

    private static bool IsMarket(string name, string exchange) => (Normalize(name), exchange) switch
    {
        ("종합" or "코스피" or "코스피종합" or "KOSPI" or "종합(KOSPI)" or "거래소종합", "KOSPI") => true,
        ("코스닥" or "코스닥종합" or "KOSDAQ" or "종합(KOSDAQ)" or "코스닥종합지수", "KOSDAQ") => true,
        _ => false
    };

    private async Task Stock(Refresh refresh, SupervisorInstrument item, string? sectorCode,string[]? metrics)
    {
        bool Needs(params string[] names) => metrics==null || names.Any(metrics.Contains);
        bool industry=Needs("업종 대비 강도","업종 확산") || !string.IsNullOrEmpty(sectorCode);
        // Read the chart series before sector pagination, quotes and diagnostics
        // compete for the same rolling quota.
        await ReadBars(refresh, false, MarketTime.Seoul).ConfigureAwait(false);
        refresh.Report("시장 지수 조회 중");
        var master = industry || Needs("시장 지수","시장 상승 비율")
            ? await refresh.Read("t8424", "KRX").ConfigureAwait(false) : null;
        var options = master?.Rows.Where(row => BrokerQueryCatalog.MonitorRequest.IndexCode(Text(row, "upcode")) &&
            Text(row, "hname") != "").Select(row => new MonitoringSector(Text(row, "upcode"), Text(row, "hname"),
                null, null, 0, master.HasMore)).DistinctBy(s => s.Code).ToArray() ?? [];
        refresh.Frame = refresh.Frame with
        {
            SectorOptions = options.Where(s => !IsMarket(s.Name, "KOSPI") && !IsMarket(s.Name, "KOSDAQ")).ToArray(),
            MarketSummary = $"{item.Exchange} · 대표 지수 미확인"
        };
        var markets = options.Where(s => IsMarket(s.Name, item.Exchange)).ToArray();
        var index = markets.Length == 1 ? markets[0] : null;
        var interval = refresh.Frame.IntervalMinutes;
        if (index != null && Needs("시장 지수"))
        {
            var history = await refresh.Read("t8409", index.Code).ConfigureAwait(false);
            refresh.Frame = refresh.Frame with { Index = Points(history, "close", intervalMinutes: interval == 1440 ? 5 : interval) };
        }

        // t1302 and intraday t1664 lack a trading date. Unlike dated t8409 / t1637
        // data, they cannot be assigned to a previous session on a holiday.
        var confirmed = refresh.Confirmed ?? refresh.Frame.Bars;
        var day = confirmed.LastOrDefault() is { } bar ? MarketTime.KoreaDay(bar.AtUtc) : (DateOnly?)null;
        var currentDay = day == MarketTime.KoreaDay(clock.GetUtcNow()) &&
            day is { DayOfWeek: not (DayOfWeek.Saturday or DayOfWeek.Sunday) };
        if (interval != 1440 && currentDay && Needs("순체결 비율","순체결 비율 · 조회","체결강도 · 조회"))
        {
            refresh.Report("분봉별 체결 조회 중");
            var trades = await refresh.Read("t1302").ConfigureAwait(false);
            var (net, strength) = Trades(trades, confirmed, interval);
            refresh.Frame = refresh.Frame with { TradeFlow = net, TradeStrength = strength };
            refresh.Notes.Add($"t1302 · t8412 일치 {net.Length}개 봉 · 실시간 누적과 별도 집계");
        }
        if (Needs("프로그램"))
        {
            refresh.Report("프로그램 수급 조회 중");
            var program = await refresh.Read("t1637").ConfigureAwait(false);
            refresh.Frame = refresh.Frame with { Program = Points(program, "svalue") };
            refresh.Notes.Add("t1637 · 프로그램 금액 · 부호·배율·누적 기준 미확인, 원자료만 표시");
        }
        if (Needs("10단 잔량")) await ReadBook(refresh,false).ConfigureAwait(false);
        refresh.Report("시장 상승 종목·투자자 수급 조회 중");
        if (index != null && Needs("시장 상승 비율"))
        {
            var quote = await refresh.Read("t1511", index.Code).ConfigureAwait(false);
            var row = quote?.Rows.FirstOrDefault();
            if (IsMarket(Text(row, "hname"), item.Exchange))
            {
                var rate = Breadth(row, out var counted);
                var label = counted ? "상승(계산)" : "상승";
                refresh.Frame = refresh.Frame with
                {
                    MarketSummary = $"{item.Exchange} {Show(Number(row, "pricejisu"))} · {Show(Number(row, "diffjisu"), "%")} · {label} {Show(rate, "%")}",
                    MarketBreadthPercent = rate,
                    Breadth = Append("KRX/breadth/" + index.Code, quote?.ReceivedAtUtc, rate)
                };
                refresh.Notes.Add($"t1511 · 상승 {Show(Number(row, "highjo"))} / 보합 {Show(Number(row, "unchgjo"))} / 하락 {Show(Number(row, "lowjo"))} · 수신 시각 기준");
            }
        }
        if (currentDay && item.Exchange is ("KOSPI" or "KOSDAQ") && Needs("외국인","기관","개인","차익","비차익"))
        {
            var flow = await refresh.Read("t1664", item.Exchange).ConfigureAwait(false);
            refresh.Frame = refresh.Frame with
            {
                InvestorForeign = Points(flow, "tjj17", day), InvestorInstitution = Points(flow, "tjj18", day),
                InvestorIndividual = Points(flow, "tjj08", day), Arbitrage = Points(flow, "cha", day),
                NonArbitrage = Points(flow, "bicha", day)
            };
            refresh.Notes.Add("t1664 · 시장 구분·시간대 대조 전, 원자료만 표시");
        }
        else if (!currentDay)
            refresh.Notes.Add("당일 봉 미확인 · 날짜가 없는 체결·투자자 수급은 이전 거래일에 표시하지 않습니다.");
        if (industry)
        {
            refresh.Report("업종 구성·종목 강도 확인 중");
            await Industry(refresh, item, sectorCode).ConfigureAwait(false);
        }
        refresh.Report("거래 상태 확인 중");
        await StockStatus(refresh, item,metrics==null).ConfigureAwait(false);
    }

    private readonly Dictionary<(long Epoch, string Exchange, string Code), MonitoringSector> _sectors = [];

    private MonitoringSector[] RecentSectors(Refresh refresh, string exchange, MonitoringSector sector)
    {
        if (sector.ReceivedAtUtc is not { } at) return [sector];
        lock (_seriesLock)
        {
            var id = (refresh.Epoch, exchange, sector.Code);
            if (!_sectors.TryGetValue(id, out var existing) || existing.ReceivedAtUtc < at)
                _sectors[id] = sector;
            if (_sectors.Count > 32) _sectors.Remove(_sectors.MinBy(pair => pair.Value.ReceivedAtUtc).Key);
            // Previously viewed sectors are reference snapshots, never a new request or
            // a market aggregate. Only carry samples from this login and freshness window.
            var earlier = _sectors.Where(p => p.Key.Epoch == refresh.Epoch && p.Key.Exchange == exchange &&
                p.Key.Code != sector.Code && p.Value.ReceivedAtUtc > at.AddMinutes(-5) && p.Value.ReceivedAtUtc <= at)
                .Select(p => p.Value).OrderByDescending(s => s.ReceivedAtUtc).Take(7).ToArray();
            foreach (var previous in earlier)
                refresh.Sources.Add(new("t1516", "Sector/KRX/" + previous.Code, "ok", previous.ReceivedAtUtc,
                    previous.Partial, "이전 조회"));
            return [sector, .. earlier];
        }
    }

    private async Task Industry(Refresh refresh, SupervisorInstrument item, string? sectorCode)
    {
        var options = refresh.Frame.SectorOptions;
        MonitoringSector? selected;
        if (string.IsNullOrEmpty(sectorCode))
        {
            var company = await refresh.Read("t3320").ConfigureAwait(false);
            var name = Text(company?.Rows.FirstOrDefault(), "sector");
            var matching = options.Where(s => Normalize(s.Name) == Normalize(name)).ToArray();
            selected = matching.Length == 1 ? matching[0] : null;
            if (name != "") refresh.Notes.Add("t3320 · 기업 분류 " + name);
        }
        else selected = options.FirstOrDefault(s => s.Code == sectorCode);
        if (selected == null)
        {
            refresh.Frame = refresh.Frame with { InstrumentSummary = "업종 매핑 미확인 · 업종 선택 가능" };
            return;
        }
        var result = await refresh.Read("t1516", selected.Code).ConfigureAwait(false);
        if (result == null) return;
        var sector = Sector(selected.Code, selected.Name, result, item.Symbol, out var relative);
        var member = result.Rows.FirstOrDefault(r => Text(r, "shcode") == item.Symbol);
        var status = sector.Partial ? "부분집계" : "조회 완료";
        var memberTime = member?.GetValueOrDefault("receivedAtUtc") as DateTimeOffset?;
        refresh.Frame = refresh.Frame with
        {
            Sectors = RecentSectors(refresh, item.Exchange, sector), SectorBreadthPercent = sector.BreadthPercent,
            InstrumentSummary = $"{sector.Name} · 상승 {Show(sector.BreadthPercent, "%")} · {sector.Count}종목 {status}",
            RelativeStrength = Append(item.Id + "/" + selected.Code, memberTime, relative)
        };
        refresh.Notes.Add($"t1516 · {sector.Name} {Show(sector.ChangePercent, "%")} · " +
            (member == null ? "선택 종목 소속 미확인" :
                $"전일 대비 상대강도 {Show(relative, "%p")} · 외인 {Show(Number(member, "frgsvolume"))} / 기관 {Show(Number(member, "orgsvolume"))} · 수신 시각 기준"));
    }

    private async Task StockStatus(Refresh refresh, SupervisorInstrument item,bool details)
    {
        var status = await refresh.Read("t1102").ConfigureAwait(false);
        var row = status?.Rows.FirstOrDefault();
        string Label(string field) => Text(row, field) is { Length: > 0 } data ? data : "미확인";
        var risk = $"정지·연장 {Label("info3")} · 투자 {Label("info4")} · 과열·VI {Label("shterm_text")}";
        refresh.Frame = refresh.Frame with
        {
            TradingStatus = status?.ReceivedAtUtc is { } received
                ? $"t1102 {Receipt(received)} · {(status.Status == "ok" ? "" : "지연·미확인 · ")}{Label("janginfo")} · {risk}"
                : "t1102 · 거래 상태 미확인"
        };
        refresh.Report("주의 종목 목록 확인 중");
        refresh.Notes.Add($"t1102 · {Label("janginfo")} · {risk} · 저유동 {Label("low_lqdt_gu")}");
        if (Number(row, "jvolume") is > 0 and decimal previous && Number(row, "volume") is >= 0 and decimal volume)
            refresh.Notes.Add($"거래량 {Show(volume / previous, "배")} · 전일 동시간 기준");
        if (!details) return;
        if (item.IsEtf)
        {
            var nav = (await refresh.Read("t1901").ConfigureAwait(false))?.Rows.FirstOrDefault();
            if (Number(nav, "nav") is > 0 and decimal value && Number(nav, "price") is > 0 and decimal price)
                refresh.Notes.Add($"t1901 · ETF NAV {Show(value)} · 동일 조회 괴리율 {Show(100 * (price / value - 1), "%")}");
        }
        // Keep enough sends for both primary markets on the next five-minute refresh.
        if (refresh.Frame.IntervalMinutes == 1440) await Daily(refresh).ConfigureAwait(false);
        else if (_budget.Remaining > 12)
        {
            var vp = await refresh.Read("t1475").ConfigureAwait(false);
            var value = vp?.Rows.FirstOrDefault();
            if (Number(value, "todayvp") != null)
                refresh.Notes.Add($"t1475 · {Text(value, "datetime")} VP {Show(Number(value, "todayvp"))} · 5일 {Show(Number(value, "ma5vp"))} · 20일 {Show(Number(value, "ma20vp"))} · 조회값");
        }
        var lists = new[] { ("t1405", "halt", "매매정지"), ("t1405", "warning", "경고"),
            ("t1405", "liquidation", "정리매매"), ("t1404", "", "관리"), ("t1410", "", "초저유동") };
        var flags = new List<string>();
        foreach (var (code, category, label) in lists)
        {
            var result = _budget.Remaining <= 12 ? null : code == "t1405"
                ? await refresh.Read(code, category: category).ConfigureAwait(false)
                : await refresh.Read(code, item.Exchange).ConfigureAwait(false);
            var found = result?.Rows.Any(r => Text(r, code == "t1405" ? "symbol" : "shcode") == item.Symbol) == true;
            var confirmed = result is { Status: "ok", HasMore: false };
            flags.Add(label + (found && result!.Status != "stale" ? " 해당" : confirmed ? " 목록 외" : " 미확인"));
        }
        refresh.Notes.Add(string.Join(" · ", flags));
        if (_budget.Remaining > 13)
        {
            var themes = await refresh.Read("t1532").ConfigureAwait(false);
            var first = themes?.Rows.FirstOrDefault();
            if (Text(first, "tmcode") is { Length: 4 } code && _budget.Remaining > 12 &&
                await refresh.Read("t1537", code).ConfigureAwait(false) is { } members)
            {
                var theme = Sector(code, Text(first, "tmname"), members, item.Symbol, out _);
                var partial = theme.Partial || theme.Count != Number(members.Rows.FirstOrDefault(), "tmcnt");
                refresh.Notes.Add($"t1532·t1537 · 테마 {theme.Name} · 상승 {Show(theme.BreadthPercent, "%")} · {theme.Count}종목" +
                    (partial ? " 부분집계" : ""));
            }
        }
    }

    private async Task Daily(Refresh refresh)
    {
        var today = MarketTime.KoreaDay(clock.GetUtcNow());
        foreach (var (code, field) in new[] { ("t1702", "tradeDate"), ("t1926", "mmdate"), ("t1927", "date"), ("t1941", "date") })
        {
            if (_budget.Remaining <= 12) break;
            var result = await refresh.Read(code).ConfigureAwait(false);
            var row = result?.Rows.Where(r => Time(Text(r, field), "153000", MarketTime.Seoul) is { } at &&
                MarketTime.KoreaDay(at) < today).MaxBy(r => Text(r, field));
            if (row == null) continue;
            var label = code switch
            {
                "t1702" => $"외인 {Show(Number(row, "foreignNet"), "주")} · 기관 {Show(Number(row, "institutionNet"), "주")}",
                "t1926" => $"융자 잔고율 {Show(Number(row, "yjrate"), "%")} · 대주 잔고율 {Show(Number(row, "djrate"), "%")}",
                "t1927" => $"공매도 거래 비중 {Show(Number(row, "gm_per"), "%")}",
                _ => $"대차 잔고 {Show(Number(row, "tovolume"), "주")} · 증감 {Show(Number(row, "tovoldif"), "주")}"
            };
            refresh.Notes.Add($"{code} · {Text(row, field)} {label} · 발표 시각 미확인");
        }
    }
}
