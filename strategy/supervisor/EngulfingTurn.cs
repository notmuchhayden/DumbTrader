/* ============================================================================
 * 전략 ID  engulfing-turn (약세 뒤 강세 장악형)
 * 대상     국내주식 / 해외선물 · 5분봉 · 롱 진입 및 보유 관리
 * 개요     두 봉의 실제 몸통을 비교해 직전 매도세가 매수세에 흡수된 구간을 찾는다.
 * 참고     https://chartschool.stockcharts.com/table-of-contents/chart-analysis/candlestick-charts/candlestick-bullish-reversal-patterns
 * 적용     완성봉에서 탐지하도록 설계한 변형으로, 임계값과 보호 규칙은 구현 설정이다.
 * ----------------------------------------------------------------------------
 * 진입     직전 5봉 수익률이 음수이고 직전 음봉 몸통을 양봉이 장악하며 종가가 직전 시가를 넘되 직전 10봉 평균보다 낮으면 매수.
 *          미보유·미체결 없음·CanEnterLong 허용, 스프레드 미제공 또는 0.5% 이하이며 국내주식 분봉은 한국시간 15:10~15:35 제외.
 * 청산     직전 10봉 평균가 회복 또는 직전 2봉 최저가 이탈로 청산.
 * 보호     손절은 두 패턴 봉의 최저가 아래 1틱에서 종가 대비 최대 4%로 제한, 추적 손절 1.5%.
 * 비중     PositionSizer에 allocationHint 0.8 전달. 손절가가 주문가의 보호 방향에 없으면 진입 보류.
 * 차트     Line(10봉 평균) · Step(직전 시가, 2봉 저가) · Band(5봉 하락 후 장악)
 *          Condition(롱 진입·청산 가격과 사유)
 * ============================================================================ */

if (Bars.Length < 11 || PendingBuy > 0 || PendingSell > 0)
    return WaitForEntry(PendingBuy > 0 || PendingSell > 0 ? "미체결 주문" : $"완성봉 부족 {Bars.Length}/11");

var latest = Bars[^1];
var prev = Bars[^2];
var close = latest.Close;
if (close <= 0)
    return WaitForEntry("유효하지 않은 종가");

var mean = Bars.Skip(Bars.Length - 11).Take(10).Average(b => b.Close);
var floor = Math.Min(prev.Low, Bars[^3].Low);
var decline = prev.Close < Bars[^7].Close;
var engulf = prev.Close < prev.Open && latest.Open <= prev.Close &&
    close > latest.Open && close > prev.Open;

Trace("10봉 평균", StrategyTraceKind.Line, mean);
Trace("직전 시가", StrategyTraceKind.Step, prev.Open);
Trace("2봉 저가", StrategyTraceKind.Step, floor);
Trace("5봉 하락 후 장악", StrategyTraceKind.Band, decline && engulf ? 1m : 0m,
    $"직전 몸통 {prev.Open - prev.Close:G8} · 현재 몸통 {close - latest.Open:G8}");

if (LongQuantity > 0 && SellableQuantity > 0 && (close >= mean || close < floor))
{
    Trace("롱 청산", StrategyTraceKind.Condition, close, close >= mean ? "10봉 평균 회복" : "직전 저가 이탈");
    return ExitLong(tag: "engulfing-turn-exit");
}

var intraday = latest.ClosedAt - prev.ClosedAt <= TimeSpan.FromHours(1);
var kst = latest.ClosedAt.ToOffset(TimeSpan.FromHours(9)).TimeOfDay;
var closingWindow = IsStock && intraday && kst >= new TimeSpan(15, 10, 0) && kst <= new TimeSpan(15, 35, 0);
var spreadOk = SpreadPercent is null or <= 0.5m;
if (EntryCheck(CanEnterLong) && EntryCheck(LongQuantity == 0) && EntryCheck(ShortQuantity == 0) && EntryCheck(!closingWindow) && EntryCheck(spreadOk) &&
    EntryCheck(decline) && EntryCheck(engulf) && EntryCheck(close < mean))
{
    var stop = Math.Max(Math.Min(prev.Low, latest.Low) - TickSize, close * 0.96m);
    if (stop <= 0 || stop >= Math.Min(close, BuyLimit))
        return WaitForEntry("손절가·지정가 부적합");

    Trace("롱 진입", StrategyTraceKind.Condition, close, $"약세 뒤 강세 장악형 · 손절 {stop:G8}");
    return EnterLong(stopLossPrice: stop, trailingStopPercent: 1.5m,
        allocationHint: 0.8m, tag: "engulfing-turn-entry");
}

return null;
