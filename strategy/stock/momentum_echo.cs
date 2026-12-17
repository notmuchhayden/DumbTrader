/* ============================================================================
 * 전략명   Novy-Marx 중간 시차 모멘텀 · 과거 강세 뒤 횡보
 * 대상     국내주식 · 일봉 시뮬레이션 및 실시간 당일봉, 매수 후 전량 매도
 * 참고     https://www.sciencedirect.com/science/article/pii/S0304405X11001152
 * 적용     단일 종목용 변형. 아래 기간·임계값과 위험 한도는 구현 설정이며 원자료의 성과와 다를 수 있다.
 * 진입     미보유 시 252일 전부터 126일 전까지 15% 초과 상승, 이후 등락 ±10% 내에서 10일 전 종가 회복.
 * 청산     과거 반기 수익률 5% 미만 또는 최근 반기 20% 초과 상승.
 * 손절     보유 중 유리한 방향의 최고/최저 관측가에서 ATR(14) × 3.5 이탈 시 청산.
 *          손절선은 완화하지 않으며 최대 63봉 보유. 봉당 신호 1회, 실시간은 가상 보유 상태를 추적.
 * 수량     Risk.EntryQuantity로 설정 한도 적용, 반대 신호로 전량 청산
 * 데이터   StockChartDatas 직전 252봉 최초 1회,
 *          RealData 시고저종·거래량으로 Context 갱신. 시뮬레이션은 다음 봉 시가 체결 기준.
 * 차트     Line(126일 평균), Step(10일 전 종가, ATR 손절), Band(진입 필터), Condition(진입·청산).
 *          StockPriceLevels 원화 기준선·손절선.
 * ============================================================================ */
using DumbTrader.Services;

const int prior = 252;
const double risk = 3.5;
const int maxBars = 63;
var w = SignalWindow.Stock("momentum_echo", prior, Stock, RealData, DbContext, Context,
    IsSimulation, SeedMoney, Logging, Risk);
if (w is null) return new ScriptResult(true, "HOLD", 0);

var echo = w.Return(126, 126);
var pause = w.Return(126);
return w.Decide(w.Return(10) > 0 && w.Return(10, 1) <= 0 ? 1 : 0,
    echo < 0.05 || pause > 0.2,
    echo > 0.15 && Math.Abs(pause) <= 0.1, $"전반기 {echo:P1} · 후반기 {pause:P1}",
    "126일 평균", w.Mean(126), "10일 전 종가", w[10].Close, risk, maxBars);
