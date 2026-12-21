/* ============================================================================
 * 전략 ID  failed-auction (해외선물 상단 돌파 실패)
 * 대상     해외선물 전용 · 5분봉 · 숏 진입 및 보유 관리
 * 개요     Adam Grimes의 실패 테스트를 두 봉으로 나눠 돌파 확인 뒤 박스에 재진입할 때만 역방향을 취한다.
 * 참고     https://www.adamhgrimes.com/failure-test-2/
 * 적용     완성봉에서 탐지하도록 설계한 변형으로, 임계값과 보호 규칙은 구현 설정이다.
 * ----------------------------------------------------------------------------
 * 진입     직전 종가가 앞선 16봉 최고가를 넘은 직후 음봉 종가가 그 고점 아래이면서 16봉 박스 중간가 위로 복귀하면 숏.
 *          미보유·미체결 없음·CanEnterShort 허용, 스프레드 미제공 또는 0.5% 이하.
 * 청산     16봉 박스 중간가 이하 또는 직전 2봉 최고가 상회로 청산.
 * 보호     손절은 두 패턴 봉의 최고가 위 1틱에서 종가 대비 최대 4%로 제한, 추적 손절 1.8%.
 *          진입 시 16봉 박스 중간가까지의 지정가 기준 여유가 손절폭의 1.5배 이상이고 최소 4틱이어야 한다.
 * 비중     PositionSizer에 allocationHint 0.8 전달. 손절가가 주문가의 보호 방향에 없으면 진입 보류.
 * 차트     Line(박스 중간가) · Step(16봉 저항, 2봉 최고가) · Band(직전 상단 돌파)
 *          Condition(숏 진입·청산 가격과 사유)
 * ============================================================================ */

if (Bars.Length < 18 || PendingBuy > 0 || PendingSell > 0)
    return WaitForEntry(PendingBuy > 0 || PendingSell > 0 ? "미체결 주문" : $"완성봉 부족 {Bars.Length}/18");

var latest = Bars[^1];
var prev = Bars[^2];
var close = latest.Close;
if (close <= 0)
    return WaitForEntry("유효하지 않은 종가");

var before = Bars.Skip(Bars.Length - 18).Take(16).ToArray();
var top = before.Max(b => b.High);
var mid = (top + before.Min(b => b.Low)) / 2m;
var resistance = Math.Max(prev.High, Bars[^3].High);
var brokeOut = prev.Close > top;

Trace("박스 중간가", StrategyTraceKind.Line, mid);
Trace("16봉 저항", StrategyTraceKind.Step, top);
Trace("2봉 최고가", StrategyTraceKind.Step, resistance);
Trace("직전 상단 돌파", StrategyTraceKind.Band, brokeOut ? 1m : 0m,
    $"돌파 폭 {prev.Close - top:G8}");

if (ShortQuantity > 0 && (close <= mid || close > resistance))
{
    Trace("숏 청산", StrategyTraceKind.Condition, close, close <= mid ? "박스 중간가 도달" : "직전 고점 돌파");
    return ExitShort(tag: "failed-auction-exit");
}

var spreadOk = SpreadPercent is null or <= 0.5m;
if (EntryCheck(CanEnterShort) && EntryCheck(LongQuantity == 0) && EntryCheck(ShortQuantity == 0) && EntryCheck(!IsStock) && EntryCheck(spreadOk) &&
    EntryCheck(brokeOut) && EntryCheck(close < latest.Open) && EntryCheck(close < top) && EntryCheck(close > mid))
{
    var stop = Math.Min(Math.Max(prev.High, latest.High) + TickSize, close * 1.04m);
    if (SellLimit <= 0 || stop <= Math.Max(close, SellLimit))
        return WaitForEntry("손절가·지정가 부적합");
    if (TickSize <= 0 || SellLimit - mid < Math.Max(4m * TickSize, 1.5m * (stop - SellLimit)))
        return WaitForEntry("최소 기대폭·손익비 미충족");

    Trace("숏 진입", StrategyTraceKind.Condition, close, $"해외선물 상단 돌파 실패 · 손절 {stop:G8}");
    return EnterShort(stopLossPrice: stop, trailingStopPercent: 1.8m,
        allocationHint: 0.8m, tag: "failed-auction-entry");
}

return null;
