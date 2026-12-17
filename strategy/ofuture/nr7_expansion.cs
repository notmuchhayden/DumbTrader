/* ============================================================================
 * 전략명   Crabel NR7 · 최저 변동폭 이후 방향 탐색
 * 대상     해외선물 · 일봉/분봉 시뮬레이션 및 실시간 현지 일봉, 롱 BUY / 숏 SELL
 * 참고     https://chartschool.stockcharts.com/table-of-contents/trading-strategies-and-models/trading-strategies/narrow-range-day-nr7
 * 적용     단일 월물용 변형. 아래 기간·임계값과 위험 한도는 구현 설정이며 원자료의 성과와 다를 수 있다.
 * 진입     미보유 시 직전 봉 고저폭이 앞선 6봉의 각 폭 미만. 직전 고가 돌파 롱, 직전 저가 이탈 숏.
 * 청산     직전 봉 중간가 반대편으로 복귀.
 * 손절     보유 중 유리한 방향의 최고/최저 관측가에서 ATR(14) × 1.7 이탈 시 청산.
 *          손절선은 완화하지 않으며 최대 5봉 보유. 봉당 신호 1회, 실시간은 가상 보유 상태를 추적.
 * 수량     Risk.EntryQuantity로 설정 한도 적용, 반대 신호로 전량 청산
 * 데이터   OFutureDailyBars(o3108/0) 또는 OFutureMinuteBars(동일 주기) 직전 14봉 최초 1회,
 *          RealData 시고저종·거래량으로 Context 갱신. 시뮬레이션은 다음 봉 시가 체결 기준.
 * 차트     Line(직전 중간가), Step(NR7 고가, ATR 손절), Band(진입 필터), Condition(진입·청산).
 *          FuturePriceLevels 추적 손절선 및 가격 돌파 기준이 있는 경우 진입선.
 * ============================================================================ */
using DumbTrader.Services;

const int prior = 14;
const double risk = 1.7;
const int maxBars = 5;
var w = SignalWindow.Future("nr7_expansion", prior, Contract, RealData, DbContext, Context,
    IsSimulation, CompletedBarIntervalMinutes, PositionSide, PositionQuantity, Logging, Risk);
if (w is null) return new ScriptResult(true, "HOLD", 0);

var prev = w[1];
var narrow = prev.Range < w.Range(6, 2).Min(b => b.Range);
var pivot = (prev.High + prev.Low) / 2;
return w.Decide(w.Price > prev.High ? 1 : w.Price < prev.Low ? -1 : 0,
    w.Side * (w.Price - pivot) < 0,
    narrow, $"NR7 폭 {prev.Range:G6} · 하단 {prev.Low:G6}",
    "직전 중간가", pivot, "NR7 고가", prev.High, risk, maxBars, prev.High, prev.Low);
