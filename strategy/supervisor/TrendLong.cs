/* ============================================================================
 * 전략 ID  : trend-long (상승 추세 추종)
 * 대상     : 국내주식 / 해외선물 · 10분봉 · 매수 진입 & 롱 보유 관리
 * 개요     : 5봉·20봉 이동평균 정배열과 20봉선 상승 기울기가 유지되는 완만한
 *            상승 추세 구간에 추종 진입하고, 20봉선 이탈 또는 데드크로스 시 청산한다.
 * ----------------------------------------------------------------------------
 * [진입 조건 (EnterLong)]
 *  - CanEnterLong == true, 미보유, 미체결 없음, 스프레드 미제공 또는 0.5% 이하, 국내주식 분봉은 15:10~15:35 KST 제외
 *  - 종가 > MA(5) > MA(20) 정배열 & 20봉선 상승(21봉 이상, MA20 > 직전 MA20)
 *  - 단기 과열 이격 제한: 종가 <= MA(20) * 1.12
 *  - 손절가와 지정가는 양수이며 손절가는 종가와 매수 지정가보다 낮아야 한다.
 *
 * [청산 / 호스트 보호 조건]
 *  - 스크립트 청산: 종가 < MA(20) 또는 MA(5) < MA(20)
 *  - 호스트 보호  : stopLossPrice = MA(20), trailingStopPercent = 2.5%, allocationHint = 1.0
 *
 * [차트 시각화 (Trace)]
 *  - Line      : 이동평균(5), 이동평균(20)
 *  - Band      : 정배열 상승 구간 (이격률% 툴팁)
 *  - Condition : 추세 추종 진입 / 이평 이탈 청산
 * ============================================================================ */

if (Bars.Length < 20 || PendingBuy > 0 || PendingSell > 0)
    return WaitForEntry(PendingBuy > 0 || PendingSell > 0 ? "미체결 주문" : $"완성봉 부족 {Bars.Length}/20");

var latest = Bars[^1];
var close = latest.Close;
if (close <= 0)
    return WaitForEntry("유효하지 않은 종가");

var fast = Bars.TakeLast(5).Average(bar => bar.Close);
var slow = Bars.TakeLast(20).Average(bar => bar.Close);
var disparityPct = slow > 0 ? (close / slow - 1m) * 100m : 0m;
var aligned = close > fast && fast > slow;

Trace("이동평균(5)", StrategyTraceKind.Line, fast);
Trace("이동평균(20)", StrategyTraceKind.Line, slow, $"이격 {disparityPct:+0.00;-0.00;0.00}%");
Trace("정배열 상승 구간", StrategyTraceKind.Band, aligned ? 1m : 0m, $"이격 {disparityPct:+0.00;-0.00;0.00}%");

if (LongQuantity > 0 && SellableQuantity > 0 && (close < slow || fast < slow))
{
    Trace("추세 이탈 청산", StrategyTraceKind.Condition, close, $"MA5={fast:G8}, MA20={slow:G8}");
    return ExitLong(tag: "trend-exit");
}

var isIntraday = (latest.ClosedAt - Bars[^2].ClosedAt) <= TimeSpan.FromHours(1);
var kst = latest.ClosedAt.ToOffset(TimeSpan.FromHours(9)).TimeOfDay;
var closingWindow = IsStock && isIntraday && kst >= new TimeSpan(15, 10, 0) && kst <= new TimeSpan(15, 35, 0);
var entryGuardOk = (SpreadPercent is null or <= 0.5m) && !closingWindow;
// 두 MA20의 공통 19봉을 빼면 신규 종가와 빠지는 종가만 남는다.
var slopeOk = Bars.Length >= 21 && close > Bars[^21].Close;
var notOverextended = close <= slow * 1.12m;

if (EntryCheck(CanEnterLong) && EntryCheck(LongQuantity == 0) && EntryCheck(ShortQuantity == 0) &&
    EntryCheck(entryGuardOk, closingWindow ? "장 마감 진입 제한" : "스프레드 0.5% 초과") && EntryCheck(aligned) && EntryCheck(slopeOk) && EntryCheck(notOverextended))
{
    var safeStop = slow;
    if (safeStop <= 0 || safeStop >= Math.Min(close, BuyLimit))
        return WaitForEntry("손절가·지정가 부적합");
    Trace("상승 추세 진입", StrategyTraceKind.Condition, close, $"이격 {disparityPct:+0.00;-0.00;0.00}% · 손절 {safeStop:G8}");
    return EnterLong(stopLossPrice: safeStop, trailingStopPercent: 2.5m, allocationHint: 1.0m, tag: "trend-entry");
}

return null;
