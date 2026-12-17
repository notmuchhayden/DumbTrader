/* ============================================================================
 * 전략명   Wilder Parabolic SAR 가속 반전
 * 대상     해외선물 · 일봉/분봉 시뮬레이션 및 실시간 현지 일봉, 롱 BUY / 숏 SELL
 * 참고     https://chartschool.stockcharts.com/table-of-contents/technical-indicators-and-overlays/technical-overlays/parabolic-sar
 * 적용     단일 월물용 변형. 아래 기간·임계값과 위험 한도는 구현 설정이며 원자료의 성과와 다를 수 있다.
 * 진입     미보유 시 60봉 전부터 가속계수 0.02, 증가 0.02, 한도 0.2로 계산한 SAR이 저항에서 지지로 바뀌면 롱, 역전은 숏. 종가 확인.
 * 청산     SAR 방향 역전.
 * 손절     보유 중 유리한 방향의 최고/최저 관측가에서 ATR(14) × 3 이탈 시 청산.
 *          손절선은 완화하지 않으며 최대 35봉 보유. 봉당 신호 1회, 실시간은 가상 보유 상태를 추적.
 * 수량     Risk.EntryQuantity로 설정 한도 적용, 반대 신호로 전량 청산
 * 데이터   OFutureDailyBars(o3108/0) 또는 OFutureMinuteBars(동일 주기) 직전 60봉 최초 1회,
 *          RealData 시고저종·거래량으로 Context 갱신. 시뮬레이션은 다음 봉 시가 체결 기준.
 * 차트     Line(10봉 평균), Step(포물선 SAR, ATR 손절), Band(진입 필터), Condition(진입·청산).
 *          FuturePriceLevels 추적 손절선 및 가격 돌파 기준이 있는 경우 진입선.
 * ============================================================================ */
using DumbTrader.Services;

const int prior = 60;
const double risk = 3;
const int maxBars = 35;
var w = SignalWindow.Future("parabolic_turn", prior, Contract, RealData, DbContext, Context,
    IsSimulation, CompletedBarIntervalMinutes, PositionSide, PositionQuantity, Logging, Risk);
if (w is null) return new ScriptResult(true, "HOLD", 0);

int side = w[59].Close >= w[60].Close ? 1 : -1;
double sar = side > 0 ? w.Lowest(2, 59) : w.Highest(2, 59);
double extreme = side > 0 ? w.Highest(2, 59) : w.Lowest(2, 59);
double acceleration = 0.02;
bool turned = false;
for (int i = 58; i >= 0; i--)
{
    sar += acceleration * (extreme - sar);
    sar = side > 0 ? Math.Min(sar, w.Lowest(2, i + 1)) : Math.Max(sar, w.Highest(2, i + 1));
    turned = side > 0 ? w[i].Low < sar : w[i].High > sar;
    if (turned)
    {
        side = -side;
        sar = extreme;
        extreme = side > 0 ? w[i].High : w[i].Low;
        acceleration = 0.02;
    }
    else if (side > 0 ? w[i].High > extreme : w[i].Low < extreme)
    {
        extreme = side > 0 ? w[i].High : w[i].Low;
        acceleration = Math.Min(0.2, acceleration + 0.02);
    }
}
return w.Decide(turned ? side : 0,
    side != w.Side,
    side * (w.Price - sar) > 0, $"가속계수 {acceleration:F2} · 방향 {side}",
    "10봉 평균", w.Mean(10), "포물선 SAR", sar, risk, maxBars, side > 0 ? sar : 0, side < 0 ? sar : 0);
