/* ============================================================================
 * 전략명   Bali 외 MAX 효과 · 급등 의존도가 낮은 상승 종목
 * 대상     국내주식 · 일봉 시뮬레이션 및 실시간 당일봉, 매수 후 전량 매도
 * 참고     https://papers.ssrn.com/sol3/papers.cfm?abstract_id=1262416
 * 적용     단일 종목용 변형. 아래 기간·임계값과 위험 한도는 구현 설정이며 원자료의 성과와 다를 수 있다.
 * 진입     미보유 시 21일 최대 일간수익이 직전 5개 월간 구간의 평균 최대치 70% 미만이고 21일 수익률 2% 초과.
 * 청산     당일 수익이 과거 평균 최대치 초과 또는 21일 손실.
 * 손절     보유 중 유리한 방향의 최고/최저 관측가에서 ATR(14) × 2.5 이탈 시 청산.
 *          손절선은 완화하지 않으며 최대 21봉 보유. 봉당 신호 1회, 실시간은 가상 보유 상태를 추적.
 * 수량     Risk.EntryQuantity로 설정 한도 적용, 반대 신호로 전량 청산
 * 데이터   StockChartDatas 직전 126봉 최초 1회,
 *          RealData 시고저종·거래량으로 Context 갱신. 시뮬레이션은 다음 봉 시가 체결 기준.
 * 차트     Line(21일 평균), Step(과거 급등 기준, ATR 손절), Band(진입 필터), Condition(진입·청산).
 *          StockPriceLevels 원화 기준선·손절선.
 * ============================================================================ */
using DumbTrader.Services;

const int prior = 126;
const double risk = 2.5;
const int maxBars = 21;
var w = SignalWindow.Stock("lottery_avoidance", prior, Stock, RealData, DbContext, Context,
    IsSimulation, SeedMoney, Logging, Risk);
if (w is null) return new ScriptResult(true, "HOLD", 0);

double MaxDay(int offset) => Enumerable.Range(offset, 21).Max(i => w.Return(1, i));
var normal = Enumerable.Range(1, 5).Average(i => MaxDay(i * 21));
var peak = MaxDay(0);
return w.Decide(peak < normal * 0.7 ? 1 : 0,
    w.Return(1) > normal || w.Return(21) < 0,
    normal > 0 && w.Return(21) > 0.02, $"MAX {peak:P2} · 평시 {normal:P2}",
    "21일 평균", w.Mean(21), "과거 급등 기준", w[1].Close * (1 + normal), risk, maxBars);
