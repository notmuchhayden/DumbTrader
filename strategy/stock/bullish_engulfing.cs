/* ============================================================================
 * 전략명   하락 추세의 강세 장악형 반전
 * 대상     국내주식 · 일봉 시뮬레이션 및 실시간 당일봉, 매수 후 전량 매도
 * 참고     https://chartschool.stockcharts.com/table-of-contents/chart-analysis/candlestick-charts/candlestick-bullish-reversal-patterns
 * 적용     단일 종목용 변형. 아래 기간·임계값과 위험 한도는 구현 설정이며 원자료의 성과와 다를 수 있다.
 * 진입     미보유 시 전일까지 5일 수익률 -3% 이하, 전일 음봉 몸통을 당일 양봉이 감싸며 종가가 전일 시가 초과 및 20일선 미만.
 * 청산     20일 이평선 도달 또는 직전 2일 저점 이탈.
 * 손절     보유 중 유리한 방향의 최고/최저 관측가에서 ATR(14) × 1.8 이탈 시 청산.
 *          손절선은 완화하지 않으며 최대 7봉 보유. 봉당 신호 1회, 실시간은 가상 보유 상태를 추적.
 * 수량     Risk.EntryQuantity로 설정 한도 적용, 반대 신호로 전량 청산
 * 데이터   StockChartDatas 직전 20봉 최초 1회,
 *          RealData 시고저종·거래량으로 Context 갱신. 시뮬레이션은 다음 봉 시가 체결 기준.
 * 차트     Line(20일 평균), Step(전일 시가, ATR 손절), Band(진입 필터), Condition(진입·청산).
 *          StockPriceLevels 원화 기준선·손절선.
 * ============================================================================ */
using DumbTrader.Services;

const int prior = 20;
const double risk = 1.8;
const int maxBars = 7;
var w = SignalWindow.Stock("bullish_engulfing", prior, Stock, RealData, DbContext, Context,
    IsSimulation, SeedMoney, Logging, Risk);
if (w is null) return new ScriptResult(true, "HOLD", 0);

var prev = w[1];
var mean = w.Mean(20);
var decline = w.Return(5, 1);
return w.Decide(w[0].Open <= prev.Close && w.Price > prev.Open && w.Price < mean ? 1 : 0,
    w.Price >= mean || w.Price < w.Lowest(2, 1),
    prev.Open > prev.Close && decline <= -0.03, $"전일 기준 5일 {decline:P1} · 몸통 {w.Price - w[0].Open:N0}",
    "20일 평균", mean, "전일 시가", prev.Open, risk, maxBars);
