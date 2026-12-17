/* ============================================================================
 * 전략명   대량 거래일 기준 앵커 VWAP 회복
 * 대상     국내주식 · 일봉 시뮬레이션 및 실시간 당일봉, 매수 후 전량 매도
 * 참고     https://chartschool.stockcharts.com/table-of-contents/technical-indicators-and-overlays/technical-overlays/anchored-vwap
 * 적용     단일 종목용 변형. 아래 기간·임계값과 위험 한도는 구현 설정이며 원자료의 성과와 다를 수 있다.
 * 진입     미보유 시 직전 40일 최대 거래량이 평균의 2배 이상이고 3봉 이상 경과. 해당일부터 전일까지 전형가격 가중평균을 종가가 상향 돌파.
 * 청산     같은 방식으로 갱신한 앵커 VWAP 하회 또는 진입가 대비 12% 상승.
 * 손절     보유 중 유리한 방향의 최고/최저 관측가에서 ATR(14) × 2.2 이탈 시 청산.
 *          손절선은 완화하지 않으며 최대 25봉 보유. 봉당 신호 1회, 실시간은 가상 보유 상태를 추적.
 * 수량     Risk.EntryQuantity로 설정 한도 적용, 반대 신호로 전량 청산
 * 데이터   StockChartDatas 직전 40봉 최초 1회,
 *          RealData 시고저종·거래량으로 Context 갱신. 시뮬레이션은 다음 봉 시가 체결 기준.
 * 차트     Line(앵커 VWAP), Step(대량 거래일 종가, ATR 손절), Band(진입 필터), Condition(진입·청산).
 *          StockPriceLevels 원화 기준선·손절선.
 * ============================================================================ */
using DumbTrader.Services;

const int prior = 40;
const double risk = 2.2;
const int maxBars = 25;
var w = SignalWindow.Stock("event_vwap", prior, Stock, RealData, DbContext, Context,
    IsSimulation, SeedMoney, Logging, Risk);
if (w is null) return new ScriptResult(true, "HOLD", 0);

var anchor = Enumerable.Range(1, prior).OrderByDescending(i => w[i].Volume).First();
var volume = w.Range(anchor, 1).Sum(b => b.Volume);
var vwap = volume > 0 ? w.Range(anchor, 1).Sum(b => b.Typical * b.Volume) / volume : w.Price;
var unusual = w[anchor].Volume >= 2 * w.Range(prior, 1).Average(b => b.Volume);
return w.Decide(w[1].Close <= vwap && w.Price > vwap ? 1 : 0,
    w.Price < vwap || w.Price >= 1.12 * w.Entry,
    volume > 0 && anchor >= 3 && unusual, $"기준일 {w[anchor].Time:yyyyMMdd} · VWAP {vwap:N0}",
    "앵커 VWAP", vwap, "대량 거래일 종가", w[anchor].Close, risk, maxBars);
