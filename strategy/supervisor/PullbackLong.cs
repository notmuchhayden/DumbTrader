/* ============================================================================
 * 전략 ID  : pullback-long (추세 눌림목 반등)
 * 대상     : 국내주식 / 해외선물 · 5분봉 · 매수 진입 & 롱 보유 관리
 * 개요     : 상승 추세(MA5 >= MA20)에서 직전 봉 저가가 5~20이평 부근까지 단기
 *            눌림을 준 뒤 현재 봉이 직전 봉 고가를 돌파하며 재상승할 때 진입한다.
 * ----------------------------------------------------------------------------
 * [진입 조건 (EnterLong)]
 *  - CanEnterLong == true, 미보유, 미체결 없음, 스프레드 미제공 또는 0.5% 이하, 국내주식 분봉은 15:10~15:35 KST 제외
 *  - 직전·현재 MA(5) >= MA(20) & 직전 봉 저가가 직전 MA(20)*0.99 ~ MA(5)*1.003 구간에서 눌림 지지
 *  - 현재 봉 종가 > 직전 봉 고가 & 종가 > MA(20) & 양봉(Close > Open)
 *  - 손절가와 지정가는 양수이며 손절가는 종가와 매수 지정가보다 낮아야 한다.
 *
 * [청산 / 호스트 보호 조건]
 *  - 스크립트 청산: 종가 < MA(20) * 0.992 또는 종가 < 직전 5봉 최저가
 *  - 호스트 보호  : stopLossPrice = Max(5봉 저가, MA20*0.992), trailing = 2.0%, allocationHint = 0.95
 *
 * [차트 시각화 (Trace)]
 *  - Line      : 이동평균(5), 이동평균(20)
 *  - Step      : 5봉 지지선, 직전봉 고가(돌파 기준)
 *  - Band      : 상승 눌림 가능 구간
 *  - Condition : 눌림목 반등 진입 / 지지 이탈 청산
 * ============================================================================ */

if (Bars.Length < 20 || PendingBuy > 0 || PendingSell > 0)
    return WaitForEntry(PendingBuy > 0 || PendingSell > 0 ? "미체결 주문" : $"완성봉 부족 {Bars.Length}/20");

var latest = Bars[^1];
var prev = Bars[^2];
var close = latest.Close;
if (close <= 0)
    return WaitForEntry("유효하지 않은 종가");

var fast = Bars.TakeLast(5).Average(bar => bar.Close);
var slow = Bars.TakeLast(20).Average(bar => bar.Close);
var swingLow = Bars.Skip(Bars.Length - 6).Take(5).Min(bar => bar.Low);
var trendOk = fast >= slow;

Trace("직전봉 고가", StrategyTraceKind.Step, prev.High);
Trace("이동평균(5)", StrategyTraceKind.Line, fast);
Trace("이동평균(20)", StrategyTraceKind.Line, slow);
Trace("5봉 지지선", StrategyTraceKind.Step, swingLow);
Trace("상승 추세 구간", StrategyTraceKind.Band, trendOk ? 1m : 0m, $"직전고가 {prev.High:G8}");

if (LongQuantity > 0 && SellableQuantity > 0 && (close < slow * 0.992m || close < swingLow))
{
    Trace("눌림 지지 이탈 청산", StrategyTraceKind.Condition, close, $"지지 {swingLow:G8} · MA20 {slow:G8}");
    return ExitLong(tag: "pullback-exit");
}

// 직전 봉의 눌림 구간에 현재 돌파 가격이 섞이지 않게 한다.
if (Bars.Length < 21)
    return WaitForEntry(PendingBuy > 0 || PendingSell > 0 ? "미체결 주문" : $"완성봉 부족 {Bars.Length}/21");
var prevFast = Bars.Skip(Bars.Length - 6).Take(5).Average(bar => bar.Close);
var prevSlow = Bars.Skip(Bars.Length - 21).Take(20).Average(bar => bar.Close);

var isIntraday = (latest.ClosedAt - prev.ClosedAt) <= TimeSpan.FromHours(1);
var kst = latest.ClosedAt.ToOffset(TimeSpan.FromHours(9)).TimeOfDay;
var closingWindow = IsStock && isIntraday && kst >= new TimeSpan(15, 10, 0) && kst <= new TimeSpan(15, 35, 0);
var entryGuardOk = (SpreadPercent is null or <= 0.5m) && !closingWindow;

if (EntryCheck(CanEnterLong) && EntryCheck(LongQuantity == 0) && EntryCheck(ShortQuantity == 0) &&
    EntryCheck(entryGuardOk, closingWindow ? "장 마감 진입 제한" : "스프레드 0.5% 초과") && EntryCheck(trendOk) &&
    EntryCheck(prevFast >= prevSlow) && EntryCheck(prev.Low <= prevFast * 1.003m) && EntryCheck(prev.Low >= prevSlow * 0.99m) &&
    EntryCheck(close > prev.High) && EntryCheck(close > slow) && EntryCheck(close > latest.Open))
{
    var safeStop = Math.Max(swingLow, slow * 0.992m);
    if (safeStop <= 0 || safeStop >= Math.Min(close, BuyLimit))
        return WaitForEntry("손절가·지정가 부적합");
    Trace("눌림목 반등 진입", StrategyTraceKind.Condition, close, $"직전고가 {prev.High:G8} 돌파 · 손절 {safeStop:G8}");
    return EnterLong(stopLossPrice: safeStop, trailingStopPercent: 2.0m, allocationHint: 0.95m, tag: "pullback-entry");
}

return null;
