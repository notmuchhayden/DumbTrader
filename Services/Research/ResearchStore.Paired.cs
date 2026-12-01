using Microsoft.Data.Sqlite;

namespace DumbTrader.Services;

internal sealed record PaperPair(Guid Id, StrategyRunDefinition A, StrategyRunDefinition B, string DatasetHash,
    DateTimeOffset RequestedUtc, string State)
{
    public string PriceSource { get; init; } = "시세 서비스 완성봉 / 거래소 시각 체결 틱";
    public string ValidationPolicy { get; init; } = ResearchReplay.PolicyVersion;
    public string PaperPolicy { get; init; } = PaperExecution.PolicyVersion;
    public DateTimeOffset? ActivatedUtc { get; init; }
    public DateTimeOffset? EndedUtc { get; init; }
    public string Caption => $"{A.Target.Instrument.Symbol} · {RequestedUtc.ToLocalTime():MM/dd HH:mm} · {State switch { "waiting" => "두 자리 대기", "running" => "진행 중", "stopping" => "청산 중", _ => "종료" }}";
}
internal sealed record PairVerdict(Guid Id, string Action, DateTimeOffset Completed, DateTimeOffset Expires, bool Incomplete);

internal sealed partial class ResearchStore
{
    private static void CreatePairSchema(SqliteConnection db, SqliteTransaction tx)
    {
        using var cmd = Command(db, tx, """
            CREATE TABLE IF NOT EXISTS PaperPairs(Id TEXT PRIMARY KEY, Created INTEGER NOT NULL, State TEXT NOT NULL, Body TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS IX_PaperPairs_State ON PaperPairs(State,Created);
            CREATE INDEX IF NOT EXISTS IX_Jobs_PairVersion ON Jobs(Subject,json_extract(Payload,'$.signal.strategyVersion'),AsOfTicks)
                WHERE Kind='signal' AND json_valid(Payload);
            CREATE TABLE IF NOT EXISTS PairEquities(RunId TEXT NOT NULL, At INTEGER NOT NULL, Equity REAL NOT NULL);
            CREATE INDEX IF NOT EXISTS IX_PairEquities_RunTime ON PairEquities(RunId, At);
            CREATE TABLE IF NOT EXISTS PairAiCosts(PairId TEXT NOT NULL, Day TEXT NOT NULL, Amount REAL NOT NULL, PRIMARY KEY(PairId,Day));
            """);
        cmd.ExecuteNonQuery();
    }

    internal PaperPair CreatePair(PaperPair proposal)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        if (ReadPair(db, tx, proposal.Id) is { } existing)
        {
            if (existing.A.ValidationId != proposal.A.ValidationId ||
                existing.A.Pair!.ThroughUtc != proposal.A.Pair!.ThroughUtc)
                throw new InvalidOperationException("같은 실험 ID에 다른 조건이 등록되어 있습니다.");
            return existing;
        }
        foreach (var arm in new[] { proposal.A, proposal.B })
        {
            using var alias = Command(db, tx, "SELECT 1 FROM PaperAccounts WHERE Alias=$a", ("$a", arm.Account));
            if (alias.ExecuteScalar() is not null) throw new InvalidOperationException("실험에 필요한 독립 모의 계정 별칭이 이미 사용 중입니다.");
        }
        using (var add = Command(db, tx, "INSERT INTO PaperPairs VALUES($id,$at,'waiting',$body)",
            ("$id", Key(proposal.Id)), ("$at", Ticks(proposal.RequestedUtc)), ("$body", ResearchJson.Write(proposal))))
            add.ExecuteNonQuery();
        PromotePairs(db, tx, proposal.RequestedUtc);
        var result = ReadPair(db, tx, proposal.Id)!;
        tx.Commit();
        return result;
    }

    private static PaperPair? ReadPair(SqliteConnection db, SqliteTransaction tx, Guid id)
    {
        using var cmd = Command(db, tx, "SELECT Body,State FROM PaperPairs WHERE Id=$id", ("$id", Key(id)));
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ResearchJson.Read<PaperPair>(reader.GetString(0)) with { State = reader.GetString(1) } : null;
    }

    internal PaperPair? Pair(Guid id)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: true);
        return ReadPair(db, tx, id);
    }

    internal PaperPair[] Pairs()
    {
        using var db = Open();
        using var cmd = Command(db, null, "SELECT Body,State FROM PaperPairs ORDER BY Created DESC,Id");
        using var rows = cmd.ExecuteReader();
        var result = new List<PaperPair>();
        while (rows.Read()) result.Add(ResearchJson.Read<PaperPair>(rows.GetString(0)) with { State = rows.GetString(1) });
        return result.ToArray();
    }

    internal StrategyRun[] QualifiedPairPilots()
    {
        using var db = Open();
        using var cmd = Command(db, null, $"SELECT {RunColumns} FROM StrategyRuns WHERE Mode='shadow' ORDER BY Created DESC,rowid DESC");
        using var rows = cmd.ExecuteReader();
        var runs = new List<StrategyRun>();
        while (rows.Read())
        {
            var run = ReadRun(rows);
            if (new StrategyRunReport(run, 0, []).ShadowQualified) runs.Add(run);
        }
        return runs.DistinctBy(r => r.Definition.ValidationId).ToArray();
    }

    internal void RefreshPairs(DateTimeOffset now)
    {
        using var db = Open();
        using var find = Command(db, null, "SELECT 1 FROM PaperPairs WHERE State IN ('waiting','running','stopping') LIMIT 1");
        if (find.ExecuteScalar() is null) return;
        using var tx = db.BeginTransaction(deferred: false);
        var due = new List<Guid>();
        using (var cmd = Command(db, tx, "SELECT Body FROM PaperPairs WHERE State='running'"))
        using (var rows = cmd.ExecuteReader())
            while (rows.Read())
            {
                var pair = ResearchJson.Read<PaperPair>(rows.GetString(0));
                if (pair.A.Pair!.ThroughUtc <= now) due.Add(pair.Id);
            }
        foreach (var id in due) StopPair(db, tx, id, now);
        PromotePairs(db, tx, now);
        tx.Commit();
    }

    private static void PromotePairs(SqliteConnection db, SqliteTransaction tx, DateTimeOffset now)
    {
        using var occupied = Command(db, tx, "SELECT COUNT(*) FROM StrategyRuns WHERE State IN ('running','stopping')");
        var slots = 12 - Convert.ToInt32(occupied.ExecuteScalar());
        var waiting = new List<PaperPair>();
        using (var cmd = Command(db, tx, "SELECT Body FROM PaperPairs WHERE State='waiting' ORDER BY Created,rowid"))
        using (var rows = cmd.ExecuteReader())
            while (rows.Read()) waiting.Add(ResearchJson.Read<PaperPair>(rows.GetString(0)));
        foreach (var proposal in waiting)
        {
            var state = "stopped";
            var pair = proposal;
            if (proposal.A.Pair!.ThroughUtc > now)
            {
                if (slots < 2) continue;
                pair = proposal with { A = proposal.A with { StartedAtUtc = now }, B = proposal.B with { StartedAtUtc = now }, ActivatedUtc = now };
                var checkpoint = new StrategyRunCheckpoint(UpdatedAtUtc: now, Detail: "첫 공통 신호 대기");
                InsertRun(db, tx, pair.A, checkpoint);
                InsertRun(db, tx, pair.B, checkpoint);
                slots -= 2;
                state = "running";
            }
            if (state == "stopped") pair = pair with { EndedUtc = pair.A.Pair!.ThroughUtc };
            using var save = Command(db, tx, "UPDATE PaperPairs SET State=$state, Body=$body WHERE Id=$id",
                ("$id", Key(pair.Id)), ("$body", ResearchJson.Write(pair)), ("$state", state));
            save.ExecuteNonQuery();
        }
    }

    internal void StopPair(Guid id, DateTimeOffset now)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        StopPair(db, tx, id, now);
        tx.Commit();
    }

    private static void StopPair(SqliteConnection db, SqliteTransaction tx, Guid id, DateTimeOffset now)
    {
        var pair = ReadPair(db, tx, id) ?? throw new InvalidOperationException("실험이 없습니다.");
        if (pair.State == "stopped") return;
        var draining = false;
        foreach (var arm in new[] { pair.A, pair.B })
        {
            using var get = Command(db, tx, $"SELECT {RunColumns} FROM StrategyRuns WHERE Id=$id", ("$id", Key(arm.Id)));
            StrategyRun? run;
            using (var row = get.ExecuteReader()) run = row.Read() ? ReadRun(row) : null;
            if (run is null || run.Checkpoint.State == "stopped") continue;
            var open = (run.Checkpoint.Position?.Quantity ?? 0) != 0;
            draining |= open;
            var next = run.Checkpoint with { State = open ? "stopping" : "stopped", AwaitingDecision = null,
                Order = run.Checkpoint.Order is { ExitOnly: true } exit ? exit : null, UpdatedAtUtc = now, Detail = open ? "실험 종료 · 청산 대기" : "실험 종료" };
            using var update = Command(db, tx, "UPDATE StrategyRuns SET Revision=Revision+1, State=$state,Checkpoint=$body WHERE Id=$id",
                ("$state", next.State), ("$body", ResearchJson.Write(next)), ("$id", Key(arm.Id)));
            update.ExecuteNonQuery();
            if (arm.Pair?.Arm == "B") RecordMissedOrigins(db, tx, run, null, now);
            var pending = run.Checkpoint.AwaitingDecision ?? (run.Checkpoint.Order is { ExitOnly: false } entry ? entry : null);
            var audit = new OperationAudit(Guid.NewGuid(), "pair/stop", "control", now, null, pending?.Action,
                "entry_stopped", OrderId: pending?.Id) { OriginId = pending?.OriginId };
            using var log = Command(db, tx, "INSERT OR IGNORE INTO StrategyRunEvents VALUES($id,$key,'control',$at,$body)",
                ("$id", Key(arm.Id)), ("$key", audit.Key), ("$at", Ticks(now)), ("$body", ResearchJson.Write(audit)));
            log.ExecuteNonQuery();
        }
        using var finish = Command(db, tx, "UPDATE PaperPairs SET State=$state,Body=$body WHERE Id=$id",
            ("$state", draining ? "stopping" : "stopped"), ("$id", Key(id)),
            ("$body", ResearchJson.Write(pair with { EndedUtc = draining ? null : now })));
        finish.ExecuteNonQuery();
    }

    private static void RecordPairEquity(SqliteConnection db, SqliteTransaction tx, StrategyRun run, StrategyRunCheckpoint next, IReadOnlyList<OperationAudit> events)
    {
        if (run.Definition.Pair is not { } membership) return;
        if (membership.Arm == "B" && next.LastBar is { } latest && latest.OpensAtUtc != run.Checkpoint.LastBar?.OpensAtUtc)
            RecordMissedOrigins(db, tx, run, latest.OpensAtUtc, next.UpdatedAtUtc!.Value);
        if (next.Position is { MarkPrice: { } price } pos && next.UpdatedAtUtc is { } at &&
            (events.Any(item => item.Kind is "signal" or "fill") || next.State == "stopped"))
        {
            using var save = Command(db, tx, "INSERT OR REPLACE INTO PairEquities VALUES($id,$at,$equity)",
                ("$id", Key(run.Definition.Id)), ("$at", Ticks(at)),
                ("$equity", PaperExecution.Equity(run.Definition.Target.Instrument, run.Definition.Policy, pos, price)));
            save.ExecuteNonQuery();
        }
        if (next.State == "stopped")
        {
            using var finish = Command(db, tx, """
                UPDATE PaperPairs SET State='stopped', Body=json_set(Body,'$.endedUtc',$end) WHERE Id=$id AND State='stopping' AND NOT EXISTS(
                  SELECT 1 FROM StrategyRuns WHERE json_extract(Definition,'$.pair.experimentId')=$guid AND State!='stopped')
                """, ("$id", Key(membership.ExperimentId)), ("$guid", membership.ExperimentId.ToString("D")),
                ("$end", next.UpdatedAtUtc?.ToString("O")));
            finish.ExecuteNonQuery();
        }
    }

    private static void RecordMissedOrigins(SqliteConnection db, SqliteTransaction tx, StrategyRun arm,
        DateTimeOffset? nextBarOpen, DateTimeOffset observed)
    {
        // A may commit an original immediately before a crash. Once B has moved past its bar,
        // retain that opportunity and the missed observation without synthesizing a historical fill.
        var missed = new List<OperationAudit>();
        using (var query = Command(db, tx, """
            SELECT e.Body FROM StrategyRunEvents e WHERE e.RunId=$a AND e.Kind='opportunity' AND e.At>=$after AND e.At<=$now
            AND NOT EXISTS(SELECT 1 FROM StrategyRunEvents ack WHERE ack.RunId=$b AND ack.At>=e.At
                AND json_extract(ack.Body,'$.originId')=json_extract(e.Body,'$.id'))
            ORDER BY e.At,e.rowid
            """, ("$a", Key(arm.Definition.Pair!.ControlRunId)), ("$b", Key(arm.Definition.Id)),
            ("$after", Ticks(arm.Checkpoint.LastBar?.OpensAtUtc ?? arm.Definition.StartedAtUtc)), ("$now", Ticks(observed))))
        using (var reader = query.ExecuteReader())
            while (reader.Read())
            {
                var original = ResearchJson.Read<OperationAudit>(reader.GetString(0));
                if (nextBarOpen is null || original.BarAtUtc < nextBarOpen) missed.Add(original);
            }
        foreach (var original in missed)
        {
            var gap = new OperationAudit(Guid.NewGuid(), $"missed/{original.Id:N}", "order", observed, original.BarAtUtc,
                original.Action, "pair_gap", original.Quantity, Detail: "같은 완성봉의 B 관측 누락") { OriginId = original.Id };
            using var write = Command(db, tx, "INSERT OR IGNORE INTO StrategyRunEvents VALUES($b,$key,'order',$at,$body)",
                ("$b", Key(arm.Definition.Id)), ("$key", gap.Key), ("$at", Ticks(observed)), ("$body", ResearchJson.Write(gap)));
            write.ExecuteNonQuery();
        }
    }

    internal OperationAudit? PairObservation(Guid control, string key)
    {
        using var db = Open();
        using var cmd = Command(db, null, "SELECT Body FROM StrategyRunEvents WHERE RunId=$run AND EventKey=$key",
            ("$run", Key(control)), ("$key", key));
        return cmd.ExecuteScalar() is string body ? ResearchJson.Read<OperationAudit>(body) : null;
    }

    internal ObservedSignal[] RecentPairSignals(DateTimeOffset now)
    {
        using var db = Open();
        using var cmd = Command(db, null, """
            SELECT e.Body,r.Definition FROM StrategyRuns r JOIN StrategyRunEvents e ON e.RunId=r.Id
            WHERE r.State='running' AND json_extract(r.Definition,'$.pair.arm')='A'
              AND e.Kind='opportunity' AND e.At>$from AND e.At<=$now ORDER BY e.At,e.rowid
            """, ("$from", Ticks(now.AddMinutes(-4))), ("$now", Ticks(now)));
        using var rows = cmd.ExecuteReader();
        var result = new List<ObservedSignal>();
        while (rows.Read())
        {
            var e = ResearchJson.Read<OperationAudit>(rows.GetString(0));
            var arm = ResearchJson.Read<StrategyRunDefinition>(rows.GetString(1));
            result.Add(new(e.Id, arm.Target.Instrument.Market, arm.Target.Instrument.Symbol, e.AtUtc,
                arm.Mode, e.Action!, e.Quantity, arm.SourceHash));
        }
        return result.ToArray();
    }

    internal PairVerdict? PairDecision(StrategyRunDefinition arm, DateTimeOffset signal, DateTimeOffset asOf)
    {
        using var db = Open();
        using var cmd = Command(db, null, """
            SELECT d.DecisionId,d.Completed,d.Body FROM Jobs j JOIN Decisions d ON d.JobId=j.Id
            WHERE j.Kind='signal' AND j.Subject=$instrument AND json_valid(j.Payload)
              AND json_extract(j.Payload,'$.signal.strategyVersion')=$hash AND j.AsOfTicks<=$signal AND d.Completed<=$now
              AND json_extract(j.Payload,'$.signal.market')=$market AND json_extract(j.Payload,'$.signal.symbol')=$symbol
            UNION ALL
            SELECT d.DecisionId,d.Completed,d.Body FROM Decisions d JOIN Jobs j ON j.Id=d.JobId
            WHERE d.DecisionId=$draftDecision AND d.Completed<=$now AND j.AsOfTicks<=$signal
            ORDER BY 2 DESC,1 DESC
            """, ("$now", Ticks(asOf)), ("$signal", Ticks(signal)), ("$draftDecision", arm.Pair!.DraftDecisionId is { } id ? Key(id) : null),
            ("$instrument", arm.Target.InstrumentId), ("$hash", arm.SourceHash), ("$market", arm.Target.Instrument.Market),
            ("$symbol", arm.Target.Instrument.Symbol));
        using var rows = cmd.ExecuteReader();
        while (rows.Read())
        {
            var result = ResearchJson.Read<ResearchAnalysisResult>(rows.GetString(2));
            if (result.Judgments.FirstOrDefault(j => j.InstrumentId == arm.Target.InstrumentId) is { } j)
                return new(Guid.Parse(rows.GetString(0)), j.Action, new(rows.GetInt64(1), TimeSpan.Zero), j.ValidUntilUtc, j.MissingInputs.Length > 0);
        }
        return null;
    }
}
