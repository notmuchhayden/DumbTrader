/* ============================================================================
 * 전략명   George·Hwang 52주 고점 접근 모멘텀
 * 대상     국내주식 · 일봉 시뮬레이션 및 실시간 당일봉, 매수 후 전량 매도
 * 참고     https://onlinelibrary.wiley.com/doi/10.1111/j.1540-6261.2004.00695.x
 * 적용     단일 종목용 변형. 아래 기간·임계값과 위험 한도는 구현 설정이며 원자료의 성과와 다를 수 있다.
 * 진입     미보유 시 63일 수익률 양수, 직전 252일 최고 종가의 95% 상향 통과.
 * 청산     고점 대비 10% 이상 하락 또는 63일 수익률 음수 전환.
 * 손절     보유 중 유리한 방향의 최고/최저 관측가에서 ATR(14) × 3 이탈 시 청산.
 *          손절선은 완화하지 않으며 최대 63봉 보유. 봉당 신호 1회, 실시간은 가상 보유 상태를 추적.
 * 수량     Risk.EntryQuantity로 설정 한도 적용, 반대 신호로 전량 청산
 * 데이터   StockChartDatas 직전 253봉 최초 1회,
 *          RealData 시고저종·거래량으로 Context 갱신. 시뮬레이션은 다음 봉 시가 체결 기준.
 * 차트     Line(63일 평균), Step(52주 고점 95%, ATR 손절), Band(진입 필터), Condition(진입·청산).
 *          StockPriceLevels 원화 기준선·손절선.
 * ============================================================================ */
using DumbTrader.Services;

const int prior = 253;
const double risk = 3;
const int maxBars = 63;
var w = SignalWindow.Stock("high_proximity", prior, Stock, RealData, DbContext, Context,
    IsSimulation, SeedMoney, Logging, Risk);
if (w is null) return new ScriptResult(true, "HOLD", 0);

var high = w.Range(252, 1).Max(b => b.Close);
var ratio = w.Price / high;
var before = w[1].Close / w.Range(252, 2).Max(b => b.Close);
var momentum = w.Return(63);
return w.Decide(before < 0.95 && ratio >= 0.95 ? 1 : 0,
    ratio <= 0.9 || momentum < 0,
    momentum > 0, $"고점 근접도 {ratio:P1} · 63일 {momentum:P1}",
    "63일 평균", w.Mean(63), "52주 고점 95%", high * 0.95, risk, maxBars);
