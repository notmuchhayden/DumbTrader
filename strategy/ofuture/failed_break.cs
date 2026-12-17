/* ============================================================================
 * 전략명   Adam Grimes 돌파 실패 · 극단 갱신 다음 봉의 반전
 * 대상     해외선물 · 일봉/분봉 시뮬레이션 및 실시간 현지 일봉, 롱 BUY / 숏 SELL
 * 참고     https://www.adamhgrimes.com/fundamental-trading-patterns/
 * 적용     단일 월물용 변형. 아래 기간·임계값과 위험 한도는 구현 설정이며 원자료의 성과와 다를 수 있다.
 * 진입     미보유 시 직전 종가가 앞선 20봉 최고가를 돌파한 뒤 현재 종가가 박스 상단 절반으로 복귀하면 숏, 최저가 이탈 후 하단 절반 복귀는 롱.
 * 청산     20봉 박스 중간가 도달 또는 지지·저항 재돌파.
 * 손절     보유 중 유리한 방향의 최고/최저 관측가에서 ATR(14) × 1.6 이탈 시 청산.
 *          손절선은 완화하지 않으며 최대 8봉 보유. 봉당 신호 1회, 실시간은 가상 보유 상태를 추적.
 * 수량     Risk.EntryQuantity로 설정 한도 적용, 반대 신호로 전량 청산
 * 데이터   OFutureDailyBars(o3108/0) 또는 OFutureMinuteBars(동일 주기) 직전 22봉 최초 1회,
 *          RealData 시고저종·거래량으로 Context 갱신. 시뮬레이션은 다음 봉 시가 체결 기준.
 * 차트     Line(박스 중간가), Step(박스 상단, ATR 손절), Band(진입 필터), Condition(진입·청산).
 *          FuturePriceLevels 추적 손절선 및 가격 돌파 기준이 있는 경우 진입선.
 * ============================================================================ */
using DumbTrader.Services;

const int prior = 22;
const double risk = 1.6;
const int maxBars = 8;
var w = SignalWindow.Future("failed_break", prior, Contract, RealData, DbContext, Context,
    IsSimulation, CompletedBarIntervalMinutes, PositionSide, PositionQuantity, Logging, Risk);
if (w is null) return new ScriptResult(true, "HOLD", 0);

var top = w.Highest(20, 2);
var bottom = w.Lowest(20, 2);
var mid = (top + bottom) / 2;
var side = w[1].Close > top ? -1 : w[1].Close < bottom ? 1 : 0;
return w.Decide(side * (w.Price - mid) < 0 ? side : 0,
    w.Side * (w.Price - mid) >= 0 || w.Price < bottom || w.Price > top,
    side != 0 && w.Price > bottom && w.Price < top, $"박스 {bottom:G6} ~ {top:G6} · 직전 {w[1].Close:G6}",
    "박스 중간가", mid, "박스 상단", top, risk, maxBars, bottom, top);
