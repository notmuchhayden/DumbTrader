/* ============================================================================
 * 전략명   Lambert CCI · 장기 추세 안에서 단기 과열 해소
 * 대상     해외선물 · 일봉/분봉 시뮬레이션 및 실시간 현지 일봉, 롱 BUY / 숏 SELL
 * 참고     https://chartschool.stockcharts.com/table-of-contents/trading-strategies-and-models/trading-strategies/cci-correction
 * 적용     단일 월물용 변형. 아래 기간·임계값과 위험 한도는 구현 설정이며 원자료의 성과와 다를 수 있다.
 * 진입     미보유 시 40봉 CCI 양수에서 5봉 CCI가 -100을 회복하면 롱, 장기 음수에서 +100 하향 통과 시 숏.
 * 청산     장기 부호 반전 또는 단기 CCI가 보유 방향 150 도달.
 * 손절     보유 중 유리한 방향의 최고/최저 관측가에서 ATR(14) × 2 이탈 시 청산.
 *          손절선은 완화하지 않으며 최대 12봉 보유. 봉당 신호 1회, 실시간은 가상 보유 상태를 추적.
 * 수량     Risk.EntryQuantity로 설정 한도 적용, 반대 신호로 전량 청산
 * 데이터   OFutureDailyBars(o3108/0) 또는 OFutureMinuteBars(동일 주기) 직전 40봉 최초 1회,
 *          RealData 시고저종·거래량으로 Context 갱신. 시뮬레이션은 다음 봉 시가 체결 기준.
 * 차트     Line(40봉 전형가 평균), Step(5봉 전형가 평균, ATR 손절), Band(진입 필터), Condition(진입·청산).
 *          FuturePriceLevels 추적 손절선 및 가격 돌파 기준이 있는 경우 진입선.
 * ============================================================================ */
using DumbTrader.Services;

const int prior = 40;
const double risk = 2;
const int maxBars = 12;
var w = SignalWindow.Future("cci_correction", prior, Contract, RealData, DbContext, Context,
    IsSimulation, CompletedBarIntervalMinutes, PositionSide, PositionQuantity, Logging, Risk);
if (w is null) return new ScriptResult(true, "HOLD", 0);

double Cci(int length, int offset)
{
    var series = w.Range(length, offset);
    var mean = series.Average(b => b.Typical);
    var deviation = series.Average(b => Math.Abs(b.Typical - mean));
    return deviation > 0 ? (w[offset].Typical - mean) / (0.015 * deviation) : 0;
}
var slow = Cci(40, 0);
var fast = Cci(5, 0);
var side = Math.Sign(slow);
return w.Decide(side * Cci(5, 1) <= -100 && side * fast > -100 ? side : 0,
    w.Side * slow <= 0 || w.Side * fast >= 150,
    side != 0, $"장기 CCI {slow:F1} · 단기 {fast:F1}",
    "40봉 전형가 평균", w.Range(40).Average(b => b.Typical), "5봉 전형가 평균", w.Range(5).Average(b => b.Typical), risk, maxBars);
