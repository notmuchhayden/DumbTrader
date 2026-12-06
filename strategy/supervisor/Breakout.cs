if (Bars.Length < 21 || PendingBuy > 0 || PendingSell > 0)
    return null;
var close = Bars[^1].Close;
var previous = Bars.Skip(Bars.Length - 21).Take(20).ToArray();
var upper = previous.Max(bar => bar.High);
var support = previous.TakeLast(5).Min(bar => bar.Low);
if (LongQuantity > 0 && SellableQuantity > 0 && close < support)
    return ExitLong(tag: "breakout-stop");
if (CanEnterLong && LongQuantity == 0 && ShortQuantity == 0 && close > upper)
    return EnterLong(stopLossPrice: support, trailingStopPercent: 2.2m, allocationHint: 1.1m, tag: "breakout-entry");
return null;
