/* ============================================================================
 * 전략명   Fernandez-Perez 외 · 상품선물 왜도 프리미엄
 * 대상     해외선물 · 일봉/분봉 시뮬레이션 및 실시간 현지 일봉, 롱 BUY / 숏 SELL
 * 참고     https://www.sciencedirect.com/science/article/pii/S0378426617301504
 * 적용     단일 월물용 변형. 아래 기간·임계값과 위험 한도는 구현 설정이며 원자료의 성과와 다를 수 있다.
 * 진입     미보유 시 60봉 단순수익률의 표준화 3차 중심적률이 -0.8 미만이면 롱, +0.8 초과면 숏. 횡단면 순위는 절대 기준으로 근사.
 * 청산     롱은 왜도 -0.1 이상, 숏은 +0.1 이하로 정상화.
 * 손절     보유 중 유리한 방향의 최고/최저 관측가에서 ATR(14) × 3 이탈 시 청산.
 *          손절선은 완화하지 않으며 최대 20봉 보유. 봉당 신호 1회, 실시간은 가상 보유 상태를 추적.
 * 수량     Risk.EntryQuantity로 설정 한도 적용, 반대 신호로 전량 청산
 * 데이터   OFutureDailyBars(o3108/0) 또는 OFutureMinuteBars(동일 주기) 직전 60봉 최초 1회,
 *          RealData 시고저종·거래량으로 Context 갱신. 시뮬레이션은 다음 봉 시가 체결 기준.
 * 차트     Line(60봉 평균), Step(직전 종가, ATR 손절), Band(진입 필터), Condition(진입·청산).
 *          FuturePriceLevels 추적 손절선 및 가격 돌파 기준이 있는 경우 진입선.
 * ============================================================================ */
using DumbTrader.Services;

const int prior = 60;
const double risk = 3;
const int maxBars = 20;
var w = SignalWindow.Future("skew_premium", prior, Contract, RealData, DbContext, Context,
    IsSimulation, CompletedBarIntervalMinutes, PositionSide, PositionQuantity, Logging, Risk);
if (w is null) return new ScriptResult(true, "HOLD", 0);

var returns = Enumerable.Range(0, prior).Select(i => w.Return(1, i)).ToArray();
var mean = returns.Average();
var sigma = Math.Sqrt(returns.Average(r => Math.Pow(r - mean, 2)));
var skew = sigma > 1e-10 ? returns.Average(r => Math.Pow((r - mean) / sigma, 3)) : 0;
return w.Decide(-Math.Sign(skew),
    w.Side * skew >= -0.1,
    Math.Abs(skew) > 0.8, $"왜도 {skew:F2} · 표준편차 {sigma:P2}",
    "60봉 평균", w.Mean(60), "직전 종가", w[1].Close, risk, maxBars);
