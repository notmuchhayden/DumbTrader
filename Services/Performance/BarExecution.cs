using DumbTrader.Models;
using DumbTrader.StrategyWorker;

namespace DumbTrader.Services;

internal static class BarExecution
{
    internal const string Version = "next-tradable-open/3";

    internal static ExecutionBar From(WorkerBar b) =>
        new(b.OpensAtUtc, b.ClosesAtUtc, b.Open, b.High, b.Low, b.Close, b.Volume);

    internal static bool Tradable(StrategyInstrument instrument, double open, double low, long volume) =>
        volume > 0 && double.IsFinite(open) && (instrument.Market != "Stock" || open > 0 && low > 0);

    internal static ExecutionOrder Signal(ExecutionBar b, StrategyInstrument instrument, string action, long quantity)
    {
        var digest = Hash(new { instrument.Market, instrument.Symbol, at = b.OpenAt.UtcTicks, action, quantity });
        return new(new Guid(Convert.FromHexString(digest[..32])), b.OpenAt, b.CloseAt, b.CloseAt, action, b.Close, quantity);
    }

    internal static double? DepthPrice(PerformanceBook book, bool buy, long quantity)
    {
        if (quantity <= 0) return null;
        var prices = buy ? book.Asks : book.Bids;
        var sizes = buy ? book.AskSizes : book.BidSizes;
        long need = quantity;
        double total = 0;
        for (int i = 0; i < Math.Min(prices.Length, sizes.Length) && need > 0; i++)
        {
            if (!double.IsFinite(prices[i]) || sizes[i] <= 0) continue;
            var take = Math.Min(need, sizes[i]);
            total += take * prices[i];
            need -= take;
        }
        return need == 0 ? total / quantity : null;
    }

    internal static ExecutionOrder Fill(StrategyLedger ledger, StrategyInstrument instrument, StrategyCosts costs,
        ExecutionOrder order, ExecutionBar b, FeeTerm[]? terms = null, int datedCostMultiplier = 1,
        ManualRiskPolicy? manual = null, double capital = 0)
    {
        var before = ledger.Save();
        var term = terms is { Length: > 0 } ? FeeTerm.At(terms, instrument, b.OpenAt) : null;
        if (term is not null) costs = Scale(term.Fees, datedCostMultiplier);
        var direction = order.Action == "BUY" ? StrategyAction.Buy : StrategyAction.Sell;
        var quantity = (int)Math.Clamp(order.Requested, 0, int.MaxValue);
        if (manual is not null && before.Position == 0)
            quantity = manual.Limit(instrument, costs, capital, b.Open, direction == StrategyAction.Buy ? 1 : -1, quantity);
        ledger.Fill(new(direction, quantity, "", 0), b.Open, costs);
        var after = ledger.Save();
        var filled = Math.Abs(after.Position - before.Position);
        var state = filled > 0 ? "filled" : order.Requested <= 0 ? "invalid_quantity"
            : before.Position != 0 ? "same_side" : instrument.Market == "Stock" && direction == StrategyAction.Sell
                ? "stock_short" : "insufficient_funds";
        return WithCosts(order with
        {
            Eligible = b.OpenAt, FillAt = filled > 0 ? b.OpenAt : null, Expected = b.Open, Volume = b.Volume,
            Before = before.Position, After = after.Position, Approved = filled, Filled = filled, State = state, AppliedTerm = term,
            ClosedProfit = after.Trades > before.Trades ? after.TradePnl - before.TradePnl : null
        }, instrument, costs, b.Open, after.Costs - before.Costs);
    }

    internal static ExecutionOrder WithCosts(ExecutionOrder order, StrategyInstrument instrument, StrategyCosts costs,
        double price, double? total) => order with
    {
        Commission = order.Filled * (costs.Commission + Math.Abs(price) * costs.CommissionRate),
        Tax = order.Action == "SELL" ? order.Filled * Math.Abs(price) * costs.SellTaxRate : 0,
        Slippage = order.Filled * costs.SlippageTicks * instrument.TickValue, Costs = total
    };

    internal static string Hash<T>(T value) => RoslynScriptRunner.ComputeHash(ResearchJson.Write(value));

    internal static StrategyCosts Scale(StrategyCosts costs, int multiplier) => multiplier == 1 ? costs :
        new(costs.Commission * multiplier, costs.SlippageTicks * multiplier,
            costs.CommissionRate * multiplier, costs.SellTaxRate * multiplier);
}
