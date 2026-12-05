if (Bars.Length < 20 || PendingBuy > 0 || PendingSell > 0)
    return null;
var close = Bars[^1].Close;
var fast = Bars.TakeLast(5).Average(bar => bar.Close);
var slow = Bars.TakeLast(20).Average(bar => bar.Close);
if (ShortQuantity > 0 && (close > slow || fast > slow))
    return new SupervisorScriptOrder(SupervisorOrderSide.Buy, ShortQuantity, BuyLimit);
if (CanEnterShort && LongQuantity == 0 && ShortQuantity == 0 && close < fast && fast < slow)
    return new SupervisorScriptOrder(SupervisorOrderSide.Sell, 1, SellLimit);
return null;
