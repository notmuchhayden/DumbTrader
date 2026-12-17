/* ============================================================================
 * 전략명   Dorsey Mass Index · 변동폭 팽창 후 수축 반전
 * 대상     해외선물 · 일봉/분봉 시뮬레이션 및 실시간 현지 일봉, 롱 BUY / 숏 SELL
 * 참고     https://chartschool.stockcharts.com/table-of-contents/technical-indicators-and-overlays/technical-indicators/mass-index
 * 적용     단일 월물용 변형. 아래 기간·임계값과 위험 한도는 구현 설정이며 원자료의 성과와 다를 수 있다.
 * 진입     미보유 시 고저폭 EMA9와 이중 EMA9 비율의 25봉 합이 최근 10봉 중 27 초과 후 26.5 하향 통과하면 종가에서 9봉 EMA까지의 방향이 EMA 기울기와 반대이면 그 방향으로 진입.
 * 청산     9봉 EMA 회귀 또는 지수 27 재돌파.
 * 손절     보유 중 유리한 방향의 최고/최저 관측가에서 ATR(14) × 2 이탈 시 청산.
 *          손절선은 완화하지 않으며 최대 10봉 보유. 봉당 신호 1회, 실시간은 가상 보유 상태를 추적.
 * 수량     Risk.EntryQuantity로 설정 한도 적용, 반대 신호로 전량 청산
 * 데이터   OFutureDailyBars(o3108/0) 또는 OFutureMinuteBars(동일 주기) 직전 80봉 최초 1회,
 *          RealData 시고저종·거래량으로 Context 갱신. 시뮬레이션은 다음 봉 시가 체결 기준.
 * 차트     Line(EMA 9), Step(직전 종가, ATR 손절), Band(진입 필터), Condition(진입·청산).
 *          FuturePriceLevels 추적 손절선 및 가격 돌파 기준이 있는 경우 진입선.
 * ============================================================================ */
using DumbTrader.Services;

const int prior = 80;
const double risk = 2;
const int maxBars = 10;
var w = SignalWindow.Future("mass_reversal", prior, Contract, RealData, DbContext, Context,
    IsSimulation, CompletedBarIntervalMinutes, PositionSide, PositionQuantity, Logging, Risk);
if (w is null) return new ScriptResult(true, "HOLD", 0);

var ratios = new double[35];
double single = w[prior].Range, twice = single;
for (int i = prior - 1; i >= 0; i--)
{
    single += (w[i].Range - single) * 0.2;
    twice += (single - twice) * 0.2;
    if (i < ratios.Length) ratios[i] = twice > 0 ? single / twice : 1;
}
double Mass(int offset) => ratios.Skip(offset).Take(25).Sum();
var peak = Enumerable.Range(1, 10).Max(i => Mass(i));
var mass = Mass(0);
var ema = w.Ema(9, prior);
var side = Math.Sign(w.Ema(9, prior, 1) - ema);
return w.Decide(side * (ema - w.Price) > 0 ? side : 0,
    w.Side * (w.Price - ema) >= 0 || mass > 27,
    peak > 27 && Mass(1) >= 26.5 && mass < 26.5, $"Mass {mass:F2} · 최고 {peak:F2}",
    "EMA 9", ema, "직전 종가", w[1].Close, risk, maxBars);
