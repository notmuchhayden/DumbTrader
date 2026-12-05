namespace DumbTrader.Models;

public sealed record SupervisorBar(DateTimeOffset ClosedAt, decimal Open, decimal High, decimal Low, decimal Close, long Volume);

public sealed record SupervisorScriptInput(SupervisorBar[] Bars, decimal LastPrice, decimal TickSize,
    long LongQuantity, long ShortQuantity, long SellableQuantity, long PendingBuy, long PendingSell,
    decimal AveragePrice, bool CanEnterLong, bool CanEnterShort)
{
    public decimal BuyLimit => TickSize > 0 ? decimal.Floor(LastPrice / TickSize) * TickSize : 0;
    public decimal SellLimit => TickSize > 0 ? decimal.Ceiling(LastPrice / TickSize) * TickSize : 0;
}

public enum SupervisorOrderSide { Buy, Sell }

public sealed record SupervisorScriptOrder(SupervisorOrderSide Side, long Quantity, decimal LimitPrice);
