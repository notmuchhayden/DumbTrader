if (Bars.Length < 20 || PendingBuy > 0 || PendingSell > 0)
    return null;
var latest = Bars[^1];
var prev = Bars[^2];
var close = latest.Close;
var fast = Bars.TakeLast(5).Average(bar => bar.Close);
var slow = Bars.TakeLast(20).Average(bar => bar.Close);
var swingHigh = Bars.Skip(Bars.Length - 6).Take(5).Max(bar => bar.High);

if (ShortQuantity > 0 && (close > slow * 1.008m || close > swingHigh))
    return ExitShort(tag: "pullback-short-exit");

if (CanEnterShort && LongQuantity == 0 && ShortQuantity == 0 &&
    fast <= slow && prev.High >= fast * 0.997m && prev.High <= slow * 1.01m && close < prev.Low && close < slow)
    return EnterShort(stopLossPrice: Math.Max(swingHigh, slow * 1.01m), trailingStopPercent: 2.0m, allocationHint: 0.95m, tag: "pullback-short-entry");

return null;
