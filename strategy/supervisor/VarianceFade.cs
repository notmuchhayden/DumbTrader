/* ============================================================================
 * 전략 ID  variance-fade (선물 분산비 과열 되돌림)
 * 대상     OFuture · 5분봉 · Short 진입 및 보유 관리
 * 개요     3봉 및 1봉 수익률 분산비를 반전 성향의 척도로만 쓴다. 통계적 유의성 검정과 구분하며 1차 상승 뒤 음봉을 확인한다.
 * 참고     Lo·MacKinlay, Variance Ratio Test https://www.nber.org/papers/t0066
 *          기간 및 진입·청산 기준은 완성봉 운용을 위한 별도 설정이다.
 * 진입     24봉 이상, 미체결·보유 없음, CanEnterShort 허용.
 *          직전 20개 표본의 3봉 수익률 분산 ÷ (1봉 분산 × 3)이 0.75 미만이고 직전 종가가 10봉 평균 위 1 ATR 이상, 평균 위에서 전봉 종가보다 낮은 음봉일 때 숏 진입. 스프레드 0.5% 이하(미제공 허용), 현재가와 종가 차이 손절폭 절반 이내.
 * 청산     종가가 직전 10봉 평균 이하, 분산비 1 이상 또는 직전 3봉 고가 돌파 시 청산. 종가 + 1.6 ATR(14) 손절(최소 2틱, 최대 3.5%), 트레일링 1.5%.
 * 리스크   allocationHint = 0.8. 손절 거리와 계좌 한도로 호스트가 수량을 정한다.
 * 차트     Line(직전 10봉 평균), Step(과열 기준), Band(분산비 반전),
 *          Condition(진입 및 청산 가격과 근거).
 * ============================================================================ */
if (Bars.Length < 24 || PendingBuy > 0 || PendingSell > 0)
    return WaitForEntry(PendingBuy > 0 || PendingSell > 0 ? "미체결 주문" : $"완성봉 부족 {Bars.Length}/24");

var latest = Bars[^1];
var close = latest.Close;
if (close <= 0) return WaitForEntry("유효하지 않은 종가");
var window = Bars.TakeLast(24).ToArray();
if (window.Any(b => b.Close <= 0)) return WaitForEntry("유효하지 않은 종가");
var atr = Enumerable.Range(window.Length - 14, 14).Average(i =>
    Math.Max(window[i].High, window[i - 1].Close) - Math.Min(window[i].Low, window[i - 1].Close));

decimal Variance(int span)
{
    var changes = Enumerable.Range(3, 20)
        .Select(i => window[i].Close / window[i - span].Close - 1m).ToArray();
    var avg = changes.Average();
    return changes.Average(x => (x - avg) * (x - avg));
}
var unit = Variance(1);
var ratio = unit > 0 ? Variance(3) / (3m * unit) : 1m;
var mean = window.Skip(13).Take(10).Average(b => b.Close);
var ceiling = window.Skip(20).Take(3).Max(b => b.High);
var filter = ratio < 0.75m && window[^2].Close >= mean + atr;
var trigger = filter && close < latest.Open && close < window[^2].Close && close > mean;
var exit = close <= mean || ratio >= 1m || close > ceiling;

var detail = $"분산비 {ratio:F2} · ATR {atr:G6}";
Trace("직전 10봉 평균", StrategyTraceKind.Line, mean);
Trace("과열 기준", StrategyTraceKind.Step, mean + atr);
Trace("분산비 반전", StrategyTraceKind.Band, filter ? 1m : 0m, detail);

if (ShortQuantity > 0 && exit)
{
    Trace("선물 분산비 과열 되돌림 청산", StrategyTraceKind.Condition, close, detail);
    return ExitShort(tag: "variance-fade-exit");
}

if (!CanEnterShort || LongQuantity != 0 || ShortQuantity != 0 || !EntryCheck(trigger) || IsStock)
    return WaitForEntry("진입 필터 미충족");
if (SpreadPercent is > 0.5m || TickSize <= 0 || atr <= 0 || 2m * TickSize > close * 0.035m)
    return WaitForEntry("스프레드·호가 단위·변동성 기준 미충족");

var distance = Math.Clamp(1.6m * atr, 2m * TickSize, close * 0.035m);
var stop = close + distance;
if (Math.Abs(LastPrice - close) > distance / 2m || SellLimit >= stop) return WaitForEntry("현재가 이격 또는 손절가 부적합");
Trace("선물 분산비 과열 되돌림 진입", StrategyTraceKind.Condition, close, $"{detail} · 손절 {stop:G8}");
return EnterShort(stopLossPrice: stop, trailingStopPercent: 1.5m, allocationHint: 0.8m, tag: "variance-fade-entry");
