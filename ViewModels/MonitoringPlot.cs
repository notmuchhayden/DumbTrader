using DumbTrader.Services;

namespace DumbTrader.ViewModels;

internal sealed record MonitoringSample(DateTimeOffset At, decimal Value, string Source, DateTimeOffset? Received,
    MonitoringCandle? Candle = null, decimal? Second = null);

internal sealed record MonitoringSeries(string Name, string Unit, MonitoringSample[] Points, bool Bars = false);

internal sealed record MonitoringPlot(MonitoringSeries[] Panels, MonitoringSample[] Price, MonitoringFrame Frame,
    MonitoringDecision[] Pins, EvidenceRow[] Evidence, DateTimeOffset Start, DateTimeOffset End, bool Future)
{
    internal static MonitoringPlot Create(MonitoringMarket board, MonitoringFrame frame, MonitoringDecision[] pins,
        MonitoringSnapshot? peer)
    {
        var tape = frame.Tape;
        var r = frame.Research;
        var future = board.IsFuture;
        var minutes = frame.Minutes;
        var live = future ? "OVC" : board.Item?.Exchange == "KOSDAQ" ? "K3_" : "S3_";
        var bars = future ? minutes == 1440 ? "o3108" : "o3103" : minutes == 1440 ? "t8410" : "t8412";
        var unit = future ? board.Item?.Currency ?? "" : "원";
        var candles = new SortedDictionary<long, MonitoringSample>();
        long Bucket(DateTimeOffset at) => minutes == 1440
            ? TimeZoneInfo.ConvertTime(at, future && board.Item != null ? MarketTime.FutureZone(board.Item.Exchange) ?? MarketTime.Seoul : MarketTime.Seoul).Date.Ticks
            : at.UtcTicks / TimeSpan.FromMinutes(minutes).Ticks;

        DateTimeOffset? Received(string tr) => r?.Sources.LastOrDefault(s => s.TrCode == tr)?.ReceivedAtUtc ?? r?.ReceivedAtUtc;
        var linked = board.Evidence.Where(x => x.Source.InstrumentId == board.Item?.Id).ToArray();
        var observations = linked.SelectMany(x => x.Source.Observations).ToArray();
        foreach (var e in linked)
        {
            foreach (var row in e.Source.Observations.Where(o => o.AsOfUtc.HasValue && o.IntervalMinutes == minutes)
                         .GroupBy(o => o.AsOfUtc!.Value))
            {
                decimal? Field(string field) => row.FirstOrDefault(o => o.Field == field)?.Value;
                if (Field("close") is not { } close || Field("open") is not { } open || Field("low") is not { } low ||
                    Field("high") is not { } high || Field("volume") is not { } volume || volume is < 0 or > long.MaxValue) continue;
                var received = row.Max(x => x.ReceivedAtUtc);
                candles[Bucket(row.Key.AddTicks(-1))] = new(row.Key, close, row.First().TrCode, received,
                    new(row.Key, received, open, high, low, close, (long)volume, null, null, null, true));
            }
        }
        foreach (var c in r?.Bars ?? [])
        {
            if (c.Volume is < 0 or > long.MaxValue || Received(bars) is not { } received) continue;
            var bucket = Bucket(c.AtUtc.AddTicks(-1));
            if (board.Frozen && candles.ContainsKey(bucket)) continue;
            candles[bucket] = new(c.AtUtc, c.Close, bars, received,
                new(c.AtUtc, received, c.Open, c.High, c.Low, c.Close, (long)c.Volume, null, null, null, true));
        }
        foreach (var c in tape.Candles)
        {
            // Never add a TR volume to a tick bucket covering the same period.
            var bucket = Bucket(c.AtUtc);
            if (board.Frozen && candles.ContainsKey(bucket) && observations.Any(o => o.Field == "close" &&
                o.IntervalMinutes == minutes && o.AsOfUtc is { } at && Bucket(at.AddTicks(-1)) == bucket)) continue;
            candles[bucket] = new(c.AtUtc, c.Close, live, c.ReceivedAtUtc, c);
        }

        // A quoted price with no candle is a single observation, never inferred OHLCV.
        MonitoringSample[] Cited(string field) => observations.Where(o => o.Field == field)
            .OrderBy(o => o.AsOfUtc ?? o.ReceivedAtUtc)
            .Select(o => new MonitoringSample(o.AsOfUtc ?? o.ReceivedAtUtc, o.Value,
                o.TrCode + (o.AsOfUtc == null ? " · 수신 기준" : ""), o.ReceivedAtUtc)).ToArray();
        var price = candles.Count == 0 ? Cited("price") : candles.Values.TakeLast(90).ToArray();
        MonitoringSample[] Points(MonitoringPoint[]? values, string tr) =>
            values?.Select(p => new MonitoringSample(p.AtUtc, p.Value, tr, p.ReceivedAtUtc ?? Received(tr))).ToArray() ?? [];
        MonitoringSample[] Ticks(Func<MonitoringCandle, decimal?> value, string field)
        {
            var ticks = tape.Candles.Where(c => value(c).HasValue)
                .Select(c => new MonitoringSample(c.AtUtc, value(c)!.Value, live, c.ReceivedAtUtc)).ToArray();
            return ticks.Length == 0 ? Cited(field) : ticks;
        }

        MonitoringSeries Make(string name) => name switch
        {
            "가격 · VWAP" => new(name, unit, price),
            "시장 지수" => new(name, "pt", Points(r?.Index, "t8409")),
            "시장 상승 비율" => new(name, "%", Points(r?.Breadth, "t1511")),
            "업종 대비 강도" => new(name, "%p", Points(r?.RelativeStrength, "t1516")),
            "순체결 비율" => new(name, "%", Ticks(c => c.FlowPercent, "flowPercent"), true),
            "순체결 비율 · 조회" => new(name, "%", Points(r?.TradeFlow, "t1302"), true),
            "체결강도 · 조회" => new(name, "%", Points(r?.TradeStrength, "t1302")),
            "프로그램" => new(name, "원자료 · 배율·누적 미확인", Points(r?.Program, "t1637")),
            "외국인" => new(name, "원자료 · 배율·누적 미확인", Points(r?.InvestorForeign, "t1664")),
            "기관" => new(name, "원자료 · 배율·누적 미확인", Points(r?.InvestorInstitution, "t1664")),
            "개인" => new(name, "원자료 · 배율·누적 미확인", Points(r?.InvestorIndividual, "t1664")),
            "차익" => new(name, "원자료 · 배율·누적 미확인", Points(r?.Arbitrage, "t1664")),
            "비차익" => new(name, "원자료 · 배율·누적 미확인", Points(r?.NonArbitrage, "t1664")),
            "CVD" => new(name, "계약 · 수집 이후", Ticks(c => c.Cvd, "cvd")),
            "세션 변동성" => SessionVolatility(tape, minutes),
            "수익률 비교" => new(name, "% · 선택 / 비교", Samples(MonitoringTape.PairReturns(tape, peer, minutes), "OVC")),
            "월물 간 가격차" when board.Comparison.Length > 0 && board.Peer != null && board.Item != null =>
                new(name, unit, Samples(MonitoringTape.Spreads(board.Item, board.Peer, tape, peer), "OVH")),
            "이동 상관" => new(name, "5분 · 동시 표본", Samples(MonitoringTape.Correlations(tape, peer, out _), "OVC")),
            "가격대별 거래량" => new(name, "계약 · 수집 이후", []),
            "업종 확산" => new(name, "%", []),
            _ => new(name, future ? "계약" : "주", [])
        };

        MonitoringSeries[] panels = [Make(board.Main), Make(board.Lower), Make(board.Aux)];
        var dates = panels.SelectMany(s => s.Points.TakeLast(90)).Select(p => p.At).ToList();
        if (tape.Book != null) dates.Add(tape.Book.ReceivedAtUtc);
        if (pins.Length > 0) dates.Add(pins[0].PublishedAtUtc);
        var end = dates.Count == 0 ? DateTimeOffset.UnixEpoch : dates.Max();
        var start = dates.Count < 2 ? end.AddMinutes(-minutes * 10) : dates.Min();
        if (end - start > TimeSpan.FromMinutes(120 * minutes)) start = end.AddMinutes(-120 * minutes);
        return new(panels, price, frame, pins, linked, start.AddMinutes(-minutes * .5), end.AddMinutes(minutes * .5), future);
    }

    private static MonitoringSample[] Samples(MonitoringMetric[] values, string tr) =>
        values.Select(x => new MonitoringSample(x.AtUtc, x.Value,
            x.Samples > 0 ? $"{tr} · {x.Samples}쌍" : tr, x.ReceivedAtUtc, Second: x.Second)).ToArray();

    private static MonitoringSeries SessionVolatility(MonitoringSnapshot snapshot, int minutes)
    {
        var values = MonitoringTape.Volatility(snapshot, minutes, out var regions);
        return new("세션 변동성", "% · 수집 이후  |  " + regions, Samples(values, "OVC"));
    }
}
