using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace DumbTrader.Services;

internal sealed partial class SupervisorStore
{
    internal MonitoringDecision[] ReadMonitoringHistory(string market, int limit, MonitoringDecision? target = null)
    {
        using var db = Open();
        using var query = Sql(db, target == null ? """
            SELECT Body FROM MonitoringDecisions WHERE Market=$market
            ORDER BY Published DESC, rowid DESC LIMIT $limit
            """ : """
            SELECT Body FROM MonitoringDecisions WHERE Account=$account AND Instrument=$instrument AND Market=$market
            ORDER BY Published DESC, rowid DESC LIMIT $limit
            """, ("$market", market), ("$limit", Math.Clamp(limit, 1, 2000)));
        if (target != null)
        {
            query.Parameters.AddWithValue("$account", target.AccountKey);
            query.Parameters.AddWithValue("$instrument", target.InstrumentId);
        }
        using var reader = query.ExecuteReader();
        var rows = new List<MonitoringDecision>();
        while (reader.Read())
            if (JsonSerializer.Deserialize<MonitoringDecision>(reader.GetString(0)) is { } decision)
                rows.Add(decision);
        return rows.ToArray();
    }

    internal string? ReadMonitoringSnapshot(string decisionId)
    {
        using var db = Open();
        using var query = Sql(db, "SELECT Snapshot FROM MonitoringDecisions WHERE Id=$id", ("$id", decisionId));
        if (query.ExecuteScalar() is not byte[] data) return null;
        using var source = new MemoryStream(data);
        using var zip = new BrotliStream(source, CompressionMode.Decompress);
        using var reader = new StreamReader(zip, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    internal static byte[]? CompressMonitoringSnapshot(string? snapshot)
    {
        if (string.IsNullOrEmpty(snapshot)) return null;
        using var buffer = new MemoryStream();
        using (var zip = new BrotliStream(buffer, CompressionLevel.Fastest))
            zip.Write(Encoding.UTF8.GetBytes(snapshot));
        return buffer.ToArray();
    }

    // Called only after the validated plan transaction has committed. The whole batch appears
    // together, independently of whether script evaluation, order submission or fills occur.
    internal int PublishDecisions(MonitoringPublication[] batch, TimeProvider clock)
    {
        if (batch.Length == 0) return 0;
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        var now = clock.GetUtcNow();
        var count = 0;
        foreach (var (item, snapshot) in batch)
        {
            if (item.ExpiresAtUtc <= now || item.DataCutoffUtc > now || item.StartedAtUtc > item.DataCutoffUtc)
                continue;
            using var previous = Sql(db, """
                SELECT Body FROM MonitoringDecisions WHERE Account=$a AND Instrument=$i
                ORDER BY Published DESC, rowid DESC LIMIT 1
                """, ("$a", item.AccountKey), ("$i", item.InstrumentId));
            previous.Transaction = tx;
            var prior = previous.ExecuteScalar() is string body ? JsonSerializer.Deserialize<MonitoringDecision>(body) : null;
            if (prior is not null && (prior.StartedAtUtc > item.StartedAtUtc ||
                prior.DataCutoffUtc > item.DataCutoffUtc || prior.PublishedAtUtc > now)) continue;

            var decision = item with { PublishedAtUtc = now, Change = Changes(prior, item) };
            using var write = Sql(db, """
                INSERT OR IGNORE INTO MonitoringDecisions
                    (Id, Session, Account, Market, Instrument, Started, Published, Body, Snapshot)
                VALUES ($id, $session, $account, $market, $instrument, $started, $published, $body, $snapshot)
                """, ("$id", item.DecisionId), ("$session", item.AnalysisSessionId),
                ("$account", item.AccountKey), ("$market", item.Market), ("$instrument", item.InstrumentId),
                ("$started", item.StartedAtUtc.UtcTicks), ("$published", now.UtcTicks),
                ("$body", JsonSerializer.Serialize(decision)), ("$snapshot", (object?)snapshot ?? DBNull.Value));
            write.Transaction = tx;
            count += write.ExecuteNonQuery();
        }
        tx.Commit();
        return count;
    }

    private static string Changes(MonitoringDecision? prior, MonitoringDecision item)
    {
        if (prior is null) return "첫 발표";
        var changes = new List<string> { prior.Direction == item.Direction
            ? $"{item.DirectionLabel} 유지" : $"{prior.DirectionLabel} → {item.DirectionLabel}" };
        if (prior.StrategyId != item.StrategyId) changes.Add("전략 변경");
        if (prior.Recheck != item.Recheck) changes.Add("재확인 조건 변경");
        if (prior.Invalidation != item.Invalidation) changes.Add("무효화 조건 변경");
        if (prior.Summary != item.Summary) changes.Add("사유 변경");
        if (!prior.Evidence.Select(e => (e.Title, e.Role)).SequenceEqual(item.Evidence.Select(e => (e.Title, e.Role))))
            changes.Add("인용 변경");
        return string.Join(" · ", changes);
    }
}
