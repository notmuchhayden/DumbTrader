// 20일 이동평균 기반 단순 돌파/이탈 전략
const int movingAverageDays = 20;

// 최근 종가 큐를 컨텍스트에 유지
if (!Context.TryGetValue("ClosePrices", out var closePricesValue) ||
    closePricesValue is not Queue<long> closePrices)
{
    closePrices = new Queue<long>();
    Context["ClosePrices"] = closePrices;
}

var previousCount = closePrices.Count;
var previousAverage = previousCount == 0 ? 0 : closePrices.Average();
var previousClose = previousCount == 0 ? RealData.price : closePrices.Last();

// 최신 종가를 추가하고 20개만 유지
closePrices.Enqueue(RealData.price);
while (closePrices.Count > movingAverageDays)
{
    closePrices.Dequeue();
}

// 데이터가 충분하지 않으면 관망
if (closePrices.Count < movingAverageDays)
{
    return new ScriptResult(true, "HOLD", 0);
}

var currentAverage = closePrices.Average();
var levels = new[] { new StockStrategyPriceLevel("MA crossover", currentAverage) };
var hasPosition = Context.TryGetValue("HasPosition", out var positionValue) &&
    positionValue is bool position &&
    position;

// 가격이 이동평균선을 상향 돌파했는지 확인
var movedAboveAverage = RealData.price > currentAverage &&
    (previousCount < movingAverageDays || previousClose <= previousAverage);
// 가격이 이동평균선을 하향 돌파했는지 확인
var movedBelowAverage = RealData.price < currentAverage &&
    previousClose >= previousAverage;

// 미보유 상태에서 상향 돌파 시 매수
var action = !hasPosition && movedAboveAverage ? "BUY" : hasPosition && movedBelowAverage ? "SELL" : "HOLD";
return new ScriptResult(true, action, action == "HOLD" ? 0 : 1)
{
    StockPriceLevels = levels,
    Traces = new StrategyTraceValue[] {
        new("이동평균(20)", StrategyTraceKind.Line, currentAverage),
        new("상향 돌파", StrategyTraceKind.Condition, movedAboveAverage ? RealData.price : null),
        new("하향 이탈", StrategyTraceKind.Condition, movedBelowAverage ? RealData.price : null)
    }
};
