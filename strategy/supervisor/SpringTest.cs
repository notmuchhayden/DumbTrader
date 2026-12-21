/* ============================================================================
 * 전략 ID  spring-test (저거래량 스프링 재확인)
 * 대상     국내주식 / 해외선물 · 5분봉 · 롱 진입 및 보유 관리
 * 개요     Wyckoff의 스프링과 재시험을 지지선 복귀와 다음 봉 저점 상승으로 근사한다.
 * 참고     https://chartschool.stockcharts.com/table-of-contents/market-analysis/wyckoff-analysis-articles/the-wyckoff-method-a-tutorial
 * 적용     완성봉에서 탐지하도록 설계한 변형으로, 임계값과 보호 규칙은 구현 설정이다.
 * ----------------------------------------------------------------------------
 * 진입     직전 봉이 앞선 16봉 평균보다 적은 양의 거래량으로 16봉 저점을 잠시 깨고 회복한 뒤 더 높은 저점의 양봉이 직전 종가 위, 16봉 고점 아래로 마감하면 매수.
 *          미보유·미체결 없음·CanEnterLong 허용, 스프레드 미제공 또는 0.5% 이하이며 국내주식 분봉은 한국시간 15:10~15:35 제외.
 * 청산     직전 16봉 최고가 도달 또는 직전 3봉 저가 이탈로 청산.
 * 보호     손절은 직전 스프링 저가 아래 1틱에서 종가 대비 최대 4%로 제한, 추적 손절 1.8%.
 *          진입 시 16봉 고점까지의 지정가 기준 여유가 손절폭의 1.5배 이상이고 최소 4틱이어야 한다.
 * 비중     PositionSizer에 allocationHint 0.8 전달. 손절가가 주문가의 보호 방향에 없으면 진입 보류.
 * 차트     Line(16봉 상단) · Step(스프링 지지선, 3봉 저가) · Band(저거래량 스프링)
 *          Condition(롱 진입·청산 가격과 사유)
 * ============================================================================ */

if (Bars.Length < 18 || PendingBuy > 0 || PendingSell > 0)
    return WaitForEntry(PendingBuy > 0 || PendingSell > 0 ? "미체결 주문" : $"완성봉 부족 {Bars.Length}/18");

var latest = Bars[^1];
var prev = Bars[^2];
var close = latest.Close;
if (close <= 0)
    return WaitForEntry("유효하지 않은 종가");

var box = Bars.Skip(Bars.Length - 18).Take(16).ToArray();
var support = box.Min(b => b.Low);
var meanVolume = box.Average(b => (decimal)b.Volume);
var ceiling = Bars.Skip(Bars.Length - 17).Take(16).Max(b => b.High);
var floor = Bars.Skip(Bars.Length - 4).Take(3).Min(b => b.Low);
var spring = prev.Volume > 0 && prev.Volume < meanVolume &&
    prev.Low < support && prev.Close >= support;

Trace("16봉 상단", StrategyTraceKind.Line, ceiling);
Trace("스프링 지지선", StrategyTraceKind.Step, support);
Trace("3봉 저가", StrategyTraceKind.Step, floor);
Trace("저거래량 스프링", StrategyTraceKind.Band, spring ? 1m : 0m,
    $"직전량 {prev.Volume:N0} · 기준 {meanVolume:N0}");

if (LongQuantity > 0 && SellableQuantity > 0 && (close >= ceiling || close < floor))
{
    Trace("롱 청산", StrategyTraceKind.Condition, close, close >= ceiling ? "박스 상단 도달" : "3봉 저점 이탈");
    return ExitLong(tag: "spring-test-exit");
}

var intraday = latest.ClosedAt - prev.ClosedAt <= TimeSpan.FromHours(1);
var kst = latest.ClosedAt.ToOffset(TimeSpan.FromHours(9)).TimeOfDay;
var closingWindow = IsStock && intraday && kst >= new TimeSpan(15, 10, 0) && kst <= new TimeSpan(15, 35, 0);
var spreadOk = SpreadPercent is null or <= 0.5m;
if (EntryCheck(CanEnterLong) && EntryCheck(LongQuantity == 0) && EntryCheck(ShortQuantity == 0) && EntryCheck(!closingWindow) && EntryCheck(spreadOk) &&
    EntryCheck(spring) && EntryCheck(latest.Low > prev.Low) && EntryCheck(close > latest.Open) && EntryCheck(close > prev.Close) && EntryCheck(close < ceiling))
{
    var stop = Math.Max(prev.Low - TickSize, close * 0.96m);
    if (stop <= 0 || stop >= Math.Min(close, BuyLimit))
        return WaitForEntry("손절가·지정가 부적합");
    if (TickSize <= 0 || ceiling - BuyLimit < Math.Max(4m * TickSize, 1.5m * (BuyLimit - stop)))
        return WaitForEntry("최소 기대폭·손익비 미충족");

    Trace("롱 진입", StrategyTraceKind.Condition, close, $"저거래량 스프링 재확인 · 손절 {stop:G8}");
    return EnterLong(stopLossPrice: stop, trailingStopPercent: 1.8m,
        allocationHint: 0.8m, tag: "spring-test-entry");
}

return null;
