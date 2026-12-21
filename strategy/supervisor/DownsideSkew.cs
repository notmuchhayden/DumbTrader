/* ============================================================================
 * 전략 ID  downside-skew (선물 음의 왜도 정상화)
 * 대상     OFuture · 10분봉 · Long 진입 및 보유 관리
 * 개요     상품선물 간 왜도 순위 대신 단일 월물의 음의 왜도와 반등을 사용한다. 추가 하락 중 추격 매수를 피한다.
 * 참고     Fernandez-Perez 외, The skewness of commodity futures returns https://www.sciencedirect.com/science/article/pii/S0378426617301504
 *          기간 및 진입·청산 기준은 완성봉 운용을 위한 별도 설정이다.
 * 진입     22봉 이상, 미체결·보유 없음, CanEnterLong 허용.
 *          직전 20개 수익률 왜도 -1 미만, 직전 고가를 양봉 종가로 회복하되 직전 20봉 평균 미만일 때 롱 진입. 스프레드 0.5% 이하(미제공 허용), 현재가와 종가 차이 손절폭 절반 이내.
 * 청산     직전 20봉 평균 도달, 왜도 -0.2 이상 또는 직전 4봉 저가 이탈 시 청산. 종가 - 1.6 ATR(14) 손절(최소 2틱, 최대 3.5%), 트레일링 1.6%.
 * 리스크   allocationHint = 0.75. 손절 거리와 계좌 한도로 호스트가 수량을 정한다.
 * 차트     Line(직전 20봉 평균), Step(반등 확인선), Band(음의 왜도),
 *          Condition(진입 및 청산 가격과 근거).
 * ============================================================================ */
if (Bars.Length < 22 || PendingBuy > 0 || PendingSell > 0)
    return WaitForEntry(PendingBuy > 0 || PendingSell > 0 ? "미체결 주문" : $"완성봉 부족 {Bars.Length}/22");

var latest = Bars[^1];
var close = latest.Close;
if (close <= 0) return WaitForEntry("유효하지 않은 종가");
var window = Bars.TakeLast(22).ToArray();
if (window.Any(b => b.Close <= 0)) return WaitForEntry("유효하지 않은 종가");
var atr = Enumerable.Range(window.Length - 14, 14).Average(i =>
    Math.Max(window[i].High, window[i - 1].Close) - Math.Min(window[i].Low, window[i - 1].Close));

var returns = Enumerable.Range(1, 20).Select(i => window[i].Close / window[i - 1].Close - 1m).ToArray();
var center = returns.Average();
var variance = returns.Average(r => (r - center) * (r - center));
var sigma = (decimal)Math.Sqrt((double)variance);
var skew = sigma > 0 ? returns.Average(r =>
{
    var z = (r - center) / sigma;
    return z * z * z;
}) : 0m;
var mean = window.Skip(1).Take(20).Average(b => b.Close);
var floor = window.Skip(17).Take(4).Min(b => b.Low);
var filter = skew < -1m;
var trigger = filter && close > latest.Open && close > window[^2].High && close < mean;
var exit = close >= mean || skew >= -0.2m || close < floor;

var detail = $"왜도 {skew:F2} · 표준편차 {sigma:P2}";
Trace("직전 20봉 평균", StrategyTraceKind.Line, mean);
Trace("반등 확인선", StrategyTraceKind.Step, window[^2].High);
Trace("음의 왜도", StrategyTraceKind.Band, filter ? 1m : 0m, detail);

if (LongQuantity > 0 && SellableQuantity > 0 && exit)
{
    Trace("선물 음의 왜도 정상화 청산", StrategyTraceKind.Condition, close, detail);
    return ExitLong(tag: "downside-skew-exit");
}

if (!CanEnterLong || LongQuantity != 0 || ShortQuantity != 0 || !EntryCheck(trigger) || IsStock)
    return WaitForEntry("진입 필터 미충족");
if (SpreadPercent is > 0.5m || TickSize <= 0 || atr <= 0 || 2m * TickSize > close * 0.035m)
    return WaitForEntry("스프레드·호가 단위·변동성 기준 미충족");

var distance = Math.Clamp(1.6m * atr, 2m * TickSize, close * 0.035m);
var stop = close - distance;
if (Math.Abs(LastPrice - close) > distance / 2m || BuyLimit <= stop) return WaitForEntry("현재가 이격 또는 손절가 부적합");
Trace("선물 음의 왜도 정상화 진입", StrategyTraceKind.Condition, close, $"{detail} · 손절 {stop:G8}");
return EnterLong(stopLossPrice: stop, trailingStopPercent: 1.6m, allocationHint: 0.75m, tag: "downside-skew-entry");
