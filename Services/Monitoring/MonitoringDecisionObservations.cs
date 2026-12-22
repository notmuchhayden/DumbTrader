using System.Globalization;
using System.Text.Json;

namespace DumbTrader.Services;

internal sealed partial class BrokerQueryCatalog
{
    internal static BrokerQueryDefinition? MonitoringDefinition(string id) =>
        Definitions.FirstOrDefault(d => d.Id == id);
}

internal static class MonitoringDecisionObservations
{
    // Project only the selected, verified numbers. Neither the underlying frame nor
    // an unverified monetary flow or an undated book is exposed to the analyst.
    internal static SupervisorEvidence[] Context(SupervisorInstrument item, MonitoringFrame frame, DateTimeOffset at)
    {
        var tape = frame.Tape;
        var stock = item.Market == "Stock";
        if (tape.Status != "실시간" || tape.Latest is not { Volume: > 0, Close: > 0 } trade ||
            trade.AtUtc > trade.ReceivedAtUtc || trade.ReceivedAtUtc > at || trade.AtUtc < at.AddSeconds(-5) ||
            tape.StartedUtc is not { } start || start >= trade.AtUtc ||
            !stock && !(tape.OpenedUtc <= start && at < tape.ClosedUtc)) return [];

        var output = new List<SupervisorEvidence>();
        void Add(string series, string title, string code, string block, DateTimeOffset? observed,
            DateTimeOffset received, params (string Field, decimal Value, string Unit)[] fields)
        {
            var id = $"monitor/{series}/{item.Id}";
            var observations = fields.Select(f => new MonitoringObservation("", code, block, f.Field, f.Unit,
                f.Value, observed, received, Quality: observed == null ? "수신 시각 기준" : "수집 구간")).ToArray();
            var payload = JsonSerializer.Serialize(fields.Select(f => new { f.Field, f.Value, f.Unit }));
            output.Add(new(id, $"{code} · {title}", null, observed, received, payload)
                { InstrumentId = item.Id, Observations = observations, SupportsEntry = false });
        }

        var source = !stock ? "OVC" : item.Exchange == "KOSDAQ" ? "K3_" : "S3_";
        var unit = stock ? "원" : "호가 단위";
        var quantity = stock ? "주" : "계약";
        var range = $"{TimeZoneInfo.ConvertTime(start, MarketTime.Seoul):MM/dd HH:mm:ss} KST 수집 이후";
        if (trade.Vwap is > 0 and decimal vwap)
            Add("price", $"체결가·VWAP ({range})", source, "OutBlock", trade.AtUtc, trade.ReceivedAtUtc,
                ("price", trade.Close, unit), ("vwap", vwap, unit));
        if (!stock && trade.Cvd is long cvd)
            Add("flow", $"CVD ({range})", source, "OutBlock", trade.AtUtc, trade.ReceivedAtUtc, ("cvd", cvd, quantity));
        if (stock && trade.FlowPercent is >= -100 and <= 100 and decimal flow && frame.Minutes is 1 or 5 or 10)
            Add("flow", $"진행 {frame.Minutes}분봉 순체결 비율", source, "OutBlock",
                trade.AtUtc, trade.ReceivedAtUtc, ("flowPercent", flow, "%"));

        var depth = stock ? 10 : 5;
        if (tape.Book is { } book && book.IsFresh(at) && book.AtUtc <= book.ReceivedAtUtc &&
            book.BidSizes.Length == depth && book.AskSizes.Length == depth &&
            book.BidSize > 0 && book.AskSize > 0 && book.DepthImbalancePercent is { } imbalance)
            Add("book", $"{depth}단 호가", !stock ? "OVH" : item.Exchange == "KOSDAQ" ? "HA_" : "H1_",
                "OutBlock", book.AtUtc, book.ReceivedAtUtc, ("bidSize", book.BidSize, quantity),
                ("askSize", book.AskSize, quantity), ("spreadTicks", book.SpreadTicks!.Value, "틱"),
                ("imbalancePercent", imbalance, "%"));

        if (stock && frame.Research is { } data && data.InstrumentId == item.Id && data.ReceivedAtUtc <= at)
        {
            bool Valid(string code, DateTimeOffset t) => t <= at && t >= at.AddMinutes(-5) &&
                data.Sources.Any(s => s.TrCode == code && s.Quality == "ok" && !s.Partial && s.ReceivedAtUtc == t);
            if (data.Breadth.LastOrDefault() is { Value: >= 0 and <= 100 } market && Valid("t1511", market.AtUtc))
                Add("breadth", $"{item.Exchange} 상승 종목 비율 · 조회값", "t1511", "t1511OutBlock",
                    null, market.AtUtc, ("marketBreadthPercent", market.Value, "%"));
            if (data.Sectors is [{ Partial: false }] && data.RelativeStrength.LastOrDefault() is { } relative &&
                Valid("t1516", relative.AtUtc))
                Add("relative", "전일 대비 업종 상대강도 · 조회값", "t1516", "t1516OutBlock1",
                    null, relative.AtUtc, ("relativeStrength", relative.Value, "%p"));
        }
        return output.ToArray();
    }

    // The universe merges several rankings. Never relabel a merged reading as a
    // single tick, or use the time the model finished as the broker's timestamp.
    internal static MonitoringObservation[] Quote(SupervisorCandidate row, DateTimeOffset scannedAt)
    {
        var codes = row.Sources.Select(s => s switch
        {
            "거래량상위" => "t1452", "거래대금상위" => "t1463", "등락률상위" => "t1441",
            "거래급증" => "t1466", "관심종목" => "t8407", "근월물" or "근월물·관심" or "순환탐색" => "o3107",
            _ => "후보 시세"
        }).Distinct().ToArray();
        var source = codes.Length == 0 ? "후보 시세" : string.Join("+", codes);
        var stock = row.Instrument.Market == "Stock";
        var unit = stock ? "원" : "호가 단위";
        var values = new List<MonitoringObservation>();
        void Add(string name, decimal? value, string units)
        {
            if (value is { } number)
                values.Add(new("", source, "후보 집계", name, units, number, null, scannedAt, Quality: "탐색 시각 기준"));
        }
        Add("price", row.LastPrice, unit);
        Add("changePercent", row.ChangePercent, "%");
        Add("volume", row.Volume, stock ? "주" : "계약");
        Add("bestBid", row.BestBid, unit);
        Add("bestAsk", row.BestAsk, unit);
        return values.ToArray();
    }

    internal static MonitoringObservation[] Comparison(ResearchReading reading, int minutes, DateTimeOffset at)
    {
        var stock = reading.Instrument.Market == "Stock";
        var unit = stock ? "원" : "호가 단위";
        var output = new List<MonitoringObservation>();
        if (reading.Bars.LastOrDefault() is { } b && b.ClosedAt <= at)
        {
            void Add(string name, decimal value, string units) =>
                output.Add(new("", "비교 자료", "Bar", name, units, value, b.ClosedAt, at, minutes, "완성봉"));
            Add("open", b.Open, unit);
            Add("high", b.High, unit);
            Add("low", b.Low, unit);
            Add("close", b.Close, unit);
            Add("volume", b.Volume, stock ? "주" : "계약");
        }
        if (reading.Received is { } received && reading.Spread is { } spread)
        {
            var code = reading.Source == "feed" ? "실시간 호가" : stock ? "t1101" : "o3106";
            void AddBook(string name, decimal value, string units) =>
                output.Add(new("", code, "최우선 호가", name, units, value, reading.BookAt, received,
                    Quality: reading.BookAt is null ? "관측 시각 미확인" : "조회값"));
            AddBook("bestBid", reading.Bid!.Value, unit);
            AddBook("bestAsk", reading.Ask!.Value, unit);
            AddBook("spreadTicks", spread, "틱");
        }
        return output.ToArray();
    }

    internal static MonitoringObservation[] Query(BrokerQueryResult result, SupervisorInstrument item, string? category)
    {
        if (result.Status is not ("ok" or "partial") || result.ReceivedAtUtc is not { } received ||
            BrokerQueryCatalog.MonitoringDefinition(result.QueryId) is not { } definition ||
            definition.Code != result.TrCode || definition.Market != item.Market ||
            !StringComparer.OrdinalIgnoreCase.Equals(result.InstrumentId, item.Id)) return [];

        var observations = new List<MonitoringObservation>();
        var zone = SupervisorResearchData.Zone(item);
        foreach (var row in result.Rows)
        {
            var observed = result.AsOfUtc;
            var interval = 0;
            if (result.TrCode is "t8412" or "o3103")
            {
                interval = category switch { "10" => 10, "1" => 1, _ => 5 };
                if (zone is null || row.GetValueOrDefault("tradeDate") is not string day ||
                    row.GetValueOrDefault("tradeTime") is not string time ||
                    LocalMarketReader.BrokerClose(result.TrCode,day,time,interval,zone,item.Id) is not { } end || end > received)
                    continue;
                observed = end;
            }
            else if (result.TrCode is "t1702" or "t8410")
            {
                if (row.GetValueOrDefault("tradeDate") is not string day ||
                    !DateOnly.TryParseExact(day, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ||
                    date >= MarketTime.KoreaDay(received)) continue;
                interval = 1440;
                // Anchor a completed daily candle at the regular close. Investor
                // reports retain their trading day but have no publication time.
                observed = result.TrCode == "t8410" ? MarketTime.KoreaStart(date).AddHours(15.5).ToUniversalTime() : null;
            }
            else if (result.TrCode == "t1101" && row.GetValueOrDefault("quoteTimeKorea") is string quoteTime)
                observed = MonitoringTape.StockTime(quoteTime, received);

            if (observed > received) continue;
            var tradingDay = row.GetValueOrDefault("tradeDate") as string;
            foreach (var col in definition.Columns.Where(c => c.Number))
            {
                if (row.GetValueOrDefault(col.Name) is not decimal value) continue;
                observations.Add(new("", definition.Code, definition.Output, col.Name, col.Unit, value,
                    observed, received, interval, result.Status == "partial" ? "부분 응답" : "조회값")
                    { TradingDay = tradingDay, SourceField = col.Field });
            }
        }
        return observations.ToArray();
    }
}
