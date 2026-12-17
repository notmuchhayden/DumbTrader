/* ============================================================================
 * 전략명   Frog in the Pan · 작은 상승이 누적되는 종목
 * 대상     국내주식 · 일봉 시뮬레이션 및 실시간 당일봉, 매수 후 전량 매도
 * 참고     https://papers.ssrn.com/sol3/papers.cfm?abstract_id=2370931
 * 적용     단일 종목용 변형. 아래 기간·임계값과 위험 한도는 구현 설정이며 원자료의 성과와 다를 수 있다.
 * 진입     미보유 시 최근 21일을 뺀 105일 수익률 8% 초과, 상승일이 하락일보다 12일 이상 많고 21일 수익률 양수.
 * 청산     상승일 우위 소멸 또는 21일 수익률 -5% 미만.
 * 손절     보유 중 유리한 방향의 최고/최저 관측가에서 ATR(14) × 3 이탈 시 청산.
 *          손절선은 완화하지 않으며 최대 42봉 보유. 봉당 신호 1회, 실시간은 가상 보유 상태를 추적.
 * 수량     Risk.EntryQuantity로 설정 한도 적용, 반대 신호로 전량 청산
 * 데이터   StockChartDatas 직전 126봉 최초 1회,
 *          RealData 시고저종·거래량으로 Context 갱신. 시뮬레이션은 다음 봉 시가 체결 기준.
 * 차트     Line(105일 평균), Step(단기 모멘텀 기준, ATR 손절), Band(진입 필터), Condition(진입·청산).
 *          StockPriceLevels 원화 기준선·손절선.
 * ============================================================================ */
using DumbTrader.Services;

const int prior = 126;
const double risk = 3;
const int maxBars = 42;
var w = SignalWindow.Stock("continuous_momentum", prior, Stock, RealData, DbContext, Context,
    IsSimulation, SeedMoney, Logging, Risk);
if (w is null) return new ScriptResult(true, "HOLD", 0);

var balance = Enumerable.Range(21, 105).Sum(i => Math.Sign(w.Return(1, i)));
var formation = w.Return(105, 21);
var recent = w.Return(21);
return w.Decide(recent > 0 ? 1 : 0,
    balance <= 0 || recent < -0.05,
    formation > 0.08 && balance >= 12, $"상승일 순차 {balance}일 · 누적 {formation:P1}",
    "105일 평균", w.Mean(105), "단기 모멘텀 기준", w[21].Close, risk, maxBars);
