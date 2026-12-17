/* ============================================================================
 * 전략명   대칭 삼각형 · 고점 하락과 저점 상승 뒤 거래량 회복
 * 대상     국내주식 · 일봉 시뮬레이션 및 실시간 당일봉, 매수 후 전량 매도
 * 참고     https://chartschool.stockcharts.com/table-of-contents/chart-analysis/chart-patterns/symmetrical-triangle
 * 적용     단일 종목용 변형. 아래 기간·임계값과 위험 한도는 구현 설정이며 원자료의 성과와 다를 수 있다.
 * 진입     미보유 시 직전 10일씩 세 구간 고점은 하락·저점은 상승, 최신 구간 평균 거래량이 최초 구간보다 낮고 당일 거래량이 최신 평균의 1.3배 이상일 때 10일 고점 돌파.
 * 청산     직전 10일 중간가 하회 또는 진입가에서 최초 구간 폭만큼 상승.
 * 손절     보유 중 유리한 방향의 최고/최저 관측가에서 ATR(14) × 2.5 이탈 시 청산.
 *          손절선은 완화하지 않으며 최대 20봉 보유. 봉당 신호 1회, 실시간은 가상 보유 상태를 추적.
 * 수량     Risk.EntryQuantity로 설정 한도 적용, 반대 신호로 전량 청산
 * 데이터   StockChartDatas 직전 30봉 최초 1회,
 *          RealData 시고저종·거래량으로 Context 갱신. 시뮬레이션은 다음 봉 시가 체결 기준.
 * 차트     Line(10일 중간가), Step(삼각형 상단, ATR 손절), Band(진입 필터), Condition(진입·청산).
 *          StockPriceLevels 원화 기준선·손절선.
 * ============================================================================ */
using DumbTrader.Services;

const int prior = 30;
const double risk = 2.5;
const int maxBars = 20;
var w = SignalWindow.Stock("triangle_release", prior, Stock, RealData, DbContext, Context,
    IsSimulation, SeedMoney, Logging, Risk);
if (w is null) return new ScriptResult(true, "HOLD", 0);

var top = w.Highest(10, 1);
var bottom = w.Lowest(10, 1);
var mid = (top + bottom) / 2;
var volume = w.Range(10, 1).Average(b => b.Volume);
var tighter = top < w.Highest(10, 11) && w.Highest(10, 11) < w.Highest(10, 21)
    && bottom > w.Lowest(10, 11) && w.Lowest(10, 11) > w.Lowest(10, 21);
var dry = volume > 0 && volume < w.Range(10, 21).Average(b => b.Volume);
return w.Decide(w.Price > top && w[0].Volume >= 1.3 * volume ? 1 : 0,
    w.Price < mid || w.Price >= w.Entry + w.Highest(10, 21) - w.Lowest(10, 21),
    tighter && dry, $"최근 폭 {top - bottom:N0} · 평균량 {volume:N0}",
    "10일 중간가", mid, "삼각형 상단", top, risk, maxBars);
