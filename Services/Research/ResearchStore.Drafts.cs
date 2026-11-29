namespace DumbTrader.Services;

internal sealed partial class ResearchStore
{
    internal void AddDraft(ResearchStrategyDraft draft, string source)
    {
        using var db = Open();
        InsertDraft(db, null, draft, source);
    }

    private static void InsertDraft(Microsoft.Data.Sqlite.SqliteConnection db, Microsoft.Data.Sqlite.SqliteTransaction? tx,
        ResearchStrategyDraft draft, string source)
    {
        using var insert = Command(db, tx, """
            INSERT INTO StrategyDrafts(Id,DecisionId,InstrumentId,SourceHash,Created,Body,Source)
            VALUES($id,$decision,$instrument,$hash,$at,$body,$source)
            """, ("$id", Key(draft.Id)), ("$decision", draft.DecisionId is { } id ? Key(id) : null),
            ("$instrument", draft.InstrumentId), ("$hash", draft.SourceHash), ("$at", Ticks(draft.CreatedAtUtc)),
            ("$body", ResearchJson.Write(draft)), ("$source", source));
        insert.ExecuteNonQuery();
    }

    internal ResearchStrategyDraft SubmitDraft(Guid client, string requestKey, string bodyHash, ResearchStrategyDraft draft, string source)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        var previous = FindSubmittedDraft(db, tx, client, requestKey, bodyHash);
        if (previous is not null) { tx.Commit(); return previous; }
        InsertDraft(db, tx, draft, source);
        using var link = Command(db, tx, "INSERT INTO ClientDraftRequests VALUES($client,$request,$hash,$draft)",
            ("$client", Key(client)), ("$request", requestKey), ("$hash", bodyHash), ("$draft", Key(draft.Id)));
        link.ExecuteNonQuery();
        tx.Commit();
        return draft;
    }

    internal ResearchStrategyDraft? FindSubmittedDraft(Guid client, string requestKey, string bodyHash)
    {
        using var db = Open();
        return FindSubmittedDraft(db, null, client, requestKey, bodyHash);
    }

    private static ResearchStrategyDraft? FindSubmittedDraft(Microsoft.Data.Sqlite.SqliteConnection db,
        Microsoft.Data.Sqlite.SqliteTransaction? tx, Guid client, string requestKey, string bodyHash)
    {
        using var read = Command(db, tx, """
            SELECT r.BodyHash,d.Body FROM ClientDraftRequests r JOIN StrategyDrafts d ON r.DraftId=d.Id
            WHERE r.ClientId=$client AND r.RequestKey=$request
            """, ("$client", Key(client)), ("$request", requestKey));
        using var row = read.ExecuteReader();
        if (!row.Read()) return null;
        if (row.GetString(0) != bodyHash)
            throw new MarketReadException("REQUEST_CONFLICT", "요청 키를 다른 본문에 사용할 수 없습니다.");
        return ResearchJson.Read<ResearchStrategyDraft>(row.GetString(1));
    }

    internal (ResearchStrategyDraft Draft, string Source)? Draft(Guid id)
    {
        using var db = Open();
        using var cmd = Command(db, null, "SELECT Body,Source FROM StrategyDrafts WHERE Id=$id", ("$id", Key(id)));
        using var row = cmd.ExecuteReader();
        return row.Read() ? (ResearchJson.Read<ResearchStrategyDraft>(row.GetString(0)), row.GetString(1)) : null;
    }

    internal ResearchStrategyDraft[] Drafts(int limit = 60)
    {
        using var db = Open();
        using var cmd = Command(db, null, "SELECT Body FROM StrategyDrafts ORDER BY Created DESC,rowid DESC LIMIT $limit",
            ("$limit", Math.Clamp(limit, 1, 200)));
        using var rows = cmd.ExecuteReader();
        var result = new List<ResearchStrategyDraft>();
        while (rows.Read()) result.Add(ResearchJson.Read<ResearchStrategyDraft>(rows.GetString(0)));
        return result.ToArray();
    }

    internal void SaveDraftReview(Guid id, DraftCodeReview review)
    {
        using var db = Open();
        using var cmd = Command(db, null, """
            INSERT INTO DraftReviews(DraftId,Hash,At,Body) VALUES($id,$hash,$at,$body)
            """, ("$id", Key(id)), ("$hash", review.SourceHash), ("$at", Ticks(review.ReviewedAtUtc)),
            ("$body", ResearchJson.Write(review)));
        cmd.ExecuteNonQuery();
    }

    internal DraftCodeReview? DraftReview(Guid id)
    {
        using var db = Open();
        using var cmd = Command(db, null, """
            SELECT Body FROM DraftReviews WHERE DraftId=$id ORDER BY At DESC,rowid DESC LIMIT 1
            """, ("$id", Key(id)));
        return cmd.ExecuteScalar() is string json ? ResearchJson.Read<DraftCodeReview>(json) : null;
    }

    internal ResearchDataset SaveDataset(ResearchDataset dataset)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        using (var save = Command(db, tx, """
               INSERT OR IGNORE INTO StrategyDatasets(Id,DraftId,Hash,Body) VALUES($id,$draft,$hash,$body)
               """, ("$id", Key(dataset.Id)), ("$draft", Key(dataset.DraftId)), ("$hash", dataset.Hash),
               ("$body", ResearchJson.Write(dataset))))
            save.ExecuteNonQuery();
        using var read = Command(db, tx, "SELECT Body FROM StrategyDatasets WHERE DraftId=$draft AND Hash=$hash",
            ("$draft", Key(dataset.DraftId)), ("$hash", dataset.Hash));
        var stored = ResearchJson.Read<ResearchDataset>((string)read.ExecuteScalar()!);
        tx.Commit();
        return stored;
    }

    internal ResearchDataset? Dataset(Guid id)
    {
        using var db = Open();
        using var read = Command(db, null, "SELECT Body FROM StrategyDatasets WHERE Id=$id", ("$id", Key(id)));
        return read.ExecuteScalar() is string json ? ResearchJson.Read<ResearchDataset>(json) : null;
    }

    internal bool ClaimFinalWindow(ResearchStrategyDraft draft, ResearchDataset dataset, DateTimeOffset start, DateTimeOffset end)
    {
        if (start < draft.InformationCutoffUtc || start >= end || end > dataset.AsOfUtc || draft.Id != dataset.DraftId)
            throw new InvalidOperationException("최종 검증 구간이 입력 가용 범위와 충돌합니다.");
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        using (var prior = Command(db, tx, """
                   SELECT 1 FROM SealedWindows WHERE InstrumentId=$instrument AND Interval=$interval
                       AND StartUtc<$end AND EndUtc>$start AND DatasetId<>$dataset LIMIT 1
                   """, ("$instrument", draft.InstrumentId), ("$interval", draft.Interval), ("$start", Ticks(start)),
                   ("$end", Ticks(end)), ("$dataset", Key(dataset.Id))))
            if (prior.ExecuteScalar() is not null) return false;
        using var add = Command(db, tx, """
            INSERT OR IGNORE INTO SealedWindows VALUES($dataset,$instrument,$interval,$start,$end)
            """, ("$dataset", Key(dataset.Id)), ("$instrument", draft.InstrumentId), ("$interval", draft.Interval),
            ("$start", Ticks(start)), ("$end", Ticks(end)));
        add.ExecuteNonQuery();
        tx.Commit();
        return true;
    }

    internal void SaveValidation(ResearchValidation validation)
    {
        using var db = Open();
        using var cmd = Command(db, null, """
            INSERT OR IGNORE INTO StrategyValidations VALUES($id,$draft,$dataset,$at,$body)
            """, ("$id", Key(validation.Id)), ("$draft", Key(validation.DraftId)), ("$dataset", Key(validation.DatasetId)),
            ("$at", Ticks(validation.CreatedAtUtc)), ("$body", ResearchJson.Write(validation)));
        cmd.ExecuteNonQuery();
    }

    internal ResearchValidation? Validation(Guid draft, Guid? dataset = null)
    {
        using var db = Open();
        using var cmd = Command(db, null, """
            SELECT Body FROM StrategyValidations WHERE DraftId=$draft AND ($dataset IS NULL OR DatasetId=$dataset)
            ORDER BY Created DESC,rowid DESC LIMIT 1
            """, ("$draft", Key(draft)), ("$dataset", dataset is { } id ? Key(id) : null));
        return cmd.ExecuteScalar() is string json ? ResearchJson.Read<ResearchValidation>(json) : null;
    }
}
