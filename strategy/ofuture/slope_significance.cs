/* ============================================================================
 * 전략명   선형 추세 기울기 t값 · 추세 강도와 잔차를 함께 평가
 * 대상     해외선물 · 일봉/분봉 시뮬레이션 및 실시간 현지 일봉, 롱 BUY / 숏 SELL
 * 참고     https://arxiv.org/abs/1904.04912
 * 적용     단일 월물용 변형. 아래 기간·임계값과 위험 한도는 구현 설정이며 원자료의 성과와 다를 수 있다.
 * 진입     미보유 시 최근 30봉 종가 회귀 기울기 t값 절댓값 3 이상, 종가가 추세선보다 추세 방향으로 1잔차표준편차 이내일 때 부호대로 진입.
 * 청산     보유 방향 t값 1 미만 또는 회귀선에서 반대로 1.5잔차표준편차 이탈.
 * 손절     보유 중 유리한 방향의 최고/최저 관측가에서 ATR(14) × 2.8 이탈 시 청산.
 *          손절선은 완화하지 않으며 최대 35봉 보유. 봉당 신호 1회, 실시간은 가상 보유 상태를 추적.
 * 수량     Risk.EntryQuantity로 설정 한도 적용, 반대 신호로 전량 청산
 * 데이터   OFutureDailyBars(o3108/0) 또는 OFutureMinuteBars(동일 주기) 직전 30봉 최초 1회,
 *          RealData 시고저종·거래량으로 Context 갱신. 시뮬레이션은 다음 봉 시가 체결 기준.
 * 차트     Line(회귀 적합가), Step(추세 무효선, ATR 손절), Band(진입 필터), Condition(진입·청산).
 *          FuturePriceLevels 추적 손절선 및 가격 돌파 기준이 있는 경우 진입선.
 * ============================================================================ */
using DumbTrader.Services;

const int prior = 30;
const double risk = 2.8;
const int maxBars = 35;
var w = SignalWindow.Future("slope_significance", prior, Contract, RealData, DbContext, Context,
    IsSimulation, CompletedBarIntervalMinutes, PositionSide, PositionQuantity, Logging, Risk);
if (w is null) return new ScriptResult(true, "HOLD", 0);

var mean = w.Mean(30);
var indices = Enumerable.Range(0, 30);
var xx = indices.Sum(i => Math.Pow(14.5 - i, 2));
var slope = indices.Sum(i => (14.5 - i) * (w[i].Close - mean)) / xx;
var fit = mean + slope * 14.5;
var error = Math.Sqrt(indices.Sum(i => Math.Pow(w[i].Close - fit + slope * i, 2)) / 28);
var score = error > 1e-10 ? slope * Math.Sqrt(xx) / error : 0;
var side = Math.Sign(score);
var distance = w.Price - fit;
return w.Decide(side * distance >= 0 && side * distance <= error ? side : 0,
    w.Side * score < 1 || w.Side * distance < -1.5 * error,
    Math.Abs(score) >= 3, $"기울기 t {score:F2} · 잔차 표준편차 {error:G5}",
    "회귀 적합가", fit, "추세 무효선", fit - (w.Side == 0 ? side : w.Side) * 1.5 * error, risk, maxBars, side > 0 ? fit : 0, side < 0 ? fit : 0);
