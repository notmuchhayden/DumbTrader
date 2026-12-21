/* ============================================================================
 * 전략 ID  obv-disagreement (OBV 강세 괴리 반전)
 * 대상     국내주식 / 해외선물 · 10분봉 · 롱 진입과 보유 관리
 * 개요     Joe Granville의 OBV를 응용한다. 하락 중 상승 봉에 거래량이 더 모인 구간을 찾고 가격이 반전할 때까지 기다린다.
 * 참고     https://chartschool.stockcharts.com/table-of-contents/technical-indicators-and-overlays/technical-indicators/on-balance-volume-obv
 *          기간, 임계값과 위험 한도는 분봉에 맞춘 구현 설정이다.
 *
 * [진입 조건]
 *  - 직전까지 12봉 종가 하락에도 OBV 순증이 동기간 거래량의 10% 이상이고 직전 고가를 넘는 양봉 종가가 직전 12봉 최고가 미만.
 *  - 완성봉 15개 이상, 매수 허용, 미보유, 미체결 없음, 현재 거래량 양수.
 *  - 스프레드 미제공 또는 0.5% 이하. 주식 장중 15:10~15:35 KST 신규 진입 차단.
 * [청산 및 보호]
 *  - 직전까지 12봉 OBV 순증 소멸, 종가가 직전 12봉 최고가 도달 또는 직전 4봉 저가 이탈 시 매도 가능 전량 청산.
 *  - stopLossPrice는 종가에서 14봉 ATR 2배를 차감한다. 손절폭은 최소 2틱, 최대 4%.
 *    손절가가 양수가 아니거나 매수 지정가 이상이면 진입하지 않는다.
 *  - trailingStopPercent 1.8%, allocationHint 0.8. 수량은 호스트 PositionSizer가 결정한다.
 * [차트 시각화]
 *  - Line(12봉 평균), Step(12봉 반등 목표), Band(OBV 강세 괴리), Condition(진입·청산).
 * ============================================================================ */

if (Bars.Length < 15 || PendingBuy > 0 || PendingSell > 0)
    return WaitForEntry(PendingBuy > 0 || PendingSell > 0 ? "미체결 주문" : $"완성봉 부족 {Bars.Length}/15");

var latest = Bars[^1];
var prev = Bars[^2];
var close = latest.Close;
if (close <= 0)
    return WaitForEntry("유효하지 않은 종가");

// 최신 봉을 제외한 직전 12개의 종가 변화에 부호를 붙인다.
decimal net = 0m, total = 0m;
for (int i = Bars.Length - 13; i < Bars.Length - 1; i++)
{
    var volume = Math.Max(0m, Bars[i].Volume);
    net += Math.Sign(Bars[i].Close - Bars[i - 1].Close) * volume;
    total += volume;
}
var ratio = total > 0 ? net / total : 0m;
var history = Bars.Skip(Bars.Length - 13).Take(12);
var mean = history.Average(b => b.Close);
var target = history.Max(b => b.High);
var support = history.TakeLast(4).Min(b => b.Low);

decimal tr = 0m;
for (int i = Bars.Length - 14; i < Bars.Length; i++)
{
    var prior = Bars[i - 1].Close;
    tr += Math.Max(Bars[i].High, prior) - Math.Min(Bars[i].Low, prior);
}
var atr = tr / 14m;
var setup = prev.Close < Bars[^14].Close && ratio >= 0.10m;

Trace("12봉 평균", StrategyTraceKind.Line, mean);
Trace("12봉 반등 목표", StrategyTraceKind.Step, target);
Trace("OBV 강세 괴리", StrategyTraceKind.Band, setup ? 1m : 0m, $"12봉 OBV 순변화율 {ratio:P1} · 직전 고가 {prev.High:G8}");

if (LongQuantity > 0 && SellableQuantity > 0 && (ratio <= 0m || close >= target || close < support))
{
    Trace("OBV 강세 괴리 반전 청산", StrategyTraceKind.Condition, close, $"12봉 OBV 순변화율 {ratio:P1} · 직전 고가 {prev.High:G8}");
    return ExitLong(tag: "obv-disagreement-exit");
}

var isIntraday = latest.ClosedAt - prev.ClosedAt <= TimeSpan.FromHours(1);
var kst = latest.ClosedAt.ToOffset(TimeSpan.FromHours(9)).TimeOfDay;
var closingWindow = IsStock && isIntraday && kst >= new TimeSpan(15, 10, 0) && kst <= new TimeSpan(15, 35, 0);
var spreadOk = SpreadPercent is null or <= 0.5m;
if (!CanEnterLong || LongQuantity != 0 || ShortQuantity != 0 || !EntryCheck(spreadOk) || !EntryCheck(!closingWindow) ||
    latest.Volume <= 0 || TickSize <= 0 || 2m * TickSize > close * 0.04m || atr <= 0)
    return WaitForEntry("진입 필터 미충족");

var stop = close - Math.Clamp(2m * atr, 2m * TickSize, close * 0.04m);
if (EntryCheck(setup) && EntryCheck(close > latest.Open) && EntryCheck(close > prev.High) && EntryCheck(close < target)
    && EntryCheck(stop > 0) && EntryCheck(stop < BuyLimit))
{
    Trace("OBV 강세 괴리 반전 진입", StrategyTraceKind.Condition, close, $"12봉 OBV 순변화율 {ratio:P1} · 직전 고가 {prev.High:G8} · 손절 {stop:G8}");
    return EnterLong(stopLossPrice: stop, trailingStopPercent: 1.8m, allocationHint: 0.8m, tag: "obv-disagreement-entry");
}
return null;
