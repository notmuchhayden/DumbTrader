/* ============================================================================
 * 전략명   AQR 시계열 모멘텀 · 세 기간의 방향 일치
 * 대상     해외선물 · 일봉/분봉 시뮬레이션 및 실시간 현지 일봉, 롱 BUY / 숏 SELL
 * 참고     https://www.aqr.com/insights/research/journal-article/demystifying-managed-futures
 * 적용     단일 월물용 변형. 아래 기간·임계값과 위험 한도는 구현 설정이며 원자료의 성과와 다를 수 있다.
 * 진입     미보유 시 21·63·126봉 가격수익률이 모두 양수면 롱, 모두 음수면 숏. 연속선물 초과수익 대신 단일 계약 가격 사용.
 * 청산     세 기간 중 둘 이상이 보유 방향을 지지하지 않으면 청산.
 * 손절     보유 중 유리한 방향의 최고/최저 관측가에서 ATR(14) × 3.5 이탈 시 청산.
 *          손절선은 완화하지 않으며 최대 84봉 보유. 봉당 신호 1회, 실시간은 가상 보유 상태를 추적.
 * 수량     Risk.EntryQuantity로 설정 한도 적용, 반대 신호로 전량 청산
 * 데이터   OFutureDailyBars(o3108/0) 또는 OFutureMinuteBars(동일 주기) 직전 126봉 최초 1회,
 *          RealData 시고저종·거래량으로 Context 갱신. 시뮬레이션은 다음 봉 시가 체결 기준.
 * 차트     Line(63봉 평균), Step(단기 손익분기, ATR 손절), Band(진입 필터), Condition(진입·청산).
 *          FuturePriceLevels 추적 손절선 및 가격 돌파 기준이 있는 경우 진입선.
 * ============================================================================ */
using DumbTrader.Services;

const int prior = 126;
const double risk = 3.5;
const int maxBars = 84;
var w = SignalWindow.Future("horizon_consensus", prior, Contract, RealData, DbContext, Context,
    IsSimulation, CompletedBarIntervalMinutes, PositionSide, PositionQuantity, Logging, Risk);
if (w is null) return new ScriptResult(true, "HOLD", 0);

var votes = new[] { 21, 63, 126 }.Sum(n => Math.Sign(w.Return(n)));
var slow = w[126].Close;
var medium = w[63].Close;
var fast = w[21].Close;
return w.Decide(Math.Sign(votes),
    votes * w.Side < 2,
    Math.Abs(votes) == 3, $"방향 합계 {votes} · 반기 대용 {w.Return(126):P2}",
    "63봉 평균", w.Mean(63), "단기 손익분기", fast, risk, maxBars, Math.Max(fast, Math.Max(medium, slow)), Math.Min(fast, Math.Min(medium, slow)));
