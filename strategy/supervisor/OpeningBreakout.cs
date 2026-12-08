/* ============================================================================
 * 전략 ID  : opening-breakout (장 초반 변동성 돌파)
 * 대상     : 국내주식 / 해외선물 · 5분봉 · 매수 진입 & 롱 보유 관리
 * 개요     : 장 초반 수급이 집중되며 단기 고점을 거래량과 함께 돌파할 때 빠르게
 *            진입하고, 짧은 4봉 저가 손절과 1.8% 트레일링 스탑으로 회전율을 높인다.
 * ----------------------------------------------------------------------------
 * [진입 조건 (EnterLong)]
 *  - CanEnterLong == true, 미보유, 미체결 없음, 스프레드 <= 0.5%, 장중 국내주식 15:10 이전
 *  - 종가 > 직전 8봉 최고가 & 양봉 이상(Close >= Open) & 과열 이격 제한(<= 8봉 고점 * 1.06)
 *  - 거래량 >= 직전 8봉 평균 거래량 * 1.1배 (거래량 존재 시)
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
    return null;

var latest = Bars[^1];
var close = latest.Close;
if (close <= 0)
    return null;

var recentWindow = Bars.Skip(Bars.Length - 9).Take(8).ToArray();
var rangeHigh = recentWindow.Max(bar => bar.High);
var recentLow = recentWindow.TakeLast(4).Min(bar => bar.Low);
var avgVol = recentWindow.Average(bar => (decimal)bar.Volume);
var relVol = avgVol > 0 ? latest.Volume / avgVol : 1.0m;

Trace("8봉 돌파선", StrategyTraceKind.Step, rangeHigh);
Trace("4봉 손절 지지선", StrategyTraceKind.Step, recentLow);
Trace("장초반 돌파 구간", StrategyTraceKind.Band, close > rangeHigh ? 1m : 0m, $"거래량 {relVol:F2}x");

if (LongQuantity > 0 && SellableQuantity > 0 && close < recentLow)
{
    Trace("4봉 저가 이탈 손절", StrategyTraceKind.Condition, close, $"종가 {close:G8} < 지지 {recentLow:G8}");
    return ExitLong(tag: "opening-breakout-stop");
}

var isIntraday = (latest.ClosedAt - Bars[^2].ClosedAt) <= TimeSpan.FromHours(1);
var kst = latest.ClosedAt.ToOffset(TimeSpan.FromHours(9)).TimeOfDay;
var closingWindow = IsStock && isIntraday && kst >= new TimeSpan(15, 10, 0) && kst <= new TimeSpan(15, 35, 0);
var entryGuardOk = (SpreadPercent is null or <= 0.5m) && !closingWindow;
var volumeOk = avgVol <= 0 || latest.Volume >= avgVol * 1.1m;
var notOverextended = close <= rangeHigh * 1.06m;

if (CanEnterLong && LongQuantity == 0 && ShortQuantity == 0 &&
    entryGuardOk && close > rangeHigh && latest.Close >= latest.Open && volumeOk && notOverextended)
{
    var safeStop = recentLow < close ? recentLow : close * 0.985m;
    Trace("장초반 돌파 진입", StrategyTraceKind.Condition, close, $"거래량 {relVol:F2}x · 손절 {safeStop:G8}");
    return EnterLong(stopLossPrice: safeStop, trailingStopPercent: 1.8m, allocationHint: 1.0m, tag: "opening-breakout-entry");
}

return null;
