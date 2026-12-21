/* ============================================================================
 * 전략 ID  : directional-strength (방향성 강도 확대 매수)
 * 대상     : 국내주식 / 해외선물 · 10분봉 · 롱 진입 및 보유 관리
 * 개요     : Wilder 방향성 지표로 고가의 상승 우위와 추세 강도 확대가 함께 나타나는지 확인한다.
 * 참고     : https://chartschool.stockcharts.com/table-of-contents/technical-indicators-and-overlays/technical-indicators/average-directional-index-adx
 *            지표를 단일 종목의 완성봉에 적용한 변형이며 임계값은 구현 설정이다.
 * 진입     : 32봉 이상, 미체결·보유 없음, CanEnterLong 허용, 스프레드 미제공 또는 0.5% 이하.
 *            국내주식 분봉의 15:10~15:35 KST 차단. 10봉 +DI > −DI, ADX(10) ≥ 22 및 상승, 10봉선 상승과 종가가 그 위 5% 이내인 양봉에서 매수.
 * 청산     : +DI ≤ −DI 또는 ADX < 18이면 청산. 미체결 시 대기하며 진입 필터는 청산에 적용하지 않는다.
 * 보호     : 종가−Wilder ATR(10) 2배 기준 손절(종가 대비 최소 1틱, 최대 3%), 트레일링 2.5%. 손절선과 지정가 사이에 1틱 이상 확보.
 * 비중     : allocationHint 1.0로 PositionSizer에 계좌 한도와 손절폭을 반영한 수량 산출 위임.
 * 차트     : Line(10봉선), Step(ATR 하단), Band(방향성 강도), Condition(진입·청산).
 * ============================================================================ */

if (Bars.Length < 32 || PendingBuy > 0 || PendingSell > 0)
    return WaitForEntry(PendingBuy > 0 || PendingSell > 0 ? "미체결 주문" : $"완성봉 부족 {Bars.Length}/32");

var latest = Bars[^1];
var close = latest.Close;
if (close <= 0)
    return WaitForEntry("유효하지 않은 종가");

const int period = 10;
var window = Bars.TakeLast(32).ToArray();
decimal plus = 0m, minus = 0m, tr = 0m;
decimal diPlus = 0m, diMinus = 0m, adx = 0m, previousAdx = 0m;
for (int i = 1; i < window.Length; i++)
{
    var bar = window[i];
    var prev = window[i - 1];
    var up = bar.High - prev.High;
    var down = prev.Low - bar.Low;
    var range = Math.Max(bar.High, prev.Close) - Math.Min(bar.Low, prev.Close);
    // 첫 10개 변화량은 합계, 이후에는 Wilder 평활 합계를 쓴다.
    var decay = i <= period ? 1m : (period - 1m) / period;
    plus = decay * plus + (up > 0 && up > down ? up : 0m);
    minus = decay * minus + (down > 0 && down > up ? down : 0m);
    tr = decay * tr + range;
    if (i < period) continue;
    diPlus = tr > 0 ? 100m * plus / tr : 0m;
    diMinus = tr > 0 ? 100m * minus / tr : 0m;
    var sum = diPlus + diMinus;
    var dx = sum > 0 ? 100m * Math.Abs(diPlus - diMinus) / sum : 0m;
    previousAdx = adx;
    adx += (dx - adx) / Math.Min(period, i - period + 1);
}
var mean = Bars.TakeLast(period).Average(b => b.Close);
var lower = close - 2m * tr / period;
var strong = diPlus > diMinus && adx >= 22m && adx > previousAdx;
var detail = $"+DI {diPlus:F1} · −DI {diMinus:F1} · ADX {adx:F1}";
Trace("10봉 평균", StrategyTraceKind.Line, mean);
Trace("ATR 하단", StrategyTraceKind.Step, lower);
Trace("방향성 확대", StrategyTraceKind.Band, strong ? 1m : 0m, detail);

if (LongQuantity > 0 && SellableQuantity > 0 && (diPlus <= diMinus || adx < 18m))
{
    Trace("방향성 강도 확대 매수 청산", StrategyTraceKind.Condition, close, detail);
    return ExitLong(tag: "directional-strength-exit");
}

var isIntraday = latest.ClosedAt - Bars[^2].ClosedAt <= TimeSpan.FromHours(1);
var kst = latest.ClosedAt.ToOffset(TimeSpan.FromHours(9)).TimeOfDay;
var closingWindow = IsStock && isIntraday && kst >= new TimeSpan(15, 10, 0) && kst <= new TimeSpan(15, 35, 0);
var spreadOk = SpreadPercent is null or <= 0.5m;
if (EntryCheck(!closingWindow) && EntryCheck(CanEnterLong) && EntryCheck(LongQuantity == 0) && EntryCheck(ShortQuantity == 0) && EntryCheck(spreadOk) &&
    EntryCheck(TickSize > 0) && EntryCheck(BuyLimit > 0) && EntryCheck(strong) && EntryCheck(close > Bars[^11].Close) &&
    EntryCheck(close > mean) && EntryCheck(close <= mean * 1.05m) && EntryCheck(close > latest.Open))
{
    var stop = Math.Max(close * 0.97m, Math.Min(lower, close - TickSize));
    if (stop > Math.Min(close, BuyLimit) - TickSize)
        return WaitForEntry("손절가·지정가 부적합");
    Trace("방향성 강도 확대 매수 진입", StrategyTraceKind.Condition, close, $"{detail} · 손절 {stop:G8}");
    return EnterLong(stopLossPrice: stop, trailingStopPercent: 2.5m, allocationHint: 1.0m, tag: "directional-strength-entry");
}

return null;
