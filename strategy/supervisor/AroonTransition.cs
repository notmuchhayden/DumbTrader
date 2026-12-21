/* ============================================================================
 * 전략 ID  : aroon-transition (아룬 하락 전환 매도)
 * 대상     : 해외선물 전용 · 10분봉 · 숏 진입 및 보유 관리
 * 개요     : 고점과 저점의 경과 봉 수를 비교해 오래된 고점과 새로운 저점이 공존하는 전환을 매도한다.
 * 참고     : https://chartschool.stockcharts.com/table-of-contents/technical-indicators-and-overlays/technical-indicators/aroon
 *            지표를 단일 종목의 완성봉에 적용한 변형이며 임계값은 구현 설정이다.
 * 진입     : 22봉 이상, 미체결·보유 없음, CanEnterShort 허용, 스프레드 미제공 또는 0.5% 이하.
 *            국내주식 진입 불가. Aroon(20) Down ≥ 80, Up ≤ 50 조합으로 새로 전환하고 10봉선 하락 및 종가가 그 아래 5% 이내인 음봉에서 숏.
 * 청산     : Down ≤ Up 또는 종가가 10봉선보다 높으면 숏 청산. 미체결 시 대기하며 진입 필터는 청산에 적용하지 않는다.
 * 보호     : 최근 5봉 최고가 기준 손절(종가 대비 최소 1틱, 최대 3%), 트레일링 2.3%. 손절선과 지정가 사이에 1틱 이상 확보.
 * 비중     : allocationHint 0.9로 PositionSizer에 계좌 한도와 손절폭을 반영한 수량 산출 위임.
 * 차트     : Line(10봉선), Step(5봉 고점), Band(아룬 하락), Condition(진입·청산).
 * ============================================================================ */

if (Bars.Length < 22 || PendingBuy > 0 || PendingSell > 0)
    return WaitForEntry(PendingBuy > 0 || PendingSell > 0 ? "미체결 주문" : $"완성봉 부족 {Bars.Length}/22");

var latest = Bars[^1];
var close = latest.Close;
if (close <= 0)
    return WaitForEntry("유효하지 않은 종가");

// 동률이면 더 최근의 극값을 사용한다. Aroon(20)의 경과 봉 수는 0~20이다.
(decimal Up, decimal Down) Aroon(int offset)
{
    int end = Bars.Length - 1 - offset;
    int high = end, low = end;
    for (int i = end - 1; i >= end - 20; i--)
    {
        if (Bars[i].High > Bars[high].High) high = i;
        if (Bars[i].Low < Bars[low].Low) low = i;
    }
    return (100m - 5m * (end - high), 100m - 5m * (end - low));
}
var now = Aroon(0);
var prior = Aroon(1);
var bearish = now.Down >= 80m && now.Up <= 50m;
var transition = bearish && (prior.Down < 80m || prior.Up > 50m);
var mean = Bars.TakeLast(10).Average(b => b.Close);
var resistance = Bars.TakeLast(5).Max(b => b.High);
var detail = $"Aroon Up {now.Up:F0} · Down {now.Down:F0}";
Trace("10봉 평균", StrategyTraceKind.Line, mean);
Trace("5봉 고점", StrategyTraceKind.Step, resistance);
Trace("아룬 하락", StrategyTraceKind.Band, bearish ? 1m : 0m, detail);

if (ShortQuantity > 0 && (now.Down <= now.Up || close > mean))
{
    Trace("아룬 하락 전환 매도 청산", StrategyTraceKind.Condition, close, detail);
    return ExitShort(tag: "aroon-transition-exit");
}

var spreadOk = SpreadPercent is null or <= 0.5m;
if (EntryCheck(!IsStock) && EntryCheck(CanEnterShort) && EntryCheck(LongQuantity == 0) && EntryCheck(ShortQuantity == 0) && EntryCheck(spreadOk) &&
    EntryCheck(TickSize > 0) && EntryCheck(SellLimit > 0) && EntryCheck(transition) && EntryCheck(close < Bars[^11].Close) &&
    EntryCheck(close < mean) && EntryCheck(close >= mean * 0.95m) && EntryCheck(close < latest.Open))
{
    var stop = Math.Min(close * 1.03m, Math.Max(resistance, close + TickSize));
    if (stop < Math.Max(close, SellLimit) + TickSize)
        return WaitForEntry("손절가·지정가 부적합");
    Trace("아룬 하락 전환 매도 진입", StrategyTraceKind.Condition, close, $"{detail} · 손절 {stop:G8}");
    return EnterShort(stopLossPrice: stop, trailingStopPercent: 2.3m, allocationHint: 0.9m, tag: "aroon-transition-entry");
}

return null;
