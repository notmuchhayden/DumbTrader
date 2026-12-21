/* ============================================================================
 * 전략 ID  : mean-reversion-long (과매도 평균회귀 반등)
 * 대상     : 국내주식 / 해외선물 · 5분봉 · 매수 진입 & 롱 보유 관리
 * 개요     : 단기 투매(직전 봉 RSI(14) <= 32 또는 볼린저 하단 2σ 이탈) 직후
 *            양봉 반전이 확인될 때 보수적 비중으로 진입하고, 20봉 중심선(SMA20)
 *            회귀 시 익절하거나 직전 3봉 최저가 이탈 시 즉시 손절한다.
 * ----------------------------------------------------------------------------
 * [진입 조건 (EnterLong)]
 *  - CanEnterLong == true, 미보유, 미체결 없음, 스프레드 미제공 또는 0.5% 이하, 국내주식 분봉은 15:10~15:35 KST 제외
 *  - 직전 봉 RSI(14) <= 32 또는 직전 봉 저가 <= 20봉 볼린저 하단(2σ)
 *  - 현재 봉 양봉(Close > Open) & 종가 > 직전 종가 & 종가 < 20봉 중심선
 *  - 매수 지정가에서 중심선까지 최소 4틱 및 초기 손절폭 이상
 *  - 손절가와 지정가는 양수이며 손절가는 종가와 매수 지정가보다 낮아야 한다.
 *
 * [청산 / 호스트 보호 조건]
 *  - 스크립트 청산: 종가 >= 20봉 중심선(익절) 또는 종가 < 직전 3봉 최저가(손절)
 *  - 호스트 보호  : stopLossPrice = 직전 3봉 최저가 - 1틱, trailing = 1.5%, allocationHint = 0.8
 *
 * [차트 시각화 (Trace)]
 *  - Line      : 볼린저 중심(20), 볼린저 하단(2σ)
 *  - Step      : 3봉 손절선
 *  - Band      : 과매도 반전 구간 (직전 RSI 툴팁)
 *  - Condition : 과매도 반등 진입 / 중심선 익절·3봉 손절
 * ============================================================================ */

if (Bars.Length < 21 || PendingBuy > 0 || PendingSell > 0)
    return WaitForEntry(PendingBuy > 0 || PendingSell > 0 ? "미체결 주문" : $"완성봉 부족 {Bars.Length}/21");

var latest = Bars[^1];
var prev = Bars[^2];
var close = latest.Close;
if (close <= 0)
    return WaitForEntry("유효하지 않은 종가");

var window = Bars.Skip(Bars.Length - 21).Take(20).ToArray();
var mean = window.Average(bar => bar.Close);
var variance = window.Average(bar =>
{
    var diff = (double)(bar.Close - mean);
    return diff * diff;
});
var stdDev = (decimal)Math.Sqrt(variance);
var lowerBand = mean - stdDev * 2.0m;

decimal gains = 0m;
decimal losses = 0m;
var rsiStart = Bars.Length - 15;
for (var i = rsiStart; i < Bars.Length - 1; i++)
{
    var diff = Bars[i].Close - Bars[i - 1].Close;
    if (diff > 0) gains += diff;
    else losses -= diff;
}
var prevRsi = losses == 0m ? (gains == 0m ? 50m : 100m) : 100m - (100m / (1m + gains / losses));
var swingLow = Bars.Skip(Bars.Length - 4).Take(3).Min(bar => bar.Low);
var oversold = stdDev > 0 && (prevRsi <= 32m || prev.Low <= lowerBand);

Trace("볼린저 중심(20)", StrategyTraceKind.Line, mean);
if (stdDev > 0) Trace("볼린저 하단(2σ)", StrategyTraceKind.Line, lowerBand);
Trace("3봉 손절선", StrategyTraceKind.Step, swingLow);
Trace("과매도 구간", StrategyTraceKind.Band, oversold ? 1m : 0m, $"직전RSI {prevRsi:F1}");

if (LongQuantity > 0 && SellableQuantity > 0 && (close >= mean || close < swingLow))
{
    var reason = close >= mean ? "중심선 회귀 익절" : "3봉 저가 이탈 손절";
    Trace("평균회귀 청산", StrategyTraceKind.Condition, close, $"{reason} ({close:G8})");
    return ExitLong(tag: "mean-reversion-exit");
}

var isIntraday = (latest.ClosedAt - prev.ClosedAt) <= TimeSpan.FromHours(1);
var kst = latest.ClosedAt.ToOffset(TimeSpan.FromHours(9)).TimeOfDay;
var closingWindow = IsStock && isIntraday && kst >= new TimeSpan(15, 10, 0) && kst <= new TimeSpan(15, 35, 0);
var entryGuardOk = (SpreadPercent is null or <= 0.5m) && !closingWindow;

if (EntryCheck(CanEnterLong) && EntryCheck(LongQuantity == 0) && EntryCheck(ShortQuantity == 0) &&
    EntryCheck(entryGuardOk, closingWindow ? "장 마감 진입 제한" : "스프레드 0.5% 초과") && EntryCheck(oversold) &&
    EntryCheck(close > latest.Open) && EntryCheck(close > prev.Close) && EntryCheck(close < mean))
{
    var safeStop = swingLow - TickSize;
    if (safeStop <= 0 || safeStop >= Math.Min(close, BuyLimit))
        return WaitForEntry("손절가·지정가 부적합");
    if (mean - BuyLimit < Math.Max(4m * TickSize, BuyLimit - safeStop))
        return WaitForEntry("최소 기대폭·손익비 미충족");
    Trace("과매도 반등 진입", StrategyTraceKind.Condition, close, $"직전RSI {prevRsi:F1} · 손절 {safeStop:G8}");
    return EnterLong(stopLossPrice: safeStop, trailingStopPercent: 1.5m, allocationHint: 0.8m, tag: "mean-reversion-entry");
}

return null;
