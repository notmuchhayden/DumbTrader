if (Bars.Length < 12 || PendingBuy > 0 || PendingSell > 0)
    return null;
var latest = Bars[^1];
var prev = Bars[^2];
var close = latest.Close;
var latestDate = latest.ClosedAt.ToOffset(TimeSpan.FromHours(9)).Date;
var sessionBars = Bars.Where(bar => bar.ClosedAt.ToOffset(TimeSpan.FromHours(9)).Date == latestDate).ToArray();
var vwapSource = sessionBars.Length >= 5 ? sessionBars : Bars.TakeLast(Math.Min(20, Bars.Length)).ToArray();

decimal pvSum = 0m;
decimal volSum = 0m;
foreach (var bar in vwapSource)
{
    var typical = (bar.High + bar.Low + bar.Close) / 3m;
    var vol = Math.Max(bar.Volume, 1L);
    pvSum += typical * vol;
    volSum += vol;
}
if (volSum <= 0)
    return null;

var vwap = pvSum / volSum;
var recentLow = Bars.Skip(Bars.Length - 5).Take(4).Min(bar => bar.Low);
var avgVol = Bars.Skip(Bars.Length - 11).Take(10).Average(bar => (decimal)bar.Volume);

if (LongQuantity > 0 && SellableQuantity > 0 && (close < vwap * 0.995m || close < recentLow))
    return ExitLong(tag: "vwap-reclaim-exit");

if (CanEnterLong && LongQuantity == 0 && ShortQuantity == 0 &&
    prev.Low <= vwap * 1.003m && close > vwap && close > latest.Open &&
    (avgVol <= 0 || latest.Volume >= avgVol))
    return EnterLong(stopLossPrice: Math.Min(vwap * 0.995m, recentLow), trailingStopPercent: 1.8m, allocationHint: 0.95m, tag: "vwap-reclaim-entry");

return null;
