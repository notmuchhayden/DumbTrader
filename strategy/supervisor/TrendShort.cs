/* ============================================================================
 * 전략 ID  : trend-short (해외선물 하락 추세)
 * 대상     : 해외선물 전용 · 10분봉 · 매도 진입 & 숏 보유 관리
 * 개요     : 해외선물 10분봉에서 5봉·20봉 이동평균 역배열과 20봉선 하락 기울기가
 *            유지될 때 추세 추종 매도 진입하고, 20봉선 상향 돌파 시 청산한다.
 * ----------------------------------------------------------------------------
 * [진입 조건 (EnterShort)]
 *  - CanEnterShort == true, 미보유, 미체결 없음, 스프레드 미제공 또는 0.5% 이하
 *  - 종가 < MA(5) < MA(20) 역배열 & 20봉선 하락(21봉 이상, MA20 < 직전 MA20)
 *  - 단기 과매도 추격 제한: 종가 >= MA(20) * 0.88
 *  - 손절가와 지정가는 양수이며 손절가는 종가와 매도 지정가보다 높아야 한다.
 *
 * [청산 / 호스트 보호 조건]
 *  - 스크립트 청산: 종가 > MA(20) 또는 MA(5) > MA(20)
 *  - 호스트 보호  : stopLossPrice = MA(20), trailingStopPercent = 2.5%, allocationHint = 1.0
 *
 * [차트 시각화 (Trace)]
 *  - Line      : 이동평균(5), 이동평균(20)
 *  - Band      : 역배열 하락 구간 (이격률% 툴팁)
 *  - Condition : 하락 추세 숏 진입 / 추세 이탈 청산
 * ============================================================================ */

if (Bars.Length < 20 || PendingBuy > 0 || PendingSell > 0)
    return WaitForEntry(PendingBuy > 0 || PendingSell > 0 ? "미체결 주문" : $"완성봉 부족 {Bars.Length}/20");

var close = Bars[^1].Close;
if (close <= 0)
    return WaitForEntry("유효하지 않은 종가");

var fast = Bars.TakeLast(5).Average(bar => bar.Close);
var slow = Bars.TakeLast(20).Average(bar => bar.Close);
var disparityPct = slow > 0 ? (close / slow - 1m) * 100m : 0m;
var aligned = close < fast && fast < slow;

Trace("이동평균(5)", StrategyTraceKind.Line, fast);
Trace("이동평균(20)", StrategyTraceKind.Line, slow, $"이격 {disparityPct:+0.00;-0.00;0.00}%");
Trace("역배열 하락 구간", StrategyTraceKind.Band, aligned ? 1m : 0m, $"이격 {disparityPct:+0.00;-0.00;0.00}%");

if (ShortQuantity > 0 && (close > slow || fast > slow))
{
    Trace("하락 추세 이탈 청산", StrategyTraceKind.Condition, close, $"MA5={fast:G8}, MA20={slow:G8}");
    return ExitShort(tag: "trend-short-exit");
}

var spreadOk = SpreadPercent is null or <= 0.5m;
// 두 MA20의 공통 19봉을 빼면 신규 종가와 빠지는 종가만 남는다.
var slopeOk = Bars.Length >= 21 && close < Bars[^21].Close;
var notOverextended = close >= slow * 0.88m;

if (EntryCheck(!IsStock) && EntryCheck(CanEnterShort) && EntryCheck(LongQuantity == 0) && EntryCheck(ShortQuantity == 0) &&
    EntryCheck(spreadOk) && EntryCheck(aligned) && EntryCheck(slopeOk) && EntryCheck(notOverextended))
{
    var safeStop = slow;
    if (SellLimit <= 0 || safeStop <= Math.Max(close, SellLimit))
        return WaitForEntry("손절가·지정가 부적합");
    Trace("하락 추세 숏 진입", StrategyTraceKind.Condition, close, $"이격 {disparityPct:+0.00;-0.00;0.00}% · 손절 {safeStop:G8}");
    return EnterShort(stopLossPrice: safeStop, trailingStopPercent: 2.5m, allocationHint: 1.0m, tag: "trend-short-entry");
}

return null;
