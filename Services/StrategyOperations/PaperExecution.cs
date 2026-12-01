using DumbTrader.Models;

namespace DumbTrader.Services;

internal static class PaperExecution
{
    internal const string PolicyVersion = "paper-observed-trade/1";
    internal static PaperPosition Mark(StrategyInstrument instrument, ResearchReplayPolicy policy, PaperPosition position,
        double price, DateTimeOffset at, DateTimeOffset quoteAt)
    {
        var equity = Equity(instrument, policy, position, price);
        var peak = Math.Max(Math.Max(position.PeakEquity, policy.Capital), equity);
        var day = DailyResearchMemory.KoreaDay(at);
        var dayStart = position.RiskDay is null ? policy.Capital
            : position.RiskDay == day ? position.DayStartEquity
            : Equity(instrument, policy, position, position.MarkPrice ?? price);
        return position with
        {
            PeakEquity = peak, Drawdown = Math.Max(position.Drawdown, (peak - equity) / peak),
            DayStartEquity = dayStart, RiskDay = day, MarkPrice = price, MarkAtUtc = quoteAt
        };
    }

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

    internal static (PaperPosition Position, long Quantity, double Cost, double Realized) Fill(StrategyRunDefinition definition,
        PaperPosition position, PaperOrder order, OperationTrade trade)
    {
        var instrument = definition.Target.Instrument;
        var policy = definition.Policy;
        var market = instrument.Market;
        var side = order.Action == "BUY" ? 1 : -1;
        var quantity = Math.Min(Math.Max(trade.Size, 0), order.Remaining);
        if (quantity <= 0 || !double.IsFinite(trade.Price) || (market == "Stock" && trade.Price <= 0))
            return (position, 0, 0, 0);
        var unit = StrategyLedger.CostPerUnit(instrument, policy.CostsAt(instrument, trade.TradeAtUtc), trade.Price, side);
        if (order.ExitOnly)
        {
            if (position.Quantity == 0 || Math.Sign(position.Quantity) == side) return (position, 0, 0, 0);
            quantity = Math.Min(quantity, Math.Abs(position.Quantity));
            var cost = unit * quantity;
            var gross = Profit(instrument, position.AveragePrice, trade.Price, -side * quantity);
            var remaining = position.Quantity + side * quantity;
            var releasedEntryCost = position.OpenCost * quantity / Math.Abs(position.Quantity);
            return (position with
            {
                Quantity = remaining, AveragePrice = remaining == 0 ? 0 : position.AveragePrice,
                OpenCost = remaining == 0 ? 0 : position.OpenCost - releasedEntryCost,
                RealizedNet = position.RealizedNet + gross - cost, PaidCosts = position.PaidCosts + cost,
                ClosedLots = position.ClosedLots + quantity
            }, quantity, cost, gross - cost);
        }

        if ((market == "Stock" && side < 0) || (position.Quantity != 0 && Math.Sign(position.Quantity) != side))
            return (position, 0, 0, 0);
        var perLot = EntryPrincipal(instrument, trade.Price);
        var oldLots = Math.Abs(position.Quantity);
        var locked = oldLots * EntryPrincipal(instrument, position.AveragePrice);
        var free = Math.Max(0, policy.Capital + position.RealizedNet - locked);
        var affordable = Math.Clamp(Math.Floor(free / (perLot + unit)), 0, Math.Max(0, policy.MaxQuantity - oldLots));
        quantity = Math.Min(quantity, (long)affordable);
        if (quantity == 0) return (position, 0, 0, 0);
        var entryCost = unit * quantity;
        return (position with
        {
            Quantity = position.Quantity + side * quantity,
            AveragePrice = (position.AveragePrice * oldLots + trade.Price * quantity) / (oldLots + quantity),
            OpenCost = position.OpenCost + entryCost, RealizedNet = position.RealizedNet - entryCost,
            PaidCosts = position.PaidCosts + entryCost
        }, quantity, entryCost, -entryCost);
    }

    private static double Profit(StrategyInstrument instrument, double entry, double price, long quantity)
    {
        return StrategyLedger.PositionProfit(instrument, entry, price, quantity);
    }

    internal static DateTimeOffset Deadline(RunTarget target, DateTimeOffset close) =>
        target.Interval == "1d" ? close.AddDays(7) : close.AddMinutes(target.Interval == "10m" ? 10 : 1);

    internal static bool IsRegularStockTrade(OperationTrade trade, DateTimeOffset signalBarClose)
    {
        var korea = TimeZoneInfo.ConvertTime(trade.TradeAtUtc, MarketTime.Seoul);
        var signal = TimeZoneInfo.ConvertTime(signalBarClose, MarketTime.Seoul);
        return korea.Date > signal.Date && korea.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)
            && korea.TimeOfDay >= TimeSpan.FromHours(9) && korea.TimeOfDay <= TimeSpan.FromHours(15.5);
    }

    internal static bool MatchesExchangeClock(RunTarget target, OperationTrade trade)
    {
        if (trade.Market == "Stock") return true;
        var parts = target.InstrumentId.Split('/');
        return parts.Length == 3 && MarketTime.FutureZone(parts[1]) is { } zone &&
            MarketTime.TryTime(trade.ExchangeDate ?? "", trade.ExchangeTime ?? "", out var local) &&
            MarketTime.TryUtc(local, zone, out var exchange) && (exchange - trade.TradeAtUtc).Duration() <= TimeSpan.FromSeconds(1);
    }
}
