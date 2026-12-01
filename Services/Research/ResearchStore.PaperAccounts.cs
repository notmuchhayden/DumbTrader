using Microsoft.Data.Sqlite;

namespace DumbTrader.Services;

internal sealed partial class ResearchStore
{
    private static string Currency(StrategyRunDefinition definition) => definition.Target.Instrument.Currency.Trim().ToUpperInvariant();
    private static string AccountOwner(StrategyRunDefinition definition) => definition.Owner?.ToString("D") ?? "";

    private static void EnsurePaperAccount(SqliteConnection db, SqliteTransaction tx, StrategyRunDefinition definition)
    {
        using var insert = Command(db, tx, """
            INSERT OR IGNORE INTO PaperAccounts(Owner,Alias,Currency,Capital) VALUES($owner,$account,$currency,$capital)
            """, ("$owner", AccountOwner(definition)), ("$account", definition.Account),
            ("$currency", Currency(definition)), ("$capital", definition.Policy.Capital));
        insert.ExecuteNonQuery();
    }

    private static PaperAccountFunds ReadPaperAccount(SqliteConnection db, SqliteTransaction tx,
        StrategyRunDefinition definition, Guid? except = null)
    {
        var currency = Currency(definition);
        var owner = AccountOwner(definition);
        using var get = Command(db, tx, """
            SELECT Capital FROM PaperAccounts WHERE Owner=$owner AND Alias=$account AND Currency=$currency
            """, ("$owner", owner), ("$account", definition.Account), ("$currency", currency));
        if (get.ExecuteScalar() is not double capital)
            throw new InvalidOperationException("모의 계정의 자본 정보를 찾을 수 없습니다.");
        using var cmd = Command(db, tx, $"""
            SELECT {RunColumns} FROM StrategyRuns WHERE Mode='paper' AND Account=$account
            AND coalesce(json_extract(Definition,'$.owner'),'')=$owner
            AND upper(trim(json_extract(Definition,'$.target.instrument.currency')))=$currency
            AND ($except IS NULL OR Id<>$except)
            ORDER BY Created, Id
            """, ("$account", definition.Account), ("$owner", owner), ("$currency", currency),
            ("$except", except is { } id ? Key(id) : null));
        double realized = 0, unrealized = 0, locked = 0, reserved = 0;
        using var rows = cmd.ExecuteReader();
        while (rows.Read())
        {
            var run = ReadRun(rows);
            var current = PaperExecution.Funds(run.Definition, run.Checkpoint);
            realized += current.Realized;
            unrealized += current.Unrealized;
            locked += current.Locked;
            reserved += current.Reserved;
        }
        return new(definition.Account, currency, capital, realized, unrealized, locked, reserved);
    }

    private static (StrategyRunCheckpoint Checkpoint, IReadOnlyList<OperationAudit> Events) CheckPaperAccount(
        SqliteConnection db, SqliteTransaction tx, StrategyRun current, StrategyRunCheckpoint next, IReadOnlyList<OperationAudit> events)
    {
        if (current.Definition.Mode != "paper") return (next, events);
        (next, events) = CheckPortfolioEntry(db, tx, current, next, events);
        var previous = current.Checkpoint;
        var entryOrder = next.Order is { ExitOnly: false } proposed && proposed.Id != previous.Order?.Id ? proposed : null;
        var entryFill = previous.Order is { ExitOnly: false } pending && events.Any(item => item.Kind == "fill") ? pending : null;
        if ((entryOrder ?? entryFill) is not { } order) return (next, events);
        var elsewhere = ReadPaperAccount(db, tx, current.Definition, current.Definition.Id);
        var after = PaperExecution.Funds(current.Definition, next);
        var projected = elsewhere.Available + after.Realized - after.Locked - after.Reserved;
        if (double.IsFinite(projected) && projected >= -0.000001) return (next, events);

        const string reason = "같은 모의 계정의 가용 자금 부족";
        var detail = FormattableString.Invariant($"{reason} · {elsewhere.Currency}");
        var generated = events.FirstOrDefault(item => item.OrderId == order.Id && item.Kind is "order" or "fill");
        var blocked = new OperationAudit(Guid.NewGuid(), $"account_limit/{order.Id:N}", "order",
            generated?.AtUtc ?? next.UpdatedAtUtc ?? order.SignalAtUtc,
            order.BarClosedAtUtc, order.Action, "account_limit", order.Remaining, OrderId: order.Id,
            Detail: detail, ObservedAtUtc: generated?.ObservedAtUtc, DecisionId: order.Authorization?.DecisionId)
            { OriginId = order.OriginId };
        var safeEvents = events.Where(item => item.OrderId != order.Id || item.Status is "ai_preapproved" or "ai_delayed")
            .Select(item => item.OrderId == order.Id ? item with { Quantity = 0 } : item).Append(blocked).ToArray();
        return (next with { Order = null, Detail = detail, Position = entryFill is null ? next.Position : previous.Position }, safeEvents);
    }
}
