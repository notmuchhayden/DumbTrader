/* ============================================================================
 * 전략 ID  : vwap-reclaim (VWAP 지지 반등)
 * 대상     : 국내주식 / 해외선물 · 5분봉 · 매수 진입 & 롱 보유 관리
 * 개요     : 장중 기관·외국인 수급의 기준이 되는 당일(또는 최근 20봉) VWAP 부근까지
 *            눌린 뒤, 평균 거래량 이상을 동반한 양봉으로 VWAP을 회복할 때 진입한다.
 * ----------------------------------------------------------------------------
 * [진입 조건 (EnterLong)]
 *  - CanEnterLong == true, 미보유, 미체결 없음, 스프레드 <= 0.5%, 장중 국내주식 15:10 이전
 *  - 직전 봉 저가 <= VWAP * 1.003 (VWAP 터치/눌림 확인)
 *  - 현재 봉 양봉(Close > Open) & 종가 > VWAP & 거래량 >= 직전 10봉 평균 거래량
 *
 * [청산 / 호스트 보호 조건]
 *  - 스크립트 청산: 종가 < VWAP * 0.995 또는 종가 < 직전 4봉 최저가
 *  - 호스트 보호  : stopLossPrice = Min(VWAP*0.995, 4봉 저가), trailing = 1.8%, allocationHint = 0.95
 *
 * [차트 시각화 (Trace)]
 *  - Line      : VWAP
 *  - Step      : 4봉 손절 지지선
 *  - Band      : VWAP 상방 수급 구간 (거래량 배수 툴팁)
 *  - Condition : VWAP 지지 반등 진입 / VWAP 이탈 손절
 * ============================================================================ */

if (Bars.Length < 12 || PendingBuy > 0 || PendingSell > 0)
    return null;

var latest = Bars[^1];
var prev = Bars[^2];
var close = latest.Close;
if (close <= 0)
    return null;

var latestDate = latest.ClosedAt.ToOffset(TimeSpan.FromHours(9)).Date;
var sessionBars = Bars.Where(bar => bar.ClosedAt.ToOffset(TimeSpan.FromHours(9)).Date == latestDate).ToArray();
var vwapSource = sessionBars.Length >= 5 ? sessionBars : Bars.TakeLast(Math.Min(20, Bars.Length)).ToArray();

decimal pvSum = 0m;
decimal volSum = 0m;
foreach (var bar in vwapSource)
{
    var typical = (bar.High + bar.Low + bar.Close) / 3m;
    var vol = Math.Max(bar.Volume, 1L);
    pvSum += typical * vol;
    volSum += vol;
}
if (volSum <= 0)
    return null;

var vwap = pvSum / volSum;
var recentLow = Bars.Skip(Bars.Length - 5).Take(4).Min(bar => bar.Low);
var avgVol = Bars.Skip(Bars.Length - 11).Take(10).Average(bar => (decimal)bar.Volume);
var relVol = avgVol > 0 ? latest.Volume / avgVol : 1.0m;

Trace("VWAP", StrategyTraceKind.Line, vwap);
Trace("4봉 지지선", StrategyTraceKind.Step, recentLow);
Trace("VWAP 상방 수급", StrategyTraceKind.Band, close > vwap ? 1m : 0m, $"거래량 {relVol:F2}x");

if (LongQuantity > 0 && SellableQuantity > 0 && (close < vwap * 0.995m || close < recentLow))
{
    Trace("VWAP 이탈 손절", StrategyTraceKind.Condition, close, $"VWAP {vwap:G8} · 지지 {recentLow:G8}");
    return ExitLong(tag: "vwap-reclaim-exit");
}

var isIntraday = (latest.ClosedAt - prev.ClosedAt) <= TimeSpan.FromHours(1);
var kst = latest.ClosedAt.ToOffset(TimeSpan.FromHours(9)).TimeOfDay;
var closingWindow = IsStock && isIntraday && kst >= new TimeSpan(15, 10, 0) && kst <= new TimeSpan(15, 35, 0);
var entryGuardOk = (SpreadPercent is null or <= 0.5m) && !closingWindow;

if (CanEnterLong && LongQuantity == 0 && ShortQuantity == 0 &&
    entryGuardOk &&
    prev.Low <= vwap * 1.003m && close > vwap && close > latest.Open &&
    (avgVol <= 0 || latest.Volume >= avgVol))
{
    var stop = Math.Min(vwap * 0.995m, recentLow);
    var safeStop = stop < close ? stop : close * 0.988m;
    Trace("VWAP 지지 반등 진입", StrategyTraceKind.Condition, close, $"거래량 {relVol:F2}x · 손절 {safeStop:G8}");
    return EnterLong(stopLossPrice: safeStop, trailingStopPercent: 1.8m, allocationHint: 0.95m, tag: "vwap-reclaim-entry");
}

return null;
