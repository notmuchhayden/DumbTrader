/* ============================================================================
 * 전략 ID  : path-efficiency (경로 효율 전환 매수)
 * 대상     : 국내주식 / 해외선물 · 10분봉 · 롱 진입 및 보유 관리
 * 개요     : 이동 거리 대비 순변위가 커질 때 적응형 평균이 위쪽으로 반응하는 경우만 매수한다.
 * 참고     : https://chartschool.stockcharts.com/table-of-contents/technical-indicators-and-overlays/technical-overlays/kaufmans-adaptive-moving-average-kama
 *            지표를 단일 종목의 완성봉에 적용한 변형이며 임계값은 구현 설정이다.
 * 진입     : 30봉 이상, 미체결·보유 없음, CanEnterLong 허용, 스프레드 미제공 또는 0.5% 이하.
 *            국내주식 분봉의 15:10~15:35 KST 차단. 10봉 효율비 ER이 0.45를 상향 돌파하고 KAMA(10,2,30)가 상승하며 종가가 KAMA 위 4% 이내인 양봉에서 매수.
 * 청산     : ER < 0.20 또는 종가가 KAMA 미만이면 청산. 미체결 시 대기하며 진입 필터는 청산에 적용하지 않는다.
 * 보호     : 최근 5봉 최저가 기준 손절(종가 대비 최소 1틱, 최대 3%), 트레일링 2.2%. 손절선과 지정가 사이에 1틱 이상 확보.
 * 비중     : allocationHint 0.95로 PositionSizer에 계좌 한도와 손절폭을 반영한 수량 산출 위임.
 * 차트     : Line(KAMA), Step(5봉 저점), Band(경로 효율), Condition(진입·청산).
 * ============================================================================ */

if (Bars.Length < 30 || PendingBuy > 0 || PendingSell > 0)
    return WaitForEntry(PendingBuy > 0 || PendingSell > 0 ? "미체결 주문" : $"완성봉 부족 {Bars.Length}/30");

var latest = Bars[^1];
var close = latest.Close;
if (close <= 0)
    return WaitForEntry("유효하지 않은 종가");

// 가장 오래된 10봉 평균을 시작점으로 매번 같은 길이의 이력에서 재구성한다.
var window = Bars.TakeLast(30).ToArray();
var kama = window.Take(10).Average(b => b.Close);
decimal previous = kama, er = 0m, previousEr = 0m;
for (int i = 10; i < window.Length; i++)
{
    decimal path = 0m;
    for (int j = i - 9; j <= i; j++)
        path += Math.Abs(window[j].Close - window[j - 1].Close);
    previousEr = er;
    er = path > 0 ? Math.Abs(window[i].Close - window[i - 10].Close) / path : 0m;
    var smoothing = 2m / 31m + er * (2m / 3m - 2m / 31m);
    previous = kama;
    kama += smoothing * smoothing * (window[i].Close - kama);
}
var support = Bars.TakeLast(5).Min(b => b.Low);
var efficient = er > 0.45m && kama > previous;
var detail = $"ER {previousEr:F2} → {er:F2} · KAMA {kama:G8}";
Trace("적응형 평균", StrategyTraceKind.Line, kama);
Trace("5봉 저점", StrategyTraceKind.Step, support);
Trace("상승 경로 효율", StrategyTraceKind.Band, efficient ? 1m : 0m, detail);

if (LongQuantity > 0 && SellableQuantity > 0 && (er < 0.20m || close < kama))
{
    Trace("경로 효율 전환 매수 청산", StrategyTraceKind.Condition, close, detail);
    return ExitLong(tag: "path-efficiency-exit");
}

var isIntraday = latest.ClosedAt - Bars[^2].ClosedAt <= TimeSpan.FromHours(1);
var kst = latest.ClosedAt.ToOffset(TimeSpan.FromHours(9)).TimeOfDay;
var closingWindow = IsStock && isIntraday && kst >= new TimeSpan(15, 10, 0) && kst <= new TimeSpan(15, 35, 0);
var spreadOk = SpreadPercent is null or <= 0.5m;
if (EntryCheck(!closingWindow) && EntryCheck(CanEnterLong) && EntryCheck(LongQuantity == 0) && EntryCheck(ShortQuantity == 0) && EntryCheck(spreadOk) &&
    EntryCheck(TickSize > 0) && EntryCheck(BuyLimit > 0) && EntryCheck(efficient) && EntryCheck(previousEr <= 0.45m) &&
    EntryCheck(close > kama) && EntryCheck(close <= kama * 1.04m) && EntryCheck(close > latest.Open))
{
    var stop = Math.Max(close * 0.97m, Math.Min(support, close - TickSize));
    if (stop > Math.Min(close, BuyLimit) - TickSize)
        return WaitForEntry("손절가·지정가 부적합");
    Trace("경로 효율 전환 매수 진입", StrategyTraceKind.Condition, close, $"{detail} · 손절 {stop:G8}");
    return EnterLong(stopLossPrice: stop, trailingStopPercent: 2.2m, allocationHint: 0.95m, tag: "path-efficiency-entry");
}

return null;
