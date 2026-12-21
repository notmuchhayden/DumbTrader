/* ============================================================================
 * 전략 ID  drift-breadth (분산된 상승 모멘텀)
 * 대상     Stock / OFuture · 10분봉 · Long 진입 및 보유 관리
 * 개요     정보가 여러 봉에 걸쳐 반영되는 추세를 찾는다. 종목 순위 대신 상승 빈도와 상승폭 집중도를 사용한다.
 * 참고     Da·Gurun·Warachka, Frog in the Pan https://papers.ssrn.com/sol3/papers.cfm?abstract_id=2370931
 *          기간 및 진입·청산 기준은 완성봉 운용을 위한 별도 설정이다.
 * 진입     21봉 이상, 미체결·보유 없음, CanEnterLong 허용.
 *          20번의 종가 변화 중 상승 13회 이상, 최대 상승폭이 양의 변화 합의 25% 이하이며 우상향 10봉선 위 3% 이내 양봉일 때 롱 진입. 스프레드 0.5% 이하(미제공 허용), 주식 15:10~15:35 제외, 현재가와 종가 차이 손절폭 절반 이내.
 * 청산     20번 중 상승이 9회 이하이거나 종가가 10봉 평균 미만 시 청산. 종가 - 1.8 ATR(14) 손절(최소 2틱, 최대 3.5%), 트레일링 2.1%.
 * 리스크   allocationHint = 0.95. 손절 거리와 계좌 한도로 호스트가 수량을 정한다.
 * 차트     Line(10봉 평균), Step(20봉 전 종가), Band(상승 분산),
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

var moves = Enumerable.Range(1, 20).Select(i => window[i].Close - window[i - 1].Close).ToArray();
var rises = moves.Count(x => x > 0);
var total = moves.Where(x => x > 0).Sum();
var share = total > 0 ? moves.Max() / total : 1m;
var mean = window.TakeLast(10).Average(b => b.Close);
var filter = rises >= 13 && share <= 0.25m;
var trigger = filter && close > window[^11].Close && close > mean && close <= mean * 1.03m && close > latest.Open;
var exit = rises <= 9 || close < mean;

var detail = $"상승 {rises}/20 · 최대 비중 {share:P1}";
Trace("10봉 평균", StrategyTraceKind.Line, mean);
Trace("20봉 전 종가", StrategyTraceKind.Step, window[0].Close);
Trace("상승 분산", StrategyTraceKind.Band, filter ? 1m : 0m, detail);

if (LongQuantity > 0 && SellableQuantity > 0 && exit)
{
    Trace("분산된 상승 모멘텀 청산", StrategyTraceKind.Condition, close, detail);
    return ExitLong(tag: "drift-breadth-exit");
}

if (!CanEnterLong || LongQuantity != 0 || ShortQuantity != 0 || !EntryCheck(trigger))
    return WaitForEntry("진입 필터 미충족");
var isIntraday = latest.ClosedAt - Bars[^2].ClosedAt <= TimeSpan.FromHours(1);
var kst = latest.ClosedAt.ToOffset(TimeSpan.FromHours(9)).TimeOfDay;
if (IsStock && isIntraday && kst >= new TimeSpan(15, 10, 0) && kst <= new TimeSpan(15, 35, 0))
    return WaitForEntry("장 마감 진입 제한");
if (SpreadPercent is > 0.5m || TickSize <= 0 || atr <= 0 || 2m * TickSize > close * 0.035m)
    return WaitForEntry("스프레드·호가 단위·변동성 기준 미충족");

var distance = Math.Clamp(1.8m * atr, 2m * TickSize, close * 0.035m);
var stop = close - distance;
if (Math.Abs(LastPrice - close) > distance / 2m || BuyLimit <= stop) return WaitForEntry("현재가 이격 또는 손절가 부적합");
Trace("분산된 상승 모멘텀 진입", StrategyTraceKind.Condition, close, $"{detail} · 손절 {stop:G8}");
return EnterLong(stopLossPrice: stop, trailingStopPercent: 2.1m, allocationHint: 0.95m, tag: "drift-breadth-entry");
