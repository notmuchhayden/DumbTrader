if (Bars.Length < 20 || PendingBuy > 0 || PendingSell > 0)
    return null;
var close = Bars[^1].Close;
var fast = Bars.TakeLast(5).Average(bar => bar.Close);
var slow = Bars.TakeLast(20).Average(bar => bar.Close);
if (LongQuantity > 0 && SellableQuantity > 0 && (close < slow || fast < slow))
    return ExitLong(tag: "trend-exit");
if (CanEnterLong && LongQuantity == 0 && ShortQuantity == 0 && close > fast && fast > slow)
    return EnterLong(stopLossPrice: slow, trailingStopPercent: 2.5m, allocationHint: 1.0m, tag: "trend-entry");
return null;
