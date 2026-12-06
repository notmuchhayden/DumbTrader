if (Bars.Length < 21 || PendingBuy > 0 || PendingSell > 0)
    return null;
var close = Bars[^1].Close;
var previous = Bars.Skip(Bars.Length - 21).Take(20).ToArray();
var lower = previous.Min(bar => bar.Low);
var resistance = previous.TakeLast(5).Max(bar => bar.High);
if (ShortQuantity > 0 && close > resistance)
    return ExitShort(tag: "breakout-short-stop");
if (CanEnterShort && LongQuantity == 0 && ShortQuantity == 0 && close < lower)
    return EnterShort(stopLossPrice: resistance, trailingStopPercent: 2.2m, allocationHint: 1.0m, tag: "breakout-short-entry");
return null;
