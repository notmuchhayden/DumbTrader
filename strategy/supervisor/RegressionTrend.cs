/* ============================================================================
 * 전략 ID  : regression-trend (회귀 기울기 추세 매수)
 * 대상     : 국내주식 / 해외선물 · 10분봉 · 롱 진입 및 보유 관리
 * 개요     : 24봉 종가 회귀선의 기울기와 잔차 대비 위치로 추세의 일관성과 추격 위험을 구분한다.
 * 참고     : https://www.cmegroup.com/content/dam/cmegroup/education/files/improving-time-series-momentum-strategies.pdf
 *            지표를 단일 종목의 완성봉에 적용한 변형이며 임계값은 구현 설정이다.
 * 진입     : 24봉 이상, 미체결·보유 없음, CanEnterLong 허용, 스프레드 미제공 또는 0.5% 이하.
 *            국내주식 분봉의 15:10~15:35 KST 차단. 잔차 표준오차 σ(하한 1틱)로 계산한 24봉 회귀 기울기 t값 ≥ 3, 적합가 ±1σ 안에서 10봉선 상승 및 양봉 시 매수.
 * 청산     : t값 < 1 또는 종가가 적합가−2σ 미만이면 청산. 미체결 시 대기하며 진입 필터는 청산에 적용하지 않는다.
 * 보호     : 적합가−2σ 기준 손절(종가 대비 최소 1틱, 최대 3%), 트레일링 2.4%. 손절선과 지정가 사이에 1틱 이상 확보.
 * 비중     : allocationHint 1.0로 PositionSizer에 계좌 한도와 손절폭을 반영한 수량 산출 위임.
 * 차트     : Line(회귀 적합가), Step(2σ 하단), Band(상승 추세와 잔차), Condition(진입·청산).
 * ============================================================================ */

if (Bars.Length < 24 || PendingBuy > 0 || PendingSell > 0)
    return WaitForEntry(PendingBuy > 0 || PendingSell > 0 ? "미체결 주문" : $"완성봉 부족 {Bars.Length}/24");

var latest = Bars[^1];
var close = latest.Close;
if (close <= 0)
    return WaitForEntry("유효하지 않은 종가");

const int length = 24;
var mean = Bars.TakeLast(length).Average(b => b.Close);
decimal xx = 0m, xy = 0m;
for (int i = 0; i < length; i++)
{
    var x = i - (length - 1) / 2m;
    xx += x * x;
    xy += x * (Bars[Bars.Length - length + i].Close - mean);
}
var slope = xy / xx;
var fit = mean + slope * (length - 1) / 2m;
decimal squared = 0m;
for (int i = 0; i < length; i++)
{
    var residual = Bars[^(i + 1)].Close - (fit - i * slope);
    squared += residual * residual;
}
var sigma = Math.Max(TickSize, (decimal)Math.Sqrt((double)(squared / (length - 2))));
var score = sigma > 0 ? slope * (decimal)Math.Sqrt((double)xx) / sigma : 0m;
var lower = fit - 2m * sigma;
// 10봉 단순평균의 기울기 부호는 새 종가와 빠져나간 종가의 차이로 결정된다.
var trend = score >= 3m && close > Bars[^11].Close;
var detail = $"기울기 t={score:F2} · 잔차 {close - fit:G6} · σ {sigma:G6}";
Trace("24봉 회귀 적합가", StrategyTraceKind.Line, fit);
Trace("회귀 하단", StrategyTraceKind.Step, lower);
Trace("회귀 상승", StrategyTraceKind.Band, trend ? 1m : 0m, detail);

if (LongQuantity > 0 && SellableQuantity > 0 && (score < 1m || close < lower))
{
    Trace("회귀 기울기 추세 매수 청산", StrategyTraceKind.Condition, close, detail);
    return ExitLong(tag: "regression-trend-exit");
}

var isIntraday = latest.ClosedAt - Bars[^2].ClosedAt <= TimeSpan.FromHours(1);
var kst = latest.ClosedAt.ToOffset(TimeSpan.FromHours(9)).TimeOfDay;
var closingWindow = IsStock && isIntraday && kst >= new TimeSpan(15, 10, 0) && kst <= new TimeSpan(15, 35, 0);
var spreadOk = SpreadPercent is null or <= 0.5m;
if (EntryCheck(!closingWindow) && EntryCheck(CanEnterLong) && EntryCheck(LongQuantity == 0) && EntryCheck(ShortQuantity == 0) && EntryCheck(spreadOk) &&
    EntryCheck(TickSize > 0) && EntryCheck(BuyLimit > 0) && EntryCheck(trend) && EntryCheck(Math.Abs(close - fit) <= sigma) && EntryCheck(close > latest.Open))
{
    var stop = Math.Max(close * 0.97m, Math.Min(lower, close - TickSize));
    if (stop > Math.Min(close, BuyLimit) - TickSize)
        return WaitForEntry("손절가·지정가 부적합");
    Trace("회귀 기울기 추세 매수 진입", StrategyTraceKind.Condition, close, $"{detail} · 손절 {stop:G8}");
    return EnterLong(stopLossPrice: stop, trailingStopPercent: 2.4m, allocationHint: 1.0m, tag: "regression-trend-entry");
}

return null;
