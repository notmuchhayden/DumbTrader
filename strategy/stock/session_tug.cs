/* ============================================================================
 * 전략명   Lou 외 · 장중 매수 우세와 야간 약세의 분리
 * 대상     국내주식 · 일봉 시뮬레이션 및 실시간 당일봉, 매수 후 전량 매도
 * 참고     https://personal.lse.ac.uk/polk/research/TugOfWar.pdf
 * 적용     단일 종목용 변형. 아래 기간·임계값과 위험 한도는 구현 설정이며 원자료의 성과와 다를 수 있다.
 * 진입     미보유 시 21일 시가→종가 로그수익 합 5% 초과, 전일 종가→시가 합 음수, 당일 하락 갭을 종가가 회복.
 * 청산     장중 누적 수익 소멸 또는 야간 누적 로그수익 3% 초과.
 * 손절     보유 중 유리한 방향의 최고/최저 관측가에서 ATR(14) × 2 이탈 시 청산.
 *          손절선은 완화하지 않으며 최대 10봉 보유. 봉당 신호 1회, 실시간은 가상 보유 상태를 추적.
 * 수량     Risk.EntryQuantity로 설정 한도 적용, 반대 신호로 전량 청산
 * 데이터   StockChartDatas 직전 21봉 최초 1회,
 *          RealData 시고저종·거래량으로 Context 갱신. 시뮬레이션은 다음 봉 시가 체결 기준.
 * 차트     Line(21일 평균), Step(갭 회복선, ATR 손절), Band(진입 필터), Condition(진입·청산).
 *          StockPriceLevels 원화 기준선·손절선.
 * ============================================================================ */
using DumbTrader.Services;

const int prior = 21;
const double risk = 2;
const int maxBars = 10;
var w = SignalWindow.Stock("session_tug", prior, Stock, RealData, DbContext, Context,
    IsSimulation, SeedMoney, Logging, Risk);
if (w is null) return new ScriptResult(true, "HOLD", 0);

var day = w.Range(21).Sum(b => Math.Log(b.Close / b.Open));
var night = Enumerable.Range(0, 21).Sum(i => Math.Log(w[i].Open / w[i + 1].Close));
var previous = w[1].Close;
return w.Decide(w[0].Open < previous && w.Price > previous ? 1 : 0,
    day <= 0 || night > 0.03,
    day > 0.05 && night < 0, $"장중 {day:P2} · 야간 {night:P2}",
    "21일 평균", w.Mean(21), "갭 회복선", previous, risk, maxBars);
