/* ============================================================================
 * 전략명   일목균형표 · 과거에 형성된 구름과 전환선 교차
 * 대상     해외선물 · 일봉/분봉 시뮬레이션 및 실시간 현지 일봉, 롱 BUY / 숏 SELL
 * 참고     https://chartschool.stockcharts.com/table-of-contents/trading-strategies-and-models/trading-strategies/ichimoku-cloud-trading-strategies
 * 적용     단일 월물용 변형. 아래 기간·임계값과 위험 한도는 구현 설정이며 원자료의 성과와 다를 수 있다.
 * 진입     미보유 시 26봉 전 계산한 선행스팬 A·B 위에서 9봉 전환선이 26봉 기준선을 상향 교차하면 롱, 구름 아래 하향 교차 시 숏.
 * 청산     종가가 기준선 반대편에 도달.
 * 손절     보유 중 유리한 방향의 최고/최저 관측가에서 ATR(14) × 3 이탈 시 청산.
 *          손절선은 완화하지 않으며 최대 45봉 보유. 봉당 신호 1회, 실시간은 가상 보유 상태를 추적.
 * 수량     Risk.EntryQuantity로 설정 한도 적용, 반대 신호로 전량 청산
 * 데이터   OFutureDailyBars(o3108/0) 또는 OFutureMinuteBars(동일 주기) 직전 78봉 최초 1회,
 *          RealData 시고저종·거래량으로 Context 갱신. 시뮬레이션은 다음 봉 시가 체결 기준.
 * 차트     Line(전환선), Step(기준선, ATR 손절), Band(진입 필터), Condition(진입·청산).
 *          FuturePriceLevels 추적 손절선 및 가격 돌파 기준이 있는 경우 진입선.
 * ============================================================================ */
using DumbTrader.Services;

const int prior = 78;
const double risk = 3;
const int maxBars = 45;
var w = SignalWindow.Future("cloud_cross", prior, Contract, RealData, DbContext, Context,
    IsSimulation, CompletedBarIntervalMinutes, PositionSide, PositionQuantity, Logging, Risk);
if (w is null) return new ScriptResult(true, "HOLD", 0);

double Mid(int n, int offset) => (w.Highest(n, offset) + w.Lowest(n, offset)) / 2;
var fast = Mid(9, 0);
var slow = Mid(26, 0);
var spanA = (Mid(9, 26) + Mid(26, 26)) / 2;
var spanB = Mid(52, 26);
var top = Math.Max(spanA, spanB);
var bottom = Math.Min(spanA, spanB);
var side = w.Price > top ? 1 : w.Price < bottom ? -1 : 0;
var crossed = side * (fast - slow) > 0 && side * (Mid(9, 1) - Mid(26, 1)) <= 0;
return w.Decide(crossed ? side : 0,
    w.Side * (w.Price - slow) <= 0,
    side != 0, $"구름 {bottom:G6} ~ {top:G6}",
    "전환선", fast, "기준선", slow, risk, maxBars, top, bottom);
