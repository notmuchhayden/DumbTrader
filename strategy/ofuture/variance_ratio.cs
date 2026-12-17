/* ============================================================================
 * 전략명   Lo·MacKinlay 분산비 · 추세 지속과 평균회귀 구분
 * 대상     해외선물 · 일봉/분봉 시뮬레이션 및 실시간 현지 일봉, 롱 BUY / 숏 SELL
 * 참고     https://www.nber.org/papers/w2168
 * 참고     https://www.sciencedirect.com/science/article/pii/S0378426615002009
 *          분산비는 국면 분류에만 사용하며 통계적 유의성 검정은 수행하지 않는다.
 * 적용     단일 월물용 변형. 아래 기간·임계값과 위험 한도는 구현 설정이며 원자료의 성과와 다를 수 있다.
 * 진입     미보유 시 직전 60개 표본의 5봉 로그수익 분산을 1봉 분산의 5배로 나눈다. 1.25 이상이면 5봉 수익 방향, 0.75 이하면 반대 방향. 변동 폭은 1봉 표준편차의 √5배 초과.
 * 청산     분산비가 중립대(0.75~1.25)로 돌아오거나 선택한 매매 방향이 바뀌면 청산.
 * 손절     보유 중 유리한 방향의 최고/최저 관측가에서 ATR(14) × 2.5 이탈 시 청산.
 *          손절선은 완화하지 않으며 최대 15봉 보유. 봉당 신호 1회, 실시간은 가상 보유 상태를 추적.
 * 수량     Risk.EntryQuantity로 설정 한도 적용, 반대 신호로 전량 청산
 * 데이터   OFutureDailyBars(o3108/0) 또는 OFutureMinuteBars(동일 주기) 직전 65봉 최초 1회,
 *          RealData 시고저종·거래량으로 Context 갱신. 시뮬레이션은 다음 봉 시가 체결 기준.
 * 차트     Line(60봉 평균), Step(5봉 전 가격, ATR 손절), Band(진입 필터), Condition(진입·청산).
 *          FuturePriceLevels 추적 손절선 및 가격 돌파 기준이 있는 경우 진입선.
 * ============================================================================ */
using DumbTrader.Services;

const int prior = 65;
const double risk = 2.5;
const int maxBars = 15;
var w = SignalWindow.Future("variance_ratio", prior, Contract, RealData, DbContext, Context,
    IsSimulation, CompletedBarIntervalMinutes, PositionSide, PositionQuantity, Logging, Risk);
if (w is null) return new ScriptResult(true, "HOLD", 0);

double LogReturn(int period, int offset) => Math.Log(w[offset].Close / w[offset + period].Close);
double Variance(int period)
{
    var values = Enumerable.Range(1, 60).Select(i => LogReturn(period, i)).ToArray();
    var mean = values.Average();
    return values.Average(x => (x - mean) * (x - mean));
}
var baseVariance = 5 * Variance(1);
var ratio = baseVariance > 1e-16 ? Variance(5) / baseVariance : 1;
var regime = ratio >= 1.25 ? 1 : ratio <= 0.75 ? -1 : 0;
var move = LogReturn(5, 0);
var side = regime * Math.Sign(move);
return w.Decide(side,
    side != w.Side,
    regime != 0 && Math.Abs(move) > Math.Sqrt(baseVariance), $"분산비 {ratio:F2} · 5봉 {move:P2}",
    "60봉 평균", w.Mean(60), "5봉 전 가격", w[5].Close, risk, maxBars);
