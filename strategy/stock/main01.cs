/* ============================================================================
 * 전략명   : 20일 이동평균 돌파/이탈 추세추종 전략 (MA20 Crossover + ATR Trailing Stop)
 * 대상     : 국내주식 (strategy/stock/main01.cs) · 실시간 틱 & 일봉 시뮬레이션 겸용
 * 개요     : 20일 이동평균선(MA20)을 핵심 추세 기준선으로 사용하여, 단기·중기
 *            추세가 받쳐주는 구간에서 가격이 20일선을 상향 돌파할 때 매수 진입하고,
 *            20일선 하향 이탈 또는 14일 ATR 기반 추적 손절가 이탈 시 청산한다.
 *            실시간 체결 틱이 반복 유입되어도 DB의 과거 일봉과 당일 1개 봉만
 *            유지하여 20일 이동평균이 왜곡되지 않도록 설계되었다.
 * ----------------------------------------------------------------------------
 * [진입 조건 (BUY)]
 *  - 미보유 상태이며 당일(periodKey) 이미 매매 신호를 내지 않았을 것
 *  - 상향 돌파: 현재가가 MA20을 상회하고, 직전 봉 종가는 직전 MA20 이하일 것
 *  - 추세 필터: 20일선 기울기가 하락 전환되지 않았고(MA20 >= 직전 MA20 * 0.998),
 *               5일 이동평균(MA5)이 20일선의 98.5% 이상에서 모멘텀을 동반할 것
 *               (60일 데이터 확보 시 MA20 >= MA60 * 0.98 중기 추세 보조 확인)
 *  - 실시간 수급 필터: 실시간 모드에서 체결강도(cpower)가 제공될 때 90.0 이상
 *
 * [청산 조건 (SELL)]
 *  - 보유 중 청산을 우선하며 실시간에는 당일 매수 후에도 청산 허용. 청산 당일 재진입 차단.
 *  - 아래 조건 중 하나라도 충족 시 청산:
 *    1) 20일선 하향 이탈: 직전 종가 >= 직전 MA20 이었고 현재가 < MA20
 *    2) 20일선 확정 이탈: 현재가 < MA20 * 0.992 (-0.8% 버퍼 하회)
 *    3) ATR 추적 손절   : 진입 이후 최고 종가 - (2.2 * 14일 ATR) 하회
 *
 * [수량 결정 (포지션 사이징)]
 *  - 매수 수량: 가용 자본금(Context["AvailableCapital"] 또는 SeedMoney)의 95%를
 *               현재가로 나눈 주수 (자본금이 1주 가격 이상이면 최소 1주, 실시간
 *               SeedMoney=0 환경에서는 기본 1주, 시뮬레이션 잔액 부족 시 진입 보류)
 *  - 매도 수량: 현재 보유 수량(Context["PositionQuantity"] 또는 실시간 추적 수량) 전량
 *  - 시뮬레이션은 보유가 확인된 첫 봉의 시가를 진입 기준으로 삼는다.
 *  - 추적 손절선은 보유 중 낮추지 않는다.
 *
 * [사용 데이터]
 *  - DB (StockChartDatas): 최초 1회 판단 기준일(periodKey) 미만 과거 최대 80일
 *                          거래량이 양수인 일봉만 조회하여 Context에 캐싱 (미래 데이터 참조 차단)
 *  - 실시간 (RealData)   : price, open, high, low, volume, value, sign, cpower
 *  - 상태 (Context)      : 일봉 버퍼, 보유 중 최고가, 당일 신호 기록, 실시간 포지션/수량,
 *                          시뮬레이션 자동 주입 키(HasPosition, PositionQuantity, AvailableCapital)
 *
 * [차트 시각화]
 *  - Line      : 이동평균(20), 이동평균(5), 이동평균(60, 데이터 60일 이상 시)
 *  - Step      : 돌파 기준가(MA20, 미보유 시) / ATR 추적 손절가(보유 시)
 *  - Band      : 20일선 상방 추세 구간 (상승 필터 충족 시 배경 음영, 툴팁에 이격률·ATR)
 *  - Condition : 상향 돌파 / 하향 이탈 발생 시점 가격 좌표 기호 + 상세 사유 툴팁
 *  - Guide     : StockPriceLevels (MA20 기준선, 보유 시 ATR 추적 손절가 수평선)
 *
 * [주요 파라미터]
 *  - fastPeriod = 5, basePeriod = 20, longPeriod = 60, atrPeriod = 14
 *  - trailingAtrMultiple = 2.2, breakdownBuffer = 0.008, minLiveCpower = 90.0
 *  - positionAllocation = 0.95 (가용 자본 대비 투입 비율)
 * ============================================================================ */

const int historyCapacity = 80;
const int fastPeriod = 5;
const int basePeriod = 20;
const int longPeriod = 60;
const int atrPeriod = 14;
const double trailingAtrMultiple = 2.2;
const double breakdownBuffer = 0.008;
const float minLiveCpower = 90.0f;
const double positionAllocation = 0.95;
const string keyPrefix = "Main01_";

// 1. 현재 판단 기준 날짜 키 (시뮬레이션: RealData.chetime="yyyyMMdd", 실시간: KST 오늘 날짜)
var periodKey = IsSimulation ? RealData.chetime
    : DateTime.UtcNow.AddHours(9).ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture);
if (!DateTime.TryParseExact(periodKey, "yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture,
        System.Globalization.DateTimeStyles.None, out _) ||
    (Context.TryGetValue(keyPrefix + "LastPeriod", out var previousDate) &&
        previousDate is string date && string.CompareOrdinal(periodKey, date) < 0))
    return new ScriptResult(true, "HOLD", 0);

var currentPrice = RealData.price;
if (currentPrice <= 0)
{
    return new ScriptResult(true, "HOLD", 0);
}

// 2. 최초 1회 과거 일봉 적재 (미래 참조 차단 + Context 캐싱)
if (!Context.TryGetValue(keyPrefix + "DailyBars", out var barsObj) ||
    barsObj is not List<StockChartData> dailyBars)
{
    if (DbContext is not null && !string.IsNullOrWhiteSpace(Stock?.shcode))
    {
        dailyBars = DbContext.StockChartDatas
            .Where(x => x.shcode == Stock.shcode && x.jdiff_vol > 0 && string.Compare(x.date, periodKey) < 0)
            .OrderByDescending(x => x.date)
            .Take(historyCapacity)
            .Select(x => new StockChartData
            {
                shcode = x.shcode,
                date = x.date,
                open = x.open,
                high = x.high,
                low = x.low,
                close = x.close,
                jdiff_vol = x.jdiff_vol,
                value = x.value,
                sign = x.sign
            })
            .ToList();
        dailyBars.Reverse();
    }
    else if (Context.TryGetValue("ClosePrices", out var legacyObj) &&
             legacyObj is Queue<long> legacyCloses &&
             legacyCloses.Count > 0)
    {
        // 단위 테스트 등 DbContext 없이 ClosePrices 큐가 주입된 경량 환경 호환
        dailyBars = legacyCloses
            .Select(close => new StockChartData
            {
                shcode = Stock?.shcode ?? string.Empty,
                date = "00000000",
                open = close,
                high = close,
                low = close,
                close = close
            })
            .ToList();
    }
    else
    {
        dailyBars = new List<StockChartData>();
    }

    Context[keyPrefix + "DailyBars"] = dailyBars;
    Context.Remove(keyPrefix + "LastPeriod");
}

// 3. 실시간 틱 또는 시뮬레이션 봉으로 현재 일봉 갱신 (같은 날은 마지막 봉만 업데이트)
var curOpen = RealData.open > 0 ? RealData.open : currentPrice;
var curHigh = RealData.high > 0 ? Math.Max(RealData.high, currentPrice) : currentPrice;
var curLow = RealData.low > 0 ? Math.Min(RealData.low, currentPrice) : currentPrice;

var isSamePeriod = Context.TryGetValue(keyPrefix + "LastPeriod", out var lastPeriodObj) &&
                   lastPeriodObj is string lastPeriod &&
                   lastPeriod == periodKey;

if (isSamePeriod && dailyBars.Count > 0)
{
    var today = dailyBars[dailyBars.Count - 1];
    today.open = today.open > 0 ? today.open : curOpen;
    today.high = Math.Max(today.high, curHigh);
    today.low = today.low > 0 ? Math.Min(today.low, curLow) : curLow;
    today.close = currentPrice;
    today.jdiff_vol = RealData.volume > 0 ? RealData.volume : today.jdiff_vol;
    today.value = RealData.value > 0 ? RealData.value : today.value;
    today.sign = string.IsNullOrEmpty(RealData.sign) ? today.sign : RealData.sign;
}
else
{
    dailyBars.Add(new StockChartData
    {
        shcode = Stock?.shcode ?? string.Empty,
        date = periodKey,
        open = curOpen,
        high = curHigh,
        low = curLow,
        close = currentPrice,
        jdiff_vol = RealData.volume,
        value = RealData.value,
        sign = RealData.sign
    });
    Context[keyPrefix + "LastPeriod"] = periodKey;
}

while (dailyBars.Count > historyCapacity)
{
    dailyBars.RemoveAt(0);
}

// 4. 워밍업 가드 (20일 이동평균 계산에 필요한 최소 봉 수 확인)
if (dailyBars.Count < basePeriod)
{
    return new ScriptResult(true, "HOLD", 0);
}

// 5. 핵심 지표 계산 (MA5, MA20, 직전 MA20, MA60, 14일 ATR)
var ma5 = dailyBars.Skip(dailyBars.Count - fastPeriod).Average(b => (double)b.close);
var ma20 = dailyBars.Skip(dailyBars.Count - basePeriod).Average(b => (double)b.close);
double? ma60 = dailyBars.Count >= longPeriod
    ? dailyBars.Skip(dailyBars.Count - longPeriod).Average(b => (double)b.close)
    : null;

var hasPriorMa20 = dailyBars.Count >= basePeriod + 1;
var prevClose = hasPriorMa20 ? (double)dailyBars[dailyBars.Count - 2].close : (double)currentPrice;
var prevMa20 = hasPriorMa20
    ? dailyBars.Skip(dailyBars.Count - basePeriod - 1).Take(basePeriod).Average(b => (double)b.close)
    : ma20;

var trueRanges = new List<double>(atrPeriod);
var atrStart = Math.Max(1, dailyBars.Count - atrPeriod);
for (var i = atrStart; i < dailyBars.Count; i++)
{
    var hl = (double)(dailyBars[i].high - dailyBars[i].low);
    var hc = Math.Abs((double)dailyBars[i].high - dailyBars[i - 1].close);
    var lc = Math.Abs((double)dailyBars[i].low - dailyBars[i - 1].close);
    trueRanges.Add(Math.Max(hl, Math.Max(hc, lc)));
}
var atr = trueRanges.Count > 0 ? trueRanges.Average() : 0.0;

var disparityPct = ma20 > 0 ? ((double)currentPrice / ma20 - 1.0) * 100.0 : 0.0;
var ma20SlopeOk = ma20 >= prevMa20 * 0.998;
var longTrendOk = !ma60.HasValue || ma20 >= ma60.Value * 0.98;
var momentumOk = ma5 >= ma20 * 0.985;
var bullishRegime = currentPrice > ma20 && ma20SlopeOk && longTrendOk;

// 상향 돌파 / 하향 이탈 판정
var movedAboveAverage = hasPriorMa20 && currentPrice > ma20 && prevClose <= prevMa20;
var movedBelowAverage = hasPriorMa20 && currentPrice < ma20 && prevClose >= prevMa20;
var hardBreakdown = currentPrice < ma20 * (1.0 - breakdownBuffer);

// 6. 포지션 상태 및 당일 중복 신호 여부 확인
// 페이퍼 신호는 다음 틱에서 거절되거나 감량될 수 있으므로 원장을 우선한다.
var hasLedger = IsSimulation || Context.ContainsKey("PositionQuantity");
var hasPosition = hasLedger
    ? (Context.TryGetValue("HasPosition", out var posObj) && posObj is bool simPos && simPos)
    : (Context.TryGetValue(keyPrefix + "LiveHasPosition", out var liveObj) && liveObj is bool livePos && livePos);

var alreadySignaledToday = Context.TryGetValue(keyPrefix + "LastSignalPeriod", out var sigObj) &&
                           sigObj is string lastSig &&
                           lastSig == periodKey;

// 7. 차트 시각화 구성 (가격선, 기준선, 배경음영, 돌파/이탈 기호)
var levels = new List<StockStrategyPriceLevel>
{
    new("MA20 기준선", ma20)
};

var regimeDetail = !IsSimulation && RealData.cpower > 0
    ? $"이격 {disparityPct:+0.00;-0.00;0.00}% · ATR {atr:N0} · 체결강도 {RealData.cpower:F0}"
    : $"이격 {disparityPct:+0.00;-0.00;0.00}% · ATR {atr:N0}";

var traces = new List<StrategyTraceValue>
{
    new("이동평균(20)", StrategyTraceKind.Line, ma20, $"MA20 {ma20:N0} · 이격 {disparityPct:+0.00;-0.00;0.00}%"),
    new("이동평균(5)", StrategyTraceKind.Line, ma5),
    new("20일선 상방 추세", StrategyTraceKind.Band, bullishRegime ? 1 : 0, regimeDetail),
    new("상향 돌파", StrategyTraceKind.Condition, movedAboveAverage ? currentPrice : null,
        movedAboveAverage ? $"현재가 {currentPrice:N0} > MA20 {ma20:N0} ({disparityPct:+0.00;-0.00;0.00}%)" : null),
    new("하향 이탈", StrategyTraceKind.Condition, movedBelowAverage ? currentPrice : null,
        movedBelowAverage ? $"현재가 {currentPrice:N0} < MA20 {ma20:N0} ({disparityPct:+0.00;-0.00;0.00}%)" : null)
};

if (ma60.HasValue)
{
    traces.Add(new("이동평균(60)", StrategyTraceKind.Line, ma60.Value));
}

// 8. 보유 포지션 청산 및 ATR 추적 손절 판단
if (hasPosition)
{
    var highestClose = Context.TryGetValue(keyPrefix + "HighestClose", out var highObj) &&
                       highObj is double savedHigh
        ? Math.Max(savedHigh, (double)currentPrice)
        : Math.Max((double)curOpen, currentPrice);
    Context[keyPrefix + "HighestClose"] = highestClose;

    var trailingStop = atr > 0 ? highestClose - (trailingAtrMultiple * atr) : ma20 * (1.0 - breakdownBuffer);
    if (Context.TryGetValue(keyPrefix + "TrailingStop", out var previousStop) && previousStop is double floor)
        trailingStop = Math.Max(floor, trailingStop);
    if (trailingStop > 0 && double.IsFinite(trailingStop))
    {
        Context[keyPrefix + "TrailingStop"] = trailingStop;
        levels.Add(new("ATR 추적 손절 <", trailingStop));
        traces.Add(new("ATR 추적 손절가", StrategyTraceKind.Step, trailingStop));
    }

    var brokeTrailing = currentPrice < trailingStop;
    var shouldSell = (!IsSimulation || !alreadySignaledToday) && (movedBelowAverage || hardBreakdown || brokeTrailing);

    if (shouldSell)
    {
        var exitReason = brokeTrailing
            ? "ATR 추적 손절 이탈"
            : movedBelowAverage
                ? "20일선 하향 이탈"
                : "20일선 버퍼 하회";

        traces.Add(new("청산 조건 포착", StrategyTraceKind.Condition, currentPrice, exitReason));
        var positionQty = hasLedger
            ? (Context.TryGetValue("PositionQuantity", out var qtyObj) && qtyObj is long simQty && simQty > 0 ? simQty : 1L)
            : (Context.TryGetValue(keyPrefix + "LivePositionQuantity", out var lqObj) && lqObj is long liveQty && liveQty > 0 ? liveQty : 1L);
        var sellQuantity = (int)Math.Clamp(positionQty, 1L, int.MaxValue);

        Context[keyPrefix + "LastSignalPeriod"] = periodKey;
        if (!IsSimulation)
        {
            Context[keyPrefix + "LiveHasPosition"] = false;
            Context[keyPrefix + "LivePositionQuantity"] = 0L;
        }
        Logging?.Log($"[MA20 매도] {Stock?.shcode} {Stock?.hname} · {sellQuantity}주 · 사유={exitReason} · 현재가={currentPrice:N0} · MA20={ma20:N0} · 손절가={trailingStop:N0}");
        return new ScriptResult(true, "SELL", sellQuantity) { StockPriceLevels = levels, Traces = traces };
    }

    return new ScriptResult(true, "HOLD", 0) { StockPriceLevels = levels, Traces = traces };
}

// 미보유 시 추적 상태 초기화
Context.Remove(keyPrefix + "HighestClose");
Context.Remove(keyPrefix + "TrailingStop");
traces.Add(new("돌파 기준가(MA20)", StrategyTraceKind.Step, ma20));

// 9. 신규 매수 진입 판단 및 수량 계산 (실시간 체결강도는 실시간 데이터 존재 시에만 적용)
var liveFlowOk = IsSimulation || RealData.cpower <= 0 || RealData.cpower >= minLiveCpower;
var shouldBuy = !alreadySignaledToday && movedAboveAverage && ma20SlopeOk && longTrendOk && momentumOk && liveFlowOk;

if (shouldBuy)
{
    var hasCash = Context.TryGetValue("AvailableCapital", out var capObj);
    var availableCapital = !hasCash ? (double)SeedMoney :
        capObj is double cap && double.IsFinite(cap) ? cap : 0.0;

    int buyQuantity;
    if (availableCapital > 0)
    {
        var sized = (long)Math.Floor(availableCapital * positionAllocation / currentPrice);
        if (sized <= 0 && availableCapital >= currentPrice)
            sized = 1;
        buyQuantity = (int)Math.Clamp(sized, 0L, int.MaxValue);
    }
    else
    {
        // 실시간 기본 실행(SeedMoney == 0)에서는 신호 단위 1주 반환
        buyQuantity = !IsSimulation && !hasCash && SeedMoney == 0 ? 1 : 0;
    }

    if (buyQuantity > 0)
    {
        Context[keyPrefix + "LastSignalPeriod"] = periodKey;
        if (!IsSimulation)
        {
            Context[keyPrefix + "HighestClose"] = (double)currentPrice;
            Context[keyPrefix + "LiveHasPosition"] = true;
            Context[keyPrefix + "LivePositionQuantity"] = (long)buyQuantity;
        }
        Logging?.Log($"[MA20 매수] {Stock?.shcode} {Stock?.hname} · {buyQuantity}주 · 현재가={currentPrice:N0} · MA20={ma20:N0} · MA5={ma5:N0} · ATR={atr:N0}");
        return new ScriptResult(true, "BUY", buyQuantity) { StockPriceLevels = levels, Traces = traces };
    }
}

return new ScriptResult(true, "HOLD", 0) { StockPriceLevels = levels, Traces = traces };
