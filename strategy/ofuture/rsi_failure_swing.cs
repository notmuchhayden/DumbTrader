/* ============================================================================
 * 전략명   Wilder RSI 실패 스윙 · 가격과 독립적인 지표 고저점 패턴
 * 대상     해외선물 · 일봉/분봉 시뮬레이션 및 실시간 현지 일봉, 롱 BUY / 숏 SELL
 * 참고     https://chartschool.stockcharts.com/table-of-contents/technical-indicators-and-overlays/technical-indicators/relative-strength-index-rsi
 * 적용     단일 월물용 변형. 아래 기간·임계값과 위험 한도는 구현 설정이며 원자료의 성과와 다를 수 있다.
 * 진입     미보유 시 단순 RSI(10)의 4~8봉 전 저점이 30 미만이고 3봉 전 반등 뒤 1~2봉 전 저점이 30 이상으로 높아진 후 반등 고점 돌파 시 롱. 70 기준 대칭 숏.
 * 청산     롱 RSI 65 이상, 숏 35 이하 또는 30·70 극단 재진입.
 * 손절     보유 중 유리한 방향의 최고/최저 관측가에서 ATR(14) × 2 이탈 시 청산.
 *          손절선은 완화하지 않으며 최대 12봉 보유. 봉당 신호 1회, 실시간은 가상 보유 상태를 추적.
 * 수량     Risk.EntryQuantity로 설정 한도 적용, 반대 신호로 전량 청산
 * 데이터   OFutureDailyBars(o3108/0) 또는 OFutureMinuteBars(동일 주기) 직전 22봉 최초 1회,
 *          RealData 시고저종·거래량으로 Context 갱신. 시뮬레이션은 다음 봉 시가 체결 기준.
 * 차트     Line(10봉 평균), Step(반등 기준 종가, ATR 손절), Band(진입 필터), Condition(진입·청산).
 *          FuturePriceLevels 추적 손절선 및 가격 돌파 기준이 있는 경우 진입선.
 * ============================================================================ */
using DumbTrader.Services;

const int prior = 22;
const double risk = 2;
const int maxBars = 12;
var w = SignalWindow.Future("rsi_failure_swing", prior, Contract, RealData, DbContext, Context,
    IsSimulation, CompletedBarIntervalMinutes, PositionSide, PositionQuantity, Logging, Risk);
if (w is null) return new ScriptResult(true, "HOLD", 0);

double Rsi(int offset)
{
    double gain = 0, change = 0;
    for (int i = offset; i < offset + 10; i++)
    {
        var delta = w[i].Close - w[i + 1].Close;
        gain += Math.Max(0, delta);
        change += Math.Abs(delta);
    }
    return change > 0 ? 100 * gain / change : 50;
}
var old = Enumerable.Range(4, 5).Select(i => Rsi(i)).ToArray();
var pivot = Rsi(3);
var value = Rsi(0);
var low = Math.Min(Rsi(1), Rsi(2));
var high = Math.Max(Rsi(1), Rsi(2));
var bull = old.Min() < 30 && low >= 30 && high < pivot;
var bear = old.Max() > 70 && high <= 70 && low > pivot;
return w.Decide(bull && value > pivot ? 1 : bear && value < pivot ? -1 : 0,
    w.Side * (value - 50) >= 15 || w.Side * (value - 50) < -20,
    bull || bear, $"RSI {value:F1} · 기준 {pivot:F1}",
    "10봉 평균", w.Mean(10), "반등 기준 종가", w[3].Close, risk, maxBars);
