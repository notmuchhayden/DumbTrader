if (Bars.Length < 21 || PendingBuy > 0 || PendingSell > 0)
    return null;
var latest = Bars[^1];
var prev = Bars[^2];
var close = latest.Close;
var window = Bars.Skip(Bars.Length - 21).Take(20).ToArray();
var mean = window.Average(bar => bar.Close);
var variance = window.Average(bar =>
{
    var diff = (double)(bar.Close - mean);
    return diff * diff;
});
var stdDev = (decimal)Math.Sqrt(variance);
var lowerBand = mean - stdDev * 2.0m;

decimal gains = 0m;
decimal losses = 0m;
var rsiStart = Bars.Length - 15;
for (var i = rsiStart; i < Bars.Length - 1; i++)
{
    var diff = Bars[i].Close - Bars[i - 1].Close;
    if (diff > 0) gains += diff;
    else losses -= diff;
}
var prevRsi = losses == 0m ? 100m : 100m - (100m / (1m + gains / losses));
var swingLow = Bars.Skip(Bars.Length - 4).Take(3).Min(bar => bar.Low);

if (LongQuantity > 0 && SellableQuantity > 0 && (close >= mean || close < swingLow))
    return ExitLong(tag: "mean-reversion-exit");

if (CanEnterLong && LongQuantity == 0 && ShortQuantity == 0 &&
    stdDev > 0 &&
    (prevRsi <= 32m || prev.Low <= lowerBand) &&
    close > latest.Open && close > prev.Close && close < mean)
    return EnterLong(stopLossPrice: swingLow - TickSize, trailingStopPercent: 1.5m, allocationHint: 0.8m, tag: "mean-reversion-entry");

return null;
