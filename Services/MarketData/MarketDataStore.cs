using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace DumbTrader.Services;

internal enum MarketTable { MarketBars, MarketObservations, MarketDepthSnapshots }
internal readonly record struct SeriesKey(string Environment, string Target, string Metric, int Minutes,
    string Spec = "raw/v1");
internal sealed record StoredSample(SeriesKey Key, MarketTable Table, long At, long Until, long? Received,
    string Payload, string Source, string Fingerprint);
internal sealed record TradingSession(string Target, string TradingDay, DateTimeOffset StartUtc,
    DateTimeOffset EndUtc, string Source, DateTimeOffset ReceivedUtc);
internal sealed record MarketDataRow<T>(T Value, long Revision, long? Received);

internal sealed partial class MarketDataStore(IDbContextFactory<DumbTraderDbContext> factory)
{
    private readonly SemaphoreSlim _write = new(1);
    private long _version;
    internal long Version => Interlocked.Read(ref _version);

    internal async Task<string> ReportAsync(string environment, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token).ConfigureAwait(false);
        await db.Database.OpenConnectionAsync(token).ConfigureAwait(false);
        using var size = Command(db,"SELECT page_count * page_size FROM pragma_page_count(), pragma_page_size()");
        List<string> lines = [$"로컬 DB {Convert.ToInt64(size.ExecuteScalar())/1048576d:N1} MB · {environment}",
            $"기존 국내주식 분봉 {await db.StockMinuteBars.CountAsync(token):N0} · 일봉 {await db.StockChartDatas.CountAsync(token):N0}",
            $"기존 해외선물 분봉 {await db.OFutureMinuteBars.CountAsync(token):N0} · 일봉 {await db.OFutureDailyBars.CountAsync(token):N0}",
            "최근 보관 구간 (KST, 종목별 누락 가능)"];
        using var command = Command(db,"""
            SELECT s.Metric,s.Minutes,min(c.StartUtc),max(c.EndUtc),count(distinct s.Target)
            FROM MarketSeries s JOIN MarketCoverage c ON c.SeriesId=s.Id
            WHERE s.Environment=$p0 AND c.State='Observed'
            GROUP BY s.Metric,s.Minutes ORDER BY max(c.EndUtc) DESC LIMIT 20
            """,environment);
        using var rows = command.ExecuteReader();
        string Display(int index) => TimeZoneInfo.ConvertTime(new DateTimeOffset(rows.GetInt64(index),TimeSpan.Zero),
            MarketTime.Seoul).ToString("yyyy-MM-dd HH:mm",CultureInfo.InvariantCulture);
        while (rows.Read())
        {
            var interval = rows.GetInt32(1) switch { 0 => "스냅샷",1440 => "일봉",var i => $"{i}분" };
            lines.Add($"{rows.GetString(0)} · {interval} · {rows.GetInt32(4)}개 대상   {Display(2)} ~ {Display(3)}");
        }
        if (lines.Count == 4) lines.Add("새 저장소에 수집한 자료가 없습니다.");
        return string.Join("\n",lines);
    }

    internal static void Extend(DumbTraderDbContext db)
    {
        db.Database.ExecuteSqlRaw("""
            CREATE TABLE IF NOT EXISTS MarketSchema(Version INTEGER PRIMARY KEY);
            INSERT OR IGNORE INTO MarketSchema VALUES(1);
            CREATE TABLE IF NOT EXISTS MarketSeries(
              Id INTEGER PRIMARY KEY, Environment TEXT NOT NULL, Target TEXT NOT NULL,
              Metric TEXT NOT NULL, Minutes INTEGER NOT NULL, Spec TEXT NOT NULL,
              UNIQUE(Environment,Target,Metric,Minutes,Spec));
            CREATE TABLE IF NOT EXISTS MarketCoverage(
              SeriesId INTEGER NOT NULL, StartUtc INTEGER NOT NULL, EndUtc INTEGER NOT NULL,
              State TEXT NOT NULL, CheckedUtc INTEGER NOT NULL, RetryUtc INTEGER, Reason TEXT,
              PRIMARY KEY(SeriesId,StartUtc,EndUtc));
            CREATE TABLE IF NOT EXISTS MarketSessions(
              Target TEXT NOT NULL, TradingDay TEXT NOT NULL, StartUtc INTEGER NOT NULL,
              EndUtc INTEGER NOT NULL, Source TEXT NOT NULL, ReceivedUtc INTEGER NOT NULL,
              PRIMARY KEY(Target,TradingDay,StartUtc,ReceivedUtc));
            CREATE TABLE IF NOT EXISTS MarketDataSets(
              Id TEXT PRIMARY KEY, CutoffUtc INTEGER NOT NULL, Payload TEXT NOT NULL, Digest TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS MarketImport(
              Source TEXT PRIMARY KEY, LastKey INTEGER NOT NULL, Imported INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS MarketUnverifiedContracts(
              Source TEXT NOT NULL, LegacyId INTEGER NOT NULL, Symbol TEXT NOT NULL, TradeDate TEXT NOT NULL,
              TradeTime TEXT NOT NULL, Minutes INTEGER NOT NULL, Payload TEXT NOT NULL,
              PRIMARY KEY(Source,LegacyId));
            """);
        foreach (var table in Enum.GetValues<MarketTable>())
        {
            // Only the closed enum above supplies SQL identifiers. Values are always bound.
            var sql = $"""
                CREATE TABLE IF NOT EXISTS {table}(
                  Revision INTEGER PRIMARY KEY, SeriesId INTEGER NOT NULL REFERENCES MarketSeries(Id),
                  EventUtc INTEGER NOT NULL, EndUtc INTEGER NOT NULL, ReceivedUtc INTEGER,
                  StoredUtc INTEGER NOT NULL, Source TEXT NOT NULL, Fingerprint TEXT NOT NULL, Payload TEXT NOT NULL);
                CREATE INDEX IF NOT EXISTS IX_{table}_Event ON {table}(SeriesId,EventUtc,Revision);
                CREATE INDEX IF NOT EXISTS IX_{table}_Received ON {table}(SeriesId,ReceivedUtc,EventUtc);
                """;
            db.Database.ExecuteSqlRaw(sql);
        }
        UpgradeBrokerMinutes(db);
    }

    internal const string StockMinuteSpec = "regular/krx-close/v2";

    internal const string HkMinuteSpec = "regular/hk-close/v3";
    // Keep v1 intact for rollback. Rebuild only verified broker series, preserving
    // original receipt, storage and revision order for as-of queries.
    private static void UpgradeBrokerMinutes(DumbTraderDbContext db)
    {
        using var transaction = db.Database.BeginTransaction();
        if (db.Database.ExecuteSqlRaw("INSERT OR IGNORE INTO MarketSchema VALUES(2)") == 1)
            Copy(StockMinuteSpec,"t8412");
        if (db.Database.ExecuteSqlRaw("INSERT OR IGNORE INTO MarketSchema VALUES(3)") == 1)
            Copy(HkMinuteSpec,"o3103");
        transaction.Commit();

        void Copy(string spec,string source) =>
            db.Database.ExecuteSqlRaw("""
                INSERT OR IGNORE INTO MarketSeries(Environment,Target,Metric,Minutes,Spec)
                SELECT Environment,Target,Metric,Minutes,{0}||substr(Spec,11) FROM MarketSeries
                WHERE Metric='bars' AND Minutes IN (1,5,10) AND (
                    ({1}='t8412' AND Target LIKE 'Stock/%' AND Spec='regular/v1') OR
                    ({1}='o3103' AND (Target LIKE 'OFuture/HKEX/%' OR Target LIKE 'OFuture/HKFE/%')
                      AND Spec LIKE 'regular/v1/%'));

                WITH corrected AS (
                    SELECT b.*, n.Id AS NewId, b.EventUtc-s.Minutes*600000000 AS StartTick
                    FROM MarketBars b JOIN MarketSeries s ON b.SeriesId=s.Id
                    JOIN MarketSeries n ON n.Target=s.Target AND n.Environment=s.Environment
                      AND n.Metric=s.Metric AND n.Minutes=s.Minutes AND n.Spec={0}||substr(s.Spec,11)
                    WHERE (s.Spec='regular/v1' OR s.Spec LIKE 'regular/v1/%') AND s.Metric='bars'
                      AND s.Minutes IN (1,5,10) AND b.Source={1}
                      AND b.EndUtc-b.EventUtc=s.Minutes*600000000
                      AND ({1}='o3103' OR b.EventUtc%864000000000 BETWEEN s.Minutes*600000000 AND 234000000000)
                      AND (b.ReceivedUtc IS NULL OR b.ReceivedUtc>=b.EventUtc)
                ), stamps AS (
                    SELECT *,strftime('%Y-%m-%dT%H:%M:%S+00:00',StartTick/10000000-62135596800,'unixepoch') AS OpenStamp,
                        strftime('%Y-%m-%dT%H:%M:%S+00:00',EventUtc/10000000-62135596800,'unixepoch') AS CloseStamp
                    FROM corrected
                )
                INSERT INTO MarketBars(SeriesId,EventUtc,EndUtc,ReceivedUtc,StoredUtc,Source,Fingerprint,Payload)
                SELECT NewId,StartTick,EventUtc,ReceivedUtc,StoredUtc,Source,
                    json_set(Fingerprint,'$.OpenUtc',OpenStamp,'$.ClosedUtc',CloseStamp),
                    json_set(Payload,'$.OpenUtc',OpenStamp,'$.ClosedUtc',CloseStamp)
                FROM stamps ORDER BY Revision;

                INSERT OR IGNORE INTO MarketCoverage
                SELECT SeriesId,EventUtc,EndUtc,'Observed',max(StoredUtc),NULL,NULL
                FROM MarketBars JOIN MarketSeries ON SeriesId=Id WHERE Spec={0} OR Spec LIKE {0}||'/%'
                GROUP BY SeriesId,EventUtc,EndUtc;
                """,spec,source);
    }

    internal static StoredSample Bar(SeriesKey key, MarketBar b) =>
        new(key, MarketTable.MarketBars, b.OpenUtc.UtcTicks, b.ClosedUtc.UtcTicks, b.ReceivedUtc?.UtcTicks,
            JsonSerializer.Serialize(b), b.Source, JsonSerializer.Serialize(b with { ReceivedUtc = null, Revision = 0 }));
    internal static StoredSample Point(SeriesKey key, MarketPoint p) =>
        new(key, MarketTable.MarketObservations, p.AtUtc.UtcTicks, p.AtUtc.UtcTicks, p.ReceivedUtc?.UtcTicks,
            JsonSerializer.Serialize(p), p.Source, JsonSerializer.Serialize(p with { ReceivedUtc = null, Revision = 0 }));
    internal static StoredSample Depth(SeriesKey key, MonitoringDepth d) =>
        new(key, MarketTable.MarketDepthSnapshots, (d.AtUtc ?? d.ReceivedAtUtc).UtcTicks, d.ReceivedAtUtc.UtcTicks,
            d.ReceivedAtUtc.UtcTicks, JsonSerializer.Serialize(d), "feed", JsonSerializer.Serialize(d));

    private static SqliteCommand Command(DumbTraderDbContext db, string sql, params object?[] values)
    {
        var command = ((SqliteConnection)db.Database.GetDbConnection()).CreateCommand();
        command.CommandText = sql;
        for (int i = 0; i < values.Length; i++)
            command.Parameters.AddWithValue("$p" + i, values[i] ?? DBNull.Value);
        command.CommandTimeout = 3;
        return command;
    }

    private static SqliteCommand Series(DumbTraderDbContext db, SeriesKey key, bool create) =>
        Command(db, (create ? "INSERT OR IGNORE INTO MarketSeries(Environment,Target,Metric,Minutes,Spec) VALUES($p0,$p1,$p2,$p3,$p4);" : "") +
            "SELECT Id FROM MarketSeries WHERE Environment=$p0 AND Target=$p1 AND Metric=$p2 AND Minutes=$p3 AND Spec=$p4",
            key.Environment, key.Target, key.Metric, key.Minutes, key.Spec);

    internal async Task SaveAsync(IEnumerable<StoredSample> values, DateTimeOffset now, CancellationToken token,
        Func<bool>? current = null, TradingSession? session = null, (string Source,long Key)? checkpoint = null,
        IReadOnlyList<UnverifiedContract>? unverified = null, TradingSession[]? calendar = null)
    {
        await _write.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await using var db = await factory.CreateDbContextAsync(token).ConfigureAwait(false);
            await db.Database.OpenConnectionAsync(token).ConfigureAwait(false);
            var connection = (SqliteConnection)db.Database.GetDbConnection();
            connection.DefaultTimeout = 3;
            using var tx = connection.BeginTransaction();
            int Execute(string sql, params object?[] args)
            {
                using var cmd = Command(db, sql, args);
                cmd.Transaction = tx;
                return cmd.ExecuteNonQuery();
            }
            var changed = 0;
            foreach (var group in values.GroupBy(v => (v.Key, v.Table)))
            {
                using var series = Series(db, group.Key.Key, true);
                series.Transaction = tx;
                var id = (long)series.ExecuteScalar()!;
                var table = group.Key.Table;
                using var insert = Command(db, $"""
                    INSERT INTO {table}(SeriesId, EventUtc, EndUtc, ReceivedUtc, StoredUtc, Source, Fingerprint, Payload)
                    SELECT $p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7
                    WHERE NOT EXISTS (SELECT 1 FROM
                     (SELECT * FROM {table} WHERE SeriesId=$p0 AND EventUtc=$p1 ORDER BY Revision DESC LIMIT 1)
                     WHERE (Fingerprint=$p6 AND (ReceivedUtc IS NOT NULL OR $p3 IS NULL))
                     OR (ReceivedUtc IS NOT NULL AND ($p3 IS NULL OR ReceivedUtc>$p3))
                     OR (Source NOT IN ('feed','legacy') AND $p5 IN ('feed','legacy')))
                    """, id, 0L, 0L, null, now.UtcTicks, "", "", "");
                insert.Transaction = tx;
                foreach (var sample in group)
                {
                    token.ThrowIfCancellationRequested();
                    insert.Parameters[1].Value = sample.At;
                    insert.Parameters[2].Value = sample.Until;
                    insert.Parameters[3].Value = (object?)sample.Received ?? DBNull.Value;
                    insert.Parameters[5].Value = sample.Source;
                    insert.Parameters[6].Value = sample.Fingerprint;
                    insert.Parameters[7].Value = sample.Payload;
                    changed += insert.ExecuteNonQuery();
                }
                foreach (var span in CoveragePlanner.Merge(group.Select(v => new MarketRange(new(v.At, TimeSpan.Zero), new(v.Until, TimeSpan.Zero)))))
                    Execute("INSERT OR REPLACE INTO MarketCoverage VALUES($p0,$p1,$p2,'Observed',$p3,NULL,NULL)",
                        id, span.FromUtc.UtcTicks, span.ToUtc.UtcTicks, now.UtcTicks);
            }
            if (session is { } s && (s.StartUtc < s.EndUtc || s.StartUtc==s.EndUtc && s.Source=="calendar/closed"))
                Execute("INSERT OR IGNORE INTO MarketSessions VALUES($p0,$p1,$p2,$p3,$p4,$p5)", s.Target,
                    s.TradingDay, s.StartUtc.UtcTicks, s.EndUtc.UtcTicks, s.Source, s.ReceivedUtc.UtcTicks);
            if (calendar != null)
                foreach (var day in calendar.GroupBy(row=>(row.Target,row.TradingDay)))
                {
                    token.ThrowIfCancellationRequested();
                    using var read=Command(db,"""
                        SELECT StartUtc,EndUtc,Source FROM MarketSessions WHERE Target=$p0 AND TradingDay=$p1
                        AND ReceivedUtc=(SELECT max(ReceivedUtc) FROM MarketSessions WHERE Target=$p0 AND TradingDay=$p1)
                        ORDER BY StartUtc
                        """,day.Key.Target,day.Key.TradingDay);
                    read.Transaction=tx;
                    var existing=new List<(long,long,string)>();
                    using (var rows=read.ExecuteReader())
                        while (rows.Read()) existing.Add((rows.GetInt64(0),rows.GetInt64(1),rows.GetString(2)));
                    if (existing.SequenceEqual(day.OrderBy(r=>r.StartUtc).Select(r=>(r.StartUtc.UtcTicks,r.EndUtc.UtcTicks,r.Source))))
                        continue;
                    foreach (var row in day)
                        changed+=Execute("INSERT INTO MarketSessions VALUES($p0,$p1,$p2,$p3,$p4,$p5)",
                            row.Target,row.TradingDay,row.StartUtc.UtcTicks,row.EndUtc.UtcTicks,row.Source,row.ReceivedUtc.UtcTicks);
                }
            if (unverified != null)
                foreach (var row in unverified)
                    changed += Execute("INSERT OR IGNORE INTO MarketUnverifiedContracts VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6)",
                        row.Source,row.Id,row.Symbol,row.Day,row.Time,row.Minutes,row.Payload);
            if (checkpoint is { } cp)
                Execute("""
                    INSERT INTO MarketImport VALUES($p0,$p1,$p2)
                    ON CONFLICT(Source) DO UPDATE SET LastKey=excluded.LastKey, Imported=Imported+excluded.Imported
                    """, cp.Source, cp.Key, changed);
            token.ThrowIfCancellationRequested();
            if (current?.Invoke() == false) throw new OperationCanceledException("시장 조회 세션 변경", token);
            tx.Commit();
            if (changed > 0 || session != null) Interlocked.Increment(ref _version);
        }
        finally { _write.Release(); }
    }

    internal async Task<MarketDataRow<T>[]> ReadAsync<T>(SeriesKey key, MarketTable table, MarketReadContext ctx,
        int limit, CancellationToken token, MarketRange? range = null)
    {
        ctx.Check();
        await using var db = await factory.CreateDbContextAsync(token).ConfigureAwait(false);
        await db.Database.OpenConnectionAsync(token).ConfigureAwait(false);
        using var series = Series(db, key, false);
        if (series.ExecuteScalar() is not long id) return [];
        using var cmd = Command(db, $"""
            SELECT Payload, Revision, ReceivedUtc FROM {table} a
            WHERE SeriesId=$p0 AND EventUtc >= $p1 AND EventUtc < $p2 AND EndUtc <= $p3
              AND ($p4 IS NULL OR ReceivedUtc <= $p4)
              AND NOT EXISTS (SELECT 1 FROM {table} b
                WHERE b.SeriesId=a.SeriesId AND b.EventUtc=a.EventUtc AND b.Revision>a.Revision
                AND b.EndUtc <= $p3 AND ($p4 IS NULL OR b.ReceivedUtc <= $p4))
            ORDER BY EventUtc DESC LIMIT $p5
            """, id, range?.FromUtc.UtcTicks ?? 0, range?.ToUtc.UtcTicks ?? DateTimeOffset.MaxValue.UtcTicks,
            ctx.AsOfUtc.UtcTicks, ctx.KnownAtUtc?.UtcTicks, limit);
        using var reader = cmd.ExecuteReader();
        List<MarketDataRow<T>> result = [];
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            result.Add(new(JsonSerializer.Deserialize<T>(reader.GetString(0))!, reader.GetInt64(1),
                reader.IsDBNull(2) ? null : reader.GetInt64(2)));
        }
        ctx.Check();
        result.Reverse();
        return result.ToArray();
    }

    internal async Task<TradingSession[]> SessionsAsync(string target, DateTimeOffset known, CancellationToken token, string? calendar = null)
    {
        await using var db = await factory.CreateDbContextAsync(token).ConfigureAwait(false);
        await db.Database.OpenConnectionAsync(token).ConfigureAwait(false);
        using var cmd = Command(db, """
            SELECT TradingDay,StartUtc,EndUtc,Source,ReceivedUtc FROM (
              SELECT *, dense_rank() OVER (PARTITION BY TradingDay ORDER BY (Target=$p2) DESC,ReceivedUtc DESC,Target DESC) AS pos
              FROM MarketSessions WHERE Target IN ($p0,$p2) AND ReceivedUtc <= $p1)
            WHERE pos=1 ORDER BY StartUtc DESC,ReceivedUtc DESC LIMIT 8192
            """, target, known.UtcTicks, calendar);
        using var reader = cmd.ExecuteReader();
        List<TradingSession> sessions = [];
        while (reader.Read())
            sessions.Add(new(target,reader.GetString(0),new(reader.GetInt64(1),TimeSpan.Zero),
                new(reader.GetInt64(2),TimeSpan.Zero),reader.GetString(3),new(reader.GetInt64(4),TimeSpan.Zero)));
        return sessions.DistinctBy(s => s.StartUtc).ToArray();
    }
}
