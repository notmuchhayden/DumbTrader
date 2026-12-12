/* ============================================================================
 * 전략명   : 해외선물 EMA(9/21/50) 추세 눌림목 양방향 전략 (EMA Pullback Trend)
 * 대상     : 해외선물 (strategy/ofuture/main02.cs) · 일봉/분봉 시뮬레이션 & 실시간 겸용
 * 개요     : 단기(9)·중기(21)·장기(50) 지수이동평균선(EMA)의 정배열/역배열로
 *            명확한 추세 방향을 필터링한 뒤, 가격이 단기 EMA 부근까지 되돌림
 *            (눌림목)을 주고 추세 방향으로 재반전할 때 진입하는 손익비 중심 전략이다.
 * ----------------------------------------------------------------------------
 * [진입 조건 (FLAT)]
 *  - 롱 진입 (BUY):
 *    1) EMA(9) > EMA(21) > EMA(50) 상승 정배열
 *    2) 직전 봉 저가가 EMA(9) * 1.002 이하로 눌렸고 EMA(50) 위에서 지지
 *    3) 현재 봉이 양봉(Close > Open)이며 직전 봉 고가 또는 EMA(9) 상향 회복
 *  - 숏 진입 (SELL):
 *    1) EMA(9) < EMA(21) < EMA(50) 하락 역배열
 *    2) 직전 봉 고가가 EMA(9) * 0.998 이상으로 반등했고 EMA(50) 아래서 저항
 *    3) 현재 봉이 음봉(Close < Open)이며 직전 봉 저가 또는 EMA(9) 하향 이탈
 *
 * [청산 조건 (LONG / SHORT)]
 *  - 롱 청산 (SELL): EMA(21) 이탈 또는 추적 손절(진입가 - 1.8*ATR / 고점 - 2.0*ATR)
 *                    또는 목표 익절(진입가 + 3.2*ATR) 도달
 *  - 숏 청산 (BUY) : EMA(21) 돌파 또는 추적 손절(진입가 + 1.8*ATR / 저점 + 2.0*ATR)
 *                    또는 목표 익절(진입가 - 3.2*ATR) 도달
 *
 * [수량 결정 (포지션 사이징)]
 *  - 진입 수량: 가용 자본(SeedMoney)의 25% 증거금 한도 내 계약 수 (최소 1계약)
 *  - 청산 수량: 현재 보유 계약 수(PositionQuantity) 전량
 *  - 일반 OVC 틱은 신호 기준 가상 포지션을 추적한다. 청산은 진입 당일에도 허용하며
 *    동일 봉 중복 진입과 청산 직후 같은 봉 재진입은 막는다.
 *  - 시뮬레이션은 포지션이 확인된 첫 봉 시가를 진입 기준으로 삼는다.
 *    보유 중 추적 손절선을 불리한 방향으로 늦추지 않는다.
 *
 * [사용 데이터]
 *  - 과거 봉은 거래량 양수인 것만 사용. 실시간 일봉 거래량은 누적 TotalQuantity 사용.
 *  - DB (OFutureDailyBars / OFutureMinuteBars): 최초 1회 과거 최대 120봉 로드
 *  - 메모리(실시간 전용): App.ServiceProvider 경유 OFutureRealDataService.GetLatestOrderBook
 *                         조회로 호가 잔량 비율을 차트 툴팁에 보조 표시
 *
 * [차트 시각화]
 *  - Line      : EMA(9), EMA(21), EMA(50)
 *  - Step      : 보유 시 추적 손절선 & 목표 익절선
 *  - Band      : 상승 정배열 / 하락 역배열 구간 음영 (+ ATR·호가비율 툴팁)
 *  - Condition : 롱 눌림목 반등 / 숏 되돌림 하락 / 청산 포착 시점 기호
 *  - Guide     : FuturePriceLevels (LongEntry, ShortEntry, ExitBoundary)
 *
 * [주요 파라미터]
 *  - fastPeriod = 9, midPeriod = 21, slowPeriod = 50, atrPeriod = 14
 *  - 최초 손절과 목표는 진입 신호의 ATR로 고정. 추적 손절은 매 봉 최신 ATR로 갱신.
 *  - initialStopAtr = 1.8, trailingStopAtr = 2.0, profitTargetAtr = 3.2
 * ============================================================================ */

const int historyCapacity = 120;
const int fastPeriod = 9;
const int midPeriod = 21;
const int slowPeriod = 50;
const int atrPeriod = 14;
const double initialStopAtr = 1.8;
const double trailingStopAtr = 2.0;
const double profitTargetAtr = 3.2;
const double marginAllocation = 0.25;
const string keyPrefix = "OFutMain02_";

var price = RealData.Price;
if (!double.IsFinite(price) || price <= 0)
{
    return new ScriptResult(true, "HOLD", 0);
}

// 1. 봉 주기 및 현재 봉 식별 키
var completed = CompletedBarIntervalMinutes ?? RealData.SimulationIntervalMinutes;
var live = !IsSimulation && !completed.HasValue;
var interval = completed ?? 0;
var barDate = string.IsNullOrWhiteSpace(RealData.OverseasDate) && SimulationDate != default
    ? SimulationDate.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture)
    : RealData.OverseasDate;
var barTime = interval == 0 ? "000000" : RealData.TradeTime;
if (!DateTime.TryParseExact(barDate + barTime, "yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture,
        System.Globalization.DateTimeStyles.None, out _))
    return new ScriptResult(true, "HOLD", 0);
var barKey = interval == 0 ? barDate : $"{barDate}_{barTime}";
if (Context.TryGetValue(keyPrefix + "LastKey", out var previousKey) &&
    previousKey is string key && string.CompareOrdinal(barKey, key) < 0)
    return new ScriptResult(true, "HOLD", 0);

// 2. 최초 1회 DB 과거 봉 로드 (미래 참조 차단)
if (!Context.TryGetValue(keyPrefix + "Bars", out var barsObj) ||
    barsObj is not List<(double Open, double High, double Low, double Close, long Volume)> bars)
{
    bars = new List<(double Open, double High, double Low, double Close, long Volume)>();
    if (DbContext is not null && !string.IsNullOrWhiteSpace(Contract?.Symbol))
    {
        if (interval == 0)
        {
            var rows = DbContext.OFutureDailyBars
                .Where(x => x.Symbol == Contract.Symbol && x.Volume > 0 && x.SourceTrCode == "o3108" && x.QueryType == "0"
                         && string.Compare(x.TradeDate, barDate) < 0)
                .OrderByDescending(x => x.TradeDate)
                .Take(historyCapacity)
                .Select(x => new { x.Open, x.High, x.Low, x.Close, x.Volume })
                .ToList();
            rows.Reverse();
            foreach (var r in rows) bars.Add((r.Open, r.High, r.Low, r.Close, r.Volume));
        }
        else
        {
            var rows = DbContext.OFutureMinuteBars
                .Where(x => x.Symbol == Contract.Symbol && x.Volume > 0 && x.IntervalMinutes == interval
                         && (string.Compare(x.TradeDate, barDate) < 0
                             || (x.TradeDate == barDate && string.Compare(x.TradeTime, barTime) < 0)))
                .OrderByDescending(x => x.TradeDate).ThenByDescending(x => x.TradeTime)
                .Take(historyCapacity)
                .Select(x => new { x.Open, x.High, x.Low, x.Close, x.Volume })
                .ToList();
            rows.Reverse();
            foreach (var r in rows) bars.Add((r.Open, r.High, r.Low, r.Close, r.Volume));
        }
    }
    Context[keyPrefix + "Bars"] = bars;
    Context.Remove(keyPrefix + "LastKey");
}

// 3. 현재 봉 반영
var curOpen = double.IsFinite(RealData.Open) && RealData.Open > 0 ? RealData.Open : price;
var curHigh = Math.Max(curOpen, double.IsFinite(RealData.High) && RealData.High > 0 ? Math.Max(RealData.High, price) : price);
var curLow = Math.Min(curOpen, double.IsFinite(RealData.Low) && RealData.Low > 0 ? Math.Min(RealData.Low, price) : price);
var volume = live && RealData.TotalQuantity > 0 ? RealData.TotalQuantity : RealData.TradeQuantity;
var sameBar = Context.TryGetValue(keyPrefix + "LastKey", out var lk) && lk is string lastKey && lastKey == barKey;

if (sameBar && bars.Count > 0)
{
    var prev = bars[bars.Count - 1];
    bars[bars.Count - 1] = (prev.Open, Math.Max(prev.High, curHigh), Math.Min(prev.Low, curLow), price,
        Math.Max(prev.Volume, volume));
}
else
{
    bars.Add((curOpen, curHigh, curLow, price, volume));
    Context[keyPrefix + "LastKey"] = barKey;
}

while (bars.Count > historyCapacity)
{
    bars.RemoveAt(0);
}

// 4. 워밍업 가드
if (bars.Count < slowPeriod + 2)
{
    return new ScriptResult(true, "HOLD", 0);
}

// 5. EMA(9/21/50) 및 14봉 ATR 계산
double CalcEma(List<(double Open, double High, double Low, double Close, long Volume)> source, int period, int offset = 0)
{
    var k = 2.0 / (period + 1.0);
    double ema = 0;
    for (var i = 0; i < period; i++) ema += source[i].Close;
    ema /= period;
    for (var i = period; i < source.Count - offset; i++)
        ema = source[i].Close * k + ema * (1.0 - k);
    return ema;
}

var emaFast = CalcEma(bars, fastPeriod);
var emaMid = CalcEma(bars, midPeriod);
var emaSlow = CalcEma(bars, slowPeriod);
var prevFast = CalcEma(bars, fastPeriod, 1);
var prevSlow = CalcEma(bars, slowPeriod, 1);

var trs = new List<double>(atrPeriod);
var atrStart = Math.Max(1, bars.Count - atrPeriod);
for (var i = atrStart; i < bars.Count; i++)
{
    var hl = bars[i].High - bars[i].Low;
    var hc = Math.Abs(bars[i].High - bars[i - 1].Close);
    var lc = Math.Abs(bars[i].Low - bars[i - 1].Close);
    trs.Add(Math.Max(hl, Math.Max(hc, lc)));
}
var atr = trs.Count > 0 ? trs.Average() : 0.0;

// 실시간 전용: 메모리 호가창 잔량 비율 읽기 (읽기 전용, 리플렉션 안전 패턴)
string bookNote = string.Empty;
if (!IsSimulation && !string.IsNullOrWhiteSpace(Contract?.Symbol))
{
    var sp = typeof(ScriptResult).Assembly
        .GetType("DumbTrader.App")?
        .GetProperty("ServiceProvider")?
        .GetValue(null) as IServiceProvider;
    if (sp?.GetService(typeof(DumbTrader.Services.OFutureRealDataService))
        is DumbTrader.Services.OFutureRealDataService futureReal)
    {
        var book = futureReal.GetLatestOrderBook(Contract.Symbol);
        if (book is not null && book.TotalAskSize > 0)
        {
            var ratio = (double)book.TotalBidSize / book.TotalAskSize;
            bookNote = $" · 호가비 {ratio:F2}";
        }
    }
}

var curBar = bars[bars.Count - 1];
var prevBar = bars[bars.Count - 2];

var bullTrend = emaFast > emaMid && emaMid > emaSlow;
var bearTrend = emaFast < emaMid && emaMid < emaSlow;

var longPullbackSetup = bullTrend &&
                        prevBar.Low <= prevFast * 1.002 &&
                        prevBar.Low >= prevSlow &&
                        curBar.Close > curBar.Open &&
                        (price > prevBar.High || (prevBar.Close <= prevFast && price > emaFast));

var shortPullbackSetup = bearTrend &&
                         prevBar.High >= prevFast * 0.998 &&
                         prevBar.High <= prevSlow &&
                         curBar.Close < curBar.Open &&
                         (price < prevBar.Low || (prevBar.Close >= prevFast && price < emaFast));

// OVC 신호에는 호스트가 실시간 포지션을 주입하지 않는다.
var side = live && Context.TryGetValue(keyPrefix + "LiveSide", out var savedSide) && savedSide is string held
    ? held : PositionSide;
var alreadySignaled = Context.TryGetValue(keyPrefix + "LastSignal", out var lastSignal) && lastSignal is string last && last == barKey;

// 6. 차트 시각화 구성
var traces = new List<StrategyTraceValue>
{
    new("EMA(9)", StrategyTraceKind.Line, emaFast),
    new("EMA(21)", StrategyTraceKind.Line, emaMid),
    new("EMA(50)", StrategyTraceKind.Line, emaSlow),
    new("상승 정배열", StrategyTraceKind.Band, bullTrend ? 1 : 0, $"ATR {atr:G4}{bookNote}"),
    new("하락 역배열", StrategyTraceKind.Band, bearTrend ? 1 : 0, $"ATR {atr:G4}{bookNote}"),
    new("롱 눌림목 반등", StrategyTraceKind.Condition, longPullbackSetup ? price : null,
        longPullbackSetup ? $"EMA9={emaFast:G}, 가격={price:G}" : null),
    new("숏 되돌림 하락", StrategyTraceKind.Condition, shortPullbackSetup ? price : null,
        shortPullbackSetup ? $"EMA9={emaFast:G}, 가격={price:G}" : null)
};

int CalcEntryContracts()
{
    if (live && SeedMoney == 0) return 1;
    if (SeedMoney > 0 && double.IsFinite(SeedMoney) && Contract is { OpeningMargin: > 0 } &&
        double.IsFinite(Contract.OpeningMargin) && SeedMoney >= Contract.OpeningMargin)
    {
        var qty = (long)Math.Floor((SeedMoney * marginAllocation) / Contract.OpeningMargin);
        return (int)Math.Clamp(Math.Max(1L, qty), 1L, int.MaxValue);
    }
    return 0;
}

var entryQty = side == "FLAT" && !alreadySignaled ? CalcEntryContracts() : 0;
var exitQty = live && Context.TryGetValue(keyPrefix + "LiveQty", out var savedQty) && savedQty is int liveQty
    ? liveQty : (int)Math.Clamp(PositionQuantity, 1L, int.MaxValue);
var longTrigger = !bullTrend ? 0.0 : prevBar.Close <= prevFast ? Math.Min(emaFast, prevBar.High) : prevBar.High;
var shortTrigger = !bearTrend ? 0.0 : prevBar.Close >= prevFast ? Math.Max(emaFast, prevBar.Low) : prevBar.Low;
var exitBoundary = emaMid;
var action = "HOLD";
var count = 0;

// 7. 포지션 관리 및 진입/청산 결정
if (side == "LONG")
{
    var entry = Context.TryGetValue(keyPrefix + "Entry", out var eObj) && eObj is double se && se > 0 ? se : curOpen;
    var peak = Context.TryGetValue(keyPrefix + "Peak", out var pObj) && pObj is double spVal ? Math.Max(spVal, price) : Math.Max(curOpen, price);
    Context[keyPrefix + "Entry"] = entry;
    var entryAtr = Context.TryGetValue(keyPrefix + "EntryAtr", out var savedAtr) && savedAtr is double firstAtr && firstAtr > 0 ? firstAtr : atr;
    Context[keyPrefix + "EntryAtr"] = entryAtr;
    Context[keyPrefix + "Peak"] = peak;

    var initStop = entryAtr > 0 ? entry - initialStopAtr * entryAtr : emaMid;
    var trailStop = atr > 0 ? peak - trailingStopAtr * atr : emaMid;
    var targetPrice = entryAtr > 0 ? entry + profitTargetAtr * entryAtr : 0.0;
    exitBoundary = Math.Max(emaMid, Math.Max(initStop, trailStop));
    if (Context.TryGetValue(keyPrefix + "Stop", out var savedStop) && savedStop is double previous)
        exitBoundary = Math.Max(previous, exitBoundary);
    Context[keyPrefix + "Stop"] = exitBoundary;

    traces.Add(new("롱 손절/추적선", StrategyTraceKind.Step, exitBoundary));
    if (targetPrice > 0) traces.Add(new("롱 목표 익절선", StrategyTraceKind.Step, targetPrice));

    var hitStop = price < exitBoundary;
    var hitTarget = targetPrice > 0 && price >= targetPrice;
    if ((live || !alreadySignaled) && (hitStop || hitTarget))
    {
        action = "SELL";
        count = exitQty;
        var reason = hitTarget ? "목표 익절 도달" : "추적 손절/EMA21 이탈";
        traces.Add(new("청산 포착", StrategyTraceKind.Condition, price, $"{reason} ({price:G})"));
        Logging?.Log($"[선물 EMA눌림 롱청산] {Contract?.Symbol} · {count}계약 · {reason} · 가격={price:G}");
    }
}
else if (side == "SHORT")
{
    var entry = Context.TryGetValue(keyPrefix + "Entry", out var eObj) && eObj is double se && se > 0 ? se : curOpen;
    var trough = Context.TryGetValue(keyPrefix + "Trough", out var tObj) && tObj is double stVal ? Math.Min(stVal, price) : Math.Min(curOpen, price);
    Context[keyPrefix + "Entry"] = entry;
    var entryAtr = Context.TryGetValue(keyPrefix + "EntryAtr", out var savedAtr) && savedAtr is double firstAtr && firstAtr > 0 ? firstAtr : atr;
    Context[keyPrefix + "EntryAtr"] = entryAtr;
    Context[keyPrefix + "Trough"] = trough;

    var initStop = entryAtr > 0 ? entry + initialStopAtr * entryAtr : emaMid;
    var trailStop = atr > 0 ? trough + trailingStopAtr * atr : emaMid;
    var targetPrice = entryAtr > 0 ? entry - profitTargetAtr * entryAtr : 0.0;
    exitBoundary = Math.Min(emaMid, Math.Min(initStop, trailStop));
    if (Context.TryGetValue(keyPrefix + "Stop", out var savedStop) && savedStop is double previous)
        exitBoundary = Math.Min(previous, exitBoundary);
    Context[keyPrefix + "Stop"] = exitBoundary;

    traces.Add(new("숏 손절/추적선", StrategyTraceKind.Step, exitBoundary));
    if (targetPrice > 0) traces.Add(new("숏 목표 익절선", StrategyTraceKind.Step, targetPrice));

    var hitStop = price > exitBoundary;
    var hitTarget = targetPrice > 0 && price <= targetPrice;
    if ((live || !alreadySignaled) && (hitStop || hitTarget))
    {
        action = "BUY";
        count = exitQty;
        var reason = hitTarget ? "목표 익절 도달" : "추적 손절/EMA21 돌파";
        traces.Add(new("청산 포착", StrategyTraceKind.Condition, price, $"{reason} ({price:G})"));
        Logging?.Log($"[선물 EMA눌림 숏청산] {Contract?.Symbol} · {count}계약 · {reason} · 가격={price:G}");
    }
}
else // FLAT
{
    Context.Remove(keyPrefix + "Stop");
    Context.Remove(keyPrefix + "Entry");
    // 체결 확인 전 같은 완성봉을 다시 평가해도 진입 신호 당시의 ATR을 보존한다.
    if (!alreadySignaled) Context.Remove(keyPrefix + "EntryAtr");
    Context.Remove(keyPrefix + "Peak");
    Context.Remove(keyPrefix + "Trough");

    if (entryQty > 0 && longPullbackSetup)
    {
        action = "BUY";
        count = entryQty;
        Context[keyPrefix + "EntryAtr"] = atr;
        if (live) Context[keyPrefix + "Entry"] = price;
        if (live) Context[keyPrefix + "Peak"] = price;
        Logging?.Log($"[선물 EMA눌림 롱진입] {Contract?.Symbol} · {count}계약 · 가격={price:G} · EMA9={emaFast:G}");
    }
    else if (entryQty > 0 && shortPullbackSetup)
    {
        action = "SELL";
        count = entryQty;
        Context[keyPrefix + "EntryAtr"] = atr;
        if (live) Context[keyPrefix + "Entry"] = price;
        if (live) Context[keyPrefix + "Trough"] = price;
        Logging?.Log($"[선물 EMA눌림 숏진입] {Contract?.Symbol} · {count}계약 · 가격={price:G} · EMA9={emaFast:G}");
    }
}

if (action != "HOLD")
{
    Context[keyPrefix + "LastSignal"] = barKey;
    if (live)
    {
        Context[keyPrefix + "LiveSide"] = side != "FLAT" ? "FLAT" : action == "BUY" ? "LONG" : "SHORT";
        Context[keyPrefix + "LiveQty"] = side == "FLAT" ? count : 0;
    }
}

return new ScriptResult(true, action, count)
{
    FuturePriceLevels = new OFuturePriceLevels(longTrigger, shortTrigger, exitBoundary),
    Traces = traces
};
