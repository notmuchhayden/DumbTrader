/* ============================================================================
 * 전략 ID  chaikin-pressure (차이킨 매집 전환)
 * 대상     국내주식 / 해외선물 · 10분봉 · 롱 진입과 보유 관리
 * 개요     Marc Chaikin의 CMF를 분봉에 적용한다. 거래량이 큰 봉에서 종가가 고가에 붙는 현상이 누적되면 매집 후보로 본다.
 * 참고     https://chartschool.stockcharts.com/table-of-contents/technical-indicators-and-overlays/technical-indicators/chaikin-money-flow-cmf
 *          기간, 임계값과 위험 한도는 분봉에 맞춘 구현 설정이다.
 *
 * [진입 조건]
 *  - 20봉 CMF가 +0.05를 상향 통과하고 종가가 10봉 평균을 넘는 양봉.
 *  - 완성봉 21개 이상, 매수 허용, 미보유, 미체결 없음, 현재 거래량 양수.
 *  - 스프레드 미제공 또는 0.5% 이하. 주식 장중 15:10~15:35 KST 신규 진입 차단.
 * [청산 및 보호]
 *  - CMF가 -0.05 미만이거나 종가가 직전 5봉 저가 이탈 시 매도 가능 전량 청산.
 *  - stopLossPrice는 종가에서 14봉 ATR 2배를 차감한다. 손절폭은 최소 2틱, 최대 4%.
 *    손절가가 양수가 아니거나 매수 지정가 이상이면 진입하지 않는다.
 *  - trailingStopPercent 2.0%, allocationHint 0.9. 수량은 호스트 PositionSizer가 결정한다.
 * [차트 시각화]
 *  - Line(10봉 평균), Step(5봉 지지), Band(매집 우위), Condition(진입·청산).
 * ============================================================================ */

if (Bars.Length < 21 || PendingBuy > 0 || PendingSell > 0)
    return WaitForEntry(PendingBuy > 0 || PendingSell > 0 ? "미체결 주문" : $"완성봉 부족 {Bars.Length}/21");

var latest = Bars[^1];
var prev = Bars[^2];
var close = latest.Close;
if (close <= 0)
    return WaitForEntry("유효하지 않은 종가");

// 종가의 봉 내 위치를 거래량으로 가중한다. 고저가가 같은 봉의 기여도는 0이다.
decimal MoneyFlow(int end)
{
    decimal sum = 0m, volume = 0m;
    for (int i = end - 20; i < end; i++)
    {
        var bar = Bars[i];
        if (bar.Volume <= 0) continue;
        var width = bar.High - bar.Low;
        if (width > 0)
            sum += (2m * bar.Close - bar.High - bar.Low) / width * bar.Volume;
        volume += bar.Volume;
    }
    return volume > 0 ? sum / volume : 0m;
}

var previousFlow = MoneyFlow(Bars.Length - 1);
var flow = MoneyFlow(Bars.Length);
var mean = Bars.TakeLast(10).Average(b => b.Close);
var support = Bars.Skip(Bars.Length - 6).Take(5).Min(b => b.Low);

decimal tr = 0m;
for (int i = Bars.Length - 14; i < Bars.Length; i++)
{
    var prior = Bars[i - 1].Close;
    tr += Math.Max(Bars[i].High, prior) - Math.Min(Bars[i].Low, prior);
}
var atr = tr / 14m;
var setup = flow > 0.05m;

Trace("10봉 평균", StrategyTraceKind.Line, mean);
Trace("5봉 지지", StrategyTraceKind.Step, support);
Trace("매집 우위", StrategyTraceKind.Band, setup ? 1m : 0m, $"CMF {flow:F3} · 직전 {previousFlow:F3}");

if (LongQuantity > 0 && SellableQuantity > 0 && (flow < -0.05m || close < support))
{
    Trace("차이킨 매집 전환 청산", StrategyTraceKind.Condition, close, $"CMF {flow:F3} · 직전 {previousFlow:F3}");
    return ExitLong(tag: "chaikin-pressure-exit");
}

var isIntraday = latest.ClosedAt - prev.ClosedAt <= TimeSpan.FromHours(1);
var kst = latest.ClosedAt.ToOffset(TimeSpan.FromHours(9)).TimeOfDay;
var closingWindow = IsStock && isIntraday && kst >= new TimeSpan(15, 10, 0) && kst <= new TimeSpan(15, 35, 0);
var spreadOk = SpreadPercent is null or <= 0.5m;
if (!CanEnterLong || LongQuantity != 0 || ShortQuantity != 0 || !EntryCheck(spreadOk) || !EntryCheck(!closingWindow) ||
    latest.Volume <= 0 || TickSize <= 0 || 2m * TickSize > close * 0.04m || atr <= 0)
    return WaitForEntry("진입 필터 미충족");

var stop = close - Math.Clamp(2m * atr, 2m * TickSize, close * 0.04m);
if (EntryCheck(setup) && EntryCheck(close > latest.Open) && EntryCheck(previousFlow <= 0.05m) && EntryCheck(close > mean)
    && EntryCheck(stop > 0) && EntryCheck(stop < BuyLimit))
{
    Trace("차이킨 매집 전환 진입", StrategyTraceKind.Condition, close, $"CMF {flow:F3} · 직전 {previousFlow:F3} · 손절 {stop:G8}");
    return EnterLong(stopLossPrice: stop, trailingStopPercent: 2.0m, allocationHint: 0.9m, tag: "chaikin-pressure-entry");
}
return null;
