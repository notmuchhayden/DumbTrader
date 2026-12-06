if (Bars.Length < 21 || PendingBuy > 0 || PendingSell > 0)
    return null;
var previous = Bars.Skip(Bars.Length - 21).Take(20).ToArray();
var lower = previous.Min(bar => bar.Low);
var upper = previous.Max(bar => bar.High);
var width = upper - lower;
var close = Bars[^1].Close;
if (width <= TickSize * 4)
    return null;

if (ShortQuantity > 0 && (close > upper || close <= lower + width * 0.2m))
    return ExitShort(tag: "range-short-exit");

if (CanEnterShort && LongQuantity == 0 && ShortQuantity == 0 && close <= upper && close >= upper - width * 0.2m)
    return EnterShort(stopLossPrice: upper + width * 0.15m, trailingStopPercent: 1.8m, allocationHint: 0.85m, tag: "range-short-sell");

return null;
