using DumbTrader.Models;

namespace DumbTrader.Services;

internal static class PaperExecution
{
    internal const string PolicyVersion = "paper-observed-trade/1";
    internal static double Equity(StrategyInstrument instrument, ResearchReplayPolicy policy, PaperPosition position, double price)
        => policy.Capital + position.RealizedNet + Profit(instrument, position.AveragePrice, price, position.Quantity);

    internal static (double Realized, double Unrealized, double Locked, double Reserved) Funds(
        StrategyRunDefinition definition, StrategyRunCheckpoint checkpoint)
    {
        var instrument = definition.Target.Instrument;
        var position = checkpoint.Position ?? new();
        var locked = Math.Abs(position.Quantity) * EntryPrincipal(instrument, position.AveragePrice);
        var reserved = 0d;
        if (checkpoint.Order is { ExitOnly: false } order)
        {
            var reservation = order.ReservationPrice ?? order.ReferencePrice;
            reserved = (EntryPrincipal(instrument, reservation) +
                StrategyLedger.CostPerUnit(instrument, definition.Policy.CostsAt(instrument, checkpoint.UpdatedAtUtc ?? order.SignalAtUtc),
                    reservation, order.Action == "BUY" ? 1 : -1)) * order.Remaining;
        }
        return (position.RealizedNet, Profit(instrument, position.AveragePrice, position.MarkPrice ?? position.AveragePrice,
            position.Quantity), locked, reserved);
    }

    private static double EntryPrincipal(StrategyInstrument instrument, double price) =>
        instrument.Market == "Stock" ? price : instrument.Margin;

    private static double Profit(StrategyInstrument instrument, double entry, double price, long quantity)
    {
        return StrategyLedger.PositionProfit(instrument, entry, price, quantity);
    }
}
