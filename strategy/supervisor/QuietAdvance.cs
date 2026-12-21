/* ============================================================================
 * 전략 ID  quiet-advance (저거래량 초기 상승 추세)
 * 대상     국내주식 / 해외선물 · 10분봉 · 롱 진입과 보유 관리
 * 개요     Lee·Swaminathan의 Price Momentum and Trading Volume을 응용한다. 종목 간 회전율 비교를 단일 종목의 단기·장기 거래량 비율로 근사한다.
 * 참고     https://www.lsvasset.com/pdf/research-papers/Price-Momentum-Trad-Vol-2000.pdf
 *          기간, 임계값과 위험 한도는 분봉에 맞춘 구현 설정이다.
 *
 * [진입 조건]
 *  - 24봉 수익 양수, 최근 6봉 평균량이 앞선 18봉의 85% 이하, 6봉 평균선 상승 중 종가가 평균선 위 1 ATR 이내인 양봉.
 *  - 완성봉 25개 이상, 매수 허용, 미보유, 미체결 없음, 현재 거래량 양수.
 *  - 스프레드 미제공 또는 0.5% 이하. 주식 장중 15:10~15:35 KST 신규 진입 차단.
 * [청산 및 보호]
 *  - 종가가 6봉 전 종가 하회 또는 거래량 비율이 1.5배 이상으로 확대 시 매도 가능 전량 청산.
 *  - stopLossPrice는 종가에서 14봉 ATR 2배를 차감한다. 손절폭은 최소 2틱, 최대 4%.
 *    손절가가 양수가 아니거나 매수 지정가 이상이면 진입하지 않는다.
 *  - trailingStopPercent 2.3%, allocationHint 0.9. 수량은 호스트 PositionSizer가 결정한다.
 * [차트 시각화]
 *  - Line(6봉 평균), Step(6봉 전 종가), Band(저거래량 상승), Condition(진입·청산).
 * ============================================================================ */

if (Bars.Length < 25 || PendingBuy > 0 || PendingSell > 0)
    return WaitForEntry(PendingBuy > 0 || PendingSell > 0 ? "미체결 주문" : $"완성봉 부족 {Bars.Length}/25");

var latest = Bars[^1];
var prev = Bars[^2];
var close = latest.Close;
if (close <= 0)
    return WaitForEntry("유효하지 않은 종가");

var recent = Bars.TakeLast(6);
var mean = recent.Average(b => b.Close);
var baseVolume = Bars.Skip(Bars.Length - 24).Take(18).Average(b => (decimal)b.Volume);
var ratio = baseVolume > 0 ? recent.Average(b => (decimal)b.Volume) / baseVolume : 0m;
// 현재 종가가 6봉 전보다 높으면 단순 6봉 평균은 직전 평균보다 상승한다.
var anchor = Bars[^7].Close;

decimal tr = 0m;
for (int i = Bars.Length - 14; i < Bars.Length; i++)
{
    var prior = Bars[i - 1].Close;
    tr += Math.Max(Bars[i].High, prior) - Math.Min(Bars[i].Low, prior);
}
var atr = tr / 14m;
var setup = close > Bars[^25].Close && ratio > 0m && ratio <= 0.85m;

Trace("6봉 평균", StrategyTraceKind.Line, mean);
Trace("6봉 전 종가", StrategyTraceKind.Step, anchor);
Trace("저거래량 상승", StrategyTraceKind.Band, setup ? 1m : 0m, $"최근 6봉/직전 18봉 거래량 {ratio:F2}배 · ATR {atr:G6}");

if (LongQuantity > 0 && SellableQuantity > 0 && (close < anchor || ratio >= 1.5m))
{
    Trace("저거래량 초기 상승 추세 청산", StrategyTraceKind.Condition, close, $"최근 6봉/직전 18봉 거래량 {ratio:F2}배 · ATR {atr:G6}");
    return ExitLong(tag: "quiet-advance-exit");
}

var isIntraday = latest.ClosedAt - prev.ClosedAt <= TimeSpan.FromHours(1);
var kst = latest.ClosedAt.ToOffset(TimeSpan.FromHours(9)).TimeOfDay;
var closingWindow = IsStock && isIntraday && kst >= new TimeSpan(15, 10, 0) && kst <= new TimeSpan(15, 35, 0);
var spreadOk = SpreadPercent is null or <= 0.5m;
if (!CanEnterLong || LongQuantity != 0 || ShortQuantity != 0 || !EntryCheck(spreadOk) || !EntryCheck(!closingWindow) ||
    latest.Volume <= 0 || TickSize <= 0 || 2m * TickSize > close * 0.04m || atr <= 0)
    return WaitForEntry("진입 필터 미충족");

var stop = close - Math.Clamp(2m * atr, 2m * TickSize, close * 0.04m);
if (EntryCheck(setup) && EntryCheck(close > latest.Open) && EntryCheck(close > anchor) && EntryCheck(close > mean) && EntryCheck(close <= mean + atr)
    && EntryCheck(stop > 0) && EntryCheck(stop < BuyLimit))
{
    Trace("저거래량 초기 상승 추세 진입", StrategyTraceKind.Condition, close, $"최근 6봉/직전 18봉 거래량 {ratio:F2}배 · ATR {atr:G6} · 손절 {stop:G8}");
    return EnterLong(stopLossPrice: stop, trailingStopPercent: 2.3m, allocationHint: 0.9m, tag: "quiet-advance-entry");
}
return null;
