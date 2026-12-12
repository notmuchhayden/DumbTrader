/* ============================================================================
 * 전략 ID  : defensive (하락 방어)
 * 대상     : 국내주식 / 해외선물 · 5분봉 · 보유 전용 (신규 진입 없음)
 * 개요     : 보유 종목의 국면이 Weakness/TrendDown으로 전환되거나 악재 발생 시
 *            AI가 배정하는 보호 전용 전략이다. 단기 5봉 평균 또는 평균단가 이탈 시
 *            즉시 전량 청산해 손실 확대를 차단한다.
 * ----------------------------------------------------------------------------
 * [진입 조건]            없음 (보유 포지션 전용)
 * [청산 조건]
 *  - 5봉 미만에는 유효한 평단가 이탈만 검사한다.
 *  - 롱 보유 시: 종가 < 5봉 평균 또는 (AveragePrice > 0 && 종가 < AveragePrice) → 즉시 청산
 *  - 숏 보유 시: 종가 > 5봉 평균 또는 (AveragePrice > 0 && 종가 > AveragePrice) → 즉시 청산
 *
 * [차트 시각화 (Trace)]
 *  - Line      : 단기 방어선(MA5)
 *  - Step      : 보유 평단가 (보유 시)
 *  - Condition : 방어 청산 발동 시점 기호
 * ============================================================================ */

if (Bars.Length == 0 || PendingBuy > 0 || PendingSell > 0)
    return null;

var close = Bars[^1].Close;
if (close <= 0)
    return null;

var average = Bars.Length >= 5 ? Bars.TakeLast(5).Average(bar => bar.Close) : (decimal?)null;
if (average.HasValue) Trace("단기 방어선(MA5)", StrategyTraceKind.Line, average);
if (AveragePrice > 0)
    Trace("보유 평단가", StrategyTraceKind.Step, AveragePrice);

if (LongQuantity > 0 && SellableQuantity > 0 && (close < average || (AveragePrice > 0 && close < AveragePrice)))
{
    var reason = AveragePrice > 0 && close < AveragePrice ? "평단가 이탈" : "5봉 평균 이탈";
    Trace("롱 방어 청산", StrategyTraceKind.Condition, close, $"{reason} ({close:G8})");
    return ExitLong(tag: "defensive-close-long");
}

if (ShortQuantity > 0 && (close > average || (AveragePrice > 0 && close > AveragePrice)))
{
    var reason = AveragePrice > 0 && close > AveragePrice ? "평단가 돌파" : "5봉 평균 돌파";
    Trace("숏 방어 청산", StrategyTraceKind.Condition, close, $"{reason} ({close:G8})");
    return ExitShort(tag: "defensive-close-short");
}

return null;
