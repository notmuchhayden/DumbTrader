if (Bars.Length < 20 || PendingBuy > 0 || PendingSell > 0)
    return null;
var close = Bars[^1].Close;
var fast = Bars.TakeLast(5).Average(bar => bar.Close);
var slow = Bars.TakeLast(20).Average(bar => bar.Close);
if (LongQuantity > 0 && SellableQuantity > 0 && (close < slow || fast < slow))
    return new SupervisorScriptOrder(SupervisorOrderSide.Sell, SellableQuantity, SellLimit);
if (CanEnterLong && LongQuantity == 0 && ShortQuantity == 0 && close > fast && fast > slow)
    return new SupervisorScriptOrder(SupervisorOrderSide.Buy, 1, BuyLimit);
return null;
