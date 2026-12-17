/* ============================================================================
 * 전략명   Heston·Sadka 같은 달의 계절성 · 최근 3개년 독립 집계
 * 대상     국내주식 · 일봉 시뮬레이션 및 실시간 당일봉, 매수 후 전량 매도
 * 참고     https://www.cambridge.org/core/journals/journal-of-financial-and-quantitative-analysis/article/seasonality-in-the-cross-section-of-stock-returns-the-international-evidence/449422A711AB698236AD46F6BA7414D6
 * 적용     단일 종목용 변형. 아래 기간·임계값과 위험 한도는 구현 설정이며 원자료의 성과와 다를 수 있다.
 * 진입     미보유 시 월 첫 관측일에 과거 3년 같은 달 중 2회 이상 양수, 평균 시가→종가 수익률 3% 초과.
 * 청산     달이 바뀌거나 당월 시작가 대비 10% 상승.
 * 손절     보유 중 유리한 방향의 최고/최저 관측가에서 ATR(14) × 3 이탈 시 청산.
 *          손절선은 완화하지 않으며 최대 22봉 보유. 봉당 신호 1회, 실시간은 가상 보유 상태를 추적.
 * 수량     Risk.EntryQuantity로 설정 한도 적용, 반대 신호로 전량 청산
 * 데이터   StockChartDatas 직전 800봉 최초 1회,
 *          RealData 시고저종·거래량으로 Context 갱신. 시뮬레이션은 다음 봉 시가 체결 기준.
 * 차트     Line(21일 평균), Step(월 시작가, ATR 손절), Band(진입 필터), Condition(진입·청산).
 *          StockPriceLevels 원화 기준선·손절선.
 * ============================================================================ */
using DumbTrader.Services;

const int prior = 800;
const double risk = 3;
const int maxBars = 22;
var w = SignalWindow.Stock("calendar_memory", prior, Stock, RealData, DbContext, Context,
    IsSimulation, SeedMoney, Logging, Risk);
if (w is null) return new ScriptResult(true, "HOLD", 0);

var now = w[0].Time;
var past = w.Range(prior, 1).Where(b => b.Time.Month == now.Month && b.Time.Year < now.Year
    && b.Time.Year >= now.Year - 3).GroupBy(b => b.Time.Year)
    .Where(g => g.Count() >= 15).Select(g => g.First().Close / g.Last().Open - 1).ToArray();
var average = past.Length > 0 ? past.Average() : 0;
var start = w.Range(31).TakeWhile(b => b.Time.Month == now.Month).Last().Open;
var first = now.Month != w[1].Time.Month;
return w.Decide(first ? 1 : 0,
    first || w.Price >= start * 1.1,
    past.Length == 3 && past.Count(x => x > 0) >= 2 && average > 0.03, $"{now.Month}월 표본 {past.Length} · 평균 {average:P1}",
    "21일 평균", w.Mean(21), "월 시작가", start, risk, maxBars);
