using System.Globalization;
using System.Text.Json;
using DumbTrader.Mcp;

namespace DumbTrader.Services;

internal sealed class ExecutionReadService(ResearchStore store)
{
    internal object Read(ExecutionGrant grant, MarketTool tool, JsonElement input)
    {
        var args = new MarketReadArguments(tool, input);
        args.Validate();
        if (!Guid.TryParse(args.Required("intentId"), out var id) || id == Guid.Empty)
            throw MarketReadArguments.Invalid("Expected an intent ID.");
        var order = store.ReviewedOrder(id);
        if (args.Required("accountAlias") != grant.Alias || order is null || order.Proposal.AccountKey != grant.AccountKey)
            throw new MarketReadException("NOT_FOUND", "이 계좌에 등록된 주문 의도가 없습니다.");
        var masked = order.BrokerNumber?.ToString("D10", CultureInfo.InvariantCulture);
        return new
        {
            schemaVersion = 1, venue = "xing_demo", intentId = id, accountAlias = grant.Alias, order.State, order.Proposal.Target.InstrumentId,
            order.Proposal.Target.Instrument.Currency, order.Proposal.Side, order.Proposal.Quantity, order.Filled, order.Remaining,
            order.AveragePrice, order.ChangedAtUtc, order.ApprovedAtUtc, order.Proposal.ExpiresAtUtc,
            brokerReference = masked is null ? null : "••••" + masked[^4..],
            reconciliationRequired = order.State is "unknown" or "submitting" or "cancel_requested" or "amend_requested"
        };
    }
}
