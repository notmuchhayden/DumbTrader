/* ============================================================================
 * 전략 ID  : opening-breakout (장 초반 변동성 돌파)
 * 대상     : 국내주식 / 해외선물 · 5분봉 · 매수 진입 & 롱 보유 관리
 * 개요     : 장 초반 수급이 집중되며 단기 고점을 거래량과 함께 돌파할 때 빠르게
 *            진입하고, 짧은 4봉 저가 손절과 1.8% 트레일링 스탑으로 회전율을 높인다.
 * ----------------------------------------------------------------------------
 * [진입 조건 (EnterLong)]
 *  - CanEnterLong == true, 미보유, 미체결 없음, 스프레드 미제공 또는 0.5% 이하, 국내주식 09:00 초과~10:00 KST 완성봉
 *  - 종가 > 직전 8봉 최고가 & 양봉, 윗꼬리 <= 고저폭 40% & 과열 이격 제한(<= 8봉 고점 * 1.06)
 *  - 거래량 >= 직전 8봉 평균 거래량 * 1.1배 (평균 > 0)
 *  - 손절가와 지정가는 양수이며 손절가는 종가와 매수 지정가보다 낮아야 한다.
 *
 * [청산 / 호스트 보호 조건]
 *  - 스크립트 청산: 종가 < 직전 4봉 최저가
 *  - 호스트 보호  : stopLossPrice = 직전 4봉 최저가, trailingStopPercent = 1.8%, allocationHint = 1.0
 *
 * [차트 시각화 (Trace)]
 *  - Step      : 8봉 돌파선, 4봉 손절 지지선
 *  - Band      : 장초반 돌파 구간 (거래량 배수 툴팁)
 *  - Condition : 장초반 돌파 진입 / 4봉 저가 손절
 * ============================================================================ */

if (Bars.Length < 10 || PendingBuy > 0 || PendingSell > 0)
    return WaitForEntry(PendingBuy > 0 || PendingSell > 0 ? "미체결 주문" : $"완성봉 부족 {Bars.Length}/10");

var latest = Bars[^1];
var close = latest.Close;
if (close <= 0)
    return WaitForEntry("유효하지 않은 종가");

var recentWindow = Bars.Skip(Bars.Length - 9).Take(8).ToArray();
var rangeHigh = recentWindow.Max(bar => bar.High);
var recentLow = recentWindow.TakeLast(4).Min(bar => bar.Low);
var avgVol = recentWindow.Average(bar => (decimal)bar.Volume);
var relVol = avgVol > 0 ? latest.Volume / avgVol : 0m;
var candleRange = latest.High - latest.Low;
var wick = latest.High - close;
var confirmed = close > latest.Open && candleRange > 0 && wick >= 0 && wick <= candleRange * 0.4m;

Trace("8봉 돌파선", StrategyTraceKind.Step, rangeHigh);
Trace("4봉 손절 지지선", StrategyTraceKind.Step, recentLow);
Trace("장초반 돌파 구간", StrategyTraceKind.Band, close > rangeHigh ? 1m : 0m, $"거래량 {relVol:F2}x");

if (LongQuantity > 0 && SellableQuantity > 0 && close < recentLow)
{
    Trace("4봉 저가 이탈 손절", StrategyTraceKind.Condition, close, $"종가 {close:G8} < 지지 {recentLow:G8}");
    return ExitLong(tag: "opening-breakout-stop");
}

var kst = latest.ClosedAt.ToOffset(TimeSpan.FromHours(9)).TimeOfDay;
var openingWindow = !IsStock || (kst > TimeSpan.FromHours(9) && kst <= TimeSpan.FromHours(10));
var entryGuardOk = (SpreadPercent is null or <= 0.5m) && openingWindow;
var volumeOk = avgVol > 0 && latest.Volume >= avgVol * 1.1m;
var notOverextended = close <= rangeHigh * 1.06m;

if (EntryCheck(CanEnterLong) && EntryCheck(LongQuantity == 0) && EntryCheck(ShortQuantity == 0) &&
    EntryCheck(entryGuardOk, !openingWindow ? "장초반 진입 시간 경과" : "스프레드 0.5% 초과") && EntryCheck(close > rangeHigh) && EntryCheck(confirmed, "양봉·윗꼬리 조건") && EntryCheck(volumeOk, $"거래량 {relVol:F2}배 / 기준 1.10배") && EntryCheck(notOverextended, "돌파선 대비 6% 초과"))
{
    var safeStop = recentLow;
    if (safeStop <= 0 || safeStop >= Math.Min(close, BuyLimit))
        return WaitForEntry("손절가·지정가 부적합");
    Trace("장초반 돌파 진입", StrategyTraceKind.Condition, close, $"거래량 {relVol:F2}x · 손절 {safeStop:G8}");
    return EnterLong(stopLossPrice: safeStop, trailingStopPercent: 1.8m, allocationHint: 1.0m, tag: "opening-breakout-entry");
}

return null;
