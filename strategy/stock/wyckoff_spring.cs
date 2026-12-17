/* ============================================================================
 * 전략명   Wyckoff 스프링 · 저거래량 지지선 이탈 후 복귀
 * 대상     국내주식 · 일봉 시뮬레이션 및 실시간 당일봉, 매수 후 전량 매도
 * 참고     https://chartschool.stockcharts.com/table-of-contents/market-analysis/wyckoff-analysis-articles/the-wyckoff-method-a-tutorial
 * 적용     단일 종목용 변형. 아래 기간·임계값과 위험 한도는 구현 설정이며 원자료의 성과와 다를 수 있다.
 * 진입     미보유 시 직전 30일 고저폭 20% 이내, 거래량이 직전 평균 미만이며 저가가 박스 하단을 깨고 종가가 하단 위로 회복.
 * 청산     박스 상단 도달 또는 하단 종가 이탈.
 * 손절     보유 중 유리한 방향의 최고/최저 관측가에서 ATR(14) × 1.8 이탈 시 청산.
 *          손절선은 완화하지 않으며 최대 12봉 보유. 봉당 신호 1회, 실시간은 가상 보유 상태를 추적.
 * 수량     Risk.EntryQuantity로 설정 한도 적용, 반대 신호로 전량 청산
 * 데이터   StockChartDatas 직전 30봉 최초 1회,
 *          RealData 시고저종·거래량으로 Context 갱신. 시뮬레이션은 다음 봉 시가 체결 기준.
 * 차트     Line(박스 상단), Step(박스 하단, ATR 손절), Band(진입 필터), Condition(진입·청산).
 *          StockPriceLevels 원화 기준선·손절선.
 * ============================================================================ */
using DumbTrader.Services;

const int prior = 30;
const double risk = 1.8;
const int maxBars = 12;
var w = SignalWindow.Stock("wyckoff_spring", prior, Stock, RealData, DbContext, Context,
    IsSimulation, SeedMoney, Logging, Risk);
if (w is null) return new ScriptResult(true, "HOLD", 0);

var low = w.Lowest(30, 1);
var high = w.Highest(30, 1);
var volume = w.Range(30, 1).Average(b => b.Volume);
return w.Decide(w[0].Low < low && w.Price > low ? 1 : 0,
    w.Price >= high || w.Price < low,
    high <= low * 1.2 && w[0].Volume > 0 && w[0].Volume < volume, $"박스 폭 {high / low - 1:P1} · 거래량 {w[0].Volume:N0}",
    "박스 상단", high, "박스 하단", low, risk, maxBars);
