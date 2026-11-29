using Microsoft.Data.Sqlite;

namespace DumbTrader.Services;

internal sealed partial class ResearchStore
{
    internal ReviewedOrder SaveOrderProposal(LiveOrderProposal proposal)
    {
        var hash = RoslynScriptRunner.ComputeHash(ResearchJson.Write(proposal));
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        using (var prior = Command(db, tx, "SELECT Body FROM ReviewedOrders WHERE Cause=$cause", ("$cause", proposal.Cause)))
            if (prior.ExecuteScalar() is string earlier) return ResearchJson.Read<ReviewedOrder>(earlier);
        var order = new ReviewedOrder(proposal, hash, "review", proposal.CreatedAtUtc);
        using var insert = Command(db, tx, """
            INSERT INTO ReviewedOrders(Id,Cause,Account,Instrument,TradeDay,Session,State,Changed,BodyHash,Body)
            VALUES($id,$cause,$account,$instrument,$day,$session,$state,$changed,$hash,$body)
            """, ("$id", Key(proposal.Id)), ("$cause", proposal.Cause), ("$account", proposal.AccountKey),
            ("$instrument", proposal.Target.InstrumentId), ("$day", DayKey(proposal.TradeDay)), ("$session", proposal.Session),
            ("$state", order.State), ("$changed", Ticks(order.ChangedAtUtc)), ("$hash", hash), ("$body", ResearchJson.Write(order)));
        insert.ExecuteNonQuery();
        RecordReviewedEvent(db, tx, order);
        tx.Commit();
        return order;
    }

    internal ReviewedOrder? ReviewedOrder(Guid id)
    {
        using var db = Open();
        using var cmd = Command(db, null, "SELECT Body FROM ReviewedOrders WHERE Id=$id", ("$id", Key(id)));
        return cmd.ExecuteScalar() is string body ? ResearchJson.Read<ReviewedOrder>(body) : null;
    }

    internal ReviewedOrder[] ReviewedOrders(string? account = null, bool pending = false)
    {
        using var db = Open();
        using var cmd = Command(db, null, """
            SELECT Body FROM ReviewedOrders WHERE ($account IS NULL OR Account=$account)
            AND ($pending=0 OR State IN ('accepted','partially_filled','submitting','unknown','cancel_requested','amend_requested'))
            ORDER BY Changed DESC,rowid DESC LIMIT 200
            """, ("$account", account), ("$pending", pending ? 1 : 0));
        return ReadReviewed(cmd);
    }

    internal bool ChangeReviewedOrder(ReviewedOrder expected, ReviewedOrder next)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        if (!ChangeReviewedOrder(db, tx, expected, next)) return false;
        tx.Commit();
        return true;
    }

    internal ReviewedOrderEvent[] ReviewedOrderEvents(Guid id)
    {
        using var db = Open();
        using var cmd = Command(db, null, """
            SELECT Body FROM ReviewedOrderEvents WHERE IntentId=$id ORDER BY Id DESC LIMIT 100
            """, ("$id", Key(id)));
        using var rows = cmd.ExecuteReader();
        var result = new List<ReviewedOrderEvent>();
        while (rows.Read()) result.Add(ResearchJson.Read<ReviewedOrderEvent>(rows.GetString(0)));
        return result.ToArray();
    }

    internal bool ReserveReviewedOrder(ReviewedOrder expected, ReviewedOrder submitting)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        var proposal = expected.Proposal;
        using var exposure = Command(db, tx, """
            SELECT Body FROM ReviewedOrders WHERE Account=$account AND Id<>$id
              AND (State IN ('submitting','unknown','accepted','partially_filled','cancel_requested','amend_requested') OR
                  (TradeDay=$day AND State IN ('filled','cancelled')))
            """, ("$account", proposal.AccountKey), ("$id", Key(proposal.Id)), ("$day", DayKey(proposal.TradeDay)));
        var orders = ReadReviewed(exposure);
        if (orders.Any(order => order.State is "submitting" or "unknown" or "amend_requested" ||
                order.Proposal.Target.InstrumentId == proposal.Target.InstrumentId &&
                order.State is "accepted" or "partially_filled" or "cancel_requested"))
            throw new MarketReadException("RECONCILIATION_REQUIRED", "미확인 접수 또는 같은 종목의 미체결을 먼저 대사하세요.");
        if (orders.Any(order => order.Proposal.SignalKey == proposal.SignalKey))
            throw new MarketReadException("SIGNAL_USED", "같은 전략 신호에 연결된 주문을 이미 전송했습니다.");
        var used = orders.Where(order => order.Proposal.TradeDay == proposal.TradeDay &&
            order.Proposal.Target.Instrument.Currency == proposal.Target.Instrument.Currency).Sum(order => order.Proposal.MaximumExposure);
        if (used + proposal.MaximumExposure > proposal.Limits.DailyNotional)
            throw new MarketReadException("RISK_LIMIT", "일일 주문 한도를 초과했습니다.");
        if (!ChangeReviewedOrder(db, tx, expected, submitting)) return false;
        tx.Commit();
        return true;
    }

    private static bool ChangeReviewedOrder(SqliteConnection db, SqliteTransaction tx, ReviewedOrder expected, ReviewedOrder next)
    {
        using var cmd = Command(db, tx, """
            UPDATE ReviewedOrders SET State=$state,Changed=$at,Body=$after
            WHERE Id=$id AND BodyHash=$hash AND Body=$before
            """, ("$state", next.State), ("$at", Ticks(next.ChangedAtUtc)), ("$after", ResearchJson.Write(next)),
            ("$id", Key(expected.Proposal.Id)), ("$hash", expected.Hash), ("$before", ResearchJson.Write(expected)));
        if (cmd.ExecuteNonQuery() != 1) return false;
        RecordReviewedEvent(db, tx, next);
        return true;
    }

    private static void RecordReviewedEvent(SqliteConnection db, SqliteTransaction tx, ReviewedOrder order)
    {
        var item = new ReviewedOrderEvent(order.ChangedAtUtc, order.State, order.Filled, order.Remaining, order.BrokerNumber,
            order.Detail, order.PriceChange);
        using var insert = Command(db, tx, "INSERT INTO ReviewedOrderEvents(IntentId,At,Body) VALUES($id,$at,$body)",
            ("$id", Key(order.Proposal.Id)), ("$at", Ticks(item.AtUtc)), ("$body", ResearchJson.Write(item)));
        insert.ExecuteNonQuery();
    }

    private static ReviewedOrder[] ReadReviewed(SqliteCommand cmd)
    {
        using var rows = cmd.ExecuteReader();
        var result = new List<ReviewedOrder>();
        while (rows.Read()) result.Add(ResearchJson.Read<ReviewedOrder>(rows.GetString(0)));
        return result.ToArray();
    }
}
