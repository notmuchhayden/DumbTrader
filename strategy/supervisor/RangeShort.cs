/* ============================================================================
 * 전략 ID  : range-short (해외선물 박스권 상단 매도)
 * 대상     : 해외선물 전용 · 10분봉 · 매도 진입 & 숏 보유 관리
 * 개요     : 해외선물 횡보(20봉 박스권)의 상단 20% 저항 구간에서 숏 진입하고,
 *            하단 20% 구간 도달 시 익절하거나 박스 상단 돌파 시 손절한다.
 * ----------------------------------------------------------------------------
 * [진입 조건 (EnterShort)]
 *  - CanEnterShort == true, 미보유, 미체결 없음, 스프레드 미제공 또는 0.5% 이하
 *  - 직전 20봉 박스폭 > TickSize * 4, 음봉이며 직전 종가보다 하락
 *  - 지정가도 진입 구간 안에 있고 목표까지 최소 4틱 및 초기 손절폭 이상
 *  - 종가가 박스 상단-20% ~ 박스 상단 구간에 위치
 *  - 손절가와 지정가는 양수이며 손절가는 종가와 매도 지정가보다 높아야 한다.
 *
 * [청산 / 호스트 보호 조건]
 *  - 스크립트 청산: 종가 > 박스 상단(손절) 또는 종가 <= 박스 하단+20%(익절)
 *  - 호스트 보호  : stopLossPrice = 상단 + 박스폭*15%, trailingStopPercent = 1.8%, allocationHint = 0.85
 *
 * [차트 시각화 (Trace)]
 *  - Step      : 박스 상단(20), 박스 하단(20), 숏 익절 목표선(하단 20%)
 *  - Band      : 박스 상단 매도 구간 (박스폭% 툴팁)
 *  - Condition : 박스 상단 숏 진입 / 박스 하단 익절·상단 손절
 * ============================================================================ */

if (Bars.Length < 21 || PendingBuy > 0 || PendingSell > 0)
    return WaitForEntry(PendingBuy > 0 || PendingSell > 0 ? "미체결 주문" : $"완성봉 부족 {Bars.Length}/21");

var close = Bars[^1].Close;
if (close <= 0)
    return WaitForEntry("유효하지 않은 종가");

var previous = Bars.Skip(Bars.Length - 21).Take(20).ToArray();
var lower = previous.Min(bar => bar.Low);
var upper = previous.Max(bar => bar.High);
var width = upper - lower;

var sellFloor = upper - width * 0.2m;
var buyTarget = lower + width * 0.2m;
var widthPct = lower > 0 ? width / lower * 100m : 0m;
var inSellZone = close <= upper && close >= sellFloor;

Trace("박스 상단(20)", StrategyTraceKind.Step, upper);
Trace("박스 하단(20)", StrategyTraceKind.Step, lower);
Trace("숏 익절 목표선", StrategyTraceKind.Step, buyTarget);
Trace("박스 상단 매도구간", StrategyTraceKind.Band, inSellZone ? 1m : 0m, $"박스폭 {widthPct:F2}%");

if (ShortQuantity > 0 && (close > upper || close <= buyTarget))
{
    var reason = close <= buyTarget ? "박스 하단 익절" : "박스 상단 돌파 손절";
    Trace("박스 숏 청산", StrategyTraceKind.Condition, close, $"{reason} ({close:G8})");
    return ExitShort(tag: "range-short-exit");
}

var spreadOk = SpreadPercent is null or <= 0.5m;
if (EntryCheck(!IsStock) && EntryCheck(CanEnterShort) && EntryCheck(LongQuantity == 0) && EntryCheck(ShortQuantity == 0) && EntryCheck(spreadOk) &&
    EntryCheck(width > TickSize * 4) && EntryCheck(inSellZone) && EntryCheck(SellLimit <= upper) && EntryCheck(SellLimit >= sellFloor) &&
    EntryCheck(close < Bars[^1].Open) && EntryCheck(close < Bars[^2].Close))
{
    var safeStop = upper + width * 0.15m;
    if (SellLimit <= 0 || safeStop <= Math.Max(close, SellLimit))
        return WaitForEntry("손절가·지정가 부적합");
    if (SellLimit - buyTarget < Math.Max(4m * TickSize, safeStop - SellLimit))
        return WaitForEntry("최소 기대폭·손익비 미충족");
    Trace("박스 상단 숏 진입", StrategyTraceKind.Condition, close, $"박스폭 {widthPct:F2}% · 손절 {safeStop:G8}");
    return EnterShort(stopLossPrice: safeStop, trailingStopPercent: 1.8m, allocationHint: 0.85m, tag: "range-short-sell");
}

return null;
