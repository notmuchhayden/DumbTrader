/* ============================================================================
 * 전략명   Gervais 외 · 이례적 거래량에 따른 관심 증가
 * 대상     국내주식 · 일봉 시뮬레이션 및 실시간 당일봉, 매수 후 전량 매도
 * 참고     https://scholars.duke.edu/publication/773086
 * 적용     단일 종목용 변형. 아래 기간·임계값과 위험 한도는 구현 설정이며 원자료의 성과와 다를 수 있다.
 * 진입     미보유 시 당일 거래량이 직전 49일 중 45일 이상을 상회하고 일간 등락률 절댓값 3% 미만.
 * 청산     거래량이 직전 49일 중 45일 이상의 거래량보다 작아지거나 진입 대비 8% 상승.
 * 손절     보유 중 유리한 방향의 최고/최저 관측가에서 ATR(14) × 2.5 이탈 시 청산.
 *          손절선은 완화하지 않으며 최대 20봉 보유. 봉당 신호 1회, 실시간은 가상 보유 상태를 추적.
 * 수량     Risk.EntryQuantity로 설정 한도 적용, 반대 신호로 전량 청산
 * 데이터   StockChartDatas 직전 49봉 최초 1회,
 *          RealData 시고저종·거래량으로 Context 갱신. 시뮬레이션은 다음 봉 시가 체결 기준.
 * 차트     Line(20일 평균), Step(전일 종가, ATR 손절), Band(진입 필터), Condition(진입·청산).
 *          StockPriceLevels 원화 기준선·손절선.
 * ============================================================================ */
using DumbTrader.Services;

const int prior = 49;
const double risk = 2.5;
const int maxBars = 20;
var w = SignalWindow.Stock("volume_premium", prior, Stock, RealData, DbContext, Context,
    IsSimulation, SeedMoney, Logging, Risk);
if (w is null) return new ScriptResult(true, "HOLD", 0);

var rank = w.Range(49, 1).Count(b => b.Volume < w[0].Volume);
var higher = w.Range(49, 1).Count(b => b.Volume > w[0].Volume);
return w.Decide(rank >= 45 ? 1 : 0,
    higher >= 45 || w.Price >= w.Entry * 1.08,
    Math.Abs(w.Return(1)) < 0.03, $"거래량 하위 일수 {rank}/49 · 등락 {w.Return(1):P2}",
    "20일 평균", w.Mean(20), "전일 종가", w[1].Close, risk, maxBars);
