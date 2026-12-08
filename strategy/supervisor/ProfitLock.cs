/* ============================================================================
 * 전략 ID  : profit-lock (수익 보호 트레일링)
 * 대상     : 국내주식 / 해외선물 · 5분봉 · 보유 전용 (신규 진입 없음)
 * 개요     : 이미 수익권에 안착한 보유 포지션이 단기 과열·고점권에 도달했을 때
 *            추세 연장 여지는 열어두되, 고점 대비 1.2% 하락 또는 직전 3봉 저가
 *            이탈 시 수익을 지키며 익절하는 수익 보존 전용 관리 전략이다.
 * ----------------------------------------------------------------------------
 * [진입 조건]            없음 (수익권 보유 포지션 전용)
 * [청산 조건]
 *  - 롱 보유 시: 종가 < 최근 10봉 고점 * 0.988 또는 종가 < 직전 3봉 저가 또는 평단가 이탈
 *  - 숏 보유 시: 종가 > 최근 10봉 저점 * 1.012 또는 종가 > 직전 3봉 고가 또는 평단가 돌파
 *
 * [차트 시각화 (Trace)]
 *  - Step      : 수익 보호 트레일선, 직전 3봉 경계선, 보유 평단가
 *  - Condition : 수익 보호 익절 발동 시점 기호
 * ============================================================================ */

if (Bars.Length < 5 || PendingBuy > 0 || PendingSell > 0)
    return null;

var close = Bars[^1].Close;
if (close <= 0)
    return null;

var lookback = Bars.TakeLast(Math.Min(10, Bars.Length)).ToArray();
var prevBars = Bars.Skip(Math.Max(0, Bars.Length - 4)).Take(Math.Min(3, Bars.Length - 1)).ToArray();

if (AveragePrice > 0)
    Trace("보유 평단가", StrategyTraceKind.Step, AveragePrice);

if (LongQuantity > 0 && SellableQuantity > 0)
{
    var peak = lookback.Max(bar => bar.High);
    var trailStop = peak * 0.988m;
    var recentLow = prevBars.Length > 0 ? prevBars.Min(bar => bar.Low) : 0m;
    var activeStop = Math.Max(trailStop, recentLow);
    Trace("수익 보호선(롱)", StrategyTraceKind.Step, activeStop, $"10봉고점 {peak:G8}");

    if (close < trailStop || (recentLow > 0 && close < recentLow) || (AveragePrice > 0 && close < AveragePrice))
    {
        Trace("롱 수익 보호 익절", StrategyTraceKind.Condition, close, $"보호선 {activeStop:G8} 이탈");
        return ExitLong(tag: "profit-lock-long");
    }
}
else if (ShortQuantity > 0)
{
    var trough = lookback.Min(bar => bar.Low);
    var trailStop = trough * 1.012m;
    var recentHigh = prevBars.Length > 0 ? prevBars.Max(bar => bar.High) : decimal.MaxValue;
    var activeStop = recentHigh < decimal.MaxValue ? Math.Min(trailStop, recentHigh) : trailStop;
    Trace("수익 보호선(숏)", StrategyTraceKind.Step, activeStop, $"10봉저점 {trough:G8}");

    if (close > trailStop || (recentHigh < decimal.MaxValue && close > recentHigh) || (AveragePrice > 0 && close > AveragePrice))
    {
        Trace("숏 수익 보호 익절", StrategyTraceKind.Condition, close, $"보호선 {activeStop:G8} 돌파");
        return ExitShort(tag: "profit-lock-short");
    }
}
else
{
    // 미보유 시뮬레이션/미리보기에서도 최근 10봉 기준 보호선 시각화
    var peak = lookback.Max(bar => bar.High);
    Trace("수익 보호선(참고)", StrategyTraceKind.Step, peak * 0.988m);
}

return null;
