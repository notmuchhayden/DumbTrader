if (Bars.Length < 10 || PendingBuy > 0 || PendingSell > 0)
    return null;
var close = Bars[^1].Close;
var recentWindow = Bars.Skip(Bars.Length - 9).Take(8).ToArray();
var rangeHigh = recentWindow.Max(bar => bar.High);
var recentLow = recentWindow.TakeLast(4).Min(bar => bar.Low);
var avgVol = recentWindow.Average(bar => (decimal)bar.Volume);
if (LongQuantity > 0 && SellableQuantity > 0 && close < recentLow)
    return ExitLong(tag: "opening-breakout-stop");
if (CanEnterLong && LongQuantity == 0 && ShortQuantity == 0 && close > rangeHigh &&
    (avgVol <= 0 || Bars[^1].Volume >= avgVol * 1.1m))
    return EnterLong(stopLossPrice: recentLow, trailingStopPercent: 1.8m, allocationHint: 1.0m, tag: "opening-breakout-entry");
return null;
