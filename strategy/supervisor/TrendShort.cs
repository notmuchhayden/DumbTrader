if (Bars.Length < 20 || PendingBuy > 0 || PendingSell > 0)
    return null;
var close = Bars[^1].Close;
var fast = Bars.TakeLast(5).Average(bar => bar.Close);
var slow = Bars.TakeLast(20).Average(bar => bar.Close);
if (ShortQuantity > 0 && (close > slow || fast > slow))
    return ExitShort(tag: "trend-short-exit");
if (CanEnterShort && LongQuantity == 0 && ShortQuantity == 0 && close < fast && fast < slow)
    return EnterShort(stopLossPrice: slow, trailingStopPercent: 2.5m, allocationHint: 1.0m, tag: "trend-short-entry");
return null;
