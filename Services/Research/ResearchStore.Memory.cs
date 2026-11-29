namespace DumbTrader.Services;

internal sealed partial class ResearchStore
{
    internal DateOnly? LastMemoryDay()
    {
        using var db = Open();
        using var cmd = Command(db, null, "SELECT MAX(Day) FROM DailyMemory");
        return cmd.ExecuteScalar() is string date
            ? DateOnly.ParseExact(date, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) : null;
    }

    internal DailyMemoryRevision? Memory(DateOnly day)
    {
        using var db = Open();
        return ReadMemory(db, null, day);
    }

    internal bool MemoryHasHash(DateOnly day, string hash)
    {
        using var db = Open();
        using var cmd = Command(db, null, "SELECT 1 FROM DailyMemory WHERE Day=$day AND Hash=$hash LIMIT 1",
            ("$day", DayKey(day)), ("$hash", hash));
        return cmd.ExecuteScalar() is not null;
    }

    internal DailyMemoryRevision SaveMemory(DateOnly day, string status, string? previousHash, string inputHash,
        string body, DateTimeOffset asOf)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        var previous = ReadMemory(db, tx, day);
        if (previous?.InputHash == inputHash)
        {
            tx.Commit();
            return previous;
        }
        var revision = new DailyMemoryRevision(day, (previous?.Revision ?? 0) + 1, status,
            RoslynScriptRunner.ComputeHash(body), previousHash, body, asOf, inputHash);
        using var insert = Command(db, tx, """
            INSERT INTO DailyMemory VALUES($day,$version,$status,$hash,$previous,$body,$at,$input)
            """, ("$day", DayKey(day)), ("$version", revision.Revision), ("$status", status),
            ("$hash", revision.Hash), ("$previous", previousHash), ("$body", body), ("$at", Ticks(asOf)),
            ("$input", inputHash));
        insert.ExecuteNonQuery();
        tx.Commit();
        return revision;
    }

    private static DailyMemoryRevision? ReadMemory(Microsoft.Data.Sqlite.SqliteConnection db,
        Microsoft.Data.Sqlite.SqliteTransaction? tx, DateOnly day)
    {
        using var read = Command(db, tx, """
            SELECT Revision,Status,Hash,PreviousHash,Body,AsOfTicks,InputHash FROM DailyMemory
            WHERE Day=$day ORDER BY Revision DESC LIMIT 1
            """, ("$day", DayKey(day)));
        using var row = read.ExecuteReader();
        return row.Read()
            ? new(day, row.GetInt32(0), row.GetString(1), row.GetString(2), row.IsDBNull(3) ? null : row.GetString(3),
                row.GetString(4), At(row.GetInt64(5)), row.IsDBNull(6) ? null : row.GetString(6))
            : null;
    }
}
