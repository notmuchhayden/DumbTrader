/* ============================================================================
 * 전략명   보통 갭 메우기 · 전봉 범위 밖 시가의 되돌림
 * 대상     해외선물 · 일봉/분봉 시뮬레이션 및 실시간 현지 일봉, 롱 BUY / 숏 SELL
 * 참고     https://chartschool.stockcharts.com/table-of-contents/chart-analysis/gaps-and-gap-analysis
 * 적용     단일 월물용 변형. 아래 기간·임계값과 위험 한도는 구현 설정이며 원자료의 성과와 다를 수 있다.
 * 진입     미보유 시 시가가 직전 범위 밖으로 0.25 ATR 이상 갭 발생. 거래량이 이전 20봉 평균 이내이고 직전 종가를 향해 시가에서 일부 회복하면 하락 갭 롱, 상승 갭 숏.
 * 청산     진입 신호 직전 종가까지 갭을 메우거나 진입가에서 1 ATR 역행.
 * 손절     보유 중 유리한 방향의 최고/최저 관측가에서 ATR(14) × 1.8 이탈 시 청산.
 *          손절선은 완화하지 않으며 최대 5봉 보유. 봉당 신호 1회, 실시간은 가상 보유 상태를 추적.
 * 수량     Risk.EntryQuantity로 설정 한도 적용, 반대 신호로 전량 청산
 * 데이터   OFutureDailyBars(o3108/0) 또는 OFutureMinuteBars(동일 주기) 직전 20봉 최초 1회,
 *          RealData 시고저종·거래량으로 Context 갱신. 시뮬레이션은 다음 봉 시가 체결 기준.
 * 차트     Line(20봉 평균), Step(갭 목표, ATR 손절), Band(진입 필터), Condition(진입·청산).
 *          FuturePriceLevels 추적 손절선 및 가격 돌파 기준이 있는 경우 진입선.
 * ============================================================================ */
using DumbTrader.Services;

const int prior = 20;
const double risk = 1.8;
const int maxBars = 5;
var w = SignalWindow.Future("gap_fill", prior, Contract, RealData, DbContext, Context,
    IsSimulation, CompletedBarIntervalMinutes, PositionSide, PositionQuantity, Logging, Risk);
if (w is null) return new ScriptResult(true, "HOLD", 0);

var open = w[0].Open;
var gap = open > w[1].High ? open - w[1].High : Math.Min(0, open - w[1].Low);
var side = -Math.Sign(gap);
var meanVolume = w.Range(20, 1).Average(b => b.Volume);
var target = w[1 + Math.Min(maxBars, w.Age)].Close;
var partial = side * (w.Price - open) > 0 && side * (target - w.Price) > 0;
return w.Decide(partial ? side : 0,
    w.Side * (w.Price - target) >= 0 || w.Side * (w.Price - w.Entry) < -w.Atr,
    Math.Abs(gap) >= 0.25 * w.Atr && w[0].Volume > 0 && w[0].Volume <= meanVolume, $"갭 {gap:G5} · ATR {w.Atr:G5}",
    "20봉 평균", w.Mean(20), "갭 목표", target, risk, maxBars, side > 0 ? open : 0, side < 0 ? open : 0);
