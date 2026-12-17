/* ============================================================================
 * 전략명   Elder Force Index · 거래량과 가격 변화의 역행
 * 대상     해외선물 · 일봉/분봉 시뮬레이션 및 실시간 현지 일봉, 롱 BUY / 숏 SELL
 * 참고     https://chartschool.stockcharts.com/table-of-contents/technical-indicators-and-overlays/technical-indicators/force-index
 * 적용     단일 월물용 변형. 아래 기간·임계값과 위험 한도는 구현 설정이며 원자료의 성과와 다를 수 있다.
 * 진입     미보유 시 종가 차이×거래량의 13봉 EMA가 양수일 때 2봉 EMA가 음수로 전환하면 롱, 장기 음수에서 단기 양수 전환 시 숏.
 * 청산     단기 힘이 보유 방향을 회복하거나 장기 힘이 반전.
 * 손절     보유 중 유리한 방향의 최고/최저 관측가에서 ATR(14) × 1.8 이탈 시 청산.
 *          손절선은 완화하지 않으며 최대 6봉 보유. 봉당 신호 1회, 실시간은 가상 보유 상태를 추적.
 * 수량     Risk.EntryQuantity로 설정 한도 적용, 반대 신호로 전량 청산
 * 데이터   OFutureDailyBars(o3108/0) 또는 OFutureMinuteBars(동일 주기) 직전 50봉 최초 1회,
 *          RealData 시고저종·거래량으로 Context 갱신. 시뮬레이션은 다음 봉 시가 체결 기준.
 * 차트     Line(13봉 평균), Step(직전 종가, ATR 손절), Band(진입 필터), Condition(진입·청산).
 *          FuturePriceLevels 추적 손절선 및 가격 돌파 기준이 있는 경우 진입선.
 * ============================================================================ */
using DumbTrader.Services;

const int prior = 50;
const double risk = 1.8;
const int maxBars = 6;
var w = SignalWindow.Future("force_pullback", prior, Contract, RealData, DbContext, Context,
    IsSimulation, CompletedBarIntervalMinutes, PositionSide, PositionQuantity, Logging, Risk);
if (w is null) return new ScriptResult(true, "HOLD", 0);

double Force(int n, int offset)
{
    double value = 0;
    for (int i = prior - 1; i >= offset; i--)
        value += ((w[i].Close - w[i + 1].Close) * w[i].Volume - value) * 2 / (n + 1);
    return value;
}
var fast = Force(2, 0);
var slow = Force(13, 0);
var side = Math.Sign(slow);
return w.Decide(side * fast < 0 && side * Force(2, 1) >= 0 ? side : 0,
    w.Side * slow <= 0 || w.Side * fast > 0,
    side != 0 && w[0].Volume > 0, $"FI(2) {fast:G5} · FI(13) {slow:G5}",
    "13봉 평균", w.Mean(13), "직전 종가", w[1].Close, risk, maxBars);
