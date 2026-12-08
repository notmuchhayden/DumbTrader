/* ============================================================================
 * 전략 ID  : range (박스권 단기 매매)
 * 대상     : 국내주식 / 해외선물 · 10분봉 · 매수 진입 & 롱 보유 관리
 * 개요     : 뚜렷한 지지·저항이 형성된 20봉 박스권의 하단 20% 구간에서 매수하고,
 *            상단 20% 저항 구간 도달 시 익절하거나 박스 하단 이탈 시 손절한다.
 * ----------------------------------------------------------------------------
 * [진입 조건 (EnterLong)]
 *  - CanEnterLong == true, 미보유, 미체결 없음, 스프레드 <= 0.5%, 장중 국내주식 15:10 이전
 *  - 직전 20봉 박스폭 > TickSize * 4
 *  - 종가가 박스 하단 ~ 하단+20% 구간에 위치
 *
 * [청산 / 호스트 보호 조건]
 *  - 스크립트 청산: 종가 < 박스 하단(손절) 또는 종가 >= 박스 상단-20%(익절)
 *  - 호스트 보호  : stopLossPrice = 하단 - 박스폭*15%, trailingStopPercent = 1.8%, allocationHint = 0.85
 *
 * [차트 시각화 (Trace)]
 *  - Step      : 박스 상단(20), 박스 하단(20), 익절 목표선(상단 20%)
 *  - Band      : 박스 하단 매수 구간 (박스폭% 툴팁)
 *  - Condition : 박스 하단 매수 / 박스 상단 익절·하단 손절
 * ============================================================================ */

if (Bars.Length < 21 || PendingBuy > 0 || PendingSell > 0)
    return null;

var latest = Bars[^1];
var close = latest.Close;
if (close <= 0)
    return null;

var previous = Bars.Skip(Bars.Length - 21).Take(20).ToArray();
var lower = previous.Min(bar => bar.Low);
var upper = previous.Max(bar => bar.High);
var width = upper - lower;
if (width <= TickSize * 4)
    return null;

var buyCeiling = lower + width * 0.2m;
var sellFloor = upper - width * 0.2m;
var widthPct = lower > 0 ? width / lower * 100m : 0m;
var inBuyZone = close >= lower && close <= buyCeiling;

Trace("박스 상단(20)", StrategyTraceKind.Step, upper);
Trace("박스 하단(20)", StrategyTraceKind.Step, lower);
Trace("익절 목표선", StrategyTraceKind.Step, sellFloor);
Trace("박스 하단 매수구간", StrategyTraceKind.Band, inBuyZone ? 1m : 0m, $"박스폭 {widthPct:F2}%");

if (LongQuantity > 0 && SellableQuantity > 0 && (close < lower || close >= sellFloor))
{
    var reason = close >= sellFloor ? "박스 상단 익절" : "박스 하단 이탈 손절";
    Trace("박스 청산", StrategyTraceKind.Condition, close, $"{reason} ({close:G8})");
    return ExitLong(tag: "range-exit");
}

var isIntraday = (latest.ClosedAt - Bars[^2].ClosedAt) <= TimeSpan.FromHours(1);
var kst = latest.ClosedAt.ToOffset(TimeSpan.FromHours(9)).TimeOfDay;
var closingWindow = IsStock && isIntraday && kst >= new TimeSpan(15, 10, 0) && kst <= new TimeSpan(15, 35, 0);
var entryGuardOk = (SpreadPercent is null or <= 0.5m) && !closingWindow;

if (CanEnterLong && LongQuantity == 0 && ShortQuantity == 0 && entryGuardOk && inBuyZone)
{
    var stop = lower - width * 0.15m;
    var safeStop = stop > 0 && stop < close ? stop : close * 0.985m;
    Trace("박스 하단 매수 진입", StrategyTraceKind.Condition, close, $"박스폭 {widthPct:F2}% · 손절 {safeStop:G8}");
    return EnterLong(stopLossPrice: safeStop, trailingStopPercent: 1.8m, allocationHint: 0.85m, tag: "range-buy");
}

return null;
