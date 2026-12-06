if (Bars.Length < 5 || PendingBuy > 0 || PendingSell > 0)
    return null;
var close = Bars[^1].Close;
var average = Bars.TakeLast(5).Average(bar => bar.Close);
if (LongQuantity > 0 && SellableQuantity > 0 && (close < average || (AveragePrice > 0 && close < AveragePrice)))
    return ExitLong(tag: "defensive-close-long");
if (ShortQuantity > 0 && (close > average || (AveragePrice > 0 && close > AveragePrice)))
    return ExitShort(tag: "defensive-close-short");
return null;
