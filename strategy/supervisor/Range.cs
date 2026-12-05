if (Bars.Length < 21 || PendingBuy > 0 || PendingSell > 0)
    return null;
var previous = Bars.Skip(Bars.Length - 21).Take(20).ToArray();
var lower = previous.Min(bar => bar.Low);
var upper = previous.Max(bar => bar.High);
var width = upper - lower;
var close = Bars[^1].Close;
if (width <= TickSize * 4)
    return null;
if (LongQuantity > 0 && SellableQuantity > 0 && (close < lower || close >= upper - width * 0.2m))
    return new SupervisorScriptOrder(SupervisorOrderSide.Sell, SellableQuantity, SellLimit);
if (CanEnterLong && LongQuantity == 0 && ShortQuantity == 0 && close >= lower && close <= lower + width * 0.2m)
    return new SupervisorScriptOrder(SupervisorOrderSide.Buy, 1, BuyLimit);
return null;
