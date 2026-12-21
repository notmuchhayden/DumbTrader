/* ============================================================================
 * 전략 ID  double-bottom (이중 바닥 목선 돌파)
 * 대상     국내주식 / 해외선물 · 10분봉 · 롱 진입 및 보유 관리
 * 개요     Lo·Mamaysky·Wang의 패턴 연구를 참고해 두 저점과 그 사이 반등 고점을 세 구간으로 근사한다.
 * 참고     https://www.nber.org/papers/w7613
 * 적용     완성봉에서 탐지하도록 설계한 변형으로, 임계값과 보호 규칙은 구현 설정이다.
 * ----------------------------------------------------------------------------
 * 진입     직전 24봉을 8봉씩 나눠 양쪽 구간 최저점이 인접 두 봉과 중앙 구간 저가보다 낮고 차이가 평균 고저폭의 절반 이내일 때 중앙 고점을 상향 돌파하는 양봉 매수.
 *          거래량은 직전 24봉 평균 이상, 윗꼬리는 고저폭 40% 이하, 초과폭은 평균 고저폭 1배 이내.
 *          미보유·미체결 없음·CanEnterLong 허용, 스프레드 미제공 또는 0.5% 이하이며 국내주식 분봉은 한국시간 15:10~15:35 제외.
 * 청산     직전 6봉 최저가 이탈 또는 평단 대비 24봉 평균 고저폭 2배 상승 시 청산.
 * 보호     손절폭은 직전 24봉 평균 고저폭 2배와 종가의 4% 중 작은 값, 추적 손절 2.2%.
 * 비중     PositionSizer에 allocationHint 0.95 전달. 손절가가 주문가의 보호 방향에 없으면 진입 보류.
 * 차트     Line(두 저점 평균) · Step(목선, 6봉 저가) · Band(이중 바닥)
 *          Condition(롱 진입·청산 가격과 사유)
 * ============================================================================ */

if (Bars.Length < 25 || PendingBuy > 0 || PendingSell > 0)
    return WaitForEntry(PendingBuy > 0 || PendingSell > 0 ? "미체결 주문" : $"완성봉 부족 {Bars.Length}/25");

var latest = Bars[^1];
var prev = Bars[^2];
var close = latest.Close;
if (close <= 0)
    return WaitForEntry("유효하지 않은 종가");

var prior = Bars.Skip(Bars.Length - 25).Take(24).ToArray();
var left = prior.Take(8).Min(b => b.Low);
var middle = prior.Skip(8).Take(8).ToArray();
var right = prior.Skip(16).Min(b => b.Low);
var neck = middle.Max(b => b.High);
var midLow = middle.Min(b => b.Low);
var width = prior.Average(b => b.High - b.Low);
var floor = prior.TakeLast(6).Min(b => b.Low);
bool IsTrough(int i, decimal low) =>
    prior[i].Low == low && prior[i - 1].Low > low && prior[i + 1].Low > low;
var paired = width > 0 && left < midLow && right < midLow && Math.Abs(left - right) <= 0.5m * width &&
    Enumerable.Range(1, 7).Any(i => IsTrough(i, left)) &&
    Enumerable.Range(16, 7).Any(i => IsTrough(i, right));
var volume = prior.Average(b => (decimal)b.Volume);
var breakout = prev.Close <= neck && close > neck && close <= neck + width &&
    close > latest.Open && latest.High - close <= (latest.High - latest.Low) * 0.4m;

Trace("두 저점 평균", StrategyTraceKind.Line, (left + right) / 2m);
Trace("목선", StrategyTraceKind.Step, neck);
Trace("6봉 저가", StrategyTraceKind.Step, floor);
Trace("이중 바닥", StrategyTraceKind.Band, paired ? 1m : 0m,
    $"두 저점 {left:G8}, {right:G8} · 평균 폭 {width:G8}");

if (LongQuantity > 0 && SellableQuantity > 0 && (close < floor || (AveragePrice > 0 && width > 0 && close >= AveragePrice + 2m * width)))
{
    Trace("롱 청산", StrategyTraceKind.Condition, close, close < floor ? "6봉 저점 이탈" : "평단 대비 목표 도달");
    return ExitLong(tag: "double-bottom-exit");
}

var intraday = latest.ClosedAt - prev.ClosedAt <= TimeSpan.FromHours(1);
var kst = latest.ClosedAt.ToOffset(TimeSpan.FromHours(9)).TimeOfDay;
var closingWindow = IsStock && intraday && kst >= new TimeSpan(15, 10, 0) && kst <= new TimeSpan(15, 35, 0);
var spreadOk = SpreadPercent is null or <= 0.5m;
if (EntryCheck(CanEnterLong) && EntryCheck(LongQuantity == 0) && EntryCheck(ShortQuantity == 0) && EntryCheck(!closingWindow) && EntryCheck(spreadOk) &&
    EntryCheck(paired) && EntryCheck(breakout) && EntryCheck(volume > 0) && EntryCheck(latest.Volume >= volume))
{
    var stop = Math.Max(close - 2m * width, close * 0.96m);
    if (stop <= 0 || stop >= Math.Min(close, BuyLimit))
        return WaitForEntry("손절가·지정가 부적합");

    Trace("롱 진입", StrategyTraceKind.Condition, close, $"이중 바닥 목선 돌파 · 손절 {stop:G8}");
    return EnterLong(stopLossPrice: stop, trailingStopPercent: 2.2m,
        allocationHint: 0.95m, tag: "double-bottom-entry");
}

return null;
