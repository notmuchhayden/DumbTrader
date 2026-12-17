/* ============================================================================
 * 전략명   Kaufman 적응형 이동평균 · 경로 효율 급상승
 * 대상     해외선물 · 일봉/분봉 시뮬레이션 및 실시간 현지 일봉, 롱 BUY / 숏 SELL
 * 참고     https://chartschool.stockcharts.com/table-of-contents/technical-indicators-and-overlays/technical-overlays/kaufmans-adaptive-moving-average-kama
 * 적용     단일 월물용 변형. 아래 기간·임계값과 위험 한도는 구현 설정이며 원자료의 성과와 다를 수 있다.
 * 진입     미보유 시 10봉 효율비가 0.5를 상향 통과할 때 KAMA(10,2,30) 상승 및 종가 상단이면 롱, 하락 및 하단이면 숏.
 * 청산     효율비 0.2 미만 또는 종가가 KAMA 반대편으로 이동.
 * 손절     보유 중 유리한 방향의 최고/최저 관측가에서 ATR(14) × 2.5 이탈 시 청산.
 *          손절선은 완화하지 않으며 최대 30봉 보유. 봉당 신호 1회, 실시간은 가상 보유 상태를 추적.
 * 수량     Risk.EntryQuantity로 설정 한도 적용, 반대 신호로 전량 청산
 * 데이터   OFutureDailyBars(o3108/0) 또는 OFutureMinuteBars(동일 주기) 직전 60봉 최초 1회,
 *          RealData 시고저종·거래량으로 Context 갱신. 시뮬레이션은 다음 봉 시가 체결 기준.
 * 차트     Line(KAMA), Step(직전 적응선, ATR 손절), Band(진입 필터), Condition(진입·청산).
 *          FuturePriceLevels 추적 손절선 및 가격 돌파 기준이 있는 경우 진입선.
 * ============================================================================ */
using DumbTrader.Services;

const int prior = 60;
const double risk = 2.5;
const int maxBars = 30;
var w = SignalWindow.Future("adaptive_efficiency", prior, Contract, RealData, DbContext, Context,
    IsSimulation, CompletedBarIntervalMinutes, PositionSide, PositionQuantity, Logging, Risk);
if (w is null) return new ScriptResult(true, "HOLD", 0);

double Efficiency(int offset)
{
    var path = Enumerable.Range(offset, 10).Sum(i => Math.Abs(w[i].Close - w[i + 1].Close));
    return path > 0 ? Math.Abs(w[offset].Close - w[offset + 10].Close) / path : 0;
}
double kama = w[50].Close, prev = kama;
for (int i = 49; i >= 0; i--)
{
    prev = kama;
    var smoothing = Math.Pow(Efficiency(i) * (2.0 / 3 - 2.0 / 31) + 2.0 / 31, 2);
    kama += smoothing * (w[i].Close - kama);
}
var ratio = Efficiency(0);
var slope = Math.Sign(kama - prev);
return w.Decide(slope * (w.Price - kama) > 0 ? slope : 0,
    ratio < 0.2 || w.Side * (w.Price - kama) < 0,
    ratio > 0.5 && Efficiency(1) <= 0.5, $"효율비 {ratio:F2} · 기울기 {kama - prev:G4}",
    "KAMA", kama, "직전 적응선", prev, risk, maxBars, kama, kama);
