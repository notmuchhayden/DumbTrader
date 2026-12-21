/* ============================================================================
 * 전략 ID  : vwap-reclaim (VWAP 지지 반등)
 * 대상     : 국내주식 / 해외선물 · 5분봉 · 매수 진입 & 롱 보유 관리
 * 개요     : 장중 기관·외국인 수급의 기준이 되는 당일(또는 최근 20봉) VWAP 부근까지
 *            눌린 뒤, 평균 거래량 이상을 동반한 양봉으로 VWAP을 회복할 때 진입한다.
 * ----------------------------------------------------------------------------
 * [진입 조건 (EnterLong)]
 *  - CanEnterLong == true, 미보유, 미체결 없음, 스프레드 미제공 또는 0.5% 이하, 국내주식 분봉은 15:10~15:35 KST 제외
 *  - 직전 봉 저가 <= 현재 비교 구간에서 이번 봉을 제외한 VWAP * 1.003
 *  - 현재 봉 양봉(Close > Open) & 종가 > VWAP & 거래량 >= 직전 10봉 평균 거래량 (평균 > 0)
 *  - 거래량 양수 봉만 가중, VWAP 미산출 시에도 4봉 저가 청산 가능
 *  - 손절가와 지정가는 양수이며 손절가는 종가와 매수 지정가보다 낮아야 한다.
 *
 * [청산 / 호스트 보호 조건]
 *  - 스크립트 청산: 종가 < VWAP * 0.995 또는 종가 < 직전 4봉 최저가
 *  - 호스트 보호  : stopLossPrice = Max(VWAP*0.995, 4봉 저가), trailing = 1.8%, allocationHint = 0.95
 *
 * [차트 시각화 (Trace)]
 *  - Line      : VWAP
 *  - Step      : 4봉 손절 지지선
 *  - Band      : VWAP 상방 수급 구간 (거래량 배수 툴팁)
 *  - Condition : VWAP 지지 반등 진입 / VWAP 이탈 손절
 * ============================================================================ */

if (Bars.Length < 12 || PendingBuy > 0 || PendingSell > 0)
    return WaitForEntry(PendingBuy > 0 || PendingSell > 0 ? "미체결 주문" : $"완성봉 부족 {Bars.Length}/12");

var latest = Bars[^1];
var prev = Bars[^2];
var close = latest.Close;
if (close <= 0)
    return WaitForEntry("유효하지 않은 종가");

var latestDate = latest.ClosedAt.ToOffset(TimeSpan.FromHours(9)).Date;
var sessionBars = Bars.Where(bar => bar.ClosedAt.ToOffset(TimeSpan.FromHours(9)).Date == latestDate).ToArray();
var vwapSource = sessionBars.Length >= 5 ? sessionBars : Bars.TakeLast(Math.Min(20, Bars.Length)).ToArray();

decimal pvSum = 0m;
decimal volSum = 0m;
foreach (var bar in vwapSource.SkipLast(1))
{
    if (bar.Volume <= 0) continue;
    pvSum += (bar.High + bar.Low + bar.Close) / 3m * bar.Volume;
    volSum += bar.Volume;
}

var priorVwap = volSum > 0 ? pvSum / volSum : 0m;
if (latest.Volume > 0)
{
    pvSum += (latest.High + latest.Low + latest.Close) / 3m * latest.Volume;
    volSum += latest.Volume;
}
var vwap = volSum > 0 ? pvSum / volSum : 0m;
var recentLow = Bars.Skip(Bars.Length - 5).Take(4).Min(bar => bar.Low);
var avgVol = Bars.Skip(Bars.Length - 11).Take(10).Average(bar => (decimal)bar.Volume);
var relVol = avgVol > 0 ? latest.Volume / avgVol : 0m;

if (vwap > 0) Trace("VWAP", StrategyTraceKind.Line, vwap);
Trace("4봉 지지선", StrategyTraceKind.Step, recentLow);
Trace("VWAP 상방 수급", StrategyTraceKind.Band, vwap > 0 && close > vwap ? 1m : 0m, $"거래량 {relVol:F2}x");

if (LongQuantity > 0 && SellableQuantity > 0 && (close < vwap * 0.995m || close < recentLow))
{
    Trace("VWAP 이탈 손절", StrategyTraceKind.Condition, close,
        close < recentLow ? $"4봉 저가 {recentLow:G8} 이탈" : $"VWAP {vwap:G8} 대비 0.5% 이탈");
    return ExitLong(tag: "vwap-reclaim-exit");
}

var isIntraday = (latest.ClosedAt - prev.ClosedAt) <= TimeSpan.FromHours(1);
var kst = latest.ClosedAt.ToOffset(TimeSpan.FromHours(9)).TimeOfDay;
var closingWindow = IsStock && isIntraday && kst >= new TimeSpan(15, 10, 0) && kst <= new TimeSpan(15, 35, 0);
var entryGuardOk = (SpreadPercent is null or <= 0.5m) && !closingWindow;

if (EntryCheck(CanEnterLong) && EntryCheck(LongQuantity == 0) && EntryCheck(ShortQuantity == 0) &&
    EntryCheck(entryGuardOk, closingWindow ? "장 마감 진입 제한" : "스프레드 0.5% 초과") &&
    EntryCheck(priorVwap > 0) && EntryCheck(prev.Low <= priorVwap * 1.003m) && EntryCheck(close > vwap, "종가 VWAP 회복 대기") && EntryCheck(close > latest.Open) &&
    EntryCheck(avgVol > 0) && EntryCheck(latest.Volume >= avgVol, $"거래량 {relVol:F2}배 / 기준 1.00배"))
{
    var safeStop = Math.Max(vwap * 0.995m, recentLow);
    if (safeStop <= 0 || safeStop >= Math.Min(close, BuyLimit))
        return WaitForEntry("손절가·지정가 부적합");
    Trace("VWAP 지지 반등 진입", StrategyTraceKind.Condition, close, $"거래량 {relVol:F2}x · 손절 {safeStop:G8}");
    return EnterLong(stopLossPrice: safeStop, trailingStopPercent: 1.8m, allocationHint: 0.95m, tag: "vwap-reclaim-entry");
}

return null;
