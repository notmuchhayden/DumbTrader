if (Bars.Length < 5 || PendingBuy > 0 || PendingSell > 0)
    return null;
var close = Bars[^1].Close;
var lookback = Bars.TakeLast(Math.Min(10, Bars.Length)).ToArray();
var prevBars = Bars.Skip(Math.Max(0, Bars.Length - 4)).Take(Math.Min(3, Bars.Length - 1)).ToArray();

if (LongQuantity > 0 && SellableQuantity > 0)
{
    var peak = lookback.Max(bar => bar.High);
    var trailStop = peak * 0.988m;
    var recentLow = prevBars.Length > 0 ? prevBars.Min(bar => bar.Low) : 0m;
    if (close < trailStop || (recentLow > 0 && close < recentLow) || (AveragePrice > 0 && close < AveragePrice))
        return ExitLong(tag: "profit-lock-long");
}

if (ShortQuantity > 0)
{
    var trough = lookback.Min(bar => bar.Low);
    var trailStop = trough * 1.012m;
    var recentHigh = prevBars.Length > 0 ? prevBars.Max(bar => bar.High) : decimal.MaxValue;
    if (close > trailStop || (recentHigh < decimal.MaxValue && close > recentHigh) || (AveragePrice > 0 && close > AveragePrice))
        return ExitShort(tag: "profit-lock-short");
}

return null;
