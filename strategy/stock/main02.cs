/* ============================================================================
 * 전략명   : 연속 등락 + RSI(5) + 볼린저 Z-Score 단기 평균회귀 전략
 * 대상     : 국내주식 (strategy/stock/main02.cs) · 실시간 틱 & 일봉 시뮬레이션 겸용
 * 개요     : 연속 하락·단기 RSI 과매도·20일 이동평균 대비 표준편차 이격도(Z-Score)를
 *            100점 만점 스코어로 합산해 단기 과매도 반등을 포착하고, 반등 과열 또는
 *            진입가 대비 고정 손절선 이탈 시 청산하는 단기 평균회귀 전략이다.
 *            같은 날짜의 실시간 체결은 당일 1개 종가로만 갱신하며 미래 데이터는
 *            참조하지 않는다.
 * ----------------------------------------------------------------------------
 * [진입 조건 (BUY)]
 *  - 미보유 상태이며 당일(periodKey) 이미 매매 신호를 내지 않았을 것
 *  - 연속 하락 일수 >= 2일 & 매수 점수(buyScore) >= 55.0점
 *    * 연속 하락 점수(최대 50점): downStreak * 15
 *    * 단기 RSI(5) 점수(최대 25점): RSI < 45일 때 (45 - RSI) / 45 * 25
 *    * 20일 이격도 점수(최대 25점): Z-Score < 0일 때 (-Z / 2.0) * 25
 *  - (실시간 전용) 체결강도(cpower)가 제공될 때 극단적 투매 구간(70 미만) 회피
 *
 * [청산 조건 (SELL)]
 *  - 보유 중 청산을 우선하며 실시간에는 당일 매수 후에도 청산 허용. 청산 당일 재진입 차단.
 *  - 아래 조건 중 하나 충족 시 보유 수량 전량 청산:
 *    1) 평균회귀 익절: 연속 상승 일수 >= 2일 & 매도 점수(sellScore) >= 55.0점
 *    2) 리스크 손절  : 현재가 <= 진입 기준가 * (1 - 5.0%)
 *
 * [수량 결정 (포지션 사이징)]
 *  - 매수 수량: 가용 자본금(Context["AvailableCapital"] 또는 SeedMoney)의 90%를
 *               현재가로 나눈 주수 (자본금이 1주 가격 이상이면 최소 1주, 실시간
 *               SeedMoney=0 환경에서는 기본 1주, 시뮬레이션 잔액 부족 시 진입 보류)
 *  - 매도 수량: 현재 보유 수량(Context["PositionQuantity"] 또는 실시간 추적 수량) 전량
 *  - 시뮬레이션은 보유가 확인된 첫 봉의 시가를 진입 기준으로 삼는다.
 *
 * [사용 데이터]
 *  - DB (StockChartDatas): 최초 1회 판단 기준일(periodKey) 미만 과거 최대 60일
 *                          거래량이 양수인 일봉 종가만 조회하여 Context에 캐싱 (미래 참조 차단)
 *  - 실시간 (RealData)   : price, chetime, cpower
 *  - 상태 (Context)      : 종가 버퍼(Main02ClosePrices), 진입가, 당일 신호 기록,
 *                          지표 스냅샷, 시뮬레이션 자동 주입 키(HasPosition,
 *                          PositionQuantity, AvailableCapital)
 *
 * [차트 시각화]
 *  - Line      : 이동평균(20), 볼린저 상단(2σ), 볼린저 하단(2σ)
 *  - Step      : 평균 회귀 목표선(미보유 시) / 손절 기준가(보유 시)
 *  - Band      : 매수 조건 충족 / 매도 조건 충족 (충족 구간 음영 + 점수·RSI·Z 툴팁)
 *  - Condition : 과매도 매수 포착 / 청산 조건 발생 시점 가격 좌표 기호 + 상세 툴팁
 *  - Guide     : StockPriceLevels (평균 회귀선 MA20, 볼린저 하단, 보유 시 손절 기준)
 *
 * [주요 파라미터]
 *  - rsiPeriod = 5, movingAveragePeriod = 20, signalThreshold = 55.0
 *  - stopLossPercent = 0.05, positionAllocation = 0.90, minLiveCpower = 70.0
 * ============================================================================ */

const int historyCapacity = 60;
const int minimumHistoryCount = 20;
const int rsiPeriod = 5;
const int movingAveragePeriod = 20;
const double signalThreshold = 55.0;
const double stopLossPercent = 0.05;
const double positionAllocation = 0.90;
const float minLiveCpower = 70.0f;

// 1. 판단 기준 날짜 키 (시뮬레이션: RealData.chetime="yyyyMMdd", 실시간: KST 오늘 날짜)
var periodKey = IsSimulation ? RealData.chetime
    : DateTime.UtcNow.AddHours(9).ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture);
if (!DateTime.TryParseExact(periodKey, "yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture,
        System.Globalization.DateTimeStyles.None, out _) ||
    (Context.TryGetValue("Main02LastPeriodKey", out var previousDate) &&
        previousDate is string date && string.CompareOrdinal(periodKey, date) < 0))
    return new ScriptResult(true, "HOLD", 0);

var currentPrice = RealData.price;
if (currentPrice <= 0)
{
    Context["Main02BuyScore"] = 0.0;
    Context["Main02SellScore"] = 0.0;
    return new ScriptResult(true, "HOLD", 0);
}

// 2. 최초 1회 현재 판단 시점보다 과거인 일봉 종가만 적재 (미래 데이터 참조 차단)
if (!Context.TryGetValue("Main02ClosePrices", out var closePricesValue) ||
    closePricesValue is not List<long> closePrices)
{
    if (DbContext is not null && !string.IsNullOrWhiteSpace(Stock?.shcode))
    {
        closePrices = DbContext.StockChartDatas
            .Where(x => x.shcode == Stock.shcode && x.jdiff_vol > 0 && string.Compare(x.date, periodKey) < 0)
            .OrderByDescending(x => x.date)
            .Take(historyCapacity)
            .Select(x => x.close)
            .ToList();
        closePrices.Reverse();
    }
    else
    {
        closePrices = new List<long>();
    }

    Context["Main02ClosePrices"] = closePrices;
    Context.Remove("Main02LastPeriodKey");
}

// 3. 같은 날짜의 실시간 체결은 오늘의 마지막 종가만 갱신
var isSamePeriod = Context.TryGetValue("Main02LastPeriodKey", out var lastPeriodValue) &&
                   lastPeriodValue is string lastPeriodKey &&
                   lastPeriodKey == periodKey;

if (isSamePeriod && closePrices.Count > 0)
{
    closePrices[closePrices.Count - 1] = currentPrice;
}
else
{
    closePrices.Add(currentPrice);
    Context["Main02LastPeriodKey"] = periodKey;
}

while (closePrices.Count > historyCapacity)
{
    closePrices.RemoveAt(0);
}

// 4. 워밍업 가드
if (closePrices.Count < minimumHistoryCount)
{
    Context["Main02BuyScore"] = 0.0;
    Context["Main02SellScore"] = 0.0;
    return new ScriptResult(true, "HOLD", 0);
}

// 5. 연속 등락 일수 계산
var upStreak = 0;
var downStreak = 0;
for (var i = closePrices.Count - 1; i > 0; i--)
{
    if (closePrices[i] > closePrices[i - 1])
    {
        if (downStreak > 0) break;
        upStreak++;
    }
    else if (closePrices[i] < closePrices[i - 1])
    {
        if (upStreak > 0) break;
        downStreak++;
    }
    else
    {
        break;
    }
}

// 6. 단기 RSI(5) 계산
var rsiChangeCount = Math.Min(rsiPeriod, closePrices.Count - 1);
double totalGain = 0;
double totalLoss = 0;
for (var i = closePrices.Count - rsiChangeCount; i < closePrices.Count; i++)
{
    var change = closePrices[i] - closePrices[i - 1];
    if (change > 0) totalGain += change;
    else totalLoss -= change;
}

double rsi;
if (totalGain == 0 && totalLoss == 0)
    rsi = 50.0;
else if (totalLoss == 0)
    rsi = 100.0;
else
{
    var relativeStrength = totalGain / totalLoss;
    rsi = 100.0 - (100.0 / (1.0 + relativeStrength));
}

// 7. 20일 이동평균, 표준편차(볼린저 2σ), Z-Score 계산
var movingAverageValues = closePrices
    .Skip(Math.Max(0, closePrices.Count - movingAveragePeriod))
    .Select(x => (double)x)
    .ToList();
var movingAverage = movingAverageValues.Average();
var variance = movingAverageValues
    .Select(x => (x - movingAverage) * (x - movingAverage))
    .Average();
var standardDeviation = Math.Sqrt(variance);
var upperBand = movingAverage + (2.0 * standardDeviation);
var lowerBand = Math.Max(0.0, movingAverage - (2.0 * standardDeviation));
var zScore = standardDeviation > 0
    ? (currentPrice - movingAverage) / standardDeviation
    : 0.0;

// 8. 평균회귀 매수/매도 점수 산출 (연속일수 50 + RSI 25 + 이격도 25 = 100점)
var buyStreakScore = Math.Min(50.0, downStreak * 15.0);
var sellStreakScore = Math.Min(50.0, upStreak * 15.0);
var buyRsiScore = rsi < 45.0 ? Math.Min(25.0, (45.0 - rsi) / 45.0 * 25.0) : 0.0;
var sellRsiScore = rsi > 55.0 ? Math.Min(25.0, (rsi - 55.0) / 45.0 * 25.0) : 0.0;
var buyDeviationScore = zScore < 0 ? Math.Min(25.0, -zScore / 2.0 * 25.0) : 0.0;
var sellDeviationScore = zScore > 0 ? Math.Min(25.0, zScore / 2.0 * 25.0) : 0.0;

var buyScore = Math.Min(100.0, buyStreakScore + buyRsiScore + buyDeviationScore);
var sellScore = Math.Min(100.0, sellStreakScore + sellRsiScore + sellDeviationScore);

Context["Main02BuyScore"] = buyScore;
Context["Main02SellScore"] = sellScore;
Context["Main02Rsi"] = rsi;
Context["Main02ZScore"] = zScore;
Context["Main02UpStreak"] = upStreak;
Context["Main02DownStreak"] = downStreak;

// 9. 포지션 상태 및 중복 신호 여부 확인
// 페이퍼 신호는 다음 틱에서 거절되거나 감량될 수 있으므로 원장을 우선한다.
var hasLedger = IsSimulation || Context.ContainsKey("PositionQuantity");
var hasPosition = hasLedger
    ? (Context.TryGetValue("HasPosition", out var positionValue) && positionValue is bool position && position)
    : (Context.TryGetValue("Main02LiveHasPosition", out var livePosObj) && livePosObj is bool livePos && livePos);

var alreadySignaledToday = Context.TryGetValue("Main02LastSignalPeriod", out var signalPeriodValue) &&
                           signalPeriodValue is string signalPeriod &&
                           signalPeriod == periodKey;

var liveFlowOk = IsSimulation || RealData.cpower <= 0 || RealData.cpower >= minLiveCpower;
var buySetup = downStreak >= 2 && buyScore >= signalThreshold && liveFlowOk;
var sellSetup = upStreak >= 2 && sellScore >= signalThreshold;

// 10. 차트 시각화 구성 (가격선, 볼린저 밴드, 배경 음영, 조건 기호, 수평 가이드선)
var levels = new List<StockStrategyPriceLevel>
{
    new("평균 회귀선(MA20)", movingAverage)
};
if (lowerBand > 0 && standardDeviation > 0)
{
    levels.Add(new("볼린저 하단(2σ)", lowerBand));
}

var traces = new List<StrategyTraceValue>
{
    new("이동평균(20)", StrategyTraceKind.Line, movingAverage, $"MA20 {movingAverage:N0} · RSI {rsi:F1} · Z {zScore:+0.00;-0.00;0.00}"),
    new("매수 조건 충족", StrategyTraceKind.Band, buySetup ? 1 : 0, $"매수 {buyScore:F1}/{signalThreshold} · 하락 {downStreak}일 · RSI {rsi:F1} · Z {zScore:F2}"),
    new("매도 조건 충족", StrategyTraceKind.Band, sellSetup ? 1 : 0, $"매도 {sellScore:F1}/{signalThreshold} · 상승 {upStreak}일 · RSI {rsi:F1} · Z {zScore:F2}")
};

if (standardDeviation > 0)
{
    traces.Add(new("볼린저 상단(2σ)", StrategyTraceKind.Line, upperBand));
    traces.Add(new("볼린저 하단(2σ)", StrategyTraceKind.Line, lowerBand));
}

// 11. 보유 포지션 관리 (평균회귀 익절 또는 고정 손절)
if (hasPosition)
{
    var entryPrice = Context.TryGetValue("PaperEntryPrice", out var paper) && paper is double filled && filled > 0
        ? filled
        : Context.TryGetValue("Main02EntryPrice", out var entryObj) && entryObj is double savedEntry && savedEntry > 0
        ? savedEntry
        : (double)(IsSimulation && RealData.open > 0 ? RealData.open : currentPrice);
    Context["Main02EntryPrice"] = entryPrice;

    var stopLossPrice = entryPrice * (1.0 - stopLossPercent);
    levels.Add(new("손절 기준 <", stopLossPrice));
    traces.Add(new("손절 기준가", StrategyTraceKind.Step, stopLossPrice));

    var hitStopLoss = currentPrice <= stopLossPrice;
    var exitTriggered = sellSetup || hitStopLoss;
    traces.Add(new("청산 조건 포착", StrategyTraceKind.Condition, exitTriggered ? currentPrice : null,
        hitStopLoss
            ? $"손절 이탈({currentPrice:N0} <= {stopLossPrice:N0})"
            : sellSetup
                ? $"평균회귀 매도(점수={sellScore:F1}, RSI={rsi:F1}, Z={zScore:F2})"
                : null));

    if ((!IsSimulation || !alreadySignaledToday) && exitTriggered)
    {
        var positionQty = hasLedger
            ? (Context.TryGetValue("PositionQuantity", out var qtyObj) && qtyObj is long simQty && simQty > 0 ? simQty : 1L)
            : (Context.TryGetValue("Main02LivePositionQuantity", out var lqObj) && lqObj is long liveQty && liveQty > 0 ? liveQty : 1L);
        var sellQuantity = (int)Math.Clamp(positionQty, 1L, int.MaxValue);
        var exitReason = hitStopLoss ? "고정 손절(-5%)" : "평균회귀 과열";

        Context["Main02LastSignalPeriod"] = periodKey;
        Context["Main02LastSignal"] = "SELL";
        if (!IsSimulation)
        {
            Context["Main02LiveHasPosition"] = false;
            Context["Main02LivePositionQuantity"] = 0L;
        }
        Logging?.Log($"[평균회귀 매도] {Stock?.shcode} {Stock?.hname} · {sellQuantity}주 · 사유={exitReason} · 점수={sellScore:F1} · 연속상승={upStreak} · RSI={rsi:F1} · Z={zScore:F2}");
        return new ScriptResult(true, "SELL", sellQuantity) { StockPriceLevels = levels, Traces = traces };
    }

    return new ScriptResult(true, "HOLD", 0) { StockPriceLevels = levels, Traces = traces };
}

// 미보유 시 진입 기준가 초기화 및 목표선 표시
Context.Remove("Main02EntryPrice");
traces.Add(new("평균 회귀 목표선", StrategyTraceKind.Step, movingAverage));
traces.Add(new("과매도 매수 포착", StrategyTraceKind.Condition, buySetup ? currentPrice : null,
    buySetup ? $"점수={buyScore:F1} · 하락={downStreak}일 · RSI={rsi:F1} · Z={zScore:F2}" : null));

// 12. 신규 매수 진입 및 수량 결정 (하루 1회 제한)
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
        Context["Main02LastSignalPeriod"] = periodKey;
        Context["Main02LastSignal"] = "BUY";
        if (!IsSimulation)
        {
            Context["Main02EntryPrice"] = (double)currentPrice;
            Context["Main02LiveHasPosition"] = true;
            Context["Main02LivePositionQuantity"] = (long)buyQuantity;
        }
        Logging?.Log($"[평균회귀 매수] {Stock?.shcode} {Stock?.hname} · {buyQuantity}주 · 점수={buyScore:F1} · 연속하락={downStreak} · RSI={rsi:F1} · Z={zScore:F2}");
        return new ScriptResult(true, "BUY", buyQuantity) { StockPriceLevels = levels, Traces = traces };
    }
}

return new ScriptResult(true, "HOLD", 0) { StockPriceLevels = levels, Traces = traces };
