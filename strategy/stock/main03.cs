/* ============================================================================
 * 전략명   : CTA 시계열 모멘텀 추세추종 전략 (MA50/200 + 55일 돈치안 + 3 ATR 손절)
 * 대상     : 국내주식 (strategy/stock/main03.cs) · 실시간 틱 & 일봉 시뮬레이션 겸용
 * 개요     : 기관·CTA(상품투자자문사)에서 널리 사용하는 중장기 추세추종(Time-Series
 *            Momentum) 전략이다. 50일/200일 이동평균 정배열로 장기 상승 추세를
 *            확인한 뒤 55일 돈치안 신고가 돌파 시 매수 진입하고, 20일 저가 이탈·
 *            3 ATR 추적 손절·장기 추세 하락 전환 중 하나 발생 시 전량 청산한다.
 * ----------------------------------------------------------------------------
 * [진입 조건 (BUY)]
 *  - 미보유 상태이며 당일(periodKey) 이미 매매 신호를 내지 않았을 것
 *  - 장기 상승 추세: MA(50) > MA(200) && 현재가 > MA(200)
 *  - 55일 돈치안 상단 돌파: 현재가 > 직전 55거래일 최고가 (당일 제외)
 *  - (실시간 전용) 체결강도(cpower)가 제공될 때 95.0 이상
 *
 * [청산 조건 (SELL)]
 *  - 보유 중 청산을 우선하며 실시간에는 당일 매수 후에도 청산 허용. 청산 당일 재진입 차단.
 *  - 아래 조건 중 하나라도 충족 시 보유 수량 전량 청산:
 *    1) ATR 추적 손절   : 현재가 < 진입 후 최고 종가 - (3.0 * 20일 ATR)
 *    2) 20일 저가 이탈  : 현재가 < 직전 20거래일 최저가 (당일 제외)
 *    3) 장기 추세 이탈  : MA(50) < MA(200) (데드크로스)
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
 *  - DB (StockChartDatas): 최초 1회 판단 기준일(periodKey) 미만 과거 최대 260일
 *                          거래량이 양수인 일봉 OHLCV 로드 후 Context에 캐싱 (미래 참조 차단)
 *  - 실시간 (RealData)   : price, open, high, low, volume, value, sign, cpower
 *  - 상태 (Context)      : 일봉 버퍼(Main03DailyBars), 보유 중 최고종가, 추적 손절가,
 *                          당일 신호 기록, 시뮬레이션 자동 주입 키(HasPosition,
 *                          PositionQuantity, AvailableCapital)
 *
 * [차트 시각화]
 *  - Line      : 이동평균(50), 이동평균(200)
 *  - Step      : 돌파 기준가(55일 고가), 이탈 기준가(20일 저가), 보유 시 ATR 추적 손절가
 *  - Band      : 장기 상승 추세 (MA50 > MA200 & 현재가 > MA200 구간 음영 + 추세강도·ATR)
 *  - Condition : 55일 고점 돌파(진입), 청산 조건 포착(손절/이탈) 시점 기호 + 상세 툴팁
 *  - Guide     : StockPriceLevels (Buy breakout >, Sell breakdown <, 보유 시 Trailing stop <)
 *
 * [주요 파라미터]
 *  - fastMovingAverageDays = 50, slowMovingAverageDays = 200
 *  - entryBreakoutDays = 55, exitBreakoutDays = 20, atrDays = 20
 *  - trailingAtrMultiple = 3.0, positionAllocation = 0.95, minLiveCpower = 95.0
 * ============================================================================ */

const int historyCapacity = 260;
const int fastMovingAverageDays = 50;
const int slowMovingAverageDays = 200;
const int entryBreakoutDays = 55;
const int exitBreakoutDays = 20;
const int atrDays = 20;
const double trailingAtrMultiple = 3.0;
const double positionAllocation = 0.95;
const float minLiveCpower = 95.0f;

// 1. 판단 기준 날짜 키 (시뮬레이션: RealData.chetime="yyyyMMdd", 실시간: KST 오늘 날짜)
var periodKey = IsSimulation ? RealData.chetime
    : DateTime.UtcNow.AddHours(9).ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture);
if (!DateTime.TryParseExact(periodKey, "yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture,
        System.Globalization.DateTimeStyles.None, out _) ||
    (Context.TryGetValue("Main03LastPeriodKey", out var previousDate) &&
        previousDate is string date && string.CompareOrdinal(periodKey, date) < 0))
    return new ScriptResult(true, "HOLD", 0);

var currentPrice = RealData.price;
if (currentPrice <= 0)
{
    Context["Main03Ready"] = false;
    return new ScriptResult(true, "HOLD", 0);
}

// 2. 최초 1회 현재 판단 시점보다 과거인 일봉만 로드 (미래 데이터 참조 방지)
if (!Context.TryGetValue("Main03DailyBars", out var dailyBarsValue) ||
    dailyBarsValue is not List<StockChartData> dailyBars)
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
    else
    {
        dailyBars = new List<StockChartData>();
    }

    Context["Main03DailyBars"] = dailyBars;
    Context.Remove("Main03LastPeriodKey");
}

// 3. 실시간 틱은 새 봉을 만들지 않고 오늘 일봉만 갱신
var currentOpen = RealData.open > 0 ? RealData.open : currentPrice;
var currentHigh = RealData.high > 0 ? Math.Max(RealData.high, currentPrice) : currentPrice;
var currentLow = RealData.low > 0 ? Math.Min(RealData.low, currentPrice) : currentPrice;

var isSamePeriod = Context.TryGetValue("Main03LastPeriodKey", out var lastPeriodValue) &&
                   lastPeriodValue is string lastPeriodKey &&
                   lastPeriodKey == periodKey;

if (isSamePeriod && dailyBars.Count > 0)
{
    var today = dailyBars[dailyBars.Count - 1];
    today.open = today.open > 0 ? today.open : currentOpen;
    today.high = Math.Max(today.high, currentHigh);
    today.low = today.low > 0 ? Math.Min(today.low, currentLow) : currentLow;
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
        open = currentOpen,
        high = currentHigh,
        low = currentLow,
        close = currentPrice,
        jdiff_vol = RealData.volume,
        value = RealData.value,
        sign = RealData.sign
    });
    Context["Main03LastPeriodKey"] = periodKey;
}

while (dailyBars.Count > historyCapacity)
{
    dailyBars.RemoveAt(0);
}

// 4. 워밍업 가드 (200일 이동평균 계산에 필요한 최소 봉 수 확인)
if (dailyBars.Count < slowMovingAverageDays)
{
    Context["Main03Ready"] = false;
    return new ScriptResult(true, "HOLD", 0);
}

Context["Main03Ready"] = true;

// 5. 핵심 지표 계산 (MA50, MA200, 55일 고점, 20일 저점, 20일 ATR)
var fastAverage = dailyBars
    .Skip(dailyBars.Count - fastMovingAverageDays)
    .Average(x => (double)x.close);
var slowAverage = dailyBars
    .Skip(dailyBars.Count - slowMovingAverageDays)
    .Average(x => (double)x.close);

// 진입·청산 돌파선은 오늘 봉을 제외한 과거 데이터만 사용
var priorBars = dailyBars.Take(dailyBars.Count - 1).ToList();
var entryHigh = priorBars
    .Skip(Math.Max(0, priorBars.Count - entryBreakoutDays))
    .Max(x => (double)x.high);
var exitLow = priorBars
    .Skip(Math.Max(0, priorBars.Count - exitBreakoutDays))
    .Min(x => (double)x.low);

// 갭을 반영한 Wilder True Range의 최근 20일 단순 평균으로 ATR 계산
var trueRanges = new List<double>(atrDays);
var atrStartIndex = Math.Max(1, dailyBars.Count - atrDays);
for (var i = atrStartIndex; i < dailyBars.Count; i++)
{
    var highLow = (double)dailyBars[i].high - dailyBars[i].low;
    var highPreviousClose = Math.Abs(dailyBars[i].high - (double)dailyBars[i - 1].close);
    var lowPreviousClose = Math.Abs(dailyBars[i].low - (double)dailyBars[i - 1].close);
    trueRanges.Add(Math.Max(highLow, Math.Max(highPreviousClose, lowPreviousClose)));
}

var atr = trueRanges.Count > 0 ? trueRanges.Average() : 0.0;
var trendStrengthPercent = slowAverage > 0
    ? (fastAverage / slowAverage - 1.0) * 100.0
    : 0.0;

Context["Main03FastAverage"] = fastAverage;
Context["Main03SlowAverage"] = slowAverage;
Context["Main03EntryHigh"] = entryHigh;
Context["Main03ExitLow"] = exitLow;
Context["Main03Atr"] = atr;
Context["Main03TrendStrengthPercent"] = trendStrengthPercent;

// 6. 포지션 상태 및 당일 중복 신호 여부 확인
// 페이퍼 신호는 다음 틱에서 거절되거나 감량될 수 있으므로 원장을 우선한다.
var hasLedger = IsSimulation || Context.ContainsKey("PositionQuantity");
var hasPosition = hasLedger
    ? (Context.TryGetValue("HasPosition", out var positionValue) && positionValue is bool position && position)
    : (Context.TryGetValue("Main03LiveHasPosition", out var liveObj) && liveObj is bool livePos && livePos);

var alreadySignaledToday = Context.TryGetValue("Main03LastSignalPeriod", out var signalPeriodValue) &&
                           signalPeriodValue is string signalPeriod &&
                           signalPeriod == periodKey;

var longTermUptrend = fastAverage > slowAverage && currentPrice > slowAverage;

// 7. 차트 시각화 구성 (추세선, 돌파/이탈 기준선, 상승 추세 음영)
var levels = new List<StockStrategyPriceLevel>
{
    new("Buy breakout >", entryHigh),
    new("Sell breakdown <", exitLow)
};

var traces = new List<StrategyTraceValue>
{
    new("이동평균(50)", StrategyTraceKind.Line, fastAverage, $"추세강도 {trendStrengthPercent:+0.00;-0.00;0.00}%"),
    new("이동평균(200)", StrategyTraceKind.Line, slowAverage, $"ATR(20) {atr:N0}"),
    new("돌파 기준가", StrategyTraceKind.Step, entryHigh),
    new("이탈 기준가", StrategyTraceKind.Step, exitLow),
    new("장기 상승 추세", StrategyTraceKind.Band, longTermUptrend ? 1 : 0, $"추세강도 {trendStrengthPercent:+0.00;-0.00;0.00}% · ATR {atr:N0}")
};

// 8. 보유 포지션 관리 (20일 이탈 / 3 ATR 추적 손절 / 장기 추세 이탈)
if (hasPosition)
{
    var highestClose = Context.TryGetValue("Main03HighestClose", out var highestCloseValue) &&
                       highestCloseValue is double savedHighestClose
        ? Math.Max(savedHighestClose, (double)currentPrice)
        : Math.Max((double)currentOpen, currentPrice);
    Context["Main03HighestClose"] = highestClose;

    var trailingStop = atr > 0 ? highestClose - (trailingAtrMultiple * atr) : 0.0;
    if (Context.TryGetValue("Main03TrailingStop", out var previousStop) && previousStop is double floor)
        trailingStop = Math.Max(floor, trailingStop);
    if (trailingStop > 0)
    {
        Context["Main03TrailingStop"] = trailingStop;
        levels.Add(new("Trailing stop <", trailingStop));
        traces.Add(new("ATR 추적 손절가", StrategyTraceKind.Step, trailingStop));
    }

    var brokeExitLow = currentPrice < exitLow;
    var brokeTrailingStop = currentPrice < trailingStop;
    var lostLongTermTrend = fastAverage < slowAverage;
    var exitTriggered = brokeExitLow || brokeTrailingStop || lostLongTermTrend;

    var exitReason = brokeTrailingStop
        ? "ATR 추적 손절"
        : brokeExitLow
            ? "20일 저가 이탈"
            : "장기 추세 하락 전환";

    traces.Add(new("청산 조건 포착", StrategyTraceKind.Condition, exitTriggered ? currentPrice : null,
        exitTriggered ? $"{exitReason} · 현재가 {currentPrice:N0}" : null));

    if ((!IsSimulation || !alreadySignaledToday) && exitTriggered)
    {
        var positionQty = hasLedger
            ? (Context.TryGetValue("PositionQuantity", out var qtyObj) && qtyObj is long simQty && simQty > 0 ? simQty : 1L)
            : (Context.TryGetValue("Main03LivePositionQuantity", out var lqObj) && lqObj is long liveQty && liveQty > 0 ? liveQty : 1L);
        var sellQuantity = (int)Math.Clamp(positionQty, 1L, int.MaxValue);

        Context["Main03LastSignalPeriod"] = periodKey;
        Context["Main03LastSignal"] = "SELL";
        Context["Main03LastExitReason"] = exitReason;
        if (!IsSimulation)
        {
            Context["Main03LiveHasPosition"] = false;
            Context["Main03LivePositionQuantity"] = 0L;
        }
        Logging?.Log($"[추세추종 매도] {Stock?.shcode} {Stock?.hname} · {sellQuantity}주 · 사유={exitReason} · 가격={currentPrice:N0} · ATR={atr:F1}");
        return new ScriptResult(true, "SELL", sellQuantity) { StockPriceLevels = levels, Traces = traces };
    }

    return new ScriptResult(true, "HOLD", 0) { StockPriceLevels = levels, Traces = traces };
}

// 미보유 시 추적 상태 초기화
Context.Remove("Main03HighestClose");
Context.Remove("Main03TrailingStop");

// 9. 신규 매수 진입 판단 및 수량 계산
var brokeEntryHigh = currentPrice > entryHigh;
var liveFlowOk = IsSimulation || RealData.cpower <= 0 || RealData.cpower >= minLiveCpower;
var buySetup = longTermUptrend && brokeEntryHigh && liveFlowOk;

traces.Add(new("55일 고점 돌파", StrategyTraceKind.Condition, buySetup ? currentPrice : null,
    buySetup ? $"현재가 {currentPrice:N0} > 55일고가 {entryHigh:N0} · 추세 {trendStrengthPercent:+0.00;-0.00;0.00}%" : null));

if (!alreadySignaledToday && buySetup)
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
        Context["Main03LastSignalPeriod"] = periodKey;
        Context["Main03LastSignal"] = "BUY";
        if (!IsSimulation)
        {
            Context["Main03HighestClose"] = (double)currentPrice;
            Context["Main03LiveHasPosition"] = true;
            Context["Main03LivePositionQuantity"] = (long)buyQuantity;
        }
        Logging?.Log($"[추세추종 매수] {Stock?.shcode} {Stock?.hname} · {buyQuantity}주 · 가격={currentPrice:N0} · 55일고가={entryHigh:N0} · 추세강도={trendStrengthPercent:F2}%");
        return new ScriptResult(true, "BUY", buyQuantity) { StockPriceLevels = levels, Traces = traces };
    }
}

return new ScriptResult(true, "HOLD", 0) { StockPriceLevels = levels, Traces = traces };
