using DumbTrader.Models;

namespace DumbTrader.Services;

internal static class SupervisorOrderRules
{
    internal static decimal StockTick(decimal price, bool fund) => price switch
    {
        < 2_000 => 1, _ when fund => 5, < 5_000 => 5, < 20_000 => 10, < 50_000 => 50,
        < 200_000 => 100, < 500_000 => 500, _ => 1_000
    };

    internal static bool FutureBookAllowsEntry(SupervisorQuote quote, DateTimeOffset now) =>
        quote.Instrument.Market != "OFuture" || quote.BookObservedAt is { } at && at <= now &&
        now - at <= TimeSpan.FromSeconds(5) && quote.BestBid > 0 && quote.BestAsk >= quote.BestBid &&
        quote.TickSize > 0 && quote.BestAsk - quote.BestBid <= 2 * quote.TickSize;

    internal static string? Reject(SupervisorAccountState account, SupervisorQuote quote, SupervisorScriptInput input,
        SupervisorScriptOrder order, DateTimeOffset now)
    {
        var tick = quote.Instrument.Market == "Stock" ? StockTick(order.LimitPrice, quote.IsFund) : quote.TickSize;
        if (!quote.Tradable || now - quote.ObservedAt > TimeSpan.FromMinutes(2) || quote.ObservedAt > now.AddSeconds(2))
            return "거래 시간 또는 최신 시세를 확인할 수 없습니다.";
        if (order.Quantity <= 0 || order.LimitPrice <= 0 || tick <= 0 || order.LimitPrice % tick != 0 ||
            quote.Floor > 0 && order.LimitPrice < quote.Floor || quote.Ceiling > 0 && order.LimitPrice > quote.Ceiling)
            return "주문 수량·가격·호가 단위가 유효하지 않습니다.";
        if (input.PendingBuy > 0 || input.PendingSell > 0)
            return "미체결 주문이 있습니다.";
        if (input.LongQuantity > 0 && input.ShortQuantity > 0)
            return "동일 계약의 매수·매도 보유분이 함께 있어 자동 주문을 보류합니다.";
        if (!IsEntry(input, order))
        {
            var closable = order.Side == SupervisorOrderSide.Buy ? input.ShortQuantity : input.SellableQuantity;
            return order.Quantity <= closable ? null : "현재 보유분을 초과하는 주문입니다.";
        }
        if (order.Side == SupervisorOrderSide.Buy ? !input.CanEnterLong : !input.CanEnterShort)
            return "현재 운용안에서 신규 진입을 허용하지 않습니다.";
        if (!FutureBookAllowsEntry(quote, now))
            return "최근 5초 양방향 호가 대기 또는 스프레드 2틱 초과";
        var required = quote.Instrument.Market == "Stock" ? order.LimitPrice : quote.EntryMargin;
        return required > 0 && account.Funds.GetValueOrDefault(quote.Currency) / order.Quantity >= required
            ? null : "가용 현금 또는 증거금이 부족합니다.";
    }

    internal static bool IsEntry(SupervisorScriptInput input, SupervisorScriptOrder order) =>
        order.Side == SupervisorOrderSide.Buy ? input.ShortQuantity == 0 : input.LongQuantity == 0;

    // SC1/TC3 can arrive before a broker balance query reflects the fill.
    internal static bool AwaitingScalpBalance(SupervisorSubmission order, SupervisorPosition position)
    {
        if (order.ScalpTradeId == null || order.QuantityBeforeScalpOrder is not { } before ||
            order.KnownFilled <= order.BalanceConfirmedFills) return false;
        var buy = order.Order.Side == SupervisorOrderSide.Buy;
        var quantity = buy == order.Opening ? position.LongQuantity : position.ShortQuantity;
        // Protect any visible position immediately, even on a partial entry.
        return order.Opening ? quantity == 0 : quantity > Math.Max(0, before - order.KnownFilled);
    }

    internal static bool InFlight(SupervisorSubmission? order) => order?.State is "pending" or "accepted" or "unknown";

    internal static SupervisorBrokerOrder? Match(SupervisorSubmission local, IEnumerable<SupervisorBrokerOrder> orders,
        string symbol)
    {
        var candidates = orders.Where(row => row.Symbol == symbol && row.Side == local.Order.Side &&
            (row.Quantity == local.Order.Quantity ||
                !local.Opening && local.BrokerNumber != null && local.PriorNumbers.Length > 0 &&
                row.Quantity > 0 && row.Quantity < local.Order.Quantity) &&
            row.Price == local.Order.LimitPrice);
        if (local.BrokerNumber is { } number)
            return candidates.FirstOrDefault(row => row.Number.TrimStart('0') == number.TrimStart('0'));
        var matching = candidates.Where(row => row.SubmittedAt is { } at &&
            at >= local.At.AddSeconds(-2) && at <= local.At.AddSeconds(30)).Take(2).ToArray();
        return matching.Length == 1 ? matching[0] : null;
    }
}
