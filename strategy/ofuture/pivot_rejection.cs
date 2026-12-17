/* ============================================================================
 * 전략명   피벗 S1·R1 돌파 실패 후 중심 회귀
 * 대상     해외선물 · 일봉/분봉 시뮬레이션 및 실시간 현지 일봉, 롱 BUY / 숏 SELL
 * 참고     https://chartschool.stockcharts.com/table-of-contents/technical-indicators-and-overlays/technical-overlays/pivot-points
 * 적용     단일 월물용 변형. 아래 기간·임계값과 위험 한도는 구현 설정이며 원자료의 성과와 다를 수 있다.
 * 진입     미보유 시 직전 봉 전형가 P에서 산출한 S1(2P−고가) 하향 이탈 후 S1과 P 사이 마감 시 롱, R1(2P−저가) 반대는 숏. 양쪽 동시 이탈 제외.
 * 청산     현재 직전 봉의 P 도달 또는 바깥 경계 재이탈.
 * 손절     보유 중 유리한 방향의 최고/최저 관측가에서 ATR(14) × 1.5 이탈 시 청산.
 *          손절선은 완화하지 않으며 최대 4봉 보유. 봉당 신호 1회, 실시간은 가상 보유 상태를 추적.
 * 수량     Risk.EntryQuantity로 설정 한도 적용, 반대 신호로 전량 청산
 * 데이터   OFutureDailyBars(o3108/0) 또는 OFutureMinuteBars(동일 주기) 직전 14봉 최초 1회,
 *          RealData 시고저종·거래량으로 Context 갱신. 시뮬레이션은 다음 봉 시가 체결 기준.
 * 차트     Line(피벗 P), Step(지지 S1, ATR 손절), Band(진입 필터), Condition(진입·청산).
 *          FuturePriceLevels 추적 손절선 및 가격 돌파 기준이 있는 경우 진입선.
 * ============================================================================ */
using DumbTrader.Services;

const int prior = 14;
const double risk = 1.5;
const int maxBars = 4;
var w = SignalWindow.Future("pivot_rejection", prior, Contract, RealData, DbContext, Context,
    IsSimulation, CompletedBarIntervalMinutes, PositionSide, PositionQuantity, Logging, Risk);
if (w is null) return new ScriptResult(true, "HOLD", 0);

var p = w[1].Typical;
var support = 2 * p - w[1].High;
var resistance = 2 * p - w[1].Low;
var down = w[0].Low < support;
var up = w[0].High > resistance;
var buy = down && w.Price > support && w.Price < p;
var sell = up && w.Price < resistance && w.Price > p;
return w.Decide(buy ? 1 : sell ? -1 : 0,
    w.Side * (w.Price - p) >= 0 || (w.Side > 0 ? w.Price < support : w.Price > resistance),
    down != up && w[1].Range > 0, $"S1 {support:G6} · R1 {resistance:G6}",
    "피벗 P", p, "지지 S1", support, risk, maxBars, support, resistance);
