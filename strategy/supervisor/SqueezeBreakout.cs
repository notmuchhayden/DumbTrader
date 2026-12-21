/* ============================================================================
 * 전략 ID  : squeeze-breakout (변동성 수축 돌파)
 * 대상     : 국내주식 / 해외선물 · 5분봉 · 매수 진입 & 롱 보유 관리
 * 개요     : 20봉 볼린저 밴드 폭이 6% 이하로 수축(에너지 응축)한 상태에서 거래량
 *            1.3배 이상을 동반해 상단 밴드(2σ)와 10봉 고점을 돌파할 때 진입한다.
 * ----------------------------------------------------------------------------
 * [진입 조건 (EnterLong)]
 *  - CanEnterLong == true, 미보유, 미체결 없음, 스프레드 미제공 또는 0.5% 이하, 국내주식 분봉은 15:10~15:35 KST 제외
 *  - 20봉 볼린저 밴드폭 <= 6.0% & 표준편차 > 0
 *  - 종가 > 볼린저 상단(2σ) & 종가 > 직전 10봉 고점 & 거래량 >= 직전 10봉 평균 * 1.3배 (평균 > 0)
 *  - 양봉, 윗꼬리 <= 고저폭 40%, 10봉 고점 초과폭 <= 6%
 *  - 손절가와 지정가는 양수이며 손절가는 종가와 매수 지정가보다 낮아야 한다.
 *
 * [청산 / 호스트 보호 조건]
 *  - 스크립트 청산: 종가 < 20봉 중심선(SMA20) 또는 종가 < 직전 5봉 저가
 *  - 호스트 보호  : stopLossPrice = Max(중심선, 5봉 저가), trailing = 2.2%, allocationHint = 1.0
 *
 * [차트 시각화 (Trace)]
 *  - Line      : 볼린저 중심(20), 볼린저 상단(2σ)
 *  - Step      : 10봉 돌파선, 5봉 지지선
 *  - Band      : 변동성 수축 구간 (밴드폭%·거래량 배수 툴팁)
 *  - Condition : 스퀴즈 돌파 진입 / 중심선·지지선 이탈 청산
 * ============================================================================ */

if (Bars.Length < 21 || PendingBuy > 0 || PendingSell > 0)
    return WaitForEntry(PendingBuy > 0 || PendingSell > 0 ? "미체결 주문" : $"완성봉 부족 {Bars.Length}/21");

var latest = Bars[^1];
var close = latest.Close;
if (close <= 0)
    return WaitForEntry("유효하지 않은 종가");

var window = Bars.Skip(Bars.Length - 21).Take(20).ToArray();
var mean = window.Average(bar => bar.Close);
var variance = window.Average(bar =>
{
    var diff = (double)(bar.Close - mean);
    return diff * diff;
});
var stdDev = (decimal)Math.Sqrt(variance);
var upperBand = mean + stdDev * 2.0m;
var bandWidthPct = mean > 0 ? (stdDev * 4.0m) / mean * 100m : 0m;
var recentLow = window.TakeLast(5).Min(bar => bar.Low);
var recentHigh = window.TakeLast(10).Max(bar => bar.High);
var avgVol = window.TakeLast(10).Average(bar => (decimal)bar.Volume);
var relVol = avgVol > 0 ? latest.Volume / avgVol : 0m;
var candleRange = latest.High - latest.Low;
var wick = latest.High - close;
var confirmed = close > latest.Open && candleRange > 0 && wick >= 0 && wick <= candleRange * 0.4m;
var squeezed = stdDev > 0 && bandWidthPct <= 6.0m;

Trace("볼린저 중심(20)", StrategyTraceKind.Line, mean);
if (stdDev > 0) Trace("볼린저 상단(2σ)", StrategyTraceKind.Line, upperBand);
Trace("10봉 돌파선", StrategyTraceKind.Step, recentHigh);
Trace("5봉 지지선", StrategyTraceKind.Step, recentLow);
Trace("변동성 수축 구간", StrategyTraceKind.Band, squeezed ? 1m : 0m, $"밴드폭 {bandWidthPct:F2}% · 거래량 {relVol:F2}x");

if (LongQuantity > 0 && SellableQuantity > 0 && (close < mean || close < recentLow))
{
    Trace("스퀴즈 청산", StrategyTraceKind.Condition, close, $"중심 {mean:G8} · 지지 {recentLow:G8}");
    return ExitLong(tag: "squeeze-breakout-exit");
}

var isIntraday = (latest.ClosedAt - Bars[^2].ClosedAt) <= TimeSpan.FromHours(1);
var kst = latest.ClosedAt.ToOffset(TimeSpan.FromHours(9)).TimeOfDay;
var closingWindow = IsStock && isIntraday && kst >= new TimeSpan(15, 10, 0) && kst <= new TimeSpan(15, 35, 0);
var entryGuardOk = (SpreadPercent is null or <= 0.5m) && !closingWindow;

if (EntryCheck(CanEnterLong) && EntryCheck(LongQuantity == 0) && EntryCheck(ShortQuantity == 0) &&
    EntryCheck(entryGuardOk, closingWindow ? "장 마감 진입 제한" : "스프레드 0.5% 초과") && EntryCheck(squeezed) &&
    EntryCheck(confirmed) && EntryCheck(close > upperBand) && EntryCheck(close > recentHigh) && EntryCheck(close <= recentHigh * 1.06m) &&
    EntryCheck(avgVol > 0) && EntryCheck(latest.Volume >= avgVol * 1.3m))
{
    var safeStop = Math.Max(mean, recentLow);
    if (safeStop <= 0 || safeStop >= Math.Min(close, BuyLimit))
        return WaitForEntry("손절가·지정가 부적합");
    Trace("스퀴즈 돌파 진입", StrategyTraceKind.Condition, close, $"밴드폭 {bandWidthPct:F2}% · 거래량 {relVol:F2}x");
    return EnterLong(stopLossPrice: safeStop, trailingStopPercent: 2.2m, allocationHint: 1.0m, tag: "squeeze-breakout-entry");
}

return null;
