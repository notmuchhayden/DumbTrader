/* ============================================================================
 * 전략 ID  gap-exhaustion (해외선물 소진 갭 반락)
 * 대상     해외선물 전용 · 10분봉 · 숏 진입 및 보유 관리
 * 개요     상승 말기 소진 갭을 각 완성봉의 시가와 직전 고가 차이로 근사한다. 거래소 개장 시각에 한정하지 않는다.
 * 참고     https://chartschool.stockcharts.com/table-of-contents/chart-analysis/gaps-and-gap-analysis
 * 적용     완성봉에서 탐지하도록 설계한 변형으로, 임계값과 보호 규칙은 구현 설정이다.
 * ----------------------------------------------------------------------------
 * 진입     직전 5봉 수익률 양수, 시가가 직전 고가보다 1틱 이상 높고 거래량이 직전 8봉 평균 이상일 때 음봉 종가가 직전 고가 아래, 8봉 평균 위로 복귀하면 숏.
 *          미보유·미체결 없음·CanEnterShort 허용, 스프레드 미제공 또는 0.5% 이하.
 * 청산     직전 8봉 평균 도달 또는 직전 3봉 최고가 상회로 청산.
 * 보호     손절은 갭 발생 봉 고가 위 1틱에서 종가 대비 최대 4%로 제한, 추적 손절 1.6%.
 *          진입 시 8봉 평균까지의 지정가 기준 여유가 손절폭의 1.5배 이상이고 최소 4틱이어야 한다.
 * 비중     PositionSizer에 allocationHint 0.8 전달. 손절가가 주문가의 보호 방향에 없으면 진입 보류.
 * 차트     Line(8봉 평균) · Step(갭 하단, 3봉 최고가) · Band(상방 갭)
 *          Condition(숏 진입·청산 가격과 사유)
 * ============================================================================ */

if (Bars.Length < 9 || PendingBuy > 0 || PendingSell > 0)
    return WaitForEntry(PendingBuy > 0 || PendingSell > 0 ? "미체결 주문" : $"완성봉 부족 {Bars.Length}/9");

var latest = Bars[^1];
var prev = Bars[^2];
var close = latest.Close;
if (close <= 0)
    return WaitForEntry("유효하지 않은 종가");

var before = Bars.Skip(Bars.Length - 9).Take(8).ToArray();
var mean = before.Average(b => b.Close);
var volume = before.Average(b => (decimal)b.Volume);
var resistance = before.TakeLast(3).Max(b => b.High);
var gap = latest.Open - prev.High;
var exhaustion = prev.Close > Bars[^7].Close && gap > 0 && gap >= TickSize;

Trace("8봉 평균", StrategyTraceKind.Line, mean);
Trace("갭 하단", StrategyTraceKind.Step, prev.High);
Trace("3봉 최고가", StrategyTraceKind.Step, resistance);
Trace("상승 후 상방 갭", StrategyTraceKind.Band, exhaustion ? 1m : 0m,
    $"갭 {gap:G8} · 거래량 {latest.Volume:N0} / 평균 {volume:N0}");

if (ShortQuantity > 0 && (close <= mean || close > resistance))
{
    Trace("숏 청산", StrategyTraceKind.Condition, close, close <= mean ? "8봉 평균 도달" : "직전 고점 돌파");
    return ExitShort(tag: "gap-exhaustion-exit");
}

var spreadOk = SpreadPercent is null or <= 0.5m;
if (EntryCheck(CanEnterShort) && EntryCheck(LongQuantity == 0) && EntryCheck(ShortQuantity == 0) && EntryCheck(!IsStock) && EntryCheck(spreadOk) &&
    EntryCheck(exhaustion) && EntryCheck(close < latest.Open) && EntryCheck(close < prev.High) && EntryCheck(close > mean) &&
    EntryCheck(volume > 0) && EntryCheck(latest.Volume >= volume))
{
    var stop = Math.Min(latest.High + TickSize, close * 1.04m);
    if (SellLimit <= 0 || stop <= Math.Max(close, SellLimit))
        return WaitForEntry("손절가·지정가 부적합");
    if (TickSize <= 0 || SellLimit - mean < Math.Max(4m * TickSize, 1.5m * (stop - SellLimit)))
        return WaitForEntry("최소 기대폭·손익비 미충족");

    Trace("숏 진입", StrategyTraceKind.Condition, close, $"해외선물 소진 갭 반락 · 손절 {stop:G8}");
    return EnterShort(stopLossPrice: stop, trailingStopPercent: 1.6m,
        allocationHint: 0.8m, tag: "gap-exhaustion-entry");
}

return null;
