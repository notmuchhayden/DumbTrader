namespace DumbTrader.Models;

public sealed record SupervisorBar(DateTimeOffset ClosedAt, decimal Open, decimal High, decimal Low, decimal Close, long Volume);

public sealed record SupervisorScriptInput(SupervisorBar[] Bars, decimal LastPrice, decimal TickSize,
    long LongQuantity, long ShortQuantity, long SellableQuantity, long PendingBuy, long PendingSell,
    decimal AveragePrice, bool CanEnterLong, bool CanEnterShort)
{
    public decimal BuyLimit => TickSize > 0 ? decimal.Floor(LastPrice / TickSize) * TickSize : 0;
    public decimal SellLimit => TickSize > 0 ? decimal.Ceiling(LastPrice / TickSize) * TickSize : 0;

    public SupervisorScriptOrder EnterLong(decimal? stopLossPrice = null, decimal? trailingStopPercent = null,
        decimal allocationHint = 1.0m, string? tag = null) =>
        new(SupervisorOrderSide.Buy, 1, BuyLimit)
        {
            AutoSize = true,
            StopLossPrice = stopLossPrice,
            TrailingStopPercent = trailingStopPercent,
            AllocationHint = allocationHint,
            Tag = tag
        };

    public SupervisorScriptOrder EnterShort(decimal? stopLossPrice = null, decimal? trailingStopPercent = null,
        decimal allocationHint = 1.0m, string? tag = null) =>
        new(SupervisorOrderSide.Sell, 1, SellLimit)
        {
            AutoSize = true,
            StopLossPrice = stopLossPrice,
            TrailingStopPercent = trailingStopPercent,
            AllocationHint = allocationHint,
            Tag = tag
        };

    public SupervisorScriptOrder ExitLong(long? quantity = null, string? tag = null) =>
        new(SupervisorOrderSide.Sell, quantity ?? SellableQuantity, SellLimit) { Tag = tag };

    public SupervisorScriptOrder ExitShort(long? quantity = null, string? tag = null) =>
        new(SupervisorOrderSide.Buy, quantity ?? ShortQuantity, BuyLimit) { Tag = tag };
}

public enum SupervisorOrderSide { Buy, Sell }

public sealed record SupervisorScriptOrder(SupervisorOrderSide Side, long Quantity, decimal LimitPrice)
{
    public bool AutoSize { get; init; }
    public decimal? StopLossPrice { get; init; }
    public decimal? TrailingStopPercent { get; init; }
    public decimal? AllocationHint { get; init; }
    public string? Tag { get; init; }
}
