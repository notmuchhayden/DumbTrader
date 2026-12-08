/* ============================================================================
 * 전략 ID  : pullback-short (해외선물 하락 되돌림 매도)
 * 대상     : 해외선물 전용 · 5분봉 · 매도 진입 & 숏 보유 관리
 * 개요     : 하락 추세(MA5 <= MA20) 중 직전 봉 고가가 5~20이평 부근까지 기술적
 *            반등을 준 뒤 현재 봉이 직전 봉 저가를 이탈하며 재하락할 때 숏 진입한다.
 * ----------------------------------------------------------------------------
 * [진입 조건 (EnterShort)]
 *  - CanEnterShort == true, 미보유, 미체결 없음, 스프레드 <= 0.5%
 *  - MA(5) <= MA(20) & 직전 봉 고가가 MA(5)*0.997 ~ MA(20)*1.01 저항권 터치
 *  - 현재 봉 종가 < 직전 봉 저가 & 종가 < MA(20) & 음봉 이하(Close <= Open)
 *
 * [청산 / 호스트 보호 조건]
 *  - 스크립트 청산: 종가 > MA(20) * 1.008 또는 종가 > 직전 5봉 최고가
 *  - 호스트 보호  : stopLossPrice = Max(5봉 고가, MA20*1.01), trailing = 2.0%, allocationHint = 0.95
 *
 * [차트 시각화 (Trace)]
 *  - Line      : 이동평균(5), 이동평균(20)
 *  - Step      : 5봉 저항선
 *  - Band      : 하락 되돌림 가능 구간
 *  - Condition : 하락 되돌림 숏 진입 / 저항 돌파 손절
 * ============================================================================ */

if (Bars.Length < 20 || PendingBuy > 0 || PendingSell > 0)
    return null;

var latest = Bars[^1];
var prev = Bars[^2];
var close = latest.Close;
if (close <= 0)
    return null;

var fast = Bars.TakeLast(5).Average(bar => bar.Close);
var slow = Bars.TakeLast(20).Average(bar => bar.Close);
var swingHigh = Bars.Skip(Bars.Length - 6).Take(5).Max(bar => bar.High);
var trendOk = fast <= slow;

Trace("이동평균(5)", StrategyTraceKind.Line, fast);
Trace("이동평균(20)", StrategyTraceKind.Line, slow);
Trace("5봉 저항선", StrategyTraceKind.Step, swingHigh);
Trace("하락 추세 구간", StrategyTraceKind.Band, trendOk ? 1m : 0m, $"직전저가 {prev.Low:G8}");

if (ShortQuantity > 0 && (close > slow * 1.008m || close > swingHigh))
{
    Trace("되돌림 저항 돌파 청산", StrategyTraceKind.Condition, close, $"저항 {swingHigh:G8} · MA20 {slow:G8}");
    return ExitShort(tag: "pullback-short-exit");
}

var spreadOk = SpreadPercent is null or <= 0.5m;
if (CanEnterShort && LongQuantity == 0 && ShortQuantity == 0 &&
    spreadOk && trendOk &&
    prev.High >= fast * 0.997m && prev.High <= slow * 1.01m &&
    close < prev.Low && close < slow && latest.Close <= latest.Open)
{
    var stop = Math.Max(swingHigh, slow * 1.01m);
    var safeStop = stop > close ? stop : close * 1.015m;
    Trace("하락 되돌림 숏 진입", StrategyTraceKind.Condition, close, $"직전저가 {prev.Low:G8} 이탈 · 손절 {safeStop:G8}");
    return EnterShort(stopLossPrice: safeStop, trailingStopPercent: 2.0m, allocationHint: 0.95m, tag: "pullback-short-entry");
}

return null;
