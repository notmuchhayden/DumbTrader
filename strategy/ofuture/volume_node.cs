/* ============================================================================
 * 전략명   가격대별 거래량 · 최대 매물대 이탈 추종
 * 대상     해외선물 · 일봉/분봉 시뮬레이션 및 실시간 현지 일봉, 롱 BUY / 숏 SELL
 * 참고     https://chartschool.stockcharts.com/table-of-contents/technical-indicators-and-overlays/technical-overlays/volume-by-price
 * 적용     단일 월물용 변형. 아래 기간·임계값과 위험 한도는 구현 설정이며 원자료의 성과와 다를 수 있다.
 * 진입     미보유 시 직전 48봉 고저폭을 12등분하고 종가에 거래량을 배정. 최대 거래 구간에서 위로 벗어나면 롱, 아래로 벗어나면 숏. 해당 구간 비중 15% 이상.
 * 청산     갱신된 최대 거래 구간의 중심 반대편으로 이동.
 * 손절     보유 중 유리한 방향의 최고/최저 관측가에서 ATR(14) × 2 이탈 시 청산.
 *          손절선은 완화하지 않으며 최대 16봉 보유. 봉당 신호 1회, 실시간은 가상 보유 상태를 추적.
 * 수량     Risk.EntryQuantity로 설정 한도 적용, 반대 신호로 전량 청산
 * 데이터   OFutureDailyBars(o3108/0) 또는 OFutureMinuteBars(동일 주기) 직전 48봉 최초 1회,
 *          RealData 시고저종·거래량으로 Context 갱신. 시뮬레이션은 다음 봉 시가 체결 기준.
 * 차트     Line(최대 거래 중심), Step(구간 상단, ATR 손절), Band(진입 필터), Condition(진입·청산).
 *          FuturePriceLevels 추적 손절선 및 가격 돌파 기준이 있는 경우 진입선.
 * ============================================================================ */
using DumbTrader.Services;

const int prior = 48;
const double risk = 2;
const int maxBars = 16;
var w = SignalWindow.Future("volume_node", prior, Contract, RealData, DbContext, Context,
    IsSimulation, CompletedBarIntervalMinutes, PositionSide, PositionQuantity, Logging, Risk);
if (w is null) return new ScriptResult(true, "HOLD", 0);

double low = w.Lowest(prior, 1);
double width = (w.Highest(prior, 1) - low) / 12;
var bins = new double[12];
if (width > 0)
    foreach (var b in w.Range(prior, 1))
        bins[Math.Clamp((int)((b.Close - low) / width), 0, 11)] += b.Volume;
var index = Array.IndexOf(bins, bins.Max());
var share = bins.Sum() > 0 ? bins[index] / bins.Sum() : 0;
var bottom = low + index * width;
var top = bottom + width;
var mid = (top + bottom) / 2;
var inside = w[1].Close >= bottom && w[1].Close <= top;
return w.Decide(w.Price > top ? 1 : w.Price < bottom ? -1 : 0,
    w.Side * (w.Price - mid) <= 0,
    inside && share >= 0.15, $"거래 집중도 {share:P1} · 하단 {bottom:G6}",
    "최대 거래 중심", mid, "구간 상단", top, risk, maxBars, top, bottom);
