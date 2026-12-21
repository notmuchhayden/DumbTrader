/* ============================================================================
 * 전략 ID  volume-node (최대 거래 가격대 상향 이탈)
 * 대상     국내주식 / 해외선물 · 10분봉 · 롱 진입과 보유 관리
 * 개요     Volume-by-Price를 응용해 직전 24봉 종가 범위를 8등분하고 각 종가에 봉 거래량을 배정한다. 가장 거래가 많았던 구간에서 벗어나는 힘을 본다.
 * 참고     https://chartschool.stockcharts.com/table-of-contents/technical-indicators-and-overlays/technical-overlays/volume-by-price
 *          기간, 임계값과 위험 한도는 분봉에 맞춘 구현 설정이다.
 *
 * [진입 조건]
 *  - 직전 종가가 최대 거래 구간(24봉 중 20% 이상, 폭 1틱 이상) 안에 있고 현재 양봉이 그 상단 돌파, 거래량은 직전 24봉 평균 이상, 윗꼬리는 고저폭의 30% 이하.
 *  - 완성봉 25개 이상, 매수 허용, 미보유, 미체결 없음, 현재 거래량 양수.
 *  - 스프레드 미제공 또는 0.5% 이하. 주식 장중 15:10~15:35 KST 신규 진입 차단.
 * [청산 및 보호]
 *  - 종가가 매 봉 갱신한 최대 거래 구간의 중심 하회 또는 직전 5봉 저가 이탈 시 매도 가능 전량 청산.
 *  - stopLossPrice는 종가에서 14봉 ATR 2배를 차감한다. 손절폭은 최소 2틱, 최대 4%.
 *    손절가가 양수가 아니거나 매수 지정가 이상이면 진입하지 않는다.
 *  - trailingStopPercent 2.2%, allocationHint 1.0. 수량은 호스트 PositionSizer가 결정한다.
 * [차트 시각화]
 *  - Line(최대 거래 구간 중심), Step(매물대 상단), Band(거래 집중), Condition(진입·청산).
 * ============================================================================ */

if (Bars.Length < 25 || PendingBuy > 0 || PendingSell > 0)
    return WaitForEntry(PendingBuy > 0 || PendingSell > 0 ? "미체결 주문" : $"완성봉 부족 {Bars.Length}/25");

var latest = Bars[^1];
var prev = Bars[^2];
var close = latest.Close;
if (close <= 0)
    return WaitForEntry("유효하지 않은 종가");

var history = Bars.Skip(Bars.Length - 25).Take(24);
var floor = history.Min(b => b.Close);
var width = (history.Max(b => b.Close) - floor) / 8m;
var volumes = new decimal[8];
if (width > 0)
{
    foreach (var bar in history)
    {
        // 최고 종가는 마지막 구간에 포함한다.
        int index = Math.Min(7, (int)((bar.Close - floor) / width));
        volumes[index] += Math.Max(0m, bar.Volume);
    }
}
var total = volumes.Sum();
var node = Array.IndexOf(volumes, volumes.Max());
var share = total > 0 ? volumes[node] / total : 0m;
var lower = floor + node * width;
var upper = lower + width;
var center = (lower + upper) / 2m;
var support = history.TakeLast(5).Min(b => b.Low);

decimal tr = 0m;
for (int i = Bars.Length - 14; i < Bars.Length; i++)
{
    var prior = Bars[i - 1].Close;
    tr += Math.Max(Bars[i].High, prior) - Math.Min(Bars[i].Low, prior);
}
var atr = tr / 14m;
var setup = width >= TickSize && share >= 0.20m;

Trace("최대 거래 구간 중심", StrategyTraceKind.Line, center);
Trace("매물대 상단", StrategyTraceKind.Step, upper);
Trace("거래 집중", StrategyTraceKind.Band, setup ? 1m : 0m, $"최대 거래 비중 {share:P1} · 폭 {width:G8}");

if (LongQuantity > 0 && SellableQuantity > 0 && (close < center || close < support))
{
    Trace("최대 거래 가격대 상향 이탈 청산", StrategyTraceKind.Condition, close, $"최대 거래 비중 {share:P1} · 폭 {width:G8}");
    return ExitLong(tag: "volume-node-exit");
}

var isIntraday = latest.ClosedAt - prev.ClosedAt <= TimeSpan.FromHours(1);
var kst = latest.ClosedAt.ToOffset(TimeSpan.FromHours(9)).TimeOfDay;
var closingWindow = IsStock && isIntraday && kst >= new TimeSpan(15, 10, 0) && kst <= new TimeSpan(15, 35, 0);
var spreadOk = SpreadPercent is null or <= 0.5m;
if (!CanEnterLong || LongQuantity != 0 || ShortQuantity != 0 || !EntryCheck(spreadOk) || !EntryCheck(!closingWindow) ||
    latest.Volume <= 0 || TickSize <= 0 || 2m * TickSize > close * 0.04m || atr <= 0)
    return WaitForEntry("진입 필터 미충족");

var stop = close - Math.Clamp(2m * atr, 2m * TickSize, close * 0.04m);
if (EntryCheck(setup) && EntryCheck(close > latest.Open) && EntryCheck(prev.Close >= lower) && EntryCheck(prev.Close <= upper) && EntryCheck(close > upper)
    && EntryCheck(latest.Volume >= total / 24m) && EntryCheck(latest.High - close <= 0.3m * (latest.High - latest.Low))
    && EntryCheck(stop > 0) && EntryCheck(stop < BuyLimit))
{
    Trace("최대 거래 가격대 상향 이탈 진입", StrategyTraceKind.Condition, close, $"최대 거래 비중 {share:P1} · 폭 {width:G8} · 손절 {stop:G8}");
    return EnterLong(stopLossPrice: stop, trailingStopPercent: 2.2m, allocationHint: 1.0m, tag: "volume-node-entry");
}
return null;
