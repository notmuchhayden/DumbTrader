if (Bars.Length < 20 || PendingBuy > 0 || PendingSell > 0)
    return null;
var latest = Bars[^1];
var prev = Bars[^2];
var close = latest.Close;
var fast = Bars.TakeLast(5).Average(bar => bar.Close);
var slow = Bars.TakeLast(20).Average(bar => bar.Close);
var swingLow = Bars.TakeLast(5).Min(bar => bar.Low);
if (LongQuantity > 0 && SellableQuantity > 0 && (close < slow * 0.992m || close < swingLow))
    return ExitLong(tag: "pullback-exit");
if (CanEnterLong && LongQuantity == 0 && ShortQuantity == 0 &&
    fast >= slow && prev.Low <= fast * 1.003m && prev.Low >= slow * 0.99m && close > prev.High && close > slow)
    return EnterLong(stopLossPrice: Math.Min(swingLow, slow * 0.99m), trailingStopPercent: 2.0m, allocationHint: 0.95m, tag: "pullback-entry");
return null;
