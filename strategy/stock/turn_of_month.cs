/* ============================================================================
 * 전략명   McConnell·Xu 월말·월초 효과 · 거래일을 달력으로 근사
 * 대상     국내주식 · 일봉 시뮬레이션 및 실시간 당일봉, 매수 후 전량 매도
 * 참고     https://rpc.cfainstitute.org/research/financial-analysts-journal/2008/equity-returns-at-the-turn-of-the-month
 * 적용     단일 종목용 변형. 아래 기간·임계값과 위험 한도는 구현 설정이며 원자료의 성과와 다를 수 있다.
 * 진입     미보유 시 월말까지 3일 이하인 첫 관측일, 현재가가 20일 평균의 95% 이상.
 * 청산     다음 달 세 번째 관측일 또는 20일 평균 대비 5% 이상 하락.
 * 손절     보유 중 유리한 방향의 최고/최저 관측가에서 ATR(14) × 2 이탈 시 청산.
 *          손절선은 완화하지 않으며 최대 7봉 보유. 봉당 신호 1회, 실시간은 가상 보유 상태를 추적.
 * 수량     Risk.EntryQuantity로 설정 한도 적용, 반대 신호로 전량 청산
 * 데이터   StockChartDatas 직전 20봉 최초 1회,
 *          RealData 시고저종·거래량으로 Context 갱신. 시뮬레이션은 다음 봉 시가 체결 기준.
 * 차트     Line(20일 평균), Step(가격 하한, ATR 손절), Band(진입 필터), Condition(진입·청산).
 *          StockPriceLevels 원화 기준선·손절선.
 * ============================================================================ */
using DumbTrader.Services;

const int prior = 20;
const double risk = 2;
const int maxBars = 7;
var w = SignalWindow.Stock("turn_of_month", prior, Stock, RealData, DbContext, Context,
    IsSimulation, SeedMoney, Logging, Risk);
if (w is null) return new ScriptResult(true, "HOLD", 0);

var today = w[0].Time;
var left = DateTime.DaysInMonth(today.Year, today.Month) - today.Day;
var mean = w.Mean(20);
var early = today.Day <= 10 && w[2].Time.Month == today.Month;
return w.Decide(w.Price >= 0.95 * mean ? 1 : 0,
    early || w.Price < 0.95 * mean,
    left <= 3 && w[1].Time < today.AddDays(left - 3), $"월말까지 {left}일",
    "20일 평균", mean, "가격 하한", mean * 0.95, risk, maxBars);
