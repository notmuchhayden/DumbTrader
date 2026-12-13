using DumbTrader.Services;

namespace DumbTrader.ViewModels;

internal sealed record MonitoringSample(DateTimeOffset At, decimal Value, string Source, DateTimeOffset? Received,
    MonitoringCandle? Candle = null, decimal? Second = null);

internal sealed record MonitoringSeries(string Name, string Unit, MonitoringSample[] Points, bool Bars = false,
    string? FallbackFor = null, bool Historical = false);

internal sealed record MonitoringPlot(MonitoringSeries[] Panels, MonitoringSample[] Price, MonitoringFrame Frame,
    MonitoringDecision[] Pins, EvidenceRow[] Evidence, DateTimeOffset Start, DateTimeOffset End, bool Future,
    int DisplayMinutes, string Notice, bool UsesStored)
{
    internal MonitoringDepth? HistoricalDepth { get; init; }
    internal MonitoringVolume[] HistoricalProfile { get; init; } = [];
    // A stored indicator may have stopped collecting before the main session.
    // Keep its dates visible without linking it to a different day's cursor.
    internal MonitoringPlot AxisFor(MonitoringSeries panel)
    {
        if (!panel.Historical || panel.Points.Length==0 ||
            panel.Points.Any(p=>p.At>=Start && p.At<=End)) return this;
        var margin=TimeSpan.FromMinutes(DisplayMinutes*.5);
        return this with { Start=panel.Points[0].At-margin, End=panel.Points[^1].At+margin, Pins=[], Evidence=[] };
    }

    internal static MonitoringPlot Create(MonitoringMarket board, MonitoringFrame frame, MonitoringDecision[] pins,
        MonitoringSnapshot? peer, StoredChart? stored = null, MonitoringFrame? published = null)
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
        // A published frame can supply a missing price history on the live board.
        // Keep it out of Frame, which is also used to compare live returns.
        var hasPublication = published?.Minutes == minutes &&
            (published.Tape.Candles.Length > 0 || published.Research?.Bars.Length > 0);
        var liveCandles = tape.Candles;
        // A five-second preview usually receives just one partial bar. Preserve the
        // labelled history for the chart while the price card still reads the live tape.
        if (board.IsPreview && liveCandles.Length == 1 && candles.Count == 0 && r?.Bars.Length is not > 0 &&
            (hasPublication && (published!.Tape.Candles.Length > 1 || published.Research?.Bars.Length > 1) ||
                !hasPublication && stored?.Bars.Length > 1 && (stored.Minutes == minutes || stored.Minutes == 1440)))
            liveCandles = [];
        var fromPublication = board.Live && candles.Count == 0 && liveCandles.Length == 0 &&
            r?.Bars.Length is not > 0 && hasPublication;
        var barData = fromPublication ? published!.Research : r;
        var trades = fromPublication ? published!.Tape.Candles : liveCandles;
        var receipt = barData?.Sources.LastOrDefault(s => s.TrCode == bars)?.ReceivedAtUtc ?? barData?.ReceivedAtUtc;
        foreach (var c in barData?.Bars ?? [])
        {
            if (c.Volume is < 0 or > long.MaxValue || receipt is not { } received) continue;
            var bucket = Bucket(c.AtUtc.AddTicks(-1));
            if (board.Frozen && candles.ContainsKey(bucket)) continue;
            candles[bucket] = new(c.AtUtc, c.Close, bars, received,
                new(c.AtUtc, received, c.Open, c.High, c.Low, c.Close, (long)c.Volume, null, null, null, true));
        }
        foreach (var c in trades)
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
        // Extend a short live series backwards only. Never replace a cited or
        // current bucket, expose these display samples to Capture, or add volumes.
        decimal? StoredVwap(DateTimeOffset end)
        {
            if (stored?.Minutes!=minutes || minutes==1440 || stored.Series==null ||
                !stored.Series.TryGetValue("VWAP",out var values)) return null;
            return values.LastOrDefault(p=>p.AtUtc>end.AddMinutes(-minutes) && p.AtUtc<=end)?.Value;
        }
        var extended = false;
        if (board.Live && !fromPublication && candles.Count is > 0 and < 90 &&
            stored is { Bars.Length: > 0 } && stored.Minutes == minutes)
        {
            var first = candles.Keys.First();
            foreach (var b in stored.Bars)
            {
                var bucket = Bucket(b.AtUtc.AddTicks(-1));
                if (bucket>=first || b.Volume is <0 or >long.MaxValue) continue;
                candles[bucket] = new(b.AtUtc,b.Close,"저장 봉",null,
                    new(b.AtUtc,default,b.Open,b.High,b.Low,b.Close,(long)b.Volume,StoredVwap(b.AtUtc),null,null,true));
                extended = true;
            }
        }
        var price = candles.Count == 0 ? Cited("price") : candles.Values.TakeLast(90).ToArray();
        MonitoringSample[] Points(MonitoringPoint[]? values, string tr) =>
            values?.Select(p => new MonitoringSample(p.AtUtc, p.Value, tr, p.ReceivedAtUtc ?? Received(tr))).ToArray() ?? [];
        MonitoringSample[] Ticks(Func<MonitoringCandle, decimal?> value, string field)
        {
            var ticks = trades.Where(c => value(c).HasValue)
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
        if (board.Live && stored?.Minutes == minutes && stored.Series != null)
        {
            for (int i = 0; i < panels.Length; i++)
            {
                var p = panels[i];
                if (!stored.Series.TryGetValue(p.Name,out var history) || history.Length == 0) continue;
                var old = history.Select(v => new MonitoringSample(v.AtUtc,v.Value,"저장 " + v.Source,v.ReceivedUtc));
                panels[i] = p with { Points = p.Points.Concat(old).DistinctBy(x => x.At).OrderBy(x => x.At)
                    .TakeLast(90).ToArray(), Historical = p.Points.Length == 0 };
            }
        }
        if (board.Lower == "순체결 비율" && panels[1].Points.Length == 0 && r?.TradeFlow.Length > 0)
            panels[1] = Make("순체결 비율 · 조회");

        var displayMinutes = minutes;
        var notice = fromPublication ? "발표 당시 시세" : stored?.Reason == "StorageError" ? "저장 이력 조회 실패" :
            extended ? "저장 이력 포함" : "";
        var usesStored = false;
        // Never put a daily candle on a minute time scale. A lone price quote is
        // useful in the decision card, but is not a replacement for price history.
        if (board.Live && candles.Count == 0 && stored is { Bars.Length: > 0 } &&
            (stored.Minutes == minutes || stored.Minutes == 1440 &&
                panels.All(p => p.Points.Length == 0 || p.Name == "가격 · VWAP" && p.Points.Length == 1)))
        {
            usesStored = true;
            displayMinutes = stored.Minutes;
            var source = displayMinutes == 1440 ? "저장 일봉" : $"저장 {minutes}분봉";
            var last = TimeZoneInfo.ConvertTime(stored.Bars[^1].AtUtc, MarketTime.Seoul);
            notice = (minutes != displayMinutes ? $"{minutes}분봉 없음 · " : "") +
                source + (displayMinutes == 1440 ? $" · {last:yyyy-MM-dd}" : $" · {last:MM/dd HH:mm}");
            price = stored.Bars.Select(b => new MonitoringSample(b.AtUtc, b.Close, source, null,
                new(b.AtUtc, default, b.Open, b.High, b.Low, b.Close, (long)b.Volume, StoredVwap(b.AtUtc), null, null, true))).ToArray();
            if (board.Main == "가격 · VWAP") panels[0] = Make(board.Main);
        }

        if (board.Live && price.Length > 0)
        {
            if (board.Main == "시장 지수" && panels[0].Points.Length == 0)
                panels[0] = Make("가격 · VWAP") with { FallbackFor = board.Main };
            if (price[0].Candle != null)
            {
                // These are distinct, explicitly labelled series. Never reconstruct
                // order flow, program trades or order book depth from OHLCV.
                if (board.Lower is ("순체결 비율" or "CVD") && panels[1].Points.Length == 0)
                    panels[1] = new("거래량", future ? "계약" : "주", price.Select(p =>
                        new MonitoringSample(p.At, p.Candle!.Volume, p.Source, p.Received)).ToArray(), true, board.Lower);
                if (board.Aux == "프로그램" && panels[2].Points.Length == 0 ||
                    board.Aux == "5단 잔량" && tape.Book == null && stored?.Depth == null)
                {
                    var changes = price.Zip(price.Skip(1)).Where(x => x.First.Value > 0)
                        .Select(x => new MonitoringSample(x.Second.At, 100 * (x.Second.Value / x.First.Value - 1),
                            x.Second.Source, x.Second.Received)).ToArray();
                    if (changes.Length > 0) panels[2] = new("전봉 대비 등락률", "%", changes, true, board.Aux);
                }
            }
        }

        // A weekend publication or a late quote must not displace the last trading
        // session. Only extend the axis to a nearby announcement.
        var series = panels.Select(p => p.Points).Where(p => p.Length > 0).ToArray();
        var anchor = series.FirstOrDefault(p => p.Length > 1) ?? series.FirstOrDefault() ?? price;
        var end = anchor.LastOrDefault()?.At ?? pins.FirstOrDefault()?.PublishedAtUtc ??
            tape.Book?.ReceivedAtUtc ?? stored?.Depth?.ReceivedAtUtc ?? DateTimeOffset.UnixEpoch;
        if (displayMinutes != 1440)
        {
            var nearby = end.AddMinutes(3 * displayMinutes);
            foreach (var at in series.Select(p => p[^1].At).Append(pins.FirstOrDefault()?.PublishedAtUtc ?? end))
                if (at > end && at <= nearby) end = at;
        }
        var start = series.SelectMany(p => p.TakeLast(90)).Select(p => p.At)
            .DefaultIfEmpty(anchor.FirstOrDefault()?.At ?? end).Min();
        if (displayMinutes != 1440 && end - start > TimeSpan.FromMinutes(120 * displayMinutes))
            start = end.AddMinutes(-120 * displayMinutes);
        if (start >= end) start = end.AddMinutes(-10 * displayMinutes);
        return new(panels, price, frame, pins, linked, start.AddMinutes(-displayMinutes * .5),
            end.AddMinutes(displayMinutes * .5), future, displayMinutes, notice, usesStored)
            {
                HistoricalDepth = board.Live && tape.Book == null ? stored?.Depth : null,
                HistoricalProfile = board.Live && tape.Profile.Length == 0 ? stored?.Profile ?? [] : []
            };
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
