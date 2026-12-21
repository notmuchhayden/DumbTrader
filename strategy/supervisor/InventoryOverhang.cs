/* ============================================================================
 * 전략 ID  inventory-overhang (추정 매입원가 이익 전환)
 * 대상     Stock · 5분봉 · Long 진입 및 보유 관리
 * 개요     유통 주식수 대신 직전 20봉 평균 거래량으로 매입원가를 근사한다. 최근 거래에 의해 교체되지 않은 물량에 가중치를 둔다.
 * 참고     Grinblatt·Han, The Disposition Effect and Momentum https://www.nber.org/papers/w8734
 *          기간 및 진입·청산 기준은 완성봉 운용을 위한 별도 설정이다.
 * 진입     21봉 이상, 미체결·보유 없음, CanEnterLong 허용.
 *          20봉선 상승 중 직전 종가가 추정 원가 이상이고 양봉 종가가 원가 위 1~2.5 ATR,
 *          직전 20봉 평균 이상 거래량. 스프레드 0.5% 이하(미제공 허용), 주식 15:10~15:35 제외,
 *          현재가와 종가 차이 손절폭 절반 이내. 얇은 원가 돌파와 추격을 모두 피한다.
 * 청산     종가가 추정 원가 이하일 때 청산. 종가 - 1.7 ATR(14) 손절(최소 2틱, 최대 3.5%), 트레일링 1.8%.
 * 리스크   allocationHint = 0.85. 손절 거리와 계좌 한도로 호스트가 수량을 정한다.
 * 차트     Line(잔존 매입원가), Step(원가 + 1 ATR), Band(거래량 회복),
 *          Condition(진입 및 청산 가격과 근거).
 * ============================================================================ */
if (Bars.Length < 21 || PendingBuy > 0 || PendingSell > 0)
    return WaitForEntry(PendingBuy > 0 || PendingSell > 0 ? "미체결 주문" : $"완성봉 부족 {Bars.Length}/21");

var latest = Bars[^1];
var close = latest.Close;
if (close <= 0) return WaitForEntry("유효하지 않은 종가");
var window = Bars.TakeLast(21).ToArray();
if (window.Any(b => b.Close <= 0)) return WaitForEntry("유효하지 않은 종가");
var atr = Enumerable.Range(window.Length - 14, 14).Average(i =>
    Math.Max(window[i].High, window[i - 1].Close) - Math.Min(window[i].Low, window[i - 1].Close));

var avg = window.Take(20).Average(b => (decimal)b.Volume);
decimal residual = 1m, cost = 0m;
for (int i = 19; i >= 0; --i)
{
    // 평균 거래량을 10% 교체로 환산하고 한 봉의 영향은 50%로 제한한다.
    var fraction = avg > 0 ? Math.Clamp(window[i].Volume / (10m * avg), 0m, 0.5m) : 0m;
    cost += window[i].Close * residual * fraction;
    residual *= 1m - fraction;
}
cost += residual * window[0].Close;
var threshold = cost + atr;
var filter = avg > 0 && latest.Volume >= avg;
var trigger = filter && window[^2].Close >= cost && close > window[0].Close && close > latest.Open
    && close >= threshold && close <= cost + 2.5m * atr;
var exit = close <= cost;

var detail = $"평균 거래량 {avg:N0} · 원가 {cost:G8}";
Trace("잔존 매입원가", StrategyTraceKind.Line, cost);
Trace("원가 + 1 ATR", StrategyTraceKind.Step, threshold);
Trace("거래량 회복", StrategyTraceKind.Band, filter ? 1m : 0m, detail);

if (LongQuantity > 0 && SellableQuantity > 0 && exit)
{
    Trace("추정 매입원가 이익 전환 청산", StrategyTraceKind.Condition, close, detail);
    return ExitLong(tag: "inventory-overhang-exit");
}

if (!CanEnterLong || LongQuantity != 0 || ShortQuantity != 0 || !EntryCheck(trigger) || IsOFuture)
    return WaitForEntry("진입 필터 미충족");
var isIntraday = latest.ClosedAt - Bars[^2].ClosedAt <= TimeSpan.FromHours(1);
var kst = latest.ClosedAt.ToOffset(TimeSpan.FromHours(9)).TimeOfDay;
if (IsStock && isIntraday && kst >= new TimeSpan(15, 10, 0) && kst <= new TimeSpan(15, 35, 0))
    return WaitForEntry("장 마감 진입 제한");
if (SpreadPercent is > 0.5m || TickSize <= 0 || atr <= 0 || 2m * TickSize > close * 0.035m)
    return WaitForEntry("스프레드·호가 단위·변동성 기준 미충족");

var distance = Math.Clamp(1.7m * atr, 2m * TickSize, close * 0.035m);
var stop = close - distance;
if (Math.Abs(LastPrice - close) > distance / 2m || BuyLimit <= stop) return WaitForEntry("현재가 이격 또는 손절가 부적합");
Trace("추정 매입원가 이익 전환 진입", StrategyTraceKind.Condition, close, $"{detail} · 손절 {stop:G8}");
return EnterLong(stopLossPrice: stop, trailingStopPercent: 1.8m, allocationHint: 0.85m, tag: "inventory-overhang-entry");
