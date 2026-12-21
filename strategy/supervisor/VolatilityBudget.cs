/* ============================================================================
 * 전략 ID  volatility-budget (위험 축소 후 추세 재개)
 * 대상     Stock / OFuture · 10분봉 · Long 진입 및 보유 관리
 * 개요     급변동 이후 실현 위험이 낮아질 때만 진입한다. 원 논문의 포트폴리오 비중 조절을 단일 자산의 진입 필터와 최초 비중으로 변형했다.
 * 참고     Moreira·Muir, Volatility Managed Portfolios https://www.nber.org/papers/w22208
 *          기간 및 진입·청산 기준은 완성봉 운용을 위한 별도 설정이다.
 * 진입     25봉 이상, 미체결·보유 없음, CanEnterLong 허용.
 *          최근 6개 수익률의 평균 제곱이 이전 18개 대비 0 초과 70% 이하, 이전 18봉 순상승,
 *          12봉선 상승 및 평균 위 2% 이내 양봉일 때 롱 진입. 스프레드 0.5% 이하(미제공 허용),
 *          주식 15:10~15:35 제외, 현재가와 종가 차이 손절폭 절반 이내.
 * 청산     위험 비율 1.3배 이상, 기준 위험 소멸 또는 24봉 평균 하회 시 청산. 종가 - 2.0 ATR(14) 손절(최소 2틱, 최대 3.5%), 트레일링 2.2%.
 * 리스크   allocationHint = 0.45 ÷ 위험 비율을 0.65~1.0으로 제한. 손절 거리와 계좌 한도로 호스트가 수량을 정한다.
 * 차트     Line(12봉·24봉 평균), Step(평균 2% 상단), Band(상대 위험 감소),
 *          Condition(진입 및 청산 가격과 근거).
 * ============================================================================ */
if (Bars.Length < 25 || PendingBuy > 0 || PendingSell > 0)
    return WaitForEntry(PendingBuy > 0 || PendingSell > 0 ? "미체결 주문" : $"완성봉 부족 {Bars.Length}/25");

var latest = Bars[^1];
var close = latest.Close;
if (close <= 0) return WaitForEntry("유효하지 않은 종가");
var window = Bars.TakeLast(25).ToArray();
if (window.Any(b => b.Close <= 0)) return WaitForEntry("유효하지 않은 종가");
var atr = Enumerable.Range(window.Length - 14, 14).Average(i =>
    Math.Max(window[i].High, window[i - 1].Close) - Math.Min(window[i].Low, window[i - 1].Close));

var squares = Enumerable.Range(1, 24).Select(i =>
{
    var change = window[i].Close / window[i - 1].Close - 1m;
    return change * change;
}).ToArray();
var baseline = squares.Take(18).Average();
var ratio = baseline > 0 ? squares.TakeLast(6).Average() / baseline : 0m;
var mean = window.TakeLast(12).Average(b => b.Close);
var slow = window.TakeLast(24).Average(b => b.Close);
var filter = ratio > 0 && ratio <= 0.7m && window[18].Close > window[0].Close;
var trigger = filter && close > window[^13].Close && close > mean && close <= mean * 1.02m && close > latest.Open;
var exit = baseline <= 0 || ratio >= 1.3m || close < slow;

var detail = $"위험 비율 {ratio:F2} · 기준 {baseline:G4}";
Trace("12봉 평균", StrategyTraceKind.Line, mean);
Trace("24봉 평균", StrategyTraceKind.Line, slow);
Trace("평균 2% 상단", StrategyTraceKind.Step, mean * 1.02m);
Trace("상대 위험 감소", StrategyTraceKind.Band, filter ? 1m : 0m, detail);

if (LongQuantity > 0 && SellableQuantity > 0 && exit)
{
    Trace("위험 축소 후 추세 재개 청산", StrategyTraceKind.Condition, close, detail);
    return ExitLong(tag: "volatility-budget-exit");
}

if (!CanEnterLong || LongQuantity != 0 || ShortQuantity != 0 || !EntryCheck(trigger))
    return WaitForEntry("진입 필터 미충족");
var isIntraday = latest.ClosedAt - Bars[^2].ClosedAt <= TimeSpan.FromHours(1);
var kst = latest.ClosedAt.ToOffset(TimeSpan.FromHours(9)).TimeOfDay;
if (IsStock && isIntraday && kst >= new TimeSpan(15, 10, 0) && kst <= new TimeSpan(15, 35, 0))
    return WaitForEntry("장 마감 진입 제한");
if (SpreadPercent is > 0.5m || TickSize <= 0 || atr <= 0 || 2m * TickSize > close * 0.035m)
    return WaitForEntry("스프레드·호가 단위·변동성 기준 미충족");

var distance = Math.Clamp(2.0m * atr, 2m * TickSize, close * 0.035m);
var stop = close - distance;
if (Math.Abs(LastPrice - close) > distance / 2m || BuyLimit <= stop) return WaitForEntry("현재가 이격 또는 손절가 부적합");
Trace("위험 축소 후 추세 재개 진입", StrategyTraceKind.Condition, close, $"{detail} · 손절 {stop:G8}");
return EnterLong(stopLossPrice: stop, trailingStopPercent: 2.2m, allocationHint: Math.Clamp(0.45m / ratio, 0.65m, 1m), tag: "volatility-budget-entry");
