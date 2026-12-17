using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using DumbTrader.Models;
using Microsoft.Data.Sqlite;

namespace DumbTrader.Services;

internal sealed record PaperSnapshot(StrategyLedger.Checkpoint Ledger, DateTime Time, long Volume, DateTime? ExitBucket);
internal sealed record PaperAccount(string Key, string Label, string Currency, string Token, PaperSnapshot? Snapshot);

// Separate SQLite file per market. State and the corresponding events commit together.
internal sealed class PaperJournal(string path)
{
    private readonly object _gate = new();
    private readonly ConcurrentDictionary<string, int> _resets = new();
    private readonly Dictionary<string, OFutureChartEvent[]> _recent = new();
    private int _resetVersion;
    private bool _created;

    internal int ResetVersion => Volatile.Read(ref _resetVersion);
    internal int Generation(string key) => _resets.GetValueOrDefault(key);
    internal static string Key(string symbol, string strategy, int? interval = null) =>
        JsonSerializer.Serialize(new { Symbol = symbol.ToUpperInvariant(), Strategy = strategy.ToUpperInvariant(), interval });

    private SqliteConnection Connect()
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, ForeignKeys = true, DefaultTimeout = 3, Pooling = false
        }.ToString());
        try
        {
            if (!_created) Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            db.Open();
            if (!_created)
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE IF NOT EXISTS Accounts(
                        Id TEXT PRIMARY KEY, Label TEXT NOT NULL, Currency TEXT NOT NULL,
                        Token TEXT NOT NULL, Snapshot TEXT);
                    CREATE TABLE IF NOT EXISTS Events(
                        Seq INTEGER PRIMARY KEY, Account TEXT NOT NULL REFERENCES Accounts(Id) ON DELETE CASCADE,
                        Payload TEXT NOT NULL);
                    CREATE INDEX IF NOT EXISTS EventsByAccount ON Events(Account, Seq);
                    """;
                cmd.ExecuteNonQuery();
                _created = true;
            }
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    private static PaperAccount Read(SqliteDataReader row) => new(row.GetString(0), row.GetString(1),
        row.GetString(2), row.GetString(3), row.IsDBNull(4) ? null :
            JsonSerializer.Deserialize<PaperSnapshot>(row.GetString(4)) ?? throw new InvalidDataException("페이퍼 원장 오류"));

    internal PaperAccount Open(StrategyInstrument instrument, string strategy, int? interval = null)
    {
        var key = Key(instrument.Symbol, strategy, interval);
        var period = interval switch { null => "틱", 0 => "일봉", _ => $"{interval}분봉" };
        lock (_gate)
        {
            using var db = Connect();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                INSERT OR IGNORE INTO Accounts(Id, Label, Currency, Token) VALUES ($id,$label,$currency,$token);
                SELECT Id, Label, Currency, Token, Snapshot FROM Accounts WHERE Id=$id;
                """;
            cmd.Parameters.AddWithValue("$id", key);
            cmd.Parameters.AddWithValue("$label", $"{instrument.Symbol} · {Path.GetFileName(strategy)} · {period}");
            cmd.Parameters.AddWithValue("$currency", instrument.Currency ?? "");
            cmd.Parameters.AddWithValue("$token", Guid.NewGuid().ToString("N"));
            using var row = cmd.ExecuteReader();
            if (!row.Read()) throw new InvalidDataException("페이퍼 원장을 열 수 없습니다.");
            var account = Read(row);
            if (account.Currency != (instrument.Currency ?? ""))
                throw new InvalidDataException("저장된 페이퍼 원장의 통화와 계약 통화가 다릅니다.");
            return account;
        }
    }

    internal PaperAccount Commit(PaperAccount account, PaperSnapshot snapshot, IEnumerable<OFutureChartEvent> events)
    {
        var next = account with { Snapshot = snapshot, Token = Guid.NewGuid().ToString("N") };
        lock (_gate)
        {
            using var db = Connect();
            using var tx = db.BeginTransaction();
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE Accounts SET Token=$next, Snapshot=$state WHERE Id=$id AND Token=$old";
            cmd.Parameters.AddWithValue("$next", next.Token);
            cmd.Parameters.AddWithValue("$state", JsonSerializer.Serialize(snapshot));
            cmd.Parameters.AddWithValue("$id", account.Key);
            cmd.Parameters.AddWithValue("$old", account.Token);
            if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException("변경되거나 초기화된 페이퍼 원장입니다.");
            cmd.CommandText = "INSERT INTO Events(Account,Payload) VALUES ($id,$event)";
            var payload = cmd.Parameters.Add("$event", SqliteType.Text);
            foreach (var item in events)
            {
                payload.Value = JsonSerializer.Serialize(item);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
            _recent.Remove(account.Key);
            return next;
        }
    }

    internal List<PaperAccount> Accounts()
    {
        lock (_gate)
        {
            using var db = Connect();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT Id,Label,Currency,Token,Snapshot FROM Accounts ORDER BY Label";
            using var reader = cmd.ExecuteReader();
            List<PaperAccount> accounts = [];
            while (reader.Read()) accounts.Add(Read(reader));
            return accounts;
        }
    }

    internal OFutureChartEvent[] History(string key, int count, int offset = 0)
    {
        lock (_gate)
        {
            using var db = Connect();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT Payload FROM Events WHERE Account=$id ORDER BY Seq DESC LIMIT $count OFFSET $offset";
            cmd.Parameters.AddWithValue("$id", key);
            cmd.Parameters.AddWithValue("$count", count);
            cmd.Parameters.AddWithValue("$offset", offset);
            using var reader = cmd.ExecuteReader();
            List<OFutureChartEvent> events = [];
            while (reader.Read()) events.Add(JsonSerializer.Deserialize<OFutureChartEvent>(reader.GetString(0))
                ?? throw new InvalidDataException("페이퍼 거래 내역 오류"));
            return events.ToArray();
        }
    }

    internal OFutureChartEvent[] ChartEvents(string key, LoggingService logging)
    {
        try { return Recent(key); }
        catch (Exception error) when (error is IOException or SqliteException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            logging.Log($"페이퍼 거래 내역 조회 실패 · {error.Message}");
            return [];
        }
    }

    internal OFutureChartEvent[] Recent(string key)
    {
        lock (_gate)
        {
            if (_recent.TryGetValue(key, out var markers)) return markers;
            markers = History(key, 2000);
            Array.Reverse(markers);
            return _recent[key] = markers;
        }
    }

    internal void Reset(PaperAccount account)
    {
        lock (_gate)
        {
            using var db = Connect();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "DELETE FROM Accounts WHERE Id=$id AND Token=$token";
            cmd.Parameters.AddWithValue("$id", account.Key);
            cmd.Parameters.AddWithValue("$token", account.Token);
            if (cmd.ExecuteNonQuery() != 1)
                throw new InvalidOperationException("거래 내역이 변경되었습니다. 새로고침 후 다시 확인하세요.");
            _recent.Remove(account.Key);
            _resets.AddOrUpdate(account.Key, 1, (_, n) => n + 1);
            Interlocked.Increment(ref _resetVersion);
        }
    }
}
