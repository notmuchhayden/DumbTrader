/* ============================================================================
 * 전략명   Lee·Swaminathan 초기 승자 · 거래회전율을 거래량 비율로 근사
 * 대상     국내주식 · 일봉 시뮬레이션 및 실시간 당일봉, 매수 후 전량 매도
 * 참고     https://www.lsvasset.com/pdf/research-papers/Price-Momentum-Trad-Vol-2000.pdf
 * 적용     단일 종목용 변형. 아래 기간·임계값과 위험 한도는 구현 설정이며 원자료의 성과와 다를 수 있다.
 * 진입     미보유 시 126일 수익률 12% 초과, 최근 21일 평균 거래량이 앞선 105일의 75% 미만, 종가가 21일선 위.
 * 청산     거래량 비율 1.5 이상 또는 63일 수익률 음수.
 * 손절     보유 중 유리한 방향의 최고/최저 관측가에서 ATR(14) × 3 이탈 시 청산.
 *          손절선은 완화하지 않으며 최대 63봉 보유. 봉당 신호 1회, 실시간은 가상 보유 상태를 추적.
 * 수량     Risk.EntryQuantity로 설정 한도 적용, 반대 신호로 전량 청산
 * 데이터   StockChartDatas 직전 126봉 최초 1회,
 *          RealData 시고저종·거래량으로 Context 갱신. 시뮬레이션은 다음 봉 시가 체결 기준.
 * 차트     Line(21일 평균), Step(63일 전 종가, ATR 손절), Band(진입 필터), Condition(진입·청산).
 *          StockPriceLevels 원화 기준선·손절선.
 * ============================================================================ */
using DumbTrader.Services;

const int prior = 126;
const double risk = 3;
const int maxBars = 63;
var w = SignalWindow.Stock("quiet_winner", prior, Stock, RealData, DbContext, Context,
    IsSimulation, SeedMoney, Logging, Risk);
if (w is null) return new ScriptResult(true, "HOLD", 0);

var baseline = w.Range(105, 21).Average(b => b.Volume);
var ratio = baseline > 0 ? w.Range(21).Average(b => b.Volume) / baseline : 0;
var mean = w.Mean(21);
return w.Decide(w.Price > mean ? 1 : 0,
    ratio >= 1.5 || w.Return(63) < 0,
    w.Return(126) > 0.12 && ratio > 0 && ratio < 0.75, $"거래량 비율 {ratio:F2} · 반기 {w.Return(126):P1}",
    "21일 평균", mean, "63일 전 종가", w[63].Close, risk, maxBars);
