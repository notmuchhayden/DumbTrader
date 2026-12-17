/* ============================================================================
 * 전략명   Grinblatt·Han 처분효과 · 잔존 매입원가를 거래량으로 추정
 * 대상     국내주식 · 일봉 시뮬레이션 및 실시간 당일봉, 매수 후 전량 매도
 * 참고     https://www.nber.org/papers/w8734
 * 적용     단일 종목용 변형. 아래 기간·임계값과 위험 한도는 구현 설정이며 원자료의 성과와 다를 수 있다.
 * 진입     미보유 시 직전 120일 거래량 가중 종가(일별 잔존율 98%) 대비 미실현 이익률이 5%를 상향 통과.
 * 청산     미실현 이익률 0% 이하 또는 25% 도달.
 * 손절     보유 중 유리한 방향의 최고/최저 관측가에서 ATR(14) × 3 이탈 시 청산.
 *          손절선은 완화하지 않으며 최대 42봉 보유. 봉당 신호 1회, 실시간은 가상 보유 상태를 추적.
 * 수량     Risk.EntryQuantity로 설정 한도 적용, 반대 신호로 전량 청산
 * 데이터   StockChartDatas 직전 120봉 최초 1회,
 *          RealData 시고저종·거래량으로 Context 갱신. 시뮬레이션은 다음 봉 시가 체결 기준.
 * 차트     Line(추정 원가), Step(이익률 5%선, ATR 손절), Band(진입 필터), Condition(진입·청산).
 *          StockPriceLevels 원화 기준선·손절선.
 * ============================================================================ */
using DumbTrader.Services;

const int prior = 120;
const double risk = 3;
const int maxBars = 42;
var w = SignalWindow.Stock("capital_overhang", prior, Stock, RealData, DbContext, Context,
    IsSimulation, SeedMoney, Logging, Risk);
if (w is null) return new ScriptResult(true, "HOLD", 0);

double weight = 0, total = 0;
for (int i = 1; i <= prior; i++)
{
    var amount = w[i].Volume * Math.Pow(0.98, i - 1);
    weight += amount;
    total += amount * w[i].Close;
}
var cost = weight > 0 ? total / weight : w.Price;
var gain = 1 - cost / w.Price;
return w.Decide(w[1].Close <= cost / 0.95 && gain > 0.05 ? 1 : 0,
    gain <= 0 || gain >= 0.25,
    weight > 0, $"추정 미실현 이익률 {gain:P1}",
    "추정 원가", cost, "이익률 5%선", cost / 0.95, risk, maxBars);
