/* ============================================================================
 * 전략명   Moreira·Muir 변동성 관리 · 자기 과거 분산으로 주식 비중 결정
 * 대상     국내주식 · 일봉 시뮬레이션 및 실시간 당일봉, 매수 후 전량 매도
 * 참고     https://www.nber.org/papers/w22208
 * 적용     단일 종목용 변형. 아래 기간·임계값과 위험 한도는 구현 설정이며 원자료의 성과와 다를 수 있다.
 * 진입     미보유 시 21일 평균 제곱수익이 앞선 63일의 80% 아래로 하락, 63일 수익 양수. 목표 일 변동성 1% 기준 역분산 비중.
 * 청산     최근 제곱수익 평균이 기저의 1.4배 이상 또는 63일 수익 음수.
 * 손절     보유 중 유리한 방향의 최고/최저 관측가에서 ATR(14) × 3 이탈 시 청산.
 *          손절선은 완화하지 않으며 최대 21봉 보유. 봉당 신호 1회, 실시간은 가상 보유 상태를 추적.
 * 수량     Risk.EntryQuantity로 설정 한도 적용 후 변동성 비중으로 추가 제한, 반대 신호로 전량 청산
 * 데이터   StockChartDatas 직전 84봉 최초 1회,
 *          RealData 시고저종·거래량으로 Context 갱신. 시뮬레이션은 다음 봉 시가 체결 기준.
 * 차트     Line(21일 평균), Step(63일 손익분기, ATR 손절), Band(진입 필터), Condition(진입·청산).
 *          StockPriceLevels 원화 기준선·손절선.
 * ============================================================================ */
using DumbTrader.Services;

const int prior = 84;
const double risk = 3;
const int maxBars = 21;
var w = SignalWindow.Stock("volatility_budget", prior, Stock, RealData, DbContext, Context,
    IsSimulation, SeedMoney, Logging, Risk);
if (w is null) return new ScriptResult(true, "HOLD", 0);

double Variance(int n, int offset) => Enumerable.Range(offset, n).Average(i => Math.Pow(w.Return(1, i), 2));
var recent = Variance(21, 0);
var baseRisk = Variance(63, 21);
var fraction = recent > 0 ? Math.Min(Risk.AllocationPercent / 100, 0.0001 / recent) : 0;
return w.Decide(recent > 0 && recent < 0.8 * baseRisk ? 1 : 0,
    recent >= 1.4 * baseRisk || w.Return(63) < 0,
    w.Return(63) > 0, $"최근 RMS {Math.Sqrt(recent):P2} · 비중 {fraction:P1}",
    "21일 평균", w.Mean(21), "63일 손익분기", w[63].Close, risk, maxBars, allocation: fraction);
