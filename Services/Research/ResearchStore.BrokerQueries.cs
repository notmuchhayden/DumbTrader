namespace DumbTrader.Services;

internal sealed record BrokerQueryEvidence(Guid JobId, BrokerQueryInput Input, string Reason, BrokerQueryResult Result);

internal sealed partial class ResearchStore
{
    internal int RemainingBrokerModelCalls(ResearchLease lease, DateTimeOffset now, int dailyBudget)
    {
        using var db = Open();
        using var command = Command(db, null, """
            SELECT MAX(0, MIN(
                6 - (SELECT COUNT(*) FROM JobAttempts WHERE JobId=$id)
                  - (SELECT COUNT(*) FROM BrokerJobCalls WHERE Kind='model' AND JobId=$id),
                $budget - (SELECT COUNT(*) FROM JobAttempts WHERE Started >= $day)
                        - (SELECT COUNT(*) FROM BrokerJobCalls WHERE Kind='model' AND Started >= $day)))
            """, ("$id", Key(lease.Job.Id)), ("$budget", dailyBudget), ("$day", Ticks(BudgetDay(now))));
        return Convert.ToInt32(command.ExecuteScalar());
    }

    internal bool TryReserveBrokerCall(ResearchLease lease, DateTimeOffset now, int dailyBudget, bool model)
    {
        using var db = Open();
        using var command = Command(db, null, """
            INSERT INTO BrokerJobCalls (JobId, Kind, Started)
            SELECT Id, $kind, $now FROM Jobs
            WHERE Id=$id AND State='running' AND Lease=$lease AND LeaseUntil>$now AND Expires>$now
            AND (($kind='query' AND (SELECT COUNT(*) FROM BrokerJobCalls WHERE Kind='query' AND JobId=$id) < 2)
                OR ($kind='model'
                    AND (SELECT COUNT(*) FROM JobAttempts WHERE JobId=$id)
                      + (SELECT COUNT(*) FROM BrokerJobCalls WHERE Kind='model' AND JobId=$id) < 6
                    AND (SELECT COUNT(*) FROM JobAttempts WHERE Started >= $day)
                      + (SELECT COUNT(*) FROM BrokerJobCalls WHERE Kind='model' AND Started >= $day) < $budget))
            """, ("$id", Key(lease.Job.Id)), ("$lease", Key(lease.Token)), ("$kind", model ? "model" : "query"),
            ("$now", Ticks(now)), ("$budget", dailyBudget), ("$day", Ticks(BudgetDay(now))));
        return command.ExecuteNonQuery() == 1;
    }

    internal BrokerQueryResult? SaveBrokerQueryEvidence(ResearchLease lease, BrokerQueryInput input, string reason,
        BrokerQueryResult result, DateTimeOffset now)
    {
        var id = Key(Guid.NewGuid());
        var saved = result with { EvidenceId = id };
        using var db = Open();
        using var command = Command(db, null, """
            INSERT INTO BrokerQueryEvidence (Id, JobId, Body)
            SELECT $evidence, Id, $body FROM Jobs
            WHERE Id=$id AND State='running' AND Lease=$lease AND LeaseUntil>$now AND Expires>$now
            """, ("$evidence", id), ("$id", Key(lease.Job.Id)), ("$lease", Key(lease.Token)), ("$now", Ticks(now)),
            ("$body", ResearchJson.Write(new BrokerQueryEvidence(lease.Job.Id, input, reason, saved))));
        return command.ExecuteNonQuery() == 1 ? saved : null;
    }

    internal BrokerQueryEvidence? FindBrokerQueryEvidence(string id)
    {
        using var db = Open();
        using var command = Command(db, null, "SELECT Body FROM BrokerQueryEvidence WHERE Id=$id", ("$id", id));
        return command.ExecuteScalar() is string body ? ResearchJson.Read<BrokerQueryEvidence>(body) : null;
    }

    private static DateTimeOffset BudgetDay(DateTimeOffset now) => DailyResearchMemory.Start(DailyResearchMemory.KoreaDay(now));
}
