/* ============================================================================
 * 전략 ID  : range (박스권 단기 매매)
 * 대상     : 국내주식 / 해외선물 · 10분봉 · 매수 진입 & 롱 보유 관리
 * 개요     : 뚜렷한 지지·저항이 형성된 20봉 박스권의 하단 20% 구간에서 매수하고,
 *            상단 20% 저항 구간 도달 시 익절하거나 박스 하단 이탈 시 손절한다.
 * ----------------------------------------------------------------------------
 * [진입 조건 (EnterLong)]
 *  - CanEnterLong == true, 미보유, 미체결 없음, 스프레드 미제공 또는 0.5% 이하, 국내주식 분봉은 15:10~15:35 KST 제외
 *  - 직전 20봉 박스폭 > TickSize * 4, 양봉이며 직전 종가보다 상승
 *  - 지정가도 진입 구간 안에 있고 목표까지 최소 4틱 및 초기 손절폭 이상
 *  - 종가가 박스 하단 ~ 하단+20% 구간에 위치
 *  - 손절가와 지정가는 양수이며 손절가는 종가와 매수 지정가보다 낮아야 한다.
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
    return WaitForEntry(PendingBuy > 0 || PendingSell > 0 ? "미체결 주문" : $"완성봉 부족 {Bars.Length}/21");

var latest = Bars[^1];
var close = latest.Close;
if (close <= 0)
    return WaitForEntry("유효하지 않은 종가");

var previous = Bars.Skip(Bars.Length - 21).Take(20).ToArray();
var lower = previous.Min(bar => bar.Low);
var upper = previous.Max(bar => bar.High);
var width = upper - lower;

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

if (EntryCheck(CanEnterLong) && EntryCheck(LongQuantity == 0) && EntryCheck(ShortQuantity == 0) && EntryCheck(entryGuardOk, closingWindow ? "장 마감 진입 제한" : "스프레드 0.5% 초과") &&
    EntryCheck(width > TickSize * 4) && EntryCheck(inBuyZone) && EntryCheck(BuyLimit >= lower) && EntryCheck(BuyLimit <= buyCeiling) &&
    EntryCheck(close > latest.Open) && EntryCheck(close > Bars[^2].Close))
{
    var safeStop = lower - width * 0.15m;
    if (safeStop <= 0 || safeStop >= Math.Min(close, BuyLimit))
        return WaitForEntry("손절가·지정가 부적합");
    if (sellFloor - BuyLimit < Math.Max(4m * TickSize, BuyLimit - safeStop))
        return WaitForEntry("최소 기대폭·손익비 미충족");
    Trace("박스 하단 매수 진입", StrategyTraceKind.Condition, close, $"박스폭 {widthPct:F2}% · 손절 {safeStop:G8}");
    return EnterLong(stopLossPrice: safeStop, trailingStopPercent: 1.8m, allocationHint: 0.85m, tag: "range-buy");
}

return null;
