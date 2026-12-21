namespace DumbTrader.Models;

public sealed record SupervisorBar(DateTimeOffset ClosedAt, decimal Open, decimal High, decimal Low, decimal Close, long Volume);

public sealed record SupervisorScriptInput(SupervisorBar[] Bars, decimal LastPrice, decimal TickSize,
    long LongQuantity, long ShortQuantity, long SellableQuantity, long PendingBuy, long PendingSell,
    decimal AveragePrice, bool CanEnterLong, bool CanEnterShort)
{
    public string Market { get; init; } = string.Empty;
    public string Symbol { get; init; } = string.Empty;
    public decimal BestBid { get; init; }
    public decimal BestAsk { get; init; }

    public decimal? SpreadPercent => BestBid > 0 && BestAsk >= BestBid
        ? (BestAsk - BestBid) / BestBid * 100m
        : null;
    public bool IsStock => string.Equals(Market, "Stock", StringComparison.OrdinalIgnoreCase);
    public bool IsOFuture => string.Equals(Market, "OFuture", StringComparison.OrdinalIgnoreCase);

    public decimal BuyLimit => TickSize > 0 ? decimal.Floor(LastPrice / TickSize) * TickSize : 0;
    public decimal SellLimit => TickSize > 0 ? decimal.Ceiling(LastPrice / TickSize) * TickSize : 0;

    [System.Text.Json.Serialization.JsonIgnore]
    public string? EntryWaitReason { get; private set; }

    // Preserve short-circuit evaluation. Only the first failed entry gate is relevant.
    public bool EntryCheck(bool passed, [System.Runtime.CompilerServices.CallerArgumentExpression("passed")] string? condition = null)
    {
        if (!passed && LongQuantity == 0 && ShortQuantity == 0)
            EntryWaitReason ??= $"진입 조건 미충족 · {condition}";
        return passed;
    }

    public SupervisorScriptOrder? WaitForEntry(string reason)
    {
        if (LongQuantity == 0 && ShortQuantity == 0) EntryWaitReason ??= reason;
        return null;
    }

    public List<StrategyTraceValue> RecordedTraces { get; } = new();

    public void Trace(string series, StrategyTraceKind kind, decimal? value, string? detail = null) =>
        Trace(series, kind, value.HasValue ? (double)value.Value : (double?)null, detail);

    public void Trace(string series, StrategyTraceKind kind, double? value, string? detail = null)
    {
        if (string.IsNullOrWhiteSpace(series)) return;
        if (value is double d && !double.IsFinite(d)) return;
        RecordedTraces.Add(new StrategyTraceValue(series, kind, value, detail));
    }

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
