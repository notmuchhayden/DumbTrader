/* ============================================================================
 * 전략명   : 해외선물 20봉 돈치안 채널 양방향 돌파 + ATR 추적 손절 (CTA 터틀 계열)
 * 대상     : 해외선물 (strategy/ofuture/main01.cs) · 일봉/분봉 시뮬레이션 & 실시간 겸용
 * 개요     : 해외선물(지수·금속·에너지·통화)의 강한 추세성과 양방향 매매 특성을
 *            활용하는 대표 추세추종 전략이다. 직전 20봉 최고가 돌파 시 롱(BUY),
 *            직전 20봉 최저가 이탈 시 숏(SELL) 진입 후, 10봉 반대 경계 또는
 *            14봉 ATR 기반 2.5배 추적 손절 이탈 시 청산한다.
 * ----------------------------------------------------------------------------
 * [진입 조건 (FLAT)]
 *  - 롱 진입 (BUY) : 현재가 > 직전 20봉 최고가 (상단 채널 돌파)
 *  - 숏 진입 (SELL): 현재가 < 직전 20봉 최저가 (하단 채널 이탈)
 *
 * [청산 조건 (LONG / SHORT)]
 *  - 롱 청산 (SELL): 현재가 < 직전 10봉 최저가 또는
 *                    현재가 < 진입 후 최고가 - (2.5 * 14봉 ATR)
 *  - 숏 청산 (BUY) : 현재가 > 직전 10봉 최고가 또는
 *                    현재가 > 진입 후 최저가 + (2.5 * 14봉 ATR)
 *
 * [수량 결정 (포지션 사이징)]
 *  - 진입 수량: SeedMoney 및 개시증거금(Contract.OpeningMargin)이 유효하면
 *               가용 자본의 30% 한도 내 계약 수 산출 (최소 1계약, 상한은 시뮬레이션
 *               최대 계약 수 설정에 자동 제한됨; 실시간 SeedMoney=0은 1계약)
 *  - 청산 수량: 현재 보유 계약 수(PositionQuantity) 전량
 *
 * [사용 데이터]
 *  - DB (OFutureDailyBars / OFutureMinuteBars): 최초 1회 현재 봉 이전 과거 최대
 *       80봉만 로드하여 Context에 캐싱 (미래 데이터 참조 차단)
 *  - 실시간/봉 (RealData, Contract): Price, Open, High, Low, TradeTime, OpeningMargin
 *
 * [차트 시각화]
 *  - Line      : 중심선(20)
 *  - Step      : 상단 돌파선(20), 하단 돌파선(20), 보유 시 청산/손절선
 *  - Band      : 상방 채널 우위 (현재가 > 중심선 구간 음영 + 채널폭·ATR 툴팁)
 *  - Condition : 상단 돌파(롱), 하단 이탈(숏), 청산 조건 포착 시점 기호
 *  - Guide     : FuturePriceLevels (LongEntry, ShortEntry, ExitBoundary)
 *
 * [주요 파라미터]
 *  - entryPeriod = 20, exitPeriod = 10, atrPeriod = 14
 *  - trailingAtrMultiple = 2.5, marginAllocation = 0.30
 * ============================================================================ */

const int historyCapacity = 80;
const int entryPeriod = 20;
const int exitPeriod = 10;
const int atrPeriod = 14;
const double trailingAtrMultiple = 2.5;
const double marginAllocation = 0.30;
const string keyPrefix = "OFutMain01_";

var price = RealData.Price;
if (!double.IsFinite(price) || price <= 0)
{
    return new ScriptResult(true, "HOLD", 0);
}

// 1. 봉 주기 및 현재 봉 식별 키 (일봉/분봉/실시간 틱 호환)
var interval = CompletedBarIntervalMinutes ?? 0;
var barDate = string.IsNullOrWhiteSpace(RealData.OverseasDate)
    ? SimulationDate.ToString("yyyyMMdd")
    : RealData.OverseasDate;
var barTime = string.IsNullOrWhiteSpace(RealData.TradeTime) ? "000000" : RealData.TradeTime;
var barKey = interval == 0 ? barDate : $"{barDate}_{barTime}";

// 2. 최초 1회 DB에서 현재 시점 이전 과거 봉만 로드 (미래 참조 차단)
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

// 3. 현재 봉 반영 (같은 봉 버킷의 실시간 틱은 마지막 봉만 갱신)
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

// 4. 워밍업 가드 (현재 봉 제외 최소 20봉 필요)
if (bars.Count < entryPeriod + 1)
{
    return new ScriptResult(true, "HOLD", 0);
}

// 5. 돈치안 채널(20/10) 및 14봉 ATR 계산 (진입·청산 기준선은 현재 봉 제외 과거 봉만 사용)
var priorCount = bars.Count - 1;
double entryHigh = double.NegativeInfinity, entryLow = double.PositiveInfinity;
for (var i = priorCount - entryPeriod; i < priorCount; i++)
{
    if (bars[i].High > entryHigh) entryHigh = bars[i].High;
    if (bars[i].Low < entryLow) entryLow = bars[i].Low;
}

double longExitLow = double.PositiveInfinity, shortExitHigh = double.NegativeInfinity;
for (var i = priorCount - exitPeriod; i < priorCount; i++)
{
    if (bars[i].Low < longExitLow) longExitLow = bars[i].Low;
    if (bars[i].High > shortExitHigh) shortExitHigh = bars[i].High;
}

var midLine = (entryHigh + entryLow) * 0.5;
var channelWidthPct = entryLow > 0 ? (entryHigh - entryLow) / entryLow * 100.0 : 0.0;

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

var longBreak = price > entryHigh;
var shortBreak = price < entryLow;

// 6. 차트 시각화 구성
var traces = new List<StrategyTraceValue>
{
    new("상단 돌파선(20)", StrategyTraceKind.Step, entryHigh),
    new("하단 돌파선(20)", StrategyTraceKind.Step, entryLow),
    new("중심선(20)", StrategyTraceKind.Line, midLine, $"폭 {channelWidthPct:F2}% · ATR {atr:G4}"),
    new("상방 채널 우위", StrategyTraceKind.Band, price > midLine ? 1 : 0, $"포지션 {PositionSide} · ATR {atr:G4}"),
    new("상단 돌파(롱)", StrategyTraceKind.Condition, longBreak ? price : null, longBreak ? $"{price:G} > {entryHigh:G}" : null),
    new("하단 이탈(숏)", StrategyTraceKind.Condition, shortBreak ? price : null, shortBreak ? $"{price:G} < {entryLow:G}" : null)
};

// 계약 수 계산 헬퍼 (증거금 기준 보수적 사이징)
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
var exitBoundary = midLine;
var action = "HOLD";
var count = 0;

// 7. 포지션별 진입 / 청산 판단
if (PositionSide == "LONG")
{
    Context.Remove(keyPrefix + "Lowest");
    var highest = Context.TryGetValue(keyPrefix + "Highest", out var hObj) && hObj is double sh
        ? Math.Max(sh, price)
        : price;
    Context[keyPrefix + "Highest"] = highest;

    var atrStop = atr > 0 ? highest - (trailingAtrMultiple * atr) : longExitLow;
    exitBoundary = Math.Max(longExitLow, atrStop);
    traces.Add(new("롱 청산/손절선", StrategyTraceKind.Step, exitBoundary));

    if (price < exitBoundary)
    {
        action = "SELL";
        count = exitQty;
        traces.Add(new("청산 조건", StrategyTraceKind.Condition, price, $"롱 청산({price:G} < {exitBoundary:G})"));
        Logging?.Log($"[선물 돈치안 롱청산] {Contract?.Symbol} · {count}계약 · 가격={price:G} · 기준={exitBoundary:G}");
    }
}
else if (PositionSide == "SHORT")
{
    Context.Remove(keyPrefix + "Highest");
    var lowest = Context.TryGetValue(keyPrefix + "Lowest", out var lObj) && lObj is double sl
        ? Math.Min(sl, price)
        : price;
    Context[keyPrefix + "Lowest"] = lowest;

    var atrStop = atr > 0 ? lowest + (trailingAtrMultiple * atr) : shortExitHigh;
    exitBoundary = Math.Min(shortExitHigh, atrStop);
    traces.Add(new("숏 청산/손절선", StrategyTraceKind.Step, exitBoundary));

    if (price > exitBoundary)
    {
        action = "BUY";
        count = exitQty;
        traces.Add(new("청산 조건", StrategyTraceKind.Condition, price, $"숏 청산({price:G} > {exitBoundary:G})"));
        Logging?.Log($"[선물 돈치안 숏청산] {Contract?.Symbol} · {count}계약 · 가격={price:G} · 기준={exitBoundary:G}");
    }
}
else // FLAT
{
    Context.Remove(keyPrefix + "Highest");
    Context.Remove(keyPrefix + "Lowest");

    if (longBreak)
    {
        action = "BUY";
        count = CalcEntryContracts();
        Context[keyPrefix + "Highest"] = price;
        Logging?.Log($"[선물 돈치안 롱진입] {Contract?.Symbol} · {count}계약 · 가격={price:G} · 20봉고가={entryHigh:G}");
    }
    else if (shortBreak)
    {
        action = "SELL";
        count = CalcEntryContracts();
        Context[keyPrefix + "Lowest"] = price;
        Logging?.Log($"[선물 돈치안 숏진입] {Contract?.Symbol} · {count}계약 · 가격={price:G} · 20봉저가={entryLow:G}");
    }
}

return new ScriptResult(true, action, count)
{
    FuturePriceLevels = new OFuturePriceLevels(entryHigh, entryLow, exitBoundary),
    Traces = traces
};
