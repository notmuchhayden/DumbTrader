/* ============================================================================
 * 전략 ID  : breakout (상승 돌파)
 * 대상     : 국내주식 / 해외선물 · 10분봉 · 매수 진입 & 롱 보유 관리
 * 개요     : 직전 20봉 박스권 상단(20봉 최고가)을 견고한 종가로 돌파할 때 진입하고,
 *            직전 5봉 저가 지지선 이탈 또는 2.2% 트레일링 스탑으로 청산한다.
 * ----------------------------------------------------------------------------
 * [진입 조건 (EnterLong)]
 *  - CanEnterLong == true, 미보유, 미체결 없음, 스프레드 미제공 또는 0.5% 이하, 국내주식 분봉은 15:10~15:35 KST 제외
 *  - 종가 > 직전 20봉 최고가 & 양봉, 윗꼬리 <= 고저폭 40% & 과열 이격 제한(<= 상단 * 1.06)
 *  - 거래량 >= 직전 20봉 평균 거래량 * 1.0배 (평균 > 0)
 *  - 손절가와 지정가는 양수이며 손절가는 종가와 매수 지정가보다 낮아야 한다.
 *
 * [청산 / 호스트 보호 조건]
 *  - 스크립트 청산: 종가 < 직전 5봉 최저가
 *  - 호스트 보호  : stopLossPrice = 직전 5봉 최저가, trailingStopPercent = 2.2%, allocationHint = 1.1
 *
 * [차트 시각화 (Trace)]
 *  - Step      : 20봉 돌파선, 5봉 지지선
 *  - Band      : 상단 돌파 구간 (거래량 배수 툴팁)
 *  - Condition : 20봉 고점 돌파 진입 / 지지선 이탈 손절
 * ============================================================================ */

if (Bars.Length < 21 || PendingBuy > 0 || PendingSell > 0)
    return WaitForEntry(PendingBuy > 0 || PendingSell > 0 ? "미체결 주문" : $"완성봉 부족 {Bars.Length}/21");

var latest = Bars[^1];
var close = latest.Close;
if (close <= 0)
    return WaitForEntry("유효하지 않은 종가");

var previous = Bars.Skip(Bars.Length - 21).Take(20).ToArray();
var upper = previous.Max(bar => bar.High);
var support = previous.TakeLast(5).Min(bar => bar.Low);
var avgVol = previous.Average(bar => (decimal)bar.Volume);
var relVol = avgVol > 0 ? latest.Volume / avgVol : 0m;
var candleRange = latest.High - latest.Low;
var wick = latest.High - close;
var confirmed = close > latest.Open && candleRange > 0 && wick >= 0 && wick <= candleRange * 0.4m;

Trace("20봉 돌파선", StrategyTraceKind.Step, upper);
Trace("5봉 지지선", StrategyTraceKind.Step, support);
Trace("상단 돌파 구간", StrategyTraceKind.Band, close > upper ? 1m : 0m, $"거래량 {relVol:F2}x");

if (LongQuantity > 0 && SellableQuantity > 0 && close < support)
{
    Trace("5봉 지지 이탈 손절", StrategyTraceKind.Condition, close, $"종가 {close:G8} < 지지 {support:G8}");
    return ExitLong(tag: "breakout-stop");
}

var isIntraday = (latest.ClosedAt - Bars[^2].ClosedAt) <= TimeSpan.FromHours(1);
var kst = latest.ClosedAt.ToOffset(TimeSpan.FromHours(9)).TimeOfDay;
var closingWindow = IsStock && isIntraday && kst >= new TimeSpan(15, 10, 0) && kst <= new TimeSpan(15, 35, 0);
var entryGuardOk = (SpreadPercent is null or <= 0.5m) && !closingWindow;
var volumeOk = avgVol > 0 && latest.Volume >= avgVol;
var notOverextended = close <= upper * 1.06m;

if (EntryCheck(CanEnterLong) && EntryCheck(LongQuantity == 0) && EntryCheck(ShortQuantity == 0) &&
    EntryCheck(entryGuardOk, closingWindow ? "장 마감 진입 제한" : "스프레드 0.5% 초과") && EntryCheck(close > upper) && EntryCheck(confirmed) && EntryCheck(volumeOk) && EntryCheck(notOverextended))
{
    var safeStop = support;
    if (safeStop <= 0 || safeStop >= Math.Min(close, BuyLimit))
        return WaitForEntry("손절가·지정가 부적합");
    Trace("20봉 고점 돌파 진입", StrategyTraceKind.Condition, close, $"거래량 {relVol:F2}x · 손절 {safeStop:G8}");
    return EnterLong(stopLossPrice: safeStop, trailingStopPercent: 2.2m, allocationHint: 1.1m, tag: "breakout-entry");
}

return null;
