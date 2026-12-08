/* ============================================================================
 * 전략명   : 해외선물 볼린저 밴드(20, 2σ) + RSI(14) + VWAP 양방향 평균회귀 전략
 * 대상     : 해외선물 (strategy/ofuture/main03.cs) · 일봉/분봉 시뮬레이션 & 실시간 겸용
 * 개요     : 해외선물 횡보·박스권 시간대(아시아/유럽 장중 등)에서 단기 과매도·과매수
 *            이탈 후 반전 캔들을 포착해 양방향 역추세 진입하고, 20봉 중심선(MA20)
 *            회귀 시 빠르게 익절하며 1.5 ATR 타이트 손절로 추세 급변을 방어한다.
 * ----------------------------------------------------------------------------
 * [진입 조건 (FLAT)]
 *  - 롱 진입 (BUY):
 *    1) 직전 봉 저가 <= 볼린저 하단(2σ) 또는 직전 봉 RSI(14) <= 30 (과매도)
 *    2) 현재 봉이 양봉(Close > Open)으로 직전 종가 위로 반등하고 중심선(MA20) 미만
 *    3) 밴드 폭이 최소 기준(0.25%) 이상으로 수수료·슬리피지 대비 기대수익 확보
 *  - 숏 진입 (SELL):
 *    1) 직전 봉 고가 >= 볼린저 상단(2σ) 또는 직전 봉 RSI(14) >= 70 (과매수)
 *    2) 현재 봉이 음봉(Close < Open)으로 직전 종가 아래로 반락하고 중심선(MA20) 초과
 *    3) 밴드 폭 >= 0.25%
 *
 * [청산 조건 (LONG / SHORT)]
 *  - 롱 청산 (SELL): 중심선(MA20) 도달 시 익절, 또는 진입가 - 1.5*ATR /
 *                    직전 3봉 최저가 이탈 시 즉시 손절
 *  - 숏 청산 (BUY) : 중심선(MA20) 도달 시 익절, 또는 진입가 + 1.5*ATR /
 *                    직전 3봉 최고가 돌파 시 즉시 손절
 *
 * [수량 결정 (포지션 사이징)]
 *  - 진입 수량: 역추세 전략 특성상 보수적으로 가용 자본(SeedMoney)의 20% 증거금
 *               한도 내 계약 수 산출 (최소 1계약)
 *  - 청산 수량: 현재 보유 계약 수(PositionQuantity) 전량
 *
 * [사용 데이터]
 *  - DB (OFutureDailyBars / OFutureMinuteBars): 최초 1회 과거 최대 100봉 로드
 *  - 실시간/봉 (RealData, Contract): Price, Open, High, Low, TradeQuantity, OpeningMargin
 *
 * [차트 시각화]
 *  - Line      : 볼린저 중심(20), 볼린저 상단(2σ), 볼린저 하단(2σ), VWAP(20)
 *  - Step      : 보유 시 손절 기준가 / 미보유 시 회귀 목표선(MA20)
 *  - Band      : 과매도 구간(RSI<=30) / 과매수 구간(RSI>=70) 음영 + RSI·밴드폭 툴팁
 *  - Condition : 과매도 롱 반전 / 과매수 숏 반전 / 익절·손절 청산 포착 기호
 *  - Guide     : FuturePriceLevels (하단 지지선, 상단 저항선, 보유 시 손절선)
 *
 * [주요 파라미터]
 *  - bbPeriod = 20, bbSigma = 2.0, rsiPeriod = 14, atrPeriod = 14
 *  - oversoldRsi = 30.0, overboughtRsi = 70.0, stopAtrMultiple = 1.5
 * ============================================================================ */

const int historyCapacity = 100;
const int bbPeriod = 20;
const double bbSigma = 2.0;
const int rsiPeriod = 14;
const int atrPeriod = 14;
const double oversoldRsi = 30.0;
const double overboughtRsi = 70.0;
const double minBandWidthPct = 0.25;
const double stopAtrMultiple = 1.5;
const double marginAllocation = 0.20;
const string keyPrefix = "OFutMain03_";

var price = RealData.Price;
if (!double.IsFinite(price) || price <= 0)
{
    return new ScriptResult(true, "HOLD", 0);
}

// 1. 봉 주기 및 현재 봉 식별 키
var interval = CompletedBarIntervalMinutes ?? 0;
var barDate = string.IsNullOrWhiteSpace(RealData.OverseasDate)
    ? SimulationDate.ToString("yyyyMMdd")
    : RealData.OverseasDate;
var barTime = string.IsNullOrWhiteSpace(RealData.TradeTime) ? "000000" : RealData.TradeTime;
var barKey = interval == 0 ? barDate : $"{barDate}_{barTime}";

// 2. 최초 1회 DB 과거 봉 로드 (미래 참조 차단)
if (!Context.TryGetValue(keyPrefix + "Bars", out var barsObj) ||
    barsObj is not List<(double Open, double High, double Low, double Close, long Volume)> bars)
{
    bars = new List<(double Open, double High, double Low, double Close, long Volume)>();
    if (DbContext is not null && !string.IsNullOrWhiteSpace(Contract?.Symbol))
    {
        if (interval == 0)
        {
            var rows = DbContext.OFutureDailyBars
                .Where(x => x.Symbol == Contract.Symbol && x.SourceTrCode == "o3108" && x.QueryType == "0"
                         && string.Compare(x.TradeDate, barDate) < 0)
                .OrderByDescending(x => x.TradeDate)
                .Take(historyCapacity)
                .Select(x => new { x.Open, x.High, x.Low, x.Close, x.Volume })
                .ToList();
            rows.Reverse();
            foreach (var r in rows) bars.Add((r.Open, r.High, r.Low, r.Close, r.Volume));
        }
        else
        {
            var rows = DbContext.OFutureMinuteBars
                .Where(x => x.Symbol == Contract.Symbol && x.IntervalMinutes == interval
                         && (string.Compare(x.TradeDate, barDate) < 0
                             || (x.TradeDate == barDate && string.Compare(x.TradeTime, barTime) < 0)))
                .OrderByDescending(x => x.TradeDate).ThenByDescending(x => x.TradeTime)
                .Take(historyCapacity)
                .Select(x => new { x.Open, x.High, x.Low, x.Close, x.Volume })
                .ToList();
            rows.Reverse();
            foreach (var r in rows) bars.Add((r.Open, r.High, r.Low, r.Close, r.Volume));
        }
    }
    Context[keyPrefix + "Bars"] = bars;
    Context.Remove(keyPrefix + "LastKey");
}

// 3. 현재 봉 반영
var curOpen = double.IsFinite(RealData.Open) && RealData.Open > 0 ? RealData.Open : price;
var curHigh = double.IsFinite(RealData.High) && RealData.High > 0 ? Math.Max(RealData.High, price) : price;
var curLow = double.IsFinite(RealData.Low) && RealData.Low > 0 ? Math.Min(RealData.Low, price) : price;
var sameBar = Context.TryGetValue(keyPrefix + "LastKey", out var lk) && lk is string lastKey && lastKey == barKey;

if (sameBar && bars.Count > 0)
{
    var prev = bars[bars.Count - 1];
    bars[bars.Count - 1] = (prev.Open, Math.Max(prev.High, curHigh), Math.Min(prev.Low, curLow), price,
        Math.Max(prev.Volume, RealData.TradeQuantity));
}
else
{
    bars.Add((curOpen, curHigh, curLow, price, RealData.TradeQuantity));
    Context[keyPrefix + "LastKey"] = barKey;
}

while (bars.Count > historyCapacity)
{
    bars.RemoveAt(0);
}

// 4. 워밍업 가드
if (bars.Count < bbPeriod + 2)
{
    return new ScriptResult(true, "HOLD", 0);
}

// 5. 볼린저 밴드(20, 2σ), Rolling VWAP(20), 직전봉 RSI(14), 14봉 ATR 계산
var bbWindow = bars.Skip(bars.Count - bbPeriod - 1).Take(bbPeriod).ToList();
var bbMid = bbWindow.Average(b => b.Close);
var bbStd = Math.Sqrt(bbWindow.Average(b => (b.Close - bbMid) * (b.Close - bbMid)));
var bbUpper = bbMid + bbSigma * bbStd;
var bbLower = bbMid - bbSigma * bbStd;
var bandWidthPct = bbMid > 0 ? (bbUpper - bbLower) / bbMid * 100.0 : 0.0;

double pvSum = 0.0, volSum = 0.0;
for (var i = bars.Count - bbPeriod; i < bars.Count; i++)
{
    var typical = (bars[i].High + bars[i].Low + bars[i].Close) / 3.0;
    var vol = Math.Max(bars[i].Volume, 1L);
    pvSum += typical * vol;
    volSum += vol;
}
var vwap = volSum > 0 ? pvSum / volSum : bbMid;

double CalcRsiAt(int endExclusive)
{
    double gain = 0.0, loss = 0.0;
    var start = Math.Max(1, endExclusive - rsiPeriod);
    for (var i = start; i < endExclusive; i++)
    {
        var diff = bars[i].Close - bars[i - 1].Close;
        if (diff > 0) gain += diff; else loss -= diff;
    }
    if (gain == 0 && loss == 0) return 50.0;
    if (loss == 0) return 100.0;
    return 100.0 - 100.0 / (1.0 + gain / loss);
}

var prevRsi = CalcRsiAt(bars.Count - 1);
var curRsi = CalcRsiAt(bars.Count);

var trs = new List<double>(atrPeriod);
var atrStart = Math.Max(1, bars.Count - atrPeriod);
for (var i = atrStart; i < bars.Count; i++)
{
    var hl = bars[i].High - bars[i].Low;
    var hc = Math.Abs(bars[i].High - bars[i - 1].Close);
    var lc = Math.Abs(bars[i].Low - bars[i - 1].Close);
    trs.Add(Math.Max(hl, Math.Max(hc, lc)));
}
var atr = trs.Count > 0 ? trs.Average() : 0.0;

var curBar = bars[bars.Count - 1];
var prevBar = bars[bars.Count - 2];
var recent3Low = bars.Skip(bars.Count - 4).Take(3).Min(b => b.Low);
var recent3High = bars.Skip(bars.Count - 4).Take(3).Max(b => b.High);

var isOversold = prevRsi <= oversoldRsi || (bbStd > 0 && prevBar.Low <= bbLower);
var isOverbought = prevRsi >= overboughtRsi || (bbStd > 0 && prevBar.High >= bbUpper);

var longReversal = bbStd > 0 && bandWidthPct >= minBandWidthPct &&
                   isOversold &&
                   curBar.Close > curBar.Open &&
                   curBar.Close > prevBar.Close &&
                   price < bbMid;

var shortReversal = bbStd > 0 && bandWidthPct >= minBandWidthPct &&
                    isOverbought &&
                    curBar.Close < curBar.Open &&
                    curBar.Close < prevBar.Close &&
                    price > bbMid;

// 6. 차트 시각화 구성
var traces = new List<StrategyTraceValue>
{
    new("볼린저 중심(20)", StrategyTraceKind.Line, bbMid, $"RSI {curRsi:F1} · 폭 {bandWidthPct:F2}% · ATR {atr:G4}"),
    new("VWAP(20)", StrategyTraceKind.Line, vwap),
    new("과매도 구간", StrategyTraceKind.Band, curRsi <= oversoldRsi ? 1 : 0, $"RSI {curRsi:F1} (기준 <= {oversoldRsi})"),
    new("과매수 구간", StrategyTraceKind.Band, curRsi >= overboughtRsi ? 1 : 0, $"RSI {curRsi:F1} (기준 >= {overboughtRsi})"),
    new("과매도 롱 반전", StrategyTraceKind.Condition, longReversal ? price : null,
        longReversal ? $"직전RSI={prevRsi:F1}, 하단={bbLower:G}" : null),
    new("과매수 숏 반전", StrategyTraceKind.Condition, shortReversal ? price : null,
        shortReversal ? $"직전RSI={prevRsi:F1}, 상단={bbUpper:G}" : null)
};

if (bbStd > 0)
{
    traces.Add(new("볼린저 상단(2σ)", StrategyTraceKind.Line, bbUpper));
    traces.Add(new("볼린저 하단(2σ)", StrategyTraceKind.Line, bbLower));
}

int CalcEntryContracts()
{
    if (SeedMoney > 0 && Contract is { OpeningMargin: > 0 } && double.IsFinite(Contract.OpeningMargin))
    {
        var qty = (long)Math.Floor((SeedMoney * marginAllocation) / Contract.OpeningMargin);
        return (int)Math.Clamp(Math.Max(1L, qty), 1L, int.MaxValue);
    }
    return 1;
}

var exitQty = (int)Math.Clamp(Math.Max(1L, PositionQuantity), 1L, int.MaxValue);
var exitBoundary = bbMid;
var action = "HOLD";
var count = 0;

// 7. 포지션 관리 및 진입/청산 결정
if (PositionSide == "LONG")
{
    var entry = Context.TryGetValue(keyPrefix + "Entry", out var eObj) && eObj is double se && se > 0 ? se : price;
    Context[keyPrefix + "Entry"] = entry;

    var atrStop = atr > 0 ? entry - stopAtrMultiple * atr : recent3Low;
    exitBoundary = Math.Min(recent3Low, atrStop);
    traces.Add(new("롱 손절선", StrategyTraceKind.Step, exitBoundary));

    var hitTarget = price >= bbMid;
    var hitStop = price < exitBoundary;
    if (hitTarget || hitStop)
    {
        action = "SELL";
        count = exitQty;
        var reason = hitTarget ? "중심선(MA20) 회귀 익절" : "손절선 이탈";
        traces.Add(new("청산 포착", StrategyTraceKind.Condition, price, $"{reason} ({price:G})"));
        Logging?.Log($"[선물 평균회귀 롱청산] {Contract?.Symbol} · {count}계약 · {reason} · 가격={price:G}");
    }
}
else if (PositionSide == "SHORT")
{
    var entry = Context.TryGetValue(keyPrefix + "Entry", out var eObj) && eObj is double se && se > 0 ? se : price;
    Context[keyPrefix + "Entry"] = entry;

    var atrStop = atr > 0 ? entry + stopAtrMultiple * atr : recent3High;
    exitBoundary = Math.Max(recent3High, atrStop);
    traces.Add(new("숏 손절선", StrategyTraceKind.Step, exitBoundary));

    var hitTarget = price <= bbMid;
    var hitStop = price > exitBoundary;
    if (hitTarget || hitStop)
    {
        action = "BUY";
        count = exitQty;
        var reason = hitTarget ? "중심선(MA20) 회귀 익절" : "손절선 돌파";
        traces.Add(new("청산 포착", StrategyTraceKind.Condition, price, $"{reason} ({price:G})"));
        Logging?.Log($"[선물 평균회귀 숏청산] {Contract?.Symbol} · {count}계약 · {reason} · 가격={price:G}");
    }
}
else // FLAT
{
    Context.Remove(keyPrefix + "Entry");
    traces.Add(new("회귀 목표선(MA20)", StrategyTraceKind.Step, bbMid));

    if (longReversal)
    {
        action = "BUY";
        count = CalcEntryContracts();
        Context[keyPrefix + "Entry"] = price;
        Logging?.Log($"[선물 평균회귀 롱진입] {Contract?.Symbol} · {count}계약 · 가격={price:G} · 직전RSI={prevRsi:F1}");
    }
    else if (shortReversal)
    {
        action = "SELL";
        count = CalcEntryContracts();
        Context[keyPrefix + "Entry"] = price;
        Logging?.Log($"[선물 평균회귀 숏진입] {Contract?.Symbol} · {count}계약 · 가격={price:G} · 직전RSI={prevRsi:F1}");
    }
}

return new ScriptResult(true, action, count)
{
    FuturePriceLevels = new OFuturePriceLevels(bbLower, bbUpper, exitBoundary),
    Traces = traces
};
