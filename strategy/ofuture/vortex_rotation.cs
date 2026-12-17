/* ============================================================================
 * 전략명   Vortex 고저점 교차 이동 거리로 추세 회전 포착
 * 대상     해외선물 · 일봉/분봉 시뮬레이션 및 실시간 현지 일봉, 롱 BUY / 숏 SELL
 * 참고     https://chartschool.stockcharts.com/table-of-contents/technical-indicators-and-overlays/technical-indicators/vortex-indicator
 * 적용     단일 월물용 변형. 아래 기간·임계값과 위험 한도는 구현 설정이며 원자료의 성과와 다를 수 있다.
 * 진입     미보유 시 14봉 VI+와 VI− 차이가 0을 돌파하고 절댓값 0.05 이상. 양수 롱, 음수 숏.
 * 청산     거리 우위 소멸 또는 반전.
 * 손절     보유 중 유리한 방향의 최고/최저 관측가에서 ATR(14) × 2.5 이탈 시 청산.
 *          손절선은 완화하지 않으며 최대 28봉 보유. 봉당 신호 1회, 실시간은 가상 보유 상태를 추적.
 * 수량     Risk.EntryQuantity로 설정 한도 적용, 반대 신호로 전량 청산
 * 데이터   OFutureDailyBars(o3108/0) 또는 OFutureMinuteBars(동일 주기) 직전 16봉 최초 1회,
 *          RealData 시고저종·거래량으로 Context 갱신. 시뮬레이션은 다음 봉 시가 체결 기준.
 * 차트     Line(14봉 평균), Step(직전 중간가, ATR 손절), Band(진입 필터), Condition(진입·청산).
 *          FuturePriceLevels 추적 손절선 및 가격 돌파 기준이 있는 경우 진입선.
 * ============================================================================ */
using DumbTrader.Services;

const int prior = 16;
const double risk = 2.5;
const int maxBars = 28;
var w = SignalWindow.Future("vortex_rotation", prior, Contract, RealData, DbContext, Context,
    IsSimulation, CompletedBarIntervalMinutes, PositionSide, PositionQuantity, Logging, Risk);
if (w is null) return new ScriptResult(true, "HOLD", 0);

double Spread(int offset)
{
    var period = Enumerable.Range(offset, 14);
    var tr = period.Sum(i => w.TrueRange(i));
    return tr > 0 ? period.Sum(i => Math.Abs(w[i].High - w[i+1].Low)
        - Math.Abs(w[i].Low - w[i+1].High)) / tr : 0;
}
var diff = Spread(0);
var before = Spread(1);
return w.Decide(diff * before <= 0 ? Math.Sign(diff) : 0,
    w.Side * diff <= 0,
    Math.Abs(diff) >= 0.05, $"VI 차이 {diff:F3} · 직전 {before:F3}",
    "14봉 평균", w.Mean(14), "직전 중간가", (w[1].High + w[1].Low) / 2, risk, maxBars);
