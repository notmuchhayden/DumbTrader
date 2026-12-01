using Microsoft.Data.Sqlite;

namespace DumbTrader.Services;

internal sealed partial class ResearchStore
{
    private const string RunColumns = "Definition,Revision,Checkpoint";

    internal ResearchValidation? ValidationById(Guid id)
    {
        using var db = Open();
        using var cmd = Command(db, null, "SELECT Body FROM StrategyValidations WHERE Id=$id", ("$id", Key(id)));
        return cmd.ExecuteScalar() is string body ? ResearchJson.Read<ResearchValidation>(body) : null;
    }

    internal StrategyRun? RunRequest(Guid owner, string key, string hash)
    {
        using var db = Open();
        return FindRunRequest(db, null, owner, key, hash);
    }

    internal StrategyRun CreateRun(StrategyRunDefinition definition, string? key = null, string? hash = null)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        var hasRequest = definition.Owner is not null && key is not null && hash is not null;
        if (hasRequest && FindRunRequest(db, tx, definition.Owner!.Value, key!, hash!) is { } prior) return prior;
        StrategyRun run;
        if (FindOpenRun(db, tx, definition) is { } existing)
        {
            if (existing.Definition.ValidationId != definition.ValidationId || existing.Definition.Owner != definition.Owner)
                throw new MarketReadException("PAPER_RUN_EXISTS", "같은 모의 계정과 종목에 활성 운용이 있습니다.");
            run = existing;
        }
        else
        {
            using var count = Command(db, tx, "SELECT count(*) FROM StrategyRuns WHERE State IN ('running','stopping')");
            if (Convert.ToInt32(count.ExecuteScalar()) >= 12)
                throw new MarketReadException("BUSY", "동시에 그림자·모의 운용을 12개까지 열 수 있습니다.");
            var checkpoint = new StrategyRunCheckpoint(Detail: "다음 완성봉 대기", UpdatedAtUtc: definition.StartedAtUtc,
                Authorization: definition.InitialAuthorization);
            InsertRun(db, tx, definition, checkpoint);
            run = new(definition, 0, checkpoint);
        }
        if (hasRequest)
        {
            using var save = Command(db, tx, """
                INSERT INTO StrategyRunRequests(ClientId, RequestKey, BodyHash, RunId) VALUES($client,$key,$hash,$run)
                """, ("$client", Key(definition.Owner!.Value)), ("$key", key!), ("$hash", hash!), ("$run", Key(run.Definition.Id)));
            save.ExecuteNonQuery();
        }
        tx.Commit();
        return run;
    }

    private static StrategyRun? FindRunRequest(SqliteConnection db, SqliteTransaction? tx, Guid owner, string key, string hash)
    {
        using var cmd = Command(db, tx, $"""
            SELECT {RunColumns},q.BodyHash FROM StrategyRunRequests q JOIN StrategyRuns r ON r.Id=q.RunId
            WHERE q.ClientId=$client AND q.RequestKey=$key
            """, ("$client", Key(owner)), ("$key", key));
        using var row = cmd.ExecuteReader();
        if (!row.Read()) return null;
        if (row.GetString(3) != hash)
            throw new MarketReadException("REQUEST_CONFLICT", "요청 키를 다른 모의 운용에 사용할 수 없습니다.");
        return ReadRun(row);
    }

    internal StrategyRun? Run(Guid id)
    {
        using var db = Open();
        using var cmd = Command(db, null, $"SELECT {RunColumns} FROM StrategyRuns WHERE Id=$id", ("$id", Key(id)));
        using var rows = cmd.ExecuteReader();
        return rows.Read() ? ReadRun(rows) : null;
    }

    internal StrategyRun[] Runs(bool activeOnly = false, string? instrumentId = null)
    {
        using var db = Open();
        using var cmd = Command(db, null, $"""
            SELECT {RunColumns} FROM StrategyRuns WHERE ($active=0 OR State IN ('running','stopping'))
            AND ($instrument IS NULL OR InstrumentId=$instrument) ORDER BY Created DESC,rowid DESC LIMIT 200
            """, ("$active", activeOnly ? 1 : 0), ("$instrument", instrumentId));
        using var rows = cmd.ExecuteReader();
        var result = new List<StrategyRun>();
        while (rows.Read()) result.Add(ReadRun(rows));
        return result.ToArray();
    }

    internal StrategyRun[] Shadows(string instrumentId, Guid validationId)
    {
        using var db = Open();
        using var cmd = Command(db, null, $"""
            SELECT {RunColumns} FROM StrategyRuns
            WHERE Mode='shadow' AND InstrumentId=$id AND ValidationId=$validation
            ORDER BY Created DESC,rowid DESC
            """, ("$id", instrumentId), ("$validation", Key(validationId)));
        using var rows = cmd.ExecuteReader();
        var result = new List<StrategyRun>();
        while (rows.Read()) result.Add(ReadRun(rows));
        return result.ToArray();
    }

    internal bool HasOperationEvent(Guid runId, string key)
    {
        using var db = Open();
        using var cmd = Command(db, null, "SELECT 1 FROM StrategyRunEvents WHERE RunId=$run AND EventKey=$key",
            ("$run", Key(runId)), ("$key", key));
        return cmd.ExecuteScalar() is not null;
    }

    internal bool CommitRun(StrategyRun current, StrategyRunCheckpoint next, IReadOnlyList<OperationAudit> events,
        StrategyRunDefinition? successor = null)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        (next, events) = CheckPaperAccount(db, tx, current, next, events);
        using var update = Command(db, tx, """
            UPDATE StrategyRuns SET Revision=Revision+1,State=$state,Checkpoint=$body
            WHERE Id=$id AND Revision=$revision
            """, ("$id", Key(current.Definition.Id)), ("$state", next.State), ("$body", ResearchJson.Write(next)),
            ("$revision", current.Revision));
        if (update.ExecuteNonQuery() != 1) return false;
        foreach (var item in events)
        {
            using var insert = Command(db, tx, """
                INSERT OR IGNORE INTO StrategyRunEvents VALUES($run,$key,$kind,$at,$body)
                """, ("$run", Key(current.Definition.Id)), ("$key", item.Key), ("$kind", item.Kind),
                ("$at", Ticks(item.ObservedAtUtc ?? item.AtUtc)), ("$body", ResearchJson.Write(item)));
            if (insert.ExecuteNonQuery() != 1) return false;
        }
        if (successor is not null)
            InsertRun(db, tx, successor, new(Detail: "이전 전략 포지션 정리 후 교체", UpdatedAtUtc: successor.StartedAtUtc,
                Authorization: successor.InitialAuthorization));
        RecordPairEquity(db, tx, current, next, events);
        tx.Commit();
        return true;
    }

    internal StrategyRunReport? RunReport(Guid id, int limit = 100)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: true);
        StrategyRun? run;
        using (var get = Command(db, tx, $"SELECT {RunColumns} FROM StrategyRuns WHERE Id=$id", ("$id", Key(id))))
        using (var row = get.ExecuteReader()) run = row.Read() ? ReadRun(row) : null;
        if (run is null) return null;
        using var count = Command(db, tx, "SELECT count(*) FROM StrategyRunEvents WHERE RunId=$run AND Kind='fill'",
            ("$run", Key(id)));
        var fills = Convert.ToInt32(count.ExecuteScalar());
        using var cmd = Command(db, tx, """
            SELECT Body FROM StrategyRunEvents WHERE RunId=$run ORDER BY At DESC,rowid DESC LIMIT $limit
            """, ("$run", Key(id)), ("$limit", Math.Clamp(limit, 1, 200)));
        var rows = new List<OperationAudit>();
        using (var events = cmd.ExecuteReader())
            while (events.Read()) rows.Add(ResearchJson.Read<OperationAudit>(events.GetString(0)));
        return new(run, fills, rows.ToArray(),
            run.Definition.Mode == "paper" ? ReadPaperAccount(db, tx, run.Definition) : null);
    }

    internal (StrategyRunDefinition Run, OperationAudit Fill)[] OperationPaperFills(DateTimeOffset from, DateTimeOffset through)
    {
        using var db = Open();
        using var cmd = Command(db, null, """
            SELECT e.Body,r.Definition FROM StrategyRunEvents e JOIN StrategyRuns r ON e.RunId=r.Id
            WHERE e.Kind='fill' AND r.Mode='paper' AND e.At>=$from AND e.At<=$through
            ORDER BY e.At DESC,e.rowid DESC LIMIT 100
            """, ("$from", Ticks(from)), ("$through", Ticks(through)));
        using var rows = cmd.ExecuteReader();
        var fills = new List<(StrategyRunDefinition, OperationAudit)>();
        while (rows.Read()) fills.Add((ResearchJson.Read<StrategyRunDefinition>(rows.GetString(1)), ResearchJson.Read<OperationAudit>(rows.GetString(0))));
        fills.Reverse();
        return fills.ToArray();
    }

    internal (StrategyRunDefinition Run, OperationAudit Fill)[] OperationPaperPositions(DateTimeOffset asOf)
    {
        using var db = Open();
        using var cmd = Command(db, null, """
            WITH observed AS (
                SELECT RunId, Body, row_number() OVER (PARTITION BY RunId ORDER BY At DESC,rowid DESC) AS n
                FROM StrategyRunEvents WHERE Kind='fill' AND At<=$asOf
            )
            SELECT o.Body,r.Definition FROM observed o JOIN StrategyRuns r ON o.RunId=r.Id
            WHERE o.n=1 AND r.Mode='paper'
            """, ("$asOf", Ticks(asOf)));
        using var rows = cmd.ExecuteReader();
        var positions = new List<(StrategyRunDefinition, OperationAudit)>();
        while (rows.Read())
        {
            var fill = ResearchJson.Read<OperationAudit>(rows.GetString(0));
            if (fill.PositionAfter is not (null or 0))
                positions.Add((ResearchJson.Read<StrategyRunDefinition>(rows.GetString(1)), fill));
        }
        return positions.ToArray();
    }

    private static StrategyRun? FindOpenRun(SqliteConnection db, SqliteTransaction tx, StrategyRunDefinition definition)
    {
        using var cmd = Command(db, tx, $"""
            SELECT {RunColumns} FROM StrategyRuns WHERE Account=$account AND InstrumentId=$instrument AND Mode=$mode
            AND State IN ('running','stopping')
            """, ("$account", definition.Account), ("$instrument", definition.Target.InstrumentId), ("$mode", definition.Mode));
        using var rows = cmd.ExecuteReader();
        return rows.Read() ? ReadRun(rows) : null;
    }

    private static void InsertRun(SqliteConnection db, SqliteTransaction tx, StrategyRunDefinition definition, StrategyRunCheckpoint checkpoint)
    {
        if (definition.Mode == "paper") EnsurePaperAccount(db, tx, definition);
        using var cmd = Command(db, tx, """
            INSERT INTO StrategyRuns(Id,ValidationId,InstrumentId,Account,Mode,State,Created,Revision,Definition,Checkpoint)
            VALUES($id,$validation,$instrument,$account,$mode,$state,$at,0,$definition,$checkpoint)
            """, ("$id", Key(definition.Id)), ("$validation", Key(definition.ValidationId)), ("$instrument", definition.Target.InstrumentId),
            ("$account", definition.Account), ("$mode", definition.Mode), ("$state", checkpoint.State), ("$at", Ticks(definition.StartedAtUtc)),
            ("$definition", ResearchJson.Write(definition)), ("$checkpoint", ResearchJson.Write(checkpoint)));
        cmd.ExecuteNonQuery();
    }

    private static StrategyRun ReadRun(SqliteDataReader row) =>
        new(ResearchJson.Read<StrategyRunDefinition>(row.GetString(0)), row.GetInt32(1), ResearchJson.Read<StrategyRunCheckpoint>(row.GetString(2)));
}
