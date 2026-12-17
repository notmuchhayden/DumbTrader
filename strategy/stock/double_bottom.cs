/* ============================================================================
 * 전략명   Lo·Mamaysky·Wang 이중 바닥 · 구간 최저점으로 패턴 근사
 * 대상     국내주식 · 일봉 시뮬레이션 및 실시간 당일봉, 매수 후 전량 매도
 * 참고     https://stuff.mit.edu/people/wangj/pap/LoMamayskyWang00.pdf
 * 적용     단일 종목용 변형. 아래 기간·임계값과 위험 한도는 구현 설정이며 원자료의 성과와 다를 수 있다.
 * 진입     미보유 시 31~45일 전과 1~15일 전 두 저점 간 차이 3% 이내, 중간 15일 고점이 양쪽 저점보다 6% 이상 높을 때 그 고점 상향 돌파.
 * 청산     두 저점 중 낮은 가격 이탈 또는 진입가에서 패턴 높이만큼 상승.
 * 손절     보유 중 유리한 방향의 최고/최저 관측가에서 ATR(14) × 2.5 이탈 시 청산.
 *          손절선은 완화하지 않으며 최대 25봉 보유. 봉당 신호 1회, 실시간은 가상 보유 상태를 추적.
 * 수량     Risk.EntryQuantity로 설정 한도 적용, 반대 신호로 전량 청산
 * 데이터   StockChartDatas 직전 45봉 최초 1회,
 *          RealData 시고저종·거래량으로 Context 갱신. 시뮬레이션은 다음 봉 시가 체결 기준.
 * 차트     Line(두 저점 평균), Step(목선, ATR 손절), Band(진입 필터), Condition(진입·청산).
 *          StockPriceLevels 원화 기준선·손절선.
 * ============================================================================ */
using DumbTrader.Services;

const int prior = 45;
const double risk = 2.5;
const int maxBars = 25;
var w = SignalWindow.Stock("double_bottom", prior, Stock, RealData, DbContext, Context,
    IsSimulation, SeedMoney, Logging, Risk);
if (w is null) return new ScriptResult(true, "HOLD", 0);

var left = w.Lowest(15, 31);
var right = w.Lowest(15, 1);
var neck = w.Highest(15, 16);
var floorPrice = Math.Min(left, right);
var aligned = Math.Abs(right / left - 1) <= 0.03 && neck >= Math.Max(left, right) * 1.06;
return w.Decide(w[1].Close <= neck && w.Price > neck ? 1 : 0,
    w.Price < floorPrice || w.Price >= w.Entry + neck - floorPrice,
    aligned, $"저점 {left:N0} / {right:N0} · 목선 {neck:N0}",
    "두 저점 평균", (left + right) / 2, "목선", neck, risk, maxBars);
