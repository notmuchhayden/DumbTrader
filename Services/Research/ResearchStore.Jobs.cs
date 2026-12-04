using Microsoft.Data.Sqlite;

namespace DumbTrader.Services;

internal sealed partial class ResearchStore
{
    private const string JobColumns = "Id,Cause,Kind,Subject,AsOfTicks,Expires,Payload,Priority,State,Attempts,Available,LeaseUntil,Error";
    internal const int MaximumAttempts = 3;
    internal const int PendingLimit = 128;

    internal ResearchJob? Enqueue(ResearchJobRequest request, DateTimeOffset now)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        var found = Enqueue(db, tx, request, now);
        tx.Commit();
        return found;
    }

    private static ResearchJob? Enqueue(SqliteConnection db, SqliteTransaction tx, ResearchJobRequest request, DateTimeOffset now)
    {
        using (var existing = Command(db, tx, $"SELECT {JobColumns} FROM Jobs WHERE Cause=$cause", ("$cause", request.Cause)))
        using (var row = existing.ExecuteReader())
            if (row.Read()) return Job(row);

        if (request.ExpiresAtUtc <= now || request.AsOfUtc > now) return null;
        if (request.Cause.Length is < 1 or > 256 || request.InputJson.Length > 150_000
            || request.Kind.Length is < 1 or > 32 || request.Subject.Length > 128)
            throw new ArgumentException("Invalid research work request.");

        using var insert = Command(db, tx, """
            INSERT INTO Jobs(Id,Cause,Kind,Subject,AsOfTicks,Expires,Available,State,Priority,Payload)
            SELECT $id,$cause,$kind,$subject,$asOf,$expiry,$now,'queued',$priority,$body
            WHERE (SELECT COUNT(*) FROM Jobs WHERE State IN ('queued','running') AND Expires>$now)<$capacity
            """, ("$id", Key(Guid.NewGuid())), ("$cause", request.Cause), ("$kind", request.Kind),
            ("$subject", request.Subject), ("$asOf", Ticks(request.AsOfUtc)), ("$expiry", Ticks(request.ExpiresAtUtc)),
            ("$now", Ticks(now)), ("$priority", request.Priority), ("$body", request.InputJson), ("$capacity", PendingLimit));
        if (insert.ExecuteNonQuery() == 0) return null;
        using var read = Command(db, tx, $"SELECT {JobColumns} FROM Jobs WHERE Cause=$cause", ("$cause", request.Cause));
        using var inserted = read.ExecuteReader();
        return inserted.Read() ? Job(inserted) : null;
    }

    internal ResearchLease? LeaseNext(DateTimeOffset now, TimeSpan lease, DateTimeOffset budgetStart, int dailyBudget,
        bool backtest = false, bool automatePaper = false)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        using (var sweep = Command(db, tx, """
            UPDATE Jobs SET State='expired', Lease=NULL, LeaseUntil=NULL, Error='입력 유효기간 만료'
            WHERE State IN ('queued','running') AND Expires<=$now;
            UPDATE Jobs SET State=CASE WHEN Attempts>=$max THEN 'failed' ELSE 'queued' END,
                Lease=NULL,LeaseUntil=NULL,Error='작업 임대 만료',Available=$now
            WHERE State='running' AND LeaseUntil<=$now;
            """, ("$now", Ticks(now)), ("$max", MaximumAttempts))) sweep.ExecuteNonQuery();
        using (var canRun = Command(db, tx, """
            SELECT NOT EXISTS(SELECT 1 FROM Jobs WHERE State='running' AND (Kind IN ('backtest','auto_backtest'))=$bt)
                AND ($bt=1 OR (SELECT COUNT(*) FROM JobAttempts WHERE Started >= $day)
                    + (SELECT COUNT(*) FROM BrokerJobCalls WHERE Kind='model' AND Started >= $day) < $budget)
            """, ("$day", Ticks(budgetStart)), ("$budget", dailyBudget), ("$bt", backtest ? 1 : 0)))
        {
            if (Convert.ToInt64(canRun.ExecuteScalar()) != 1) { tx.Commit(); return null; }
        }

        ResearchJob? job;
        using (var select = Command(db, tx, $"SELECT {JobColumns} FROM Jobs WHERE State='queued' AND Available<=$now " +
                   "AND (Kind IN ('backtest','auto_backtest'))=$bt " +
                   "AND ($auto=1 OR Kind NOT IN ('auto_draft','auto_review','auto_backtest')) ORDER BY Priority DESC, Available, rowid LIMIT 1",
                   ("$now", Ticks(now)), ("$bt", backtest ? 1 : 0), ("$auto", automatePaper ? 1 : 0)))
        using (var row = select.ExecuteReader())
            job = row.Read() ? Job(row) : null;
        if (job is null) { tx.Commit(); return null; }
        var token = Guid.NewGuid();
        var until = now + lease;
        if (until > job.Request.ExpiresAtUtc) until = job.Request.ExpiresAtUtc;
        using var claim = Command(db, tx, """
            UPDATE Jobs SET State='running',Attempts=Attempts+1,LeaseUntil=$until,Lease=$lease WHERE Id=$id
            """, ("$id", Key(job.Id)), ("$until", Ticks(until)), ("$lease", Key(token)));
        claim.ExecuteNonQuery();
        tx.Commit();
        return new(job with { State = "running", Attempts = job.Attempts + 1, LeaseUntilUtc = until }, token);
    }

    internal bool StartAttempt(ResearchLease lease, DateTimeOffset now, string? model, string? effort, string prompt, string promptHash,
        int? brokerDailyBudget = null)
    {
        using var db = Open();
        using var cmd = Command(db, null, """
            INSERT INTO JobAttempts(JobId,Attempt,Started,Model,Effort,Prompt,PromptHash)
            SELECT Id,Attempts,$at,$model,$effort,$prompt,$hash FROM Jobs
            WHERE Id=$id AND State='running' AND Lease=$token AND LeaseUntil>$at
            AND ($budget IS NULL OR (
                (SELECT COUNT(*) FROM JobAttempts WHERE JobId=$id)
                  + (SELECT COUNT(*) FROM BrokerJobCalls WHERE Kind='model' AND JobId=$id) < 6
                AND (SELECT COUNT(*) FROM JobAttempts WHERE Started >= $day)
                  + (SELECT COUNT(*) FROM BrokerJobCalls WHERE Kind='model' AND Started >= $day) < $budget))
            """, ("$id", Key(lease.Job.Id)), ("$token", Key(lease.Token)), ("$at", Ticks(now)), ("$model", model),
            ("$effort", effort), ("$prompt", prompt), ("$hash", promptHash),
            ("$budget", brokerDailyBudget), ("$day", Ticks(BudgetDay(now))));
        return cmd.ExecuteNonQuery() == 1;
    }

    internal void RecordResponse(ResearchLease lease, string response)
    {
        using var db = Open();
        using var cmd = Command(db, null, "UPDATE JobAttempts SET Response=$body WHERE JobId=$id AND Attempt=$attempt",
            ("$body", response), ("$id", Key(lease.Job.Id)), ("$attempt", lease.Job.Attempts));
        cmd.ExecuteNonQuery();
    }

    internal bool Complete(ResearchLease lease, ResearchDecision decision, ResearchJobRequest? followup = null)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        using var finish = Command(db, tx, """
            UPDATE Jobs SET State='completed',Lease=NULL,LeaseUntil=NULL,Error=NULL
            WHERE Id=$id AND State='running' AND Lease=$token AND LeaseUntil>$now
            """, ("$id", Key(lease.Job.Id)), ("$token", Key(lease.Token)), ("$now", Ticks(decision.CompletedAtUtc)));
        if (finish.ExecuteNonQuery() != 1) return false;
        using var insert = Command(db, tx, """
            INSERT INTO Decisions(DecisionId,JobId,Completed,Body) VALUES($decision,$id,$now,$body)
            """, ("$decision", Key(decision.DecisionId)), ("$id", Key(lease.Job.Id)), ("$now", Ticks(decision.CompletedAtUtc)),
            ("$body", decision.Body));
        insert.ExecuteNonQuery();
        if (followup is not null && Enqueue(db, tx, followup, decision.CompletedAtUtc) is null) return false;
        tx.Commit();
        return true;
    }

    internal bool CompleteResearchTask(ResearchLease lease, DateTimeOffset now)
    {
        using var db = Open();
        using var finish = Command(db, null, """
            UPDATE Jobs SET State='completed',Lease=NULL,LeaseUntil=NULL,Error=NULL
            WHERE Id=$id AND State='running' AND Lease=$token AND LeaseUntil>$now
            """, ("$id", Key(lease.Job.Id)), ("$token", Key(lease.Token)), ("$now", Ticks(now)));
        return finish.ExecuteNonQuery() == 1;
    }

    internal void Fail(ResearchLease lease, DateTimeOffset now, DateTimeOffset retryAt, bool retryable, string reason)
    {
        using var db = Open();
        using var cmd = Command(db, null, """
            UPDATE Jobs SET State=CASE WHEN Expires<=$now THEN 'expired'
                WHEN $retry=1 AND Attempts<$max AND Expires>$next THEN 'queued' ELSE 'failed' END,
                Available=$next,Lease=NULL,LeaseUntil=NULL,Error=$error
            WHERE Id=$id AND State='running' AND Lease=$token
            """, ("$retry", retryable ? 1 : 0), ("$now", Ticks(now)), ("$next", Ticks(retryAt)), ("$max", MaximumAttempts),
            ("$error", reason), ("$id", Key(lease.Job.Id)), ("$token", Key(lease.Token)));
        cmd.ExecuteNonQuery();
    }

    internal bool Cancel(Guid id)
    {
        using var db = Open();
        using var cmd = Command(db, null, """
            UPDATE Jobs SET State='cancelled',Lease=NULL,LeaseUntil=NULL,Error='사용자가 작업을 취소했습니다.'
            WHERE Id=$id AND State IN ('queued','running')
            """, ("$id", Key(id)));
        return cmd.ExecuteNonQuery() == 1;
    }

    internal bool RetryAnalysis(Guid id, DateTimeOffset now, int dailyBudget, bool brokerQueries)
    {
        using var db = Open();
        using var cmd = Command(db, null, """
            UPDATE Jobs SET State='queued',Available=$now
            WHERE Id=$id AND State='failed' AND Kind IN ('briefing','signal')
              AND Expires>$now AND Attempts<$max
              AND (SELECT COUNT(*) FROM Jobs WHERE State IN ('queued','running') AND Expires>$now)<$capacity
              AND (SELECT COUNT(*) FROM JobAttempts WHERE Started >= $day)
                + (SELECT COUNT(*) FROM BrokerJobCalls WHERE Kind='model' AND Started >= $day) < $budget
              AND ($broker=0 OR (SELECT COUNT(*) FROM JobAttempts WHERE JobId=$id)
                + (SELECT COUNT(*) FROM BrokerJobCalls WHERE Kind='model' AND JobId=$id) < 6)
            """, ("$id", Key(id)), ("$now", Ticks(now)), ("$max", MaximumAttempts), ("$capacity", PendingLimit),
            ("$day", Ticks(BudgetDay(now))), ("$budget", dailyBudget), ("$broker", brokerQueries ? 1 : 0));
        return cmd.ExecuteNonQuery() == 1;
    }

    internal (int Candidates, int Ready, int ModelCalls, int BrokerSends)? AnalysisProgress(Guid id)
    {
        using var db = Open();
        using var cmd = Command(db, null, """
            SELECT COALESCE(json_array_length(j.Payload,'$.instruments'),0),
                (SELECT COUNT(*) FROM json_each(j.Payload,'$.instruments') c WHERE json_extract(c.value,'$.quality')='ready'),
                (SELECT COUNT(*) FROM JobAttempts WHERE JobId=j.Id)
                    + (SELECT COUNT(*) FROM BrokerJobCalls WHERE JobId=j.Id AND Kind='model'),
                (SELECT COUNT(*) FROM BrokerJobCalls WHERE JobId=j.Id AND Kind='query')
            FROM Jobs j WHERE j.Id=$id AND j.Kind IN ('briefing','signal')
            """, ("$id", Key(id)));
        using var row = cmd.ExecuteReader();
        return row.Read() ? (row.GetInt32(0), row.GetInt32(1), row.GetInt32(2), row.GetInt32(3)) : null;
    }

    internal ResearchJob[] Jobs(int limit = 40)
    {
        using var db = Open();
        using var cmd = Command(db, null, $"SELECT {JobColumns} FROM Jobs ORDER BY rowid DESC LIMIT $limit",
            ("$limit", Math.Clamp(limit, 1, 200)));
        using var row = cmd.ExecuteReader();
        var jobs = new List<ResearchJob>();
        while (row.Read()) jobs.Add(Job(row));
        return jobs.ToArray();
    }

    internal (string Kind, string State, int Count)[] QueueCounts(DateTimeOffset since)
    {
        using var db = Open();
        using var cmd = Command(db, null, """
            SELECT Kind,State,count(*) FROM Jobs WHERE AsOfTicks >= $from OR State IN ('queued','running')
            GROUP BY Kind,State ORDER BY Kind,State
            """, ("$from", Ticks(since)));
        using var rows = cmd.ExecuteReader();
        var result = new List<(string, string, int)>();
        while (rows.Read()) result.Add((rows.GetString(0), rows.GetString(1), rows.GetInt32(2)));
        return result.ToArray();
    }

    internal bool HasJob(string cause)
    {
        using var db = Open();
        using var cmd = Command(db, null, "SELECT 1 FROM Jobs WHERE Cause=$cause LIMIT 1", ("$cause", cause));
        return cmd.ExecuteScalar() is not null;
    }

    internal ResearchJob? FindJob(Guid id)
    {
        using var db = Open();
        using var cmd = Command(db, null, $"SELECT {JobColumns} FROM Jobs WHERE Id=$id", ("$id", Key(id)));
        using var rows = cmd.ExecuteReader();
        return rows.Read() ? Job(rows) : null;
    }

    internal ResearchJob? FindJobByCause(string cause)
    {
        using var db = Open();
        using var cmd = Command(db, null, $"SELECT {JobColumns} FROM Jobs WHERE Cause=$cause", ("$cause", cause));
        using var rows = cmd.ExecuteReader();
        return rows.Read() ? Job(rows) : null;
    }

    internal bool CompleteBacktest(ResearchLease lease, ResearchValidation validation, DateTimeOffset now)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        using var update = Command(db, tx, """
            UPDATE Jobs SET State='completed',Lease=NULL,LeaseUntil=NULL,Error=NULL
            WHERE Id=$id AND Kind IN ('backtest','auto_backtest') AND State='running' AND Lease=$token AND LeaseUntil>$now
            """, ("$id", Key(lease.Job.Id)), ("$token", Key(lease.Token)), ("$now", Ticks(now)));
        if (update.ExecuteNonQuery() != 1) return false;
        using var save = Command(db, tx, "INSERT INTO BacktestJobResults VALUES($job,$result)",
            ("$job", Key(lease.Job.Id)), ("$result", Key(validation.Id)));
        save.ExecuteNonQuery();
        tx.Commit();
        return true;
    }

    internal ResearchValidation? BacktestResult(Guid jobId)
    {
        using var db = Open();
        using var cmd = Command(db, null, """
            SELECT v.Body FROM BacktestJobResults b JOIN StrategyValidations v ON v.Id=b.ValidationId WHERE b.JobId=$id
            """, ("$id", Key(jobId)));
        return cmd.ExecuteScalar() is string json ? ResearchJson.Read<ResearchValidation>(json) : null;
    }

    internal ResearchDecision? FindDecision(Guid id)
    {
        using var db = Open();
        using var cmd = Command(db, null, """
            SELECT DecisionId,JobId,Completed,Body FROM Decisions WHERE DecisionId=$id
            """, ("$id", Key(id)));
        using var row = cmd.ExecuteReader();
        return row.Read() ? Decision(row) : null;
    }

    internal ResearchDecision? DecisionForJob(Guid id)
    {
        using var db = Open();
        using var cmd = Command(db, null, """
            SELECT DecisionId,JobId,Completed,Body FROM Decisions WHERE JobId=$id
            """, ("$id", Key(id)));
        using var row = cmd.ExecuteReader();
        return row.Read() ? Decision(row) : null;
    }

    internal ResearchCandidate? FindSnapshotEvidence(string id)
    {
        using var db = Open();
        using var cmd = Command(db, null, """
            SELECT item.value FROM Jobs, json_each(Jobs.Payload, '$.instruments') AS item
            WHERE json_extract(item.value, '$.evidenceId')=$id LIMIT 1
            """, ("$id", id));
        return cmd.ExecuteScalar() is string json ? ResearchJson.Read<ResearchCandidate>(json) : null;
    }

    internal IReadOnlyList<ResearchDecision> Decisions(DateTimeOffset from, DateTimeOffset to, int limit = 100,
        bool localInputsOnly = false)
    {
        using var db = Open();
        using var cmd = Command(db, null, """
            SELECT d.DecisionId,d.JobId,d.Completed,d.Body FROM Decisions d JOIN Jobs j ON j.Id=d.JobId
            WHERE d.Completed >= $from AND d.Completed < $to
              AND ($local=0 OR (COALESCE(json_array_length(j.Payload,'$.observations'),0)=0
                AND COALESCE(length(json_extract(j.Payload,'$.handoff.text')),0)=0))
            ORDER BY d.Completed DESC, d.DecisionId LIMIT $limit
            """, ("$from", Ticks(from)), ("$to", Ticks(to)), ("$limit", Math.Clamp(limit, 1, 200)),
            ("$local", localInputsOnly ? 1 : 0));
        using var row = cmd.ExecuteReader();
        var decisions = new List<ResearchDecision>();
        while (row.Read()) decisions.Add(Decision(row));
        return decisions;
    }

    internal ResearchDecision[] DecisionsForInstrument(string instrument, DateTimeOffset through)
    {
        using var db = Open();
        using var cmd = Command(db, null, """
            SELECT d.DecisionId,d.JobId,d.Completed,d.Body FROM Decisions d WHERE d.Completed<=$through
            AND EXISTS(SELECT 1 FROM json_each(d.Body,'$.judgments') AS j WHERE json_extract(j.value,'$.instrumentId')=$instrument)
            ORDER BY d.Completed DESC,d.rowid DESC LIMIT 30
            """, ("$instrument", instrument), ("$through", Ticks(through)));
        using var row = cmd.ExecuteReader();
        var result = new List<ResearchDecision>();
        while (row.Read()) result.Add(Decision(row));
        return result.ToArray();
    }

    private static ResearchDecision Decision(SqliteDataReader row) =>
        new(Guid.Parse(row.GetString(0)), Guid.Parse(row.GetString(1)), At(row.GetInt64(2)), row.GetString(3));

    private static ResearchJob Job(SqliteDataReader row) =>
        new(Guid.Parse(row.GetString(0)), new(row.GetString(1), row.GetString(2), row.GetString(3), At(row.GetInt64(4)),
            At(row.GetInt64(5)), row.GetString(6), row.GetInt32(7)), row.GetString(8), row.GetInt32(9),
            At(row.GetInt64(10)), row.IsDBNull(11) ? null : At(row.GetInt64(11)), row.IsDBNull(12) ? null : row.GetString(12));
}
