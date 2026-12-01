// Hang Seng Biotech Index(2026.11). 10-minute bar simulation, calibrated on 291 positive-volume training bars.
const int lookback = 20;
const int breakoutTicks = 1;
var hold = new ScriptResult(true, "HOLD", 0);

if (Contract.Symbol != "HBIX26" || CompletedBarIntervalMinutes != 10
    || RealData.TradeQuantity <= 0 || !double.IsFinite(RealData.Price) || RealData.Price <= 0)
    return hold;

if (!Context.TryGetValue("closes", out var stored) || stored is not Queue<double> closes)
{
    closes = new Queue<double>();
    Context["closes"] = closes;
}

var action = "HOLD";
var traces = new List<StrategyTraceValue>();
if (closes.Count == lookback)
{
    var upper = closes.Max();
    var lower = closes.Min();
    var midpoint = (upper + lower) / 2;
    var buffer = breakoutTicks * Contract.TickSize;
    traces.Add(new StrategyTraceValue("상단 돌파 기준", StrategyTraceKind.Step, upper + buffer));
    traces.Add(new StrategyTraceValue("하단 돌파 기준", StrategyTraceKind.Step, lower - buffer));
    traces.Add(new StrategyTraceValue("청산 중심선", StrategyTraceKind.Step, midpoint));

    if (PositionSide == "FLAT")
    {
        if (RealData.Price >= upper + buffer)
            action = "BUY";
        else if (RealData.Price <= lower - buffer)
            action = "SELL";
        if (action != "HOLD")
            traces.Add(new StrategyTraceValue("가격 돌파", StrategyTraceKind.Condition, RealData.Price,
                action == "BUY" ? "직전 20봉 상단 돌파" : "직전 20봉 하단 돌파"));
    }
    else if (PositionSide == "LONG" && RealData.Price < midpoint)
        action = "SELL";
    else if (PositionSide == "SHORT" && RealData.Price > midpoint)
        action = "BUY";

    closes.Dequeue();
}
closes.Enqueue(RealData.Price);

var result = action == "HOLD" ? hold : new ScriptResult(true, action, 1);
if (closes.Count < lookback)
    return result;

// These levels are for the next completed bar, after the current close enters the window.
var nextUpper = closes.Max();
var nextLower = closes.Min();
var nextBuffer = breakoutTicks * Contract.TickSize;
return result with
{
    Traces = traces,
    FuturePriceLevels = new OFuturePriceLevels(
        nextUpper + nextBuffer, nextLower - nextBuffer, (nextUpper + nextLower) / 2)
};
