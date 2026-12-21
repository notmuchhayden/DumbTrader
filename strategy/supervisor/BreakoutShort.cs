/* ============================================================================
 * 전략 ID  : breakout-short (해외선물 하단 이탈 매도)
 * 대상     : 해외선물 전용 · 5분봉 · 매도 진입 & 숏 보유 관리
 * 개요     : 해외선물 주요 지지선(직전 20봉 최저가)을 하향 붕괴할 때 숏 진입하고,
 *            직전 5봉 최고가 돌파 또는 2.2% 트레일링 스탑으로 손절·익절한다.
 * ----------------------------------------------------------------------------
 * [진입 조건 (EnterShort)]
 *  - CanEnterShort == true, 미보유, 미체결 없음, 스프레드 미제공 또는 0.5% 이하
 *  - 종가 < 직전 20봉 최저가 & 음봉, 아래꼬리 <= 고저폭 40% & 과도 급락 제한(>= 하단 * 0.94)
 *  - 거래량 >= 직전 20봉 평균 거래량 (평균 > 0)
 *  - 손절가와 지정가는 양수이며 손절가는 종가와 매도 지정가보다 높아야 한다.
 *
 * [청산 / 호스트 보호 조건]
 *  - 스크립트 청산: 종가 > 직전 5봉 최고가
 *  - 호스트 보호  : stopLossPrice = 직전 5봉 최고가, trailingStopPercent = 2.2%, allocationHint = 1.0
 *
 * [차트 시각화 (Trace)]
 *  - Step      : 20봉 하단 이탈선, 5봉 저항선
 *  - Band      : 하단 붕괴 구간 (거래량 배수 툴팁)
 *  - Condition : 하단 이탈 숏 진입 / 5봉 저항 돌파 손절
 * ============================================================================ */

if (Bars.Length < 21 || PendingBuy > 0 || PendingSell > 0)
    return WaitForEntry(PendingBuy > 0 || PendingSell > 0 ? "미체결 주문" : $"완성봉 부족 {Bars.Length}/21");

var latest = Bars[^1];
var close = latest.Close;
if (close <= 0)
    return WaitForEntry("유효하지 않은 종가");

var previous = Bars.Skip(Bars.Length - 21).Take(20).ToArray();
var lower = previous.Min(bar => bar.Low);
var resistance = previous.TakeLast(5).Max(bar => bar.High);
var avgVol = previous.Average(bar => (decimal)bar.Volume);
var relVol = avgVol > 0 ? latest.Volume / avgVol : 0m;
var candleRange = latest.High - latest.Low;
var wick = close - latest.Low;
var confirmed = close < latest.Open && candleRange > 0 && wick >= 0 && wick <= candleRange * 0.4m;

Trace("20봉 하단 이탈선", StrategyTraceKind.Step, lower);
Trace("5봉 저항선", StrategyTraceKind.Step, resistance);
Trace("하단 이탈 구간", StrategyTraceKind.Band, close < lower ? 1m : 0m, $"거래량 {relVol:F2}x");

if (ShortQuantity > 0 && close > resistance)
{
    Trace("5봉 저항 돌파 손절", StrategyTraceKind.Condition, close, $"종가 {close:G8} > 저항 {resistance:G8}");
    return ExitShort(tag: "breakout-short-stop");
}

var spreadOk = SpreadPercent is null or <= 0.5m;
var notOverextended = close >= lower * 0.94m;

if (EntryCheck(!IsStock) && EntryCheck(CanEnterShort) && EntryCheck(LongQuantity == 0) && EntryCheck(ShortQuantity == 0) &&
    EntryCheck(spreadOk) && EntryCheck(close < lower) && EntryCheck(confirmed) && EntryCheck(notOverextended) &&
    EntryCheck(avgVol > 0) && EntryCheck(latest.Volume >= avgVol))
{
    var safeStop = resistance;
    if (SellLimit <= 0 || safeStop <= Math.Max(close, SellLimit))
        return WaitForEntry("손절가·지정가 부적합");
    Trace("하단 이탈 숏 진입", StrategyTraceKind.Condition, close, $"거래량 {relVol:F2}x · 손절 {safeStop:G8}");
    return EnterShort(stopLossPrice: safeStop, trailingStopPercent: 2.2m, allocationHint: 1.0m, tag: "breakout-short-entry");
}

return null;
