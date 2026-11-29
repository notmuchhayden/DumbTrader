using Microsoft.Data.Sqlite;

namespace DumbTrader.Services;

internal sealed record AutomatedStrategyPlan(Guid Id, Guid DecisionId, string InstrumentId, string Interval,
    string State, DateTimeOffset CreatedAtUtc, DateTimeOffset DueUtc, string Detail,
    Guid? ValidationId = null, Guid? ShadowId = null, Guid? PaperId = null, Guid? ReplacementFor = null);

internal sealed partial class ResearchStore
{
    internal AutomatedStrategyPlan? AdmitStrategyPlan(Guid decision, string instrument, string interval, DateTimeOffset now)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        var plan = new AutomatedStrategyPlan(Guid.NewGuid(), decision, instrument, interval, "draft", now, now, "전략 생성 대기");
        using var cmd = Command(db, tx, """
            INSERT OR IGNORE INTO AutomatedStrategyPlans(Id,DecisionId,InstrumentId,State,Due,Body)
            SELECT $id,$decision,$instrument,$state,$due,$body
            WHERE NOT EXISTS(SELECT 1 FROM AutomatedStrategyPlans
                WHERE InstrumentId=$instrument AND State NOT IN ('paper','closed','failed'))
            """, ("$id", Key(plan.Id)), ("$decision", Key(decision)), ("$instrument", instrument), ("$state", plan.State),
            ("$due", Ticks(now)), ("$body", ResearchJson.Write(plan)));
        var inserted = cmd.ExecuteNonQuery() == 1;
        tx.Commit();
        return inserted ? plan : null;
    }

    internal AutomatedStrategyPlan? StrategyPlan(Guid id)
    {
        using var db = Open();
        using var cmd = Command(db, null, "SELECT Body FROM AutomatedStrategyPlans WHERE Id=$id", ("$id", Key(id)));
        return cmd.ExecuteScalar() is string body ? ResearchJson.Read<AutomatedStrategyPlan>(body) : null;
    }

    internal AutomatedStrategyPlan[] StrategyPlans(DateTimeOffset? due = null)
    {
        using var db = Open();
        using var cmd = Command(db, null, """
            SELECT Body FROM AutomatedStrategyPlans
            WHERE $due IS NULL OR (Due<=$due AND State NOT IN ('closed','failed'))
            ORDER BY CASE WHEN State IN ('paper','closed','failed') THEN 1 ELSE 0 END,
                CASE WHEN $due IS NULL THEN -rowid ELSE Due END, rowid LIMIT 120
            """, ("$due", due is { } time ? Ticks(time) : null));
        using var rows = cmd.ExecuteReader();
        var result = new List<AutomatedStrategyPlan>();
        while (rows.Read()) result.Add(ResearchJson.Read<AutomatedStrategyPlan>(rows.GetString(0)));
        return result.ToArray();
    }

    internal bool UpdateStrategyPlan(AutomatedStrategyPlan current, AutomatedStrategyPlan next)
    {
        using var db = Open();
        using var cmd = Command(db, null, """
            UPDATE AutomatedStrategyPlans SET Body=$body,State=$state,Due=$due
            WHERE Id=$id AND Body=$before
            """, ("$body", ResearchJson.Write(next)), ("$state", next.State), ("$due", Ticks(next.DueUtc)),
            ("$id", Key(current.Id)), ("$before", ResearchJson.Write(current)));
        return cmd.ExecuteNonQuery() == 1;
    }

    internal ResearchDecision[] StrategicDecisions(DateTimeOffset now, bool localInputsOnly)
    {
        using var db = Open();
        using var cmd = Command(db, null, """
            SELECT d.DecisionId,d.JobId,d.Completed,d.Body FROM Decisions d JOIN Jobs j ON j.Id=d.JobId
            WHERE j.Kind='briefing' AND d.Completed >= $from AND d.Completed <= $now
            AND ($local=0 OR (coalesce(json_array_length(j.Payload,'$.observations'),0)=0
                AND coalesce(length(json_extract(j.Payload,'$.handoff.text')),0)=0))
            ORDER BY d.Completed DESC,d.DecisionId DESC LIMIT 12
            """, ("$from", Ticks(now.AddDays(-4))), ("$now", Ticks(now)), ("$local", localInputsOnly ? 1 : 0));
        using var rows = cmd.ExecuteReader();
        var result = new List<ResearchDecision>();
        while (rows.Read()) result.Add(Decision(rows));
        return result.ToArray();
    }
}
