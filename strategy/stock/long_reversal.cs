/* ============================================================================
 * 전략명   De Bondt·Thaler 장기 과잉반응 · 낙폭 과대 이후 회복
 * 대상     국내주식 · 일봉 시뮬레이션 및 실시간 당일봉, 매수 후 전량 매도
 * 참고     https://onlinelibrary.wiley.com/doi/10.1111/j.1540-6261.1985.tb05004.x
 * 적용     단일 종목용 변형. 아래 기간·임계값과 위험 한도는 구현 설정이며 원자료의 성과와 다를 수 있다.
 * 진입     미보유 시 63일 전까지 693일 동안 35% 이상 하락한 뒤 최근 63일 10% 이상 회복, 종가 120일선 위.
 * 청산     252일 평균 대비 20% 상승 또는 63일 수익률 음수.
 * 손절     보유 중 유리한 방향의 최고/최저 관측가에서 ATR(14) × 4 이탈 시 청산.
 *          손절선은 완화하지 않으며 최대 126봉 보유. 봉당 신호 1회, 실시간은 가상 보유 상태를 추적.
 * 수량     Risk.EntryQuantity로 설정 한도 적용, 반대 신호로 전량 청산
 * 데이터   StockChartDatas 직전 756봉 최초 1회,
 *          RealData 시고저종·거래량으로 Context 갱신. 시뮬레이션은 다음 봉 시가 체결 기준.
 * 차트     Line(120일 평균), Step(회복 목표, ATR 손절), Band(진입 필터), Condition(진입·청산).
 *          StockPriceLevels 원화 기준선·손절선.
 * ============================================================================ */
using DumbTrader.Services;

const int prior = 756;
const double risk = 4;
const int maxBars = 126;
var w = SignalWindow.Stock("long_reversal", prior, Stock, RealData, DbContext, Context,
    IsSimulation, SeedMoney, Logging, Risk);
if (w is null) return new ScriptResult(true, "HOLD", 0);

var draw = w.Return(693, 63);
var recovery = w.Return(63);
var mean = w.Mean(120);
var target = 1.2 * w.Mean(252);
return w.Decide(w.Price > mean ? 1 : 0,
    recovery < 0 || w.Price >= target,
    draw <= -0.35 && recovery >= 0.1, $"과거 {draw:P1} · 회복 {recovery:P1}",
    "120일 평균", mean, "회복 목표", target, risk, maxBars);
