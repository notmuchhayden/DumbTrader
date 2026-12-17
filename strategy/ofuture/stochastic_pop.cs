/* ============================================================================
 * 전략명   Stochastic Pop and Drop · 저추세 구간의 모멘텀 점프
 * 대상     해외선물 · 일봉/분봉 시뮬레이션 및 실시간 현지 일봉, 롱 BUY / 숏 SELL
 * 참고     https://chartschool.stockcharts.com/table-of-contents/trading-strategies-and-models/trading-strategies/stochastic-pop-and-drop
 * 적용     단일 월물용 변형. 아래 기간·임계값과 위험 한도는 구현 설정이며 원자료의 성과와 다를 수 있다.
 * 진입     미보유 시 직전 10봉 DX 단순평균(각 10봉)이 25 미만. 70봉 %K가 50 위에서 14봉 %K가 80 돌파 시 롱, 50 아래에서 20 하향 이탈 시 숏.
 * 청산     14봉 %K가 50 반대편으로 복귀.
 * 손절     보유 중 유리한 방향의 최고/최저 관측가에서 ATR(14) × 2.5 이탈 시 청산.
 *          손절선은 완화하지 않으며 최대 18봉 보유. 봉당 신호 1회, 실시간은 가상 보유 상태를 추적.
 * 수량     Risk.EntryQuantity로 설정 한도 적용, 반대 신호로 전량 청산
 * 데이터   OFutureDailyBars(o3108/0) 또는 OFutureMinuteBars(동일 주기) 직전 70봉 최초 1회,
 *          RealData 시고저종·거래량으로 Context 갱신. 시뮬레이션은 다음 봉 시가 체결 기준.
 * 차트     Line(14봉 중간가), Step(70봉 중간가, ATR 손절), Band(진입 필터), Condition(진입·청산).
 *          FuturePriceLevels 추적 손절선 및 가격 돌파 기준이 있는 경우 진입선.
 * ============================================================================ */
using DumbTrader.Services;

const int prior = 70;
const double risk = 2.5;
const int maxBars = 18;
var w = SignalWindow.Future("stochastic_pop", prior, Contract, RealData, DbContext, Context,
    IsSimulation, CompletedBarIntervalMinutes, PositionSide, PositionQuantity, Logging, Risk);
if (w is null) return new ScriptResult(true, "HOLD", 0);

double K(int n, int offset)
{
    var bottom = w.Lowest(n, offset);
    var width = w.Highest(n, offset) - bottom;
    return width > 0 ? 100 * (w[offset].Close - bottom) / width : 50;
}
double Dx(int offset)
{
    double plus = 0, minus = 0;
    for (int i = offset; i < offset + 10; i++)
    {
        var up = w[i].High - w[i+1].High;
        var down = w[i+1].Low - w[i].Low;
        if (up > down && up > 0) plus += up;
        if (down > up && down > 0) minus += down;
    }
    return plus + minus > 0 ? 100 * Math.Abs(plus - minus) / (plus + minus) : 0;
}
var strength = Enumerable.Range(1, 10).Average(i => Dx(i));
var slow = K(70, 0);
var fast = K(14, 0);
var side = Math.Sign(slow - 50);
var jump = side * (fast - 50) > 30 && side * (K(14, 1) - 50) <= 30;
return w.Decide(jump ? side : 0,
    w.Side * (fast - 50) <= 0,
    strength < 25 && side != 0, $"DX 평균 {strength:F1} · %K {fast:F1} / {slow:F1}",
    "14봉 중간가", (w.Highest(14) + w.Lowest(14)) / 2, "70봉 중간가", (w.Highest(70) + w.Lowest(70)) / 2, risk, maxBars);
