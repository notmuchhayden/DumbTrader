/* ============================================================================
 * 전략명   Baz 외 변동성 표준화 MACD · 과도한 이격 시 노출 축소
 * 대상     해외선물 · 일봉/분봉 시뮬레이션 및 실시간 현지 일봉, 롱 BUY / 숏 SELL
 * 참고     https://arxiv.org/abs/1904.04912
 * 적용     단일 월물용 변형. 아래 기간·임계값과 위험 한도는 구현 설정이며 원자료의 성과와 다를 수 있다.
 * 진입     미보유 시 EMA(8)−EMA(24)를 30봉 종가 표준편차로 나눈 값이 절댓값 0.45~1.25, 부호 방향으로 강해지면 롱 또는 숏.
 * 청산     보유 방향 표준화 값 0.15 미만 또는 1.5 초과 과열.
 * 손절     보유 중 유리한 방향의 최고/최저 관측가에서 ATR(14) × 2.5 이탈 시 청산.
 *          손절선은 완화하지 않으며 최대 30봉 보유. 봉당 신호 1회, 실시간은 가상 보유 상태를 추적.
 * 수량     Risk.EntryQuantity로 설정 한도 적용, 반대 신호로 전량 청산
 * 데이터   OFutureDailyBars(o3108/0) 또는 OFutureMinuteBars(동일 주기) 직전 96봉 최초 1회,
 *          RealData 시고저종·거래량으로 Context 갱신. 시뮬레이션은 다음 봉 시가 체결 기준.
 * 차트     Line(EMA 24), Step(EMA 8, ATR 손절), Band(진입 필터), Condition(진입·청산).
 *          FuturePriceLevels 추적 손절선 및 가격 돌파 기준이 있는 경우 진입선.
 * ============================================================================ */
using DumbTrader.Services;

const int prior = 96;
const double risk = 2.5;
const int maxBars = 30;
var w = SignalWindow.Future("scaled_macd", prior, Contract, RealData, DbContext, Context,
    IsSimulation, CompletedBarIntervalMinutes, PositionSide, PositionQuantity, Logging, Risk);
if (w is null) return new ScriptResult(true, "HOLD", 0);

double Score(int offset)
{
    var mean = w.Mean(30, offset);
    var sigma = Math.Sqrt(w.Range(30, offset).Average(b => Math.Pow(b.Close - mean, 2)));
    return sigma > 1e-10 ? (w.Ema(8, prior, offset) - w.Ema(24, prior, offset)) / sigma : 0;
}
var score = Score(0);
var side = Math.Sign(score);
var rising = side * (score - Score(1)) > 0;
return w.Decide(rising ? side : 0,
    score * w.Side < 0.15 || score * w.Side > 1.5,
    Math.Abs(score) >= 0.45 && Math.Abs(score) <= 1.25, $"표준화 MACD {score:F3}",
    "EMA 24", w.Ema(24, prior), "EMA 8", w.Ema(8, prior), risk, maxBars);
