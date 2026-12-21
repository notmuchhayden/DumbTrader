/* ============================================================================
 * 전략 ID  : pullback-short (해외선물 하락 되돌림 매도)
 * 대상     : 해외선물 전용 · 5분봉 · 매도 진입 & 숏 보유 관리
 * 개요     : 하락 추세(MA5 <= MA20) 중 직전 봉 고가가 5~20이평 부근까지 기술적
 *            반등을 준 뒤 현재 봉이 직전 봉 저가를 이탈하며 재하락할 때 숏 진입한다.
 * ----------------------------------------------------------------------------
 * [진입 조건 (EnterShort)]
 *  - CanEnterShort == true, 미보유, 미체결 없음, 스프레드 미제공 또는 0.5% 이하
 *  - 직전·현재 MA(5) <= MA(20) & 직전 봉 고가가 직전 MA(5)*0.997 ~ MA(20)*1.01 저항권 터치
 *  - 현재 봉 종가 < 직전 봉 저가 & 종가 < MA(20) & 음봉(Close < Open)
 *  - 손절가와 지정가는 양수이며 손절가는 종가와 매도 지정가보다 높아야 한다.
 *
 * [청산 / 호스트 보호 조건]
 *  - 스크립트 청산: 종가 > MA(20) * 1.008 또는 종가 > 직전 5봉 최고가
 *  - 호스트 보호  : stopLossPrice = Min(5봉 고가, MA20*1.008), trailing = 2.0%, allocationHint = 0.95
 *
 * [차트 시각화 (Trace)]
 *  - Line      : 이동평균(5), 이동평균(20)
 *  - Step      : 5봉 저항선, 직전봉 저가(이탈 기준)
 *  - Band      : 하락 되돌림 가능 구간
 *  - Condition : 하락 되돌림 숏 진입 / 저항 돌파 손절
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
var swingHigh = Bars.Skip(Bars.Length - 6).Take(5).Max(bar => bar.High);
var trendOk = fast <= slow;

Trace("직전봉 저가", StrategyTraceKind.Step, prev.Low);
Trace("이동평균(5)", StrategyTraceKind.Line, fast);
Trace("이동평균(20)", StrategyTraceKind.Line, slow);
Trace("5봉 저항선", StrategyTraceKind.Step, swingHigh);
Trace("하락 추세 구간", StrategyTraceKind.Band, trendOk ? 1m : 0m, $"직전저가 {prev.Low:G8}");

if (ShortQuantity > 0 && (close > slow * 1.008m || close > swingHigh))
{
    Trace("되돌림 저항 돌파 청산", StrategyTraceKind.Condition, close, $"저항 {swingHigh:G8} · MA20 {slow:G8}");
    return ExitShort(tag: "pullback-short-exit");
}

// 직전 봉의 눌림 구간에 현재 돌파 가격이 섞이지 않게 한다.
if (Bars.Length < 21)
    return WaitForEntry(PendingBuy > 0 || PendingSell > 0 ? "미체결 주문" : $"완성봉 부족 {Bars.Length}/21");
var prevFast = Bars.Skip(Bars.Length - 6).Take(5).Average(bar => bar.Close);
var prevSlow = Bars.Skip(Bars.Length - 21).Take(20).Average(bar => bar.Close);

var spreadOk = SpreadPercent is null or <= 0.5m;
if (EntryCheck(!IsStock) && EntryCheck(CanEnterShort) && EntryCheck(LongQuantity == 0) && EntryCheck(ShortQuantity == 0) &&
    EntryCheck(spreadOk) && EntryCheck(trendOk) &&
    EntryCheck(prevFast <= prevSlow) && EntryCheck(prev.High >= prevFast * 0.997m) && EntryCheck(prev.High <= prevSlow * 1.01m) &&
    EntryCheck(close < prev.Low) && EntryCheck(close < slow) && EntryCheck(close < latest.Open))
{
    var safeStop = Math.Min(swingHigh, slow * 1.008m);
    if (SellLimit <= 0 || safeStop <= Math.Max(close, SellLimit))
        return WaitForEntry("손절가·지정가 부적합");
    Trace("하락 되돌림 숏 진입", StrategyTraceKind.Condition, close, $"직전저가 {prev.Low:G8} 이탈 · 손절 {safeStop:G8}");
    return EnterShort(stopLossPrice: safeStop, trailingStopPercent: 2.0m, allocationHint: 0.95m, tag: "pullback-short-entry");
}

return null;
