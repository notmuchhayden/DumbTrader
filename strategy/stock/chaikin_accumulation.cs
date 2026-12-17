/* ============================================================================
 * 전략명   Chaikin Money Flow · 횡보 중 매집 전환
 * 대상     국내주식 · 일봉 시뮬레이션 및 실시간 당일봉, 매수 후 전량 매도
 * 참고     https://chartschool.stockcharts.com/table-of-contents/technical-indicators-and-overlays/technical-indicators/chaikin-money-flow-cmf
 * 적용     단일 종목용 변형. 아래 기간·임계값과 위험 한도는 구현 설정이며 원자료의 성과와 다를 수 있다.
 * 진입     미보유 시 20일 등락률 절댓값 5% 이내, 20일 CMF가 +0.1 상향 돌파.
 * 청산     CMF 음수 또는 직전 20일 최고가 도달.
 * 손절     보유 중 유리한 방향의 최고/최저 관측가에서 ATR(14) × 2.2 이탈 시 청산.
 *          손절선은 완화하지 않으며 최대 15봉 보유. 봉당 신호 1회, 실시간은 가상 보유 상태를 추적.
 * 수량     Risk.EntryQuantity로 설정 한도 적용, 반대 신호로 전량 청산
 * 데이터   StockChartDatas 직전 21봉 최초 1회,
 *          RealData 시고저종·거래량으로 Context 갱신. 시뮬레이션은 다음 봉 시가 체결 기준.
 * 차트     Line(20일 평균), Step(직전 매물대 상단, ATR 손절), Band(진입 필터), Condition(진입·청산).
 *          StockPriceLevels 원화 기준선·손절선.
 * ============================================================================ */
using DumbTrader.Services;

const int prior = 21;
const double risk = 2.2;
const int maxBars = 15;
var w = SignalWindow.Stock("chaikin_accumulation", prior, Stock, RealData, DbContext, Context,
    IsSimulation, SeedMoney, Logging, Risk);
if (w is null) return new ScriptResult(true, "HOLD", 0);

double Flow(int offset)
{
    var bars = w.Range(20, offset);
    var total = bars.Sum(b => b.Volume);
    return total > 0 ? bars.Sum(b => b.Range > 0 ? b.Volume * (2 * b.Close - b.Low - b.High) / b.Range : 0) / total : 0;
}
var flow = Flow(0);
var ceiling = w.Highest(20, 1);
return w.Decide(Flow(1) <= 0.1 && flow > 0.1 ? 1 : 0,
    flow < 0 || w.Price >= ceiling,
    Math.Abs(w.Return(20)) < 0.05, $"CMF {flow:F2} · 20일 {w.Return(20):P1}",
    "20일 평균", w.Mean(20), "직전 매물대 상단", ceiling, risk, maxBars);
