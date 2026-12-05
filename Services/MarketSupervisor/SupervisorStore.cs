using System.IO;
using System.Text.Json;
using DumbTrader.Models;
using Microsoft.Data.Sqlite;

namespace DumbTrader.Services;

internal sealed record SupervisorSubmission(string AccountKey, string InstrumentId, long Bar, DateTimeOffset At,
    SupervisorScriptOrder Order, string? BrokerNumber, string State)
{
    public string? StrategyId { get; init; }
    public string? SourceHash { get; init; }
    public DateTimeOffset? PlanIssuedAt { get; init; }
}

internal sealed class SupervisorStore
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
            CREATE TABLE IF NOT EXISTS SupervisorAssignments (
                Account TEXT NOT NULL, Instrument TEXT NOT NULL, Body TEXT NOT NULL, PRIMARY KEY (Account, Instrument));
            CREATE TABLE IF NOT EXISTS SupervisorAssignmentHistory (
                Account TEXT NOT NULL, Instrument TEXT NOT NULL, Applied INTEGER NOT NULL, Strategy TEXT NOT NULL,
                SourceHash TEXT NOT NULL, Body TEXT NOT NULL, PRIMARY KEY (Account, Instrument, Applied));
            CREATE TABLE IF NOT EXISTS SupervisorOrders (
                Account TEXT NOT NULL, Instrument TEXT NOT NULL, Bar INTEGER NOT NULL, At INTEGER NOT NULL,
                Body TEXT NOT NULL, PRIMARY KEY (Account, Instrument, Bar));
            """);
        command.ExecuteNonQuery();
    }

    internal SupervisorPlan[] Plans(string account) => Read<SupervisorPlan>("SupervisorPlans", account);
    internal SupervisorAssignment[] Assignments(string account) => Read<SupervisorAssignment>("SupervisorAssignments", account);

    internal void SavePlans(string account, IEnumerable<SupervisorPlan> plans)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction();
        using var clear = Sql(db, "DELETE FROM SupervisorPlans WHERE Account=$a", ("$a", account));
        clear.Transaction = transaction;
        clear.ExecuteNonQuery();
        foreach (var plan in plans)
        {
            using var write = Sql(db, "INSERT INTO SupervisorPlans VALUES ($a,$i,$b)", ("$a", account),
                ("$i", plan.Selection.InstrumentId), ("$b", JsonSerializer.Serialize(plan)));
            write.Transaction = transaction;
            write.ExecuteNonQuery();
        }
        transaction.Commit();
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
