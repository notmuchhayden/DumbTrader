using System.Globalization;
using System.IO;
using Microsoft.Data.Sqlite;

namespace DumbTrader.Services;

internal sealed partial class ResearchStore
{
    private readonly string _connectionString;
    private readonly Lazy<bool> _initialized;

    public ResearchStore(string path)
    {
        var full = Path.GetFullPath(path);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = full, DefaultTimeout = 3, ForeignKeys = true
        }.ToString();
        _initialized = new(() => Initialize(full));
    }

    private bool Initialize(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var db = Connect();
        using (var wal = Command(db, null, "PRAGMA journal_mode = WAL")) wal.ExecuteScalar();
        using var tx = db.BeginTransaction(deferred: false);
        var version = Convert.ToInt32(Command(db, tx, "PRAGMA user_version").ExecuteScalar(), CultureInfo.InvariantCulture);
        if (version > 13) throw new InvalidOperationException("지원하지 않는 AI 운용 DB 버전입니다.");
        if (version == 0)
        {
            using var schema = Command(db, tx, """
                CREATE TABLE IF NOT EXISTS Evidence (
                    EvidenceId TEXT PRIMARY KEY, SourceId TEXT NOT NULL, ExternalId TEXT NOT NULL,
                    Subject TEXT NOT NULL, Received INTEGER NOT NULL, Published INTEGER,
                    Revision INTEGER NOT NULL, Digest TEXT NOT NULL, Body TEXT NOT NULL,
                    UNIQUE(SourceId, ExternalId, Revision)
                );
                CREATE INDEX IF NOT EXISTS IX_Evidence_Received ON Evidence(Received);
                CREATE INDEX IF NOT EXISTS IX_Evidence_Subject ON Evidence(Subject, Received);
                CREATE TABLE IF NOT EXISTS SourceState (
                    Id TEXT PRIMARY KEY, State TEXT NOT NULL, LocalDay TEXT NOT NULL, Calls INTEGER NOT NULL,
                    Failures INTEGER NOT NULL, LastSuccess INTEGER, NextAttempt INTEGER NOT NULL, Lease TEXT
                );
                CREATE TABLE IF NOT EXISTS Jobs (
                    Id TEXT PRIMARY KEY, Cause TEXT NOT NULL UNIQUE, Kind TEXT NOT NULL, Subject TEXT NOT NULL,
                    AsOfTicks INTEGER NOT NULL, Expires INTEGER NOT NULL, Available INTEGER NOT NULL,
                    State TEXT NOT NULL, Attempts INTEGER NOT NULL DEFAULT 0, Priority INTEGER NOT NULL,
                    LeaseUntil INTEGER, Lease TEXT, Payload TEXT NOT NULL, Error TEXT
                );
                CREATE INDEX IF NOT EXISTS IX_Jobs_Dispatch ON Jobs(State, Available, Priority);
                CREATE TABLE IF NOT EXISTS JobAttempts (
                    JobId TEXT NOT NULL REFERENCES Jobs(Id), Attempt INTEGER NOT NULL, Model TEXT,
                    Effort TEXT, Started INTEGER NOT NULL, Prompt TEXT NOT NULL, PromptHash TEXT NOT NULL, Response TEXT,
                    PRIMARY KEY(JobId, Attempt)
                );
                CREATE TABLE IF NOT EXISTS Decisions (
                    DecisionId TEXT PRIMARY KEY, JobId TEXT NOT NULL UNIQUE REFERENCES Jobs(Id),
                    Completed INTEGER NOT NULL, Body TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS IX_Decisions_Completed ON Decisions(Completed);
                CREATE TABLE IF NOT EXISTS DailyMemory (
                    Day TEXT NOT NULL, Revision INTEGER NOT NULL, Status TEXT NOT NULL, Hash TEXT NOT NULL,
                    PreviousHash TEXT, Body TEXT NOT NULL, AsOfTicks INTEGER NOT NULL, InputHash TEXT,
                    PRIMARY KEY(Day, Revision)
                );
                PRAGMA user_version = 1;
                """);
            schema.ExecuteNonQuery();
        }
        if (version < 2)
        {
            using var schema = Command(db, tx, """
                CREATE TABLE IF NOT EXISTS PaperFills (
                    EventId TEXT PRIMARY KEY, RunId TEXT NOT NULL, Market TEXT NOT NULL, Symbol TEXT NOT NULL,
                    Observed INTEGER NOT NULL, Body TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS IX_PaperFills_Observed ON PaperFills(Observed);
                PRAGMA user_version = 2;
                """);
            schema.ExecuteNonQuery();
        }
        if (version < 3)
        {
            using var schema = Command(db, tx, """
                CREATE TABLE IF NOT EXISTS StrategyDrafts (
                    Id TEXT PRIMARY KEY, DecisionId TEXT REFERENCES Decisions(DecisionId), InstrumentId TEXT NOT NULL,
                    SourceHash TEXT NOT NULL, Created INTEGER NOT NULL, Body TEXT NOT NULL, Source TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS DraftReviews (
                    DraftId TEXT NOT NULL REFERENCES StrategyDrafts(Id), Hash TEXT NOT NULL, At INTEGER NOT NULL, Body TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS IX_DraftReviews_Draft ON DraftReviews(DraftId,At);
                CREATE TABLE IF NOT EXISTS StrategyDatasets (
                    Id TEXT PRIMARY KEY, DraftId TEXT NOT NULL REFERENCES StrategyDrafts(Id), Hash TEXT NOT NULL,
                    Body TEXT NOT NULL, UNIQUE(DraftId,Hash)
                );
                CREATE TABLE IF NOT EXISTS SealedWindows (
                    DatasetId TEXT PRIMARY KEY REFERENCES StrategyDatasets(Id), InstrumentId TEXT NOT NULL,
                    Interval TEXT NOT NULL, StartUtc INTEGER NOT NULL, EndUtc INTEGER NOT NULL
                );
                CREATE INDEX IF NOT EXISTS IX_SealedWindows_Target ON SealedWindows(InstrumentId,Interval,StartUtc,EndUtc);
                CREATE TABLE IF NOT EXISTS StrategyValidations (
                    Id TEXT PRIMARY KEY, DraftId TEXT NOT NULL REFERENCES StrategyDrafts(Id),
                    DatasetId TEXT NOT NULL UNIQUE REFERENCES StrategyDatasets(Id), Created INTEGER NOT NULL, Body TEXT NOT NULL
                );
                PRAGMA user_version = 3;
                """);
            schema.ExecuteNonQuery();
        }
        if (version < 4)
        {
            using var schema = Command(db, tx, """
                CREATE TABLE IF NOT EXISTS ClientDraftRequests (
                    ClientId TEXT NOT NULL, RequestKey TEXT NOT NULL, BodyHash TEXT NOT NULL,
                    DraftId TEXT NOT NULL REFERENCES StrategyDrafts(Id), PRIMARY KEY(ClientId,RequestKey)
                );
                CREATE TABLE IF NOT EXISTS BacktestJobResults (
                    JobId TEXT PRIMARY KEY REFERENCES Jobs(Id), ValidationId TEXT NOT NULL REFERENCES StrategyValidations(Id)
                );
                PRAGMA user_version = 4;
                """);
            schema.ExecuteNonQuery();
        }
        if (version < 5)
        {
            using var schema = Command(db, tx, """
                CREATE TABLE IF NOT EXISTS StrategyRuns (
                    Id TEXT PRIMARY KEY, ValidationId TEXT NOT NULL REFERENCES StrategyValidations(Id), InstrumentId TEXT NOT NULL,
                    Account TEXT NOT NULL, Mode TEXT NOT NULL, State TEXT NOT NULL, Created INTEGER NOT NULL,
                    Revision INTEGER NOT NULL, Definition TEXT NOT NULL, Checkpoint TEXT NOT NULL
                );
                CREATE UNIQUE INDEX IF NOT EXISTS IX_StrategyRuns_Active
                ON StrategyRuns(Account,InstrumentId,Mode) WHERE State IN ('running','stopping');
                CREATE TABLE IF NOT EXISTS StrategyRunEvents (
                    RunId TEXT NOT NULL REFERENCES StrategyRuns(Id), EventKey TEXT NOT NULL,
                    Kind TEXT NOT NULL, At INTEGER NOT NULL, Body TEXT NOT NULL, PRIMARY KEY(RunId,EventKey)
                );
                CREATE INDEX IF NOT EXISTS IX_StrategyRunEvents_At ON StrategyRunEvents(At);
                PRAGMA user_version = 5;
                """);
            schema.ExecuteNonQuery();
        }
        if (version < 6)
        {
            using var schema = Command(db, tx, """
                CREATE TABLE IF NOT EXISTS StrategyRunRequests (
                    ClientId TEXT NOT NULL, RequestKey TEXT NOT NULL, BodyHash TEXT NOT NULL,
                    RunId TEXT NOT NULL REFERENCES StrategyRuns(Id), PRIMARY KEY(ClientId,RequestKey)
                );
                PRAGMA user_version = 6;
                """);
            schema.ExecuteNonQuery();
        }
        if (version < 7)
        {
            using var schema = Command(db, tx, """
                CREATE TABLE IF NOT EXISTS AutomatedStrategyPlans (
                    Id TEXT PRIMARY KEY, DecisionId TEXT NOT NULL REFERENCES Decisions(DecisionId),
                    InstrumentId TEXT NOT NULL, State TEXT NOT NULL, Due INTEGER NOT NULL, Body TEXT NOT NULL,
                    UNIQUE(DecisionId,InstrumentId)
                );
                CREATE INDEX IF NOT EXISTS IX_AutomatedStrategyPlans_Due ON AutomatedStrategyPlans(State,Due);
                PRAGMA user_version = 7;
                """);
            schema.ExecuteNonQuery();
        }
        if (version < 8)
        {
            using var schema = Command(db, tx, """
                CREATE TABLE IF NOT EXISTS PaperAccounts (
                    Owner TEXT NOT NULL, Alias TEXT NOT NULL, Currency TEXT NOT NULL, Capital REAL NOT NULL,
                    PRIMARY KEY(Owner,Alias,Currency)
                );
                CREATE INDEX IF NOT EXISTS IX_StrategyRuns_AccountMode ON StrategyRuns(Account,Mode);
                INSERT OR IGNORE INTO PaperAccounts(Owner,Alias,Currency,Capital)
                SELECT coalesce(json_extract(Definition,'$.owner'),''),
                       Account,upper(trim(json_extract(Definition,'$.target.instrument.currency'))),
                       min(json_extract(Definition,'$.policy.capital'))
                FROM StrategyRuns WHERE Mode='paper'
                GROUP BY 1,2,3;
                PRAGMA user_version = 8;
                """);
            schema.ExecuteNonQuery();
        }
        if (version < 9)
        {
            using var schema = Command(db, tx, """
                CREATE TABLE IF NOT EXISTS ReviewedOrders (
                    Id TEXT PRIMARY KEY, Cause TEXT NOT NULL UNIQUE, Account TEXT NOT NULL, Instrument TEXT NOT NULL,
                    TradeDay TEXT NOT NULL, Session TEXT NOT NULL, State TEXT NOT NULL, Changed INTEGER NOT NULL,
                    BodyHash TEXT NOT NULL, Body TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS IX_ReviewedOrders_Account ON ReviewedOrders(Account,State,Changed);
                PRAGMA user_version = 9;
                """);
            schema.ExecuteNonQuery();
        }
        if (version < 10)
        {
            using var schema = Command(db, tx, """
                CREATE TABLE IF NOT EXISTS ReviewedOrderEvents (
                    Id INTEGER PRIMARY KEY, IntentId TEXT NOT NULL REFERENCES ReviewedOrders(Id),
                    At INTEGER NOT NULL, Body TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS IX_ReviewedOrderEvents_Intent ON ReviewedOrderEvents(IntentId,Id);
                INSERT INTO ReviewedOrderEvents(IntentId,At,Body)
                SELECT Id,Changed,json_object('atUtc',json_extract(Body,'$.changedAtUtc'),'state',State,
                    'filled',json_extract(Body,'$.filled'),'remaining',json_extract(Body,'$.remaining'),
                    'brokerNumber',json_extract(Body,'$.brokerNumber'),'detail',json_extract(Body,'$.detail'))
                FROM ReviewedOrders r WHERE NOT EXISTS(SELECT 1 FROM ReviewedOrderEvents e WHERE e.IntentId=r.Id);
                PRAGMA user_version = 10;
                """);
            schema.ExecuteNonQuery();
        }
        if (version < 11)
        {
            CreateExecutionLedgerSchema(db, tx);
            CreatePairSchema(db, tx);
            InitializePortfolioSql(db, tx);
            CreateFilterSchema(db, tx);
            using var migrated = Command(db, tx, "PRAGMA user_version = 11");
            migrated.ExecuteNonQuery();
        }
        if (version < 12)
        {
            CreateDatedTermsSchema(db, tx);
            using var migration = Command(db, tx, """
                CREATE TABLE IF NOT EXISTS PerformanceFeedGaps(Market TEXT, Symbol TEXT, Started INTEGER,
                    Ended INTEGER NOT NULL, Lost INTEGER NOT NULL, PRIMARY KEY(Market,Symbol,Started));
                PRAGMA user_version = 12;
                """);
            migration.ExecuteNonQuery();
        }
        if (version < 13)
        {
            using var migration = Command(db, tx, """
                CREATE TABLE IF NOT EXISTS BrokerQueryEvidence (
                    Id TEXT PRIMARY KEY, JobId TEXT NOT NULL REFERENCES Jobs(Id), Body TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS BrokerJobCalls (
                    Id INTEGER PRIMARY KEY, JobId TEXT NOT NULL REFERENCES Jobs(Id), Kind TEXT NOT NULL, Started INTEGER NOT NULL
                );
                CREATE INDEX IF NOT EXISTS IX_BrokerJobCalls_Job ON BrokerJobCalls(JobId,Kind);
                CREATE INDEX IF NOT EXISTS IX_BrokerJobCalls_Started ON BrokerJobCalls(Started,Kind);
                PRAGMA user_version = 13;
                """);
            migration.ExecuteNonQuery();
        }
        tx.Commit();
        return true;
    }

    private SqliteConnection Connect()
    {
        var db = new SqliteConnection(_connectionString);
        try { db.Open(); return db; }
        catch { db.Dispose(); throw; }
    }

    private SqliteConnection Open()
    {
        _ = _initialized.Value;
        return Connect();
    }

    private static long Ticks(DateTimeOffset value) => value.UtcTicks;
    private static DateTimeOffset At(long ticks) => new(ticks, TimeSpan.Zero);
    private static string DayKey(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static string Key(Guid id) => id.ToString("N");
    private static object DbValue(object? value) => value ?? DBNull.Value;

    private static SqliteCommand Command(SqliteConnection db, SqliteTransaction? tx, string sql,
        params (string Name, object? Value)[] parameters)
    {
        var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, DbValue(value));
        return command;
    }

    internal ResearchObservation? FindEvidence(string id)
    {
        using var db = Open();
        using var cmd = Command(db, null, "SELECT Body FROM Evidence WHERE EvidenceId=$id", ("$id", id));
        return cmd.ExecuteScalar() is string json ? ResearchJson.Read<ResearchObservation>(json) : null;
    }

    internal IReadOnlyList<ResearchObservation> EvidenceAsOf(DateTimeOffset cutoff, DateTimeOffset since,
        bool requireExactPublication, string? subject = null, int limit = 100)
    {
        using var db = Open();
        using var cmd = Command(db, null, """
            SELECT Body FROM (
                SELECT Body, Received, ROW_NUMBER() OVER
                    (PARTITION BY SourceId, ExternalId ORDER BY Received DESC, Revision DESC) AS Rank
                FROM Evidence
                WHERE Received >= $since AND Received <= $at
                  AND (Published IS NULL OR Published <= $at)
                  AND ($exact = 0 OR Published IS NOT NULL)
                  AND ($subject IS NULL OR Subject = $subject OR Subject LIKE 'Macro/%')
            ) WHERE Rank=1 ORDER BY Received DESC, Body LIMIT $limit
            """, ("$since", Ticks(since)), ("$at", Ticks(cutoff)), ("$exact", requireExactPublication ? 1 : 0),
            ("$subject", subject), ("$limit", Math.Clamp(limit, 1, 500)));
        using var rows = cmd.ExecuteReader();
        var result = new List<ResearchObservation>();
        while (rows.Read()) result.Add(ResearchJson.Read<ResearchObservation>(rows.GetString(0)));
        return result;
    }

    internal Guid? ClaimSource(string id, DateOnly day, DateTimeOffset now, TimeSpan lease, int requestBudget, int plannedCalls = 1)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        using (var insert = Command(db, tx, """
            INSERT OR IGNORE INTO SourceState VALUES($id, 'waiting', $day, 0, 0, NULL, 0, NULL)
            """, ("$id", id), ("$day", DayKey(day)))) insert.ExecuteNonQuery();
        var token = Guid.NewGuid();
        using var claim = Command(db, tx, """
            UPDATE SourceState SET State='running', Calls=CASE WHEN LocalDay=$day THEN Calls+$calls ELSE $calls END,
                LocalDay=$day, NextAttempt=$until, Lease=$token
            WHERE Id=$id AND NextAttempt<=$now AND (CASE WHEN LocalDay=$day THEN Calls ELSE 0 END)+$calls<=$budget
            """, ("$id", id), ("$day", DayKey(day)), ("$now", Ticks(now)), ("$until", Ticks(now + lease)),
            ("$token", Key(token)), ("$budget", requestBudget), ("$calls", plannedCalls));
        var found = claim.ExecuteNonQuery() == 1;
        tx.Commit();
        return found ? token : null;
    }

    internal int FinishSource(string sourceId, Guid token, DateTimeOffset received, DateTimeOffset next,
        string state, IReadOnlyList<ObservationInput> observations)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        using var finish = Command(db, tx, """
            UPDATE SourceState SET State=$state, Lease=NULL, NextAttempt=$next,
                Failures=CASE WHEN $state='ok' THEN 0 ELSE Failures+1 END,
                LastSuccess=CASE WHEN $state='ok' THEN $at ELSE LastSuccess END
            WHERE Id=$id AND Lease=$token
            """, ("$state", state), ("$next", Ticks(next)), ("$at", Ticks(received)), ("$id", sourceId), ("$token", Key(token)));
        if (finish.ExecuteNonQuery() != 1) return 0;
        var inserted = 0;
        foreach (var input in observations)
        {
            var digest = RoslynScriptRunner.ComputeHash(ResearchJson.Write(input));
            int revision;
            using (var previous = Command(db, tx, """
                   SELECT Revision, Digest FROM Evidence WHERE SourceId=$source AND ExternalId=$external
                   ORDER BY Revision DESC LIMIT 1
                   """, ("$source", sourceId), ("$external", input.ExternalId)))
            using (var row = previous.ExecuteReader())
            {
                if (row.Read())
                {
                    if (row.GetString(1) == digest) continue;
                    revision = row.GetInt32(0) + 1;
                }
                else revision = 1;
            }

            var evidence = new ResearchObservation(Key(Guid.NewGuid()), sourceId, input.ExternalId, input.Subject,
                input.Period, input.PublicationDate, input.PublishedAtUtc, received, revision,
                input.Value, input.Unit, input.Title, input.SourceUrl, input.Quality);
            using var add = Command(db, tx, """
                INSERT INTO Evidence VALUES($id,$source,$external,$subject,$received,$published,$revision,$digest,$body)
                """, ("$id", evidence.EvidenceId), ("$source", sourceId), ("$external", input.ExternalId),
                ("$subject", input.Subject), ("$received", Ticks(received)), ("$published", input.PublishedAtUtc?.UtcTicks),
                ("$revision", revision), ("$digest", digest), ("$body", ResearchJson.Write(evidence)));
            inserted += add.ExecuteNonQuery();
        }
        tx.Commit();
        return inserted;
    }

    internal SourceHealth[] Sources()
    {
        using var db = Open();
        using var cmd = Command(db, null, "SELECT Id,State,Calls,Failures,LastSuccess,NextAttempt FROM SourceState ORDER BY Id");
        using var reader = cmd.ExecuteReader();
        var rows = new List<SourceHealth>();
        while (reader.Read())
            rows.Add(new(reader.GetString(0), reader.GetString(1), reader.GetInt32(2), reader.GetInt32(3),
                reader.IsDBNull(4) ? null : At(reader.GetInt64(4)), At(reader.GetInt64(5))));
        return rows.ToArray();
    }
}
