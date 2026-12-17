/* ============================================================================
 * 전략명   Kudryavtsev 거래량 동반 급락 반전
 * 대상     국내주식 · 일봉 시뮬레이션 및 실시간 당일봉, 매수 후 전량 매도
 * 참고     https://ea.ekof.bg.ac.rs/index.php/economicannals/article/view/279
 * 적용     단일 종목용 변형. 아래 기간·임계값과 위험 한도는 구현 설정이며 원자료의 성과와 다를 수 있다.
 * 진입     미보유 시 일간 4% 이상 하락, 거래량이 직전 20일 평균 2배 이상, 저가에서 당일 범위 30% 이상 반등.
 * 청산     진입가에서 4% 반등 또는 직전 5일 평균가 회복.
 * 손절     보유 중 유리한 방향의 최고/최저 관측가에서 ATR(14) × 1.5 이탈 시 청산.
 *          손절선은 완화하지 않으며 최대 5봉 보유. 봉당 신호 1회, 실시간은 가상 보유 상태를 추적.
 * 수량     Risk.EntryQuantity로 설정 한도 적용, 반대 신호로 전량 청산
 * 데이터   StockChartDatas 직전 21봉 최초 1회,
 *          RealData 시고저종·거래량으로 Context 갱신. 시뮬레이션은 다음 봉 시가 체결 기준.
 * 차트     Line(직전 5일 평균), Step(종가 회복 기준, ATR 손절), Band(진입 필터), Condition(진입·청산).
 *          StockPriceLevels 원화 기준선·손절선.
 * ============================================================================ */
using DumbTrader.Services;

const int prior = 21;
const double risk = 1.5;
const int maxBars = 5;
var w = SignalWindow.Stock("volume_shock", prior, Stock, RealData, DbContext, Context,
    IsSimulation, SeedMoney, Logging, Risk);
if (w is null) return new ScriptResult(true, "HOLD", 0);

var volume = w.Range(20, 1).Average(b => b.Volume);
var rebound = w[0].Low + w[0].Range * 0.3;
var target = w.Mean(5, 1);
return w.Decide(w[0].Range > 0 && w.Price >= rebound ? 1 : 0,
    w.Price >= w.Entry * 1.04 || w.Price >= target,
    w.Return(1) <= -0.04 && volume > 0 && w[0].Volume >= 2 * volume, $"일간 {w.Return(1):P1} · 거래량 {w[0].Volume:N0} / 평균 {volume:N0}",
    "직전 5일 평균", target, "종가 회복 기준", rebound, risk, maxBars);
