/* ============================================================================
 * 전략 ID  : scaled-macd (표준화 MACD 하락 가속 매도)
 * 대상     : 해외선물 전용 · 10분봉 · 숏 진입 및 보유 관리
 * 개요     : Baz 외의 변동성 정규화 방식에서 1차 가격 표준화만 사용해 추세 강도를 비교하고 극단적 하락 추격은 피한다.
 * 참고     : https://arxiv.org/pdf/1904.04912#page=4
 *            지표를 단일 종목의 완성봉에 적용한 변형이며 임계값은 구현 설정이다.
 * 진입     : 40봉 이상, 미체결·보유 없음, CanEnterShort 허용, 스프레드 미제공 또는 0.5% 이하.
 *            국내주식 진입 불가. (EMA6−EMA18)/20봉 종가 표준편차가 −1.25~−0.45에서 직전보다 하락하고 EMA18 하락 및 종가가 그 아래 5% 이내인 음봉에서 숏.
 * 청산     : 표준화 MACD ≥ −0.15 또는 ≤ −1.5이면 숏 청산. 미체결 시 대기하며 진입 필터는 청산에 적용하지 않는다.
 * 보호     : EMA18 기준 손절(종가 대비 최소 1틱, 최대 3%), 트레일링 2.1%. 손절선과 지정가 사이에 1틱 이상 확보.
 * 비중     : allocationHint 0.9로 PositionSizer에 계좌 한도와 손절폭을 반영한 수량 산출 위임.
 * 차트     : Line(EMA6·EMA18), Step(최근 5봉 고점), Band(하락 가속), Condition(진입·청산).
 * ============================================================================ */

if (Bars.Length < 40 || PendingBuy > 0 || PendingSell > 0)
    return WaitForEntry(PendingBuy > 0 || PendingSell > 0 ? "미체결 주문" : $"완성봉 부족 {Bars.Length}/40");

var latest = Bars[^1];
var close = latest.Close;
if (close <= 0)
    return WaitForEntry("유효하지 않은 종가");

var window = Bars.TakeLast(40).ToArray();
decimal Score(int end, decimal difference)
{
    decimal mean = 0m, variance = 0m;
    for (int i = end - 19; i <= end; i++)
        mean += window[i].Close / 20m;
    for (int i = end - 19; i <= end; i++)
    {
        var delta = window[i].Close - mean;
        variance += delta * delta / 20m;
    }
    var sigma = (decimal)Math.Sqrt((double)variance);
    return sigma > 0 ? difference / sigma : 0m;
}

decimal fast = window[0].Close, slow = fast;
decimal prevFast = fast, prevSlow = slow;
for (int i = 1; i < window.Length; i++)
{
    prevFast = fast;
    prevSlow = slow;
    fast += 2m / 7m * (window[i].Close - fast);
    slow += 2m / 19m * (window[i].Close - slow);
}
var score = Score(39, fast - slow);
var previous = Score(38, prevFast - prevSlow);
var accelerating = score >= -1.25m && score <= -0.45m && score < previous && slow < prevSlow;
var detail = $"표준화 MACD {previous:F2} → {score:F2}";
Trace("EMA(6)", StrategyTraceKind.Line, fast);
Trace("EMA(18)", StrategyTraceKind.Line, slow);
Trace("5봉 고점", StrategyTraceKind.Step, Bars.TakeLast(5).Max(b => b.High));
Trace("하락 가속", StrategyTraceKind.Band, accelerating ? 1m : 0m, detail);

if (ShortQuantity > 0 && (score >= -0.15m || score <= -1.5m))
{
    Trace("표준화 MACD 하락 가속 매도 청산", StrategyTraceKind.Condition, close, detail);
    return ExitShort(tag: "scaled-macd-exit");
}

var spreadOk = SpreadPercent is null or <= 0.5m;
if (EntryCheck(!IsStock) && EntryCheck(CanEnterShort) && EntryCheck(LongQuantity == 0) && EntryCheck(ShortQuantity == 0) && EntryCheck(spreadOk) &&
    EntryCheck(TickSize > 0) && EntryCheck(SellLimit > 0) && EntryCheck(accelerating) && EntryCheck(close < slow) && EntryCheck(close >= slow * 0.95m) && EntryCheck(close < latest.Open))
{
    var stop = Math.Min(close * 1.03m, Math.Max(slow, close + TickSize));
    if (stop < Math.Max(close, SellLimit) + TickSize)
        return WaitForEntry("손절가·지정가 부적합");
    Trace("표준화 MACD 하락 가속 매도 진입", StrategyTraceKind.Condition, close, $"{detail} · 손절 {stop:G8}");
    return EnterShort(stopLossPrice: stop, trailingStopPercent: 2.1m, allocationHint: 0.9m, tag: "scaled-macd-entry");
}

return null;
