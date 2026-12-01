using Microsoft.Data.Sqlite;

namespace DumbTrader.Services;

internal sealed partial class ResearchStore
{
    private static (StrategyRunCheckpoint, IReadOnlyList<OperationAudit>) CheckPortfolioEntry(SqliteConnection db,
        SqliteTransaction tx, StrategyRun run, StrategyRunCheckpoint next, IReadOnlyList<OperationAudit> events)
    {
        var prior = run.Checkpoint;
        var submit = next.Order?.Id != prior.Order?.Id && next.Order is not null;
        var order = submit ? next.Order : prior.Order;
        if (order is not { ExitOnly: false }) return (next, events);
        var definition = run.Definition;
        var audit = events.FirstOrDefault(e => e.OrderId == order.Id &&
            (submit ? e.Status is "queued" or "ai_preapproved" or "ai_delayed" : e.Kind == "fill"));
        if (audit is null && !submit) return (next, events);
        var account = new RiskAccount(AccountOwner(definition), definition.Account);
        if (RiskPolicy(db, tx, account) is not { } policy) return (next, events);
        audit ??= new OperationAudit(Guid.NewGuid(), $"submit/{order.Id:N}", "order", order.SignalAtUtc, order.BarClosedAtUtc,
            order.Action, "queued", order.Remaining, OrderId: order.Id) { OriginId = order.OriginId };

        var at = audit.ObservedAtUtc ?? next.UpdatedAtUtc ?? audit.AtUtc;
        var quoteAt = submit ? order.BarClosedAtUtc : audit.AtUtc;
        var price = submit ? order.ReferencePrice : audit.Price!.Value;
        var marketQuote = PortfolioQuote(db, tx, definition.Target.Instrument, at, policy.QuoteAgeMinutes);
        var executable = marketQuote is null ? price : order.Action == "BUY" ? marketQuote.Asks[0] : marketQuote.Bids[0];
        if (submit && marketQuote is not null && marketQuote.ObservedAt > quoteAt)
        {
            price = executable;
            quoteAt = marketQuote.ObservedAt;
        }
        var marked = PaperExecution.Mark(definition.Target.Instrument, definition.Policy, prior.Position ?? new(), price, at, quoteAt);
        var before = next with { Position = marked, Order = null };
        var book = ReadPortfolioBook(db, tx, account, policy, at, run with { Checkpoint = before });
        // An outstanding remainder still reserves its submitted price if the new trade is cheaper.
        var reservePrice = order.ReservationPrice ?? order.ReferencePrice;
        if (Math.Abs(price) > Math.Abs(reservePrice)) reservePrice = price;
        if (marketQuote is not null && marketQuote.ObservedAt >= quoteAt && Math.Abs(executable) > Math.Abs(reservePrice))
            reservePrice = executable;
        var (allowed, reason) = book.Valuation.Size(definition, order, reservePrice, quoteAt);
        var otherFunds = ReadPaperAccount(db, tx, definition, definition.Id);
        var own = PaperExecution.Funds(definition, before);
        var unit = PaperExecution.Funds(definition, before with { Order = order with { ReservationPrice = reservePrice, Remaining = 1 } }).Reserved;
        var affordable = unit > 0 ? Math.Floor((otherFunds.Available + own.Realized - own.Locked + 1e-8) / unit) : 0;
        if (allowed > affordable)
        {
            allowed = (long)Math.Max(0, affordable);
            reason = $"가용 자금 한도 · {otherFunds.Currency}";
        }
        var status = allowed == 0 ? "거절" : allowed < order.Remaining ? "축소" : "허용";
        var record = new PortfolioDecision(at, policy.Group, policy.BaseCurrency, definition.Target.InstrumentId,
            order.Id, order.Remaining, allowed, status, reason, policy, book.Valuation.Exposures,
            book.Rates.Values.ToArray(), price, book.Rules.GetValueOrDefault(definition.Target.InstrumentId), book.Caps, quoteAt, reservePrice,
            marketQuote?.ObservedAt, marketQuote?.Bids[0], marketQuote?.Asks[0]);
        using var insert = Command(db, tx, """
            INSERT OR IGNORE INTO PortfolioDecisions VALUES($run,$key,$owner,$alias,$group,$at,$record)
            """, ("$run", Key(definition.Id)), ("$key", audit.Key), ("$owner", account.Owner), ("$alias", account.Alias),
            ("$group", policy.Group), ("$at", Ticks(at)), ("$record", ResearchJson.Write(record)));
        insert.ExecuteNonQuery();
        if (allowed == order.Remaining)
            return (next with { Order = next.Order is null ? null : next.Order with { ReservationPrice = reservePrice } }, events);

        var detail = $"{reason} · {order.Remaining:N0} → {allowed:N0}";
        var risk = audit with { Id = Guid.NewGuid(), Key = $"portfolio/{audit.Key}", Kind = "order", Detail = detail,
            Status = allowed == 0 ? "portfolio_rejected" : "portfolio_reduced", Quantity = order.Remaining - allowed,
            Price = price, Cost = null, Realized = null, PositionAfter = null, OriginId = order.OriginId };
        var updated = events.Where(e => e != audit).ToList();
        if (allowed == 0)
        {
            if (audit.Status is "ai_preapproved" or "ai_delayed") updated.Add(audit with { Quantity = 0 });
            updated.Add(risk);
            return (next with { Order = null, Position = marked, Detail = detail }, updated);
        }
        if (submit)
        {
            updated.Add(audit with { Quantity = allowed });
            updated.Add(risk);
            return (next with { Order = order with { Remaining = allowed, ReservationPrice = reservePrice }, Detail = detail }, updated);
        }
        updated.Add(risk);
        var restricted = order with { Remaining = allowed };
        var trade = new OperationTrade(definition.Target.Instrument.Market, definition.Target.Instrument.Symbol,
            quoteAt, at, price, audit.Quantity, audit.Key);
        var fill = PaperExecution.Fill(definition, marked, restricted, trade);
        var remainder = allowed - fill.Quantity;
        var position = PaperExecution.Mark(definition.Target.Instrument, definition.Policy, fill.Position, price, at, quoteAt);
        updated.Add(audit with { Quantity = fill.Quantity, Cost = fill.Cost, Realized = fill.Realized,
            PositionAfter = position.Quantity, Status = remainder > 0 ? "partial" : "filled" });
        return (next with { Order = remainder > 0 ? order with { Remaining = remainder, ReservationPrice = reservePrice } : null,
            Position = position, Detail = detail }, updated);
    }
}
