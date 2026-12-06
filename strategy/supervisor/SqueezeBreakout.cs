if (Bars.Length < 21 || PendingBuy > 0 || PendingSell > 0)
    return null;
var latest = Bars[^1];
var close = latest.Close;
var window = Bars.Skip(Bars.Length - 21).Take(20).ToArray();
var mean = window.Average(bar => bar.Close);
var variance = window.Average(bar =>
{
    var diff = (double)(bar.Close - mean);
    return diff * diff;
});
var stdDev = (decimal)Math.Sqrt(variance);
var upperBand = mean + stdDev * 2.0m;
var bandWidthPct = mean > 0 ? (stdDev * 4.0m) / mean * 100m : 0m;
var recentLow = window.TakeLast(5).Min(bar => bar.Low);
var recentHigh = window.TakeLast(10).Max(bar => bar.High);
var avgVol = window.TakeLast(10).Average(bar => (decimal)bar.Volume);

if (LongQuantity > 0 && SellableQuantity > 0 && (close < mean || close < recentLow))
    return ExitLong(tag: "squeeze-breakout-exit");

if (CanEnterLong && LongQuantity == 0 && ShortQuantity == 0 &&
    stdDev > 0 && bandWidthPct <= 6.0m &&
    close > upperBand && close > recentHigh &&
    (avgVol <= 0 || latest.Volume >= avgVol * 1.3m))
    return EnterLong(stopLossPrice: Math.Max(mean, recentLow), trailingStopPercent: 2.2m, allocationHint: 1.0m, tag: "squeeze-breakout-entry");

return null;
