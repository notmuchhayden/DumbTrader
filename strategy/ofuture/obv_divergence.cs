/* ============================================================================
 * 전략명   Granville OBV와 종가의 방향 불일치
 * 대상     해외선물 · 일봉/분봉 시뮬레이션 및 실시간 현지 일봉, 롱 BUY / 숏 SELL
 * 참고     https://chartschool.stockcharts.com/table-of-contents/technical-indicators-and-overlays/technical-indicators/on-balance-volume-obv
 * 적용     단일 월물용 변형. 아래 기간·임계값과 위험 한도는 구현 설정이며 원자료의 성과와 다를 수 있다.
 * 진입     미보유 시 20봉 종가 하락에도 OBV 순증이 누적량 15% 초과일 때 직전 고가 돌파 롱. 상승 중 순감 15% 초과와 직전 저가 이탈은 숏.
 * 청산     OBV 순증감 방향 반전 또는 종가가 20봉 전 가격 도달.
 * 손절     보유 중 유리한 방향의 최고/최저 관측가에서 ATR(14) × 2 이탈 시 청산.
 *          손절선은 완화하지 않으며 최대 12봉 보유. 봉당 신호 1회, 실시간은 가상 보유 상태를 추적.
 * 수량     Risk.EntryQuantity로 설정 한도 적용, 반대 신호로 전량 청산
 * 데이터   OFutureDailyBars(o3108/0) 또는 OFutureMinuteBars(동일 주기) 직전 21봉 최초 1회,
 *          RealData 시고저종·거래량으로 Context 갱신. 시뮬레이션은 다음 봉 시가 체결 기준.
 * 차트     Line(20봉 평균), Step(20봉 전 종가, ATR 손절), Band(진입 필터), Condition(진입·청산).
 *          FuturePriceLevels 추적 손절선 및 가격 돌파 기준이 있는 경우 진입선.
 * ============================================================================ */
using DumbTrader.Services;

const int prior = 21;
const double risk = 2;
const int maxBars = 12;
var w = SignalWindow.Future("obv_divergence", prior, Contract, RealData, DbContext, Context,
    IsSimulation, CompletedBarIntervalMinutes, PositionSide, PositionQuantity, Logging, Risk);
if (w is null) return new ScriptResult(true, "HOLD", 0);

var volume = w.Range(20, 1).Sum(b => b.Volume);
var signed = Enumerable.Range(1, 20).Sum(i => Math.Sign(w.Return(1, i)) * w[i].Volume);
var flow = volume > 0 ? signed / volume : 0;
var side = Math.Sign(flow);
var trigger = side > 0 ? w[1].High : w[1].Low;
return w.Decide(side * (w.Price - trigger) > 0 ? side : 0,
    flow * w.Side <= 0 || w.Side * (w.Price - w[20].Close) >= 0,
    Math.Abs(flow) > 0.15 && side * w.Return(20, 1) < 0, $"OBV 순변화율 {flow:P1} · 가격 {w.Return(20, 1):P1}",
    "20봉 평균", w.Mean(20), "20봉 전 종가", w[20].Close, risk, maxBars, side > 0 ? trigger : 0, side < 0 ? trigger : 0);
