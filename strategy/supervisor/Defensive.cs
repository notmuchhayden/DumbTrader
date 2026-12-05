if (Bars.Length < 5 || PendingBuy > 0 || PendingSell > 0)
    return null;
var close = Bars[^1].Close;
var average = Bars.TakeLast(5).Average(bar => bar.Close);
if (LongQuantity > 0 && SellableQuantity > 0 && (close < average || (AveragePrice > 0 && close < AveragePrice)))
    return new SupervisorScriptOrder(SupervisorOrderSide.Sell, SellableQuantity, SellLimit);
if (ShortQuantity > 0 && (close > average || (AveragePrice > 0 && close > AveragePrice)))
    return new SupervisorScriptOrder(SupervisorOrderSide.Buy, ShortQuantity, BuyLimit);
return null;
