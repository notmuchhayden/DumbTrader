/* ============================================================================
 * 전략 ID  force-recovery (엘더 강도지수 재가속)
 * 대상     국내주식 / 해외선물 · 5분봉 · 롱 진입과 보유 관리
 * 개요     Alexander Elder의 Force Index를 적용한다. 종가 차이와 거래량의 곱을 장단기 EMA로 평활해 큰 흐름에서 단기 매도 압력이 풀리는 순간을 찾는다.
 * 참고     https://chartschool.stockcharts.com/table-of-contents/technical-indicators-and-overlays/technical-indicators/force-index
 *          기간, 임계값과 위험 한도는 분봉에 맞춘 구현 설정이다.
 *
 * [진입 조건]
 *  - 최근 24개 Force Index의 EMA13이 양수이고 EMA2가 0 이하에서 양수로 전환할 때 종가가 직전 종가보다 높은 양봉.
 *  - 완성봉 25개 이상, 매수 허용, 미보유, 미체결 없음, 현재 거래량 양수.
 *  - 스프레드 미제공 또는 0.5% 이하. 주식 장중 15:10~15:35 KST 신규 진입 차단.
 * [청산 및 보호]
 *  - 강도지수 EMA13이 0 이하이거나 종가가 직전 4봉 저가 이탈 시 매도 가능 전량 청산.
 *  - stopLossPrice는 종가에서 14봉 ATR 2배를 차감한다. 손절폭은 최소 2틱, 최대 4%.
 *    손절가가 양수가 아니거나 매수 지정가 이상이면 진입하지 않는다.
 *  - trailingStopPercent 1.9%, allocationHint 0.95. 수량은 호스트 PositionSizer가 결정한다.
 * [차트 시각화]
 *  - Line(13봉 평균), Step(4봉 지지), Band(장기 강도 양수), Condition(진입·청산).
 * ============================================================================ */

if (Bars.Length < 25 || PendingBuy > 0 || PendingSell > 0)
    return WaitForEntry(PendingBuy > 0 || PendingSell > 0 ? "미체결 주문" : $"완성봉 부족 {Bars.Length}/25");

var latest = Bars[^1];
var prev = Bars[^2];
var close = latest.Close;
if (close <= 0)
    return WaitForEntry("유효하지 않은 종가");

// 과거 25봉으로 24개의 강도지수를 만들고 첫 관측값으로 두 EMA를 초기화한다.
decimal fast = 0m, slow = 0m, before = 0m;
for (int i = Bars.Length - 24; i < Bars.Length; i++)
{
    var force = (Bars[i].Close - Bars[i - 1].Close) * Math.Max(0m, Bars[i].Volume);
    before = fast;
    if (i == Bars.Length - 24)
        fast = slow = force;
    else
    {
        fast += (force - fast) * 2m / 3m;
        slow += (force - slow) * 2m / 14m;
    }
}
var mean = Bars.TakeLast(13).Average(b => b.Close);
var support = Bars.Skip(Bars.Length - 5).Take(4).Min(b => b.Low);

decimal tr = 0m;
for (int i = Bars.Length - 14; i < Bars.Length; i++)
{
    var prior = Bars[i - 1].Close;
    tr += Math.Max(Bars[i].High, prior) - Math.Min(Bars[i].Low, prior);
}
var atr = tr / 14m;
var setup = slow > 0m;

Trace("13봉 평균", StrategyTraceKind.Line, mean);
Trace("4봉 지지", StrategyTraceKind.Step, support);
Trace("장기 강도 양수", StrategyTraceKind.Band, setup ? 1m : 0m, $"FI(2) {fast:G5} · FI(13) {slow:G5}");

if (LongQuantity > 0 && SellableQuantity > 0 && (slow <= 0m || close < support))
{
    Trace("엘더 강도지수 재가속 청산", StrategyTraceKind.Condition, close, $"FI(2) {fast:G5} · FI(13) {slow:G5}");
    return ExitLong(tag: "force-recovery-exit");
}

var isIntraday = latest.ClosedAt - prev.ClosedAt <= TimeSpan.FromHours(1);
var kst = latest.ClosedAt.ToOffset(TimeSpan.FromHours(9)).TimeOfDay;
var closingWindow = IsStock && isIntraday && kst >= new TimeSpan(15, 10, 0) && kst <= new TimeSpan(15, 35, 0);
var spreadOk = SpreadPercent is null or <= 0.5m;
if (!CanEnterLong || LongQuantity != 0 || ShortQuantity != 0 || !EntryCheck(spreadOk) || !EntryCheck(!closingWindow) ||
    latest.Volume <= 0 || TickSize <= 0 || 2m * TickSize > close * 0.04m || atr <= 0)
    return WaitForEntry("진입 필터 미충족");

var stop = close - Math.Clamp(2m * atr, 2m * TickSize, close * 0.04m);
if (EntryCheck(setup) && EntryCheck(close > latest.Open) && EntryCheck(before <= 0m) && EntryCheck(fast > 0m) && EntryCheck(close > prev.Close)
    && EntryCheck(stop > 0) && EntryCheck(stop < BuyLimit))
{
    Trace("엘더 강도지수 재가속 진입", StrategyTraceKind.Condition, close, $"FI(2) {fast:G5} · FI(13) {slow:G5} · 손절 {stop:G8}");
    return EnterLong(stopLossPrice: stop, trailingStopPercent: 1.9m, allocationHint: 0.95m, tag: "force-recovery-entry");
}
return null;
