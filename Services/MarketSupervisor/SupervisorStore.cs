using System.IO;
using System.Text.Json;
using DumbTrader.Models;
using Microsoft.Data.Sqlite;

namespace DumbTrader.Services;

internal sealed record SupervisorSubmission(string AccountKey, string InstrumentId, long Bar, DateTimeOffset At,
    SupervisorScriptOrder Order, string? BrokerNumber, string State)
{
    public string? StrategyId { get; init; }
    public string? Horizon { get; init; }
    public int? AutoSessions { get; init; }
    public decimal? ProfitTarget { get; init; }
    public DateTimeOffset? PlannedExit { get; init; }
    public string? SourceHash { get; init; }
    public DateTimeOffset? PlanIssuedAt { get; init; }
    public string? SignalId { get; init; }
    public string? LastOrderIssue { get; init; }
    // Unlike SignalId (entry deduplication), this key also travels with every exit attempt.
    public string? ScalpTradeId { get; init; }
    public ScalpFill[] ScalpFills { get; init; } = [];
    public StockSlice? Slice { get; init; }
    public bool Opening { get; init; }
    public string? TradingDay { get; init; }
    public string[] PriorNumbers { get; init; } = [];
    public long Filled { get; init; }
    // Broker snapshots are cumulative. Never add them to individual execution notices.
    public long ReportedFilled { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    internal long? JournalAmount { get; init; }
    internal long KnownFilled => Math.Max(Filled, ReportedFilled);
    public long? QuantityBeforeScalpOrder { get; init; }
    public long BalanceConfirmedFills { get; init; }
    public DateTimeOffset? FirstFill { get; init; }
    public decimal? EntryBasis { get; init; }
    public decimal ExitAmount { get; init; }
    public DateTimeOffset? ExitAt { get; init; }
    public string? ReviewEnvironment { get; init; }
    public int ReplaceAttempts { get; init; }
}

internal sealed record SupervisorSavedAccountSelection(string Market, string AccountNumber);

internal sealed record SupervisorPositionProtection(
    string AccountKey,
    string InstrumentId,
    decimal? StopLossPrice,
    decimal? TrailingStopPercent,
    decimal PeakPrice,
    decimal TroughPrice,
    DateTimeOffset UpdatedAt);

internal sealed partial class SupervisorStore
{
    private readonly string _connectionString;

    internal SupervisorStore(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path }.ToString();
        using var db = Open();
        using var command = Sql(db, """
            CREATE TABLE IF NOT EXISTS SupervisorPlans (
                Account TEXT NOT NULL, Instrument TEXT NOT NULL, Body TEXT NOT NULL, PRIMARY KEY (Account, Instrument));
            CREATE TABLE IF NOT EXISTS MonitoringDecisions (
                Id TEXT PRIMARY KEY, Session TEXT NOT NULL, Account TEXT NOT NULL, Market TEXT NOT NULL,
                Instrument TEXT NOT NULL, Started INTEGER NOT NULL, Published INTEGER NOT NULL,
                Body TEXT NOT NULL, Snapshot BLOB, UNIQUE(Session, Account, Instrument));
            CREATE INDEX IF NOT EXISTS IX_MonitoringHistory ON MonitoringDecisions(Market, Published DESC);
            CREATE INDEX IF NOT EXISTS IX_MonitoringPrevious ON MonitoringDecisions(Account, Instrument, Published DESC);
            CREATE TABLE IF NOT EXISTS SupervisorCodexSettings (
                Id INTEGER PRIMARY KEY CHECK (Id = 1), Body TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS SupervisorRiskConfig (
                Id INTEGER PRIMARY KEY CHECK (Id = 1), Body TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS SupervisorAccountSelections (
                Market TEXT PRIMARY KEY NOT NULL, AccountNumber TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS SupervisorProtections (
                Account TEXT NOT NULL, Instrument TEXT NOT NULL, Body TEXT NOT NULL, PRIMARY KEY (Account, Instrument));
            CREATE TABLE IF NOT EXISTS SupervisorAssignments (
                Account TEXT NOT NULL, Instrument TEXT NOT NULL, Body TEXT NOT NULL, PRIMARY KEY (Account, Instrument));
            CREATE TABLE IF NOT EXISTS SupervisorAssignmentHistory (
                Account TEXT NOT NULL, Instrument TEXT NOT NULL, Applied INTEGER NOT NULL, Strategy TEXT NOT NULL,
                SourceHash TEXT NOT NULL, Body TEXT NOT NULL, PRIMARY KEY (Account, Instrument, Applied));
            CREATE TABLE IF NOT EXISTS SupervisorShadowPairs (
                Account TEXT NOT NULL, Instrument TEXT NOT NULL, Issued INTEGER NOT NULL, State TEXT NOT NULL,
                Body TEXT NOT NULL, PRIMARY KEY(Account, Instrument, Issued));
            CREATE UNIQUE INDEX IF NOT EXISTS SupervisorShadowActive ON SupervisorShadowPairs(Account,Instrument)
                WHERE State IN ('signal','open');
            CREATE TABLE IF NOT EXISTS SupervisorResearchPairs(Id TEXT PRIMARY KEY,Account TEXT,Due INTEGER,Done INTEGER,Body TEXT);
            CREATE INDEX IF NOT EXISTS IX_ResearchPairs_Due ON SupervisorResearchPairs(Account,Done,Due);
            CREATE TABLE IF NOT EXISTS SupervisorLabs(Id TEXT PRIMARY KEY,Account TEXT,Created INTEGER,Spec TEXT,State TEXT,Next INTEGER,Claim TEXT,Frozen TEXT,Report TEXT,Reason TEXT);
            CREATE INDEX IF NOT EXISTS IX_Labs_Work ON SupervisorLabs(Account,State,Next);
            CREATE TABLE IF NOT EXISTS SupervisorLabForward(Id TEXT, Start INTEGER, End INTEGER, Report TEXT, PRIMARY KEY(Id,Start));
            CREATE TABLE IF NOT EXISTS SupervisorLabWindows(Id TEXT PRIMARY KEY,Instrument TEXT,Start INTEGER,End INTEGER);
            CREATE TABLE IF NOT EXISTS SupervisorSectors(Instrument TEXT, Seen INTEGER, Sector TEXT, PRIMARY KEY(Instrument,Seen));
            CREATE TABLE IF NOT EXISTS SupervisorReviewLog(Account TEXT,Instrument TEXT,Issued INTEGER,Event INTEGER,Body TEXT,PRIMARY KEY(Account,Instrument,Issued,Event));
            CREATE TABLE IF NOT EXISTS SupervisorSignalChecks (Seq INTEGER PRIMARY KEY AUTOINCREMENT, Body TEXT);
            CREATE TABLE IF NOT EXISTS SupervisorTapeRules (Hash TEXT PRIMARY KEY, Source TEXT);
            CREATE TABLE IF NOT EXISTS SupervisorTape (Seq INTEGER PRIMARY KEY AUTOINCREMENT, Instrument TEXT, Body TEXT);
            CREATE TABLE IF NOT EXISTS SupervisorSignals (Id TEXT PRIMARY KEY, Reserved INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS SupervisorExecutions (Account TEXT, Instrument TEXT, Execution TEXT,
                PRIMARY KEY(Account, Instrument, Execution));
            CREATE TABLE IF NOT EXISTS SupervisorStopReviews (
                Account TEXT, Instrument TEXT, Bar INTEGER, Minutes INTEGER, Body TEXT NOT NULL,
                PRIMARY KEY(Account,Instrument,Bar,Minutes));
            CREATE TABLE IF NOT EXISTS SupervisorOrders (
                Account TEXT NOT NULL, Instrument TEXT NOT NULL, Bar INTEGER NOT NULL, At INTEGER NOT NULL,
                Body TEXT NOT NULL, PRIMARY KEY (Account, Instrument, Bar));
            CREATE TABLE IF NOT EXISTS SupervisorScalpAmounts (
                Account TEXT, Instrument TEXT, Bar INTEGER, Number TEXT, Quantity INTEGER, Amount INTEGER,
                PRIMARY KEY(Account,Instrument,Bar));
            CREATE TABLE IF NOT EXISTS SupervisorScalpSignals (
                Account TEXT NOT NULL, Id TEXT NOT NULL, At INTEGER NOT NULL, Body TEXT NOT NULL,
                PRIMARY KEY (Account, Id));
            CREATE INDEX IF NOT EXISTS ScalpByAccount ON SupervisorScalpSignals(Account,At DESC);
            CREATE INDEX IF NOT EXISTS OrdersByScalp ON SupervisorOrders(Account,json_extract(Body,'$.ScalpTradeId'));
            """);
        command.ExecuteNonQuery();
    }

    internal SupervisorCodexSettings? LoadCodexSettings()
    {
        using var db = Open();
        using var command = Sql(db, "SELECT Body FROM SupervisorCodexSettings WHERE Id = 1");
        return command.ExecuteScalar() is string body ? JsonSerializer.Deserialize<SupervisorCodexSettings>(body) : null;
    }

    internal void SaveCodexSettings(SupervisorCodexSettings value)
    {
        using var db = Open();
        using var command = Sql(db, """
            INSERT INTO SupervisorCodexSettings (Id, Body) VALUES (1, $body)
            ON CONFLICT(Id) DO UPDATE SET Body = excluded.Body
            """, ("$body", JsonSerializer.Serialize(value)));
        command.ExecuteNonQuery();
    }

    internal SupervisorRiskSettings LoadRiskSettings()
    {
        using var db = Open();
        using var command = Sql(db, "SELECT Body FROM SupervisorRiskConfig WHERE Id = 1");
        return command.ExecuteScalar() is string body && JsonSerializer.Deserialize<SupervisorRiskSettings>(body) is { } parsed
            ? parsed.Normalize()
            : SupervisorRiskSettings.Default;
    }

    internal void SaveRiskSettings(SupervisorRiskSettings value)
    {
        using var db = Open();
        using var command = Sql(db, """
            INSERT INTO SupervisorRiskConfig (Id, Body) VALUES (1, $body)
            ON CONFLICT(Id) DO UPDATE SET Body = excluded.Body
            """, ("$body", JsonSerializer.Serialize(value.Normalize())));
        command.ExecuteNonQuery();
    }

    internal SupervisorSavedAccountSelection[] LoadSelectedAccounts()
    {
        using var db = Open();
        using var command = Sql(db, "SELECT Market, AccountNumber FROM SupervisorAccountSelections");
        using var reader = command.ExecuteReader();
        var list = new List<SupervisorSavedAccountSelection>();
        while (reader.Read())
            list.Add(new(reader.GetString(0), reader.GetString(1)));
        return list.ToArray();
    }

    internal void SaveSelectedAccounts(IEnumerable<SupervisorSavedAccountSelection> selections)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var clear = Sql(db, "DELETE FROM SupervisorAccountSelections");
        clear.Transaction = tx;
        clear.ExecuteNonQuery();
        // No rows means first use. An empty number is an explicit per-market opt-out.
        var selected = selections.ToDictionary(s => s.Market, s => s.AccountNumber);
        foreach (var market in new[] { "Stock", "OFuture" })
        {
            using var insert = Sql(db, "INSERT INTO SupervisorAccountSelections VALUES ($m, $n)",
                ("$m", market), ("$n", selected.GetValueOrDefault(market) ?? ""));
            insert.Transaction = tx;
            insert.ExecuteNonQuery();
        }
        tx.Commit();
    }

    internal SupervisorPositionProtection? LoadProtection(string account, string instrument)
    {
        using var db = Open();
        using var command = Sql(db, "SELECT Body FROM SupervisorProtections WHERE Account=$a AND Instrument=$i",
            ("$a", account), ("$i", instrument));
        return command.ExecuteScalar() is string body ? JsonSerializer.Deserialize<SupervisorPositionProtection>(body) : null;
    }

    internal void SaveProtection(SupervisorPositionProtection value)
    {
        using var db = Open();
        using var command = Sql(db, """
            INSERT INTO SupervisorProtections VALUES ($a, $i, $b)
            ON CONFLICT(Account, Instrument) DO UPDATE SET Body = excluded.Body
            """, ("$a", value.AccountKey), ("$i", value.InstrumentId), ("$b", JsonSerializer.Serialize(value)));
        command.ExecuteNonQuery();
    }

    internal void RemoveProtection(string account, string instrument)
    {
        using var db = Open();
        using var command = Sql(db, "DELETE FROM SupervisorProtections WHERE Account=$a AND Instrument=$i",
            ("$a", account), ("$i", instrument));
        command.ExecuteNonQuery();
    }

    internal SupervisorPlan[] Plans(string account) => Read<SupervisorPlan>("SupervisorPlans", account);
    internal SupervisorAssignment[] Assignments(string account) => Read<SupervisorAssignment>("SupervisorAssignments", account);

    internal void SavePlans(string account, IEnumerable<SupervisorPlan> plans, bool replaceAll = true)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction();
        using var clear = Sql(db, "DELETE FROM SupervisorPlans WHERE Account=$a", ("$a", account));
        clear.Transaction = transaction;
        if (replaceAll) clear.ExecuteNonQuery();
        foreach (var plan in plans)
        {
            using var write = Sql(db, "INSERT INTO SupervisorPlans VALUES ($a,$i,$b) ON CONFLICT(Account,Instrument) DO UPDATE SET Body=excluded.Body", ("$a", account),
                ("$i", plan.Selection.InstrumentId), ("$b", JsonSerializer.Serialize(plan)));
            write.Transaction = transaction;
            write.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    internal SupervisorSubmission[] UnresolvedOrders(string account)
    {
        using var db = Open();
        using var command = Sql(db, """
            SELECT Body FROM SupervisorOrders WHERE Account=$a
                AND json_extract(Body,'$.State') IN ('pending','accepted','unknown') ORDER BY At
            """, ("$a", account));
        using var reader = command.ExecuteReader();
        var result = new List<SupervisorSubmission>();
        while (reader.Read())
            result.Add(JsonSerializer.Deserialize<SupervisorSubmission>(reader.GetString(0))
                ?? throw new InvalidOperationException("미확정 주문 기록을 읽을 수 없습니다."));
        return result.ToArray();
    }

    internal bool HasUnresolvedOrder(string account)
    {
        using var db = Open();
        using var command = Sql(db, """
            SELECT 1 FROM SupervisorOrders WHERE Account=$a
                AND json_extract(Body,'$.State') IN ('pending','accepted','unknown') LIMIT 1
            """, ("$a", account));
        return command.ExecuteScalar() is not null;
    }

    internal void Assign(SupervisorAssignment value)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction();
        using var command = Sql(db, """
            INSERT INTO SupervisorAssignments VALUES ($a,$i,$b)
            ON CONFLICT(Account,Instrument) DO UPDATE SET Body=excluded.Body
            """, ("$a", value.AccountKey), ("$i", value.InstrumentId), ("$b", JsonSerializer.Serialize(value)));
        command.Transaction = transaction;
        command.ExecuteNonQuery();
        using var history = Sql(db, """
            INSERT OR IGNORE INTO SupervisorAssignmentHistory VALUES($a,$i,$at,$strategy,$hash,$body)
            """, ("$a", value.AccountKey), ("$i", value.InstrumentId), ("$at", value.AppliedAt.UtcTicks),
            ("$strategy", value.StrategyId), ("$hash", value.SourceHash), ("$body", JsonSerializer.Serialize(value)));
        history.Transaction = transaction;
        history.ExecuteNonQuery();
        transaction.Commit();
    }

    internal SupervisorSubmission? LastOrder(string account, string instrument)
    {
        using var db = Open();
        using var command = Sql(db, """
            SELECT Body FROM SupervisorOrders WHERE Account=$a AND Instrument=$i ORDER BY Bar DESC LIMIT 1
            """, ("$a", account), ("$i", instrument));
        return command.ExecuteScalar() is string data ? JsonSerializer.Deserialize<SupervisorSubmission>(data) : null;
    }

    internal SupervisorSubmission? ReserveSignal(SupervisorSubmission value)
    {
        if (string.IsNullOrEmpty(value.SignalId)) throw new ArgumentException("신호 키가 없습니다.");
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var take = Sql(db, "INSERT OR IGNORE INTO SupervisorSignals VALUES($id,$at)",
            ("$id", value.SignalId), ("$at", value.At.UtcTicks));
        take.Transaction = tx;
        if (take.ExecuteNonQuery() == 0) return null;
        using var latest = Sql(db, """
            SELECT COALESCE(MAX(Bar),0) FROM SupervisorOrders WHERE Account=$a AND Instrument=$i
            """, ("$a",value.AccountKey), ("$i",value.InstrumentId));
        latest.Transaction = tx;
        var bar = Math.Max(checked((long)latest.ExecuteScalar()! + 1), value.At.UtcTicks);
        value = value with { Bar = bar };
        using var insert = Sql(db, """
            INSERT INTO SupervisorOrders SELECT $a,$i,$bar,$at,$body WHERE NOT EXISTS
              (SELECT 1 FROM SupervisorOrders WHERE Account=$a AND Instrument=$i
               AND json_extract(Body,'$.State') IN ('pending','accepted','unknown'))
            """, ("$a",value.AccountKey), ("$i",value.InstrumentId), ("$bar",bar),
            ("$at",value.At.UtcTicks), ("$body",JsonSerializer.Serialize(value)));
        insert.Transaction = tx;
        if (insert.ExecuteNonQuery() != 1) return null;
        tx.Commit();
        return value;
    }

    internal bool Reserve(SupervisorSubmission value)
    {
        using var db = Open();
        using var command = Sql(db, """
            INSERT OR IGNORE INTO SupervisorOrders
            SELECT $a,$i,$bar,$at,$b
            WHERE NOT EXISTS (SELECT 1 FROM SupervisorOrders WHERE Account=$a AND Instrument=$i AND
                (Bar >= $bar OR json_extract(Body,'$.State') IN ('pending','accepted','unknown')))
            """, ("$a", value.AccountKey), ("$i", value.InstrumentId), ("$bar", value.Bar),
            ("$at", value.At.UtcTicks), ("$b", JsonSerializer.Serialize(value)));
        return command.ExecuteNonQuery() == 1;
    }

    internal void RecordOrder(SupervisorSubmission value)
    {
        using var db = Open();
        using var command = Sql(db, """
            UPDATE SupervisorOrders SET Body=$b WHERE Account=$a AND Instrument=$i AND Bar=$bar
            """, ("$a", value.AccountKey), ("$i", value.InstrumentId), ("$bar", value.Bar), ("$b", JsonSerializer.Serialize(value)));
        command.ExecuteNonQuery();
        if (value.ScalpTradeId != null) Interlocked.Increment(ref _scalpVersion);
    }

    private T[] Read<T>(string table, string account)
    {
        using var db = Open();
        using var command = Sql(db, $"SELECT Body FROM {table} WHERE Account=$a", ("$a", account));
        using var reader = command.ExecuteReader();
        var result = new List<T>();
        while (reader.Read())
            result.Add(JsonSerializer.Deserialize<T>(reader.GetString(0)) ?? throw new InvalidOperationException("운용 기록을 읽을 수 없습니다."));
        return result.ToArray();
    }

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(_connectionString);
        db.Open();
        return db;
    }

    private static SqliteCommand Sql(SqliteConnection db, string sql, params (string Name, object Value)[] values)
    {
        var command = db.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in values)
            command.Parameters.AddWithValue(name, value);
        return command;
    }
}
