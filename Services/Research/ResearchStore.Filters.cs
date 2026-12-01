using Microsoft.Data.Sqlite;

namespace DumbTrader.Services;

internal sealed partial class ResearchStore
{
    private static void CreateFilterSchema(SqliteConnection db, SqliteTransaction tx)
    {
        using var cmd = Command(db, tx, """
            CREATE TABLE IF NOT EXISTS PerformanceBooks(Market TEXT, Symbol TEXT, Seen INTEGER, Bucket INTEGER, Body TEXT NOT NULL,
                PRIMARY KEY(Market,Symbol,Bucket));
            CREATE INDEX IF NOT EXISTS IX_PerformanceBooks_Time ON PerformanceBooks(Market,Symbol,Seen);
            CREATE TABLE IF NOT EXISTS FilterTape(Market TEXT, Symbol TEXT, EventKey TEXT, EventAt INTEGER NOT NULL,
                Seen INTEGER NOT NULL, Price REAL NOT NULL, Cumulative INTEGER NOT NULL, PRIMARY KEY(Market,Symbol,EventKey));
            CREATE INDEX IF NOT EXISTS IX_FilterTape_Time ON FilterTape(Market,Symbol,Seen);
            CREATE TABLE IF NOT EXISTS FilterStudies(Id TEXT PRIMARY KEY, Market TEXT NOT NULL, Symbol TEXT NOT NULL,
                FinalDay INTEGER NOT NULL, EndDay INTEGER NOT NULL, Body TEXT NOT NULL, Report TEXT);
            CREATE INDEX IF NOT EXISTS IX_FilterStudies_Target ON FilterStudies(Market,Symbol,EndDay);
            """);
        cmd.ExecuteNonQuery();
    }

    internal void SaveMarketObservations(IReadOnlyList<MarketSample> samples, IReadOnlyList<MarketGap>? gaps = null)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var book = Command(db, tx, """
            INSERT INTO PerformanceBooks VALUES($m,$s,$at,$bucket,$body)
            ON CONFLICT(Market,Symbol,Bucket) DO UPDATE SET Seen=excluded.Seen,Body=excluded.Body WHERE excluded.Seen<Seen
            """, ("$m", ""), ("$s", ""), ("$at", 0L), ("$bucket", 0L), ("$body", ""));
        using var tick = Command(db, tx, """
            INSERT OR IGNORE INTO FilterTape VALUES($m,$s,$key,$event,$seen,$price,$vol)
            """, ("$m", ""), ("$s", ""), ("$key", ""), ("$event", 0L), ("$seen", 0L), ("$price", 0d), ("$vol", 0L));
        foreach (var sample in samples)
        {
            if (sample.Book is { Usable: true } b)
            {
                book.Parameters["$m"].Value = b.Market;
                book.Parameters["$s"].Value = b.Symbol;
                book.Parameters["$at"].Value = Ticks(b.ObservedAt);
                book.Parameters["$bucket"].Value = b.ObservedAt.ToUnixTimeSeconds();
                book.Parameters["$body"].Value = ResearchJson.Write(b);
                book.ExecuteNonQuery();
            }
            if (sample.Tick is not { } t) continue;
            tick.Parameters["$m"].Value = sample.Market;
            tick.Parameters["$s"].Value = sample.Symbol;
            tick.Parameters["$key"].Value = t.Key;
            tick.Parameters["$event"].Value = Ticks(t.Time);
            tick.Parameters["$seen"].Value = Ticks(t.Received);
            tick.Parameters["$price"].Value = t.Price;
            tick.Parameters["$vol"].Value = t.Volume;
            tick.ExecuteNonQuery();
        }
        foreach (var g in gaps ?? [])
        {
            using var missing = Command(db, tx, """
                INSERT INTO PerformanceFeedGaps VALUES($m,$s,$a,$b,$n)
                ON CONFLICT(Market,Symbol,Started) DO UPDATE SET Ended=max(Ended,$b),Lost=Lost+$n
                """, ("$m", g.Market), ("$s", g.Symbol), ("$a", Ticks(g.From)), ("$b", Ticks(g.Through)), ("$n", g.Lost));
            missing.ExecuteNonQuery();
        }
        tx.Commit();
    }

    internal PerformanceBook? BookAt(string market, string symbol, DateTimeOffset asOf)
    {
        using var db = Open();
        return BookAt(db, null, market, symbol, asOf);
    }

    private static PerformanceBook? BookAt(SqliteConnection db, SqliteTransaction? tx, string market, string symbol, DateTimeOffset asOf)
    {
        using var cmd = Command(db, tx, """
            SELECT Body FROM PerformanceBooks WHERE Market=$m AND Symbol=$s AND Seen BETWEEN $from AND $to
            ORDER BY Seen DESC LIMIT 1
            """, ("$m", market), ("$s", symbol), ("$from", Ticks(asOf.AddSeconds(-5))), ("$to", Ticks(asOf)));
        return cmd.ExecuteScalar() is string json ? ResearchJson.Read<PerformanceBook>(json) : null;
    }

    internal void RegisterFilter(FilterStudy study)
    {
        study.Validate();
        var registeredDay = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(study.Registered,
            TimeZoneInfo.FindSystemTimeZoneById(study.Zone)).Date);
        if (registeredDay >= study.Forward)
            throw new InvalidOperationException("첫 전진 구간이 시작되기 전에 실험을 등록하세요. 이후 구간에는 미사용 날짜를 지정해야 합니다.");
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        using var check = Command(db, tx, "SELECT Body, Report IS NULL FROM FilterStudies WHERE Market=$m AND Symbol=$s AND EndDay>=$first",
            ("$m", study.Instrument.Market), ("$s", study.Instrument.Symbol), ("$first", study.Start.DayNumber));
        using (var rows = check.ExecuteReader())
            while (rows.Read())
            {
                var prior = ResearchJson.Read<FilterStudy>(rows.GetString(0));
                if (study.Final <= prior.End && study.End >= prior.Start ||
                    rows.GetBoolean(1) && study.Start <= prior.End && study.End >= prior.Final)
                    throw new InvalidOperationException("이미 사용한 관측 구간이나 다른 실험의 예약된 최종 기간이 겹칩니다.");
            }
        study = study with { FeeTerms = ReadFeeTerms(db, tx, study.Instrument) };
        using var insert = Command(db, tx, "INSERT INTO FilterStudies VALUES($id,$m,$s,$f,$e,$body,NULL)",
            ("$id", Key(study.Id)), ("$m", study.Instrument.Market), ("$s", study.Instrument.Symbol),
            ("$f", study.Final.DayNumber), ("$e", study.End.DayNumber), ("$body", ResearchJson.Write(study)));
        insert.ExecuteNonQuery();
        tx.Commit();
    }

    internal FilterStudy[] FilterStudies(bool pendingOnly = false)
    {
        using var db = Open();
        using var cmd = Command(db, null, "SELECT Body FROM FilterStudies WHERE $all=1 OR Report IS NULL ORDER BY rowid DESC",
            ("$all", pendingOnly ? 0 : 1));
        using var rows = cmd.ExecuteReader();
        var studies = new List<FilterStudy>();
        while (rows.Read()) studies.Add(ResearchJson.Read<FilterStudy>(rows.GetString(0)));
        return studies.ToArray();
    }

    internal FilterReport? FilterResult(Guid id)
    {
        using var db = Open();
        using var cmd = Command(db, null, "SELECT Report FROM FilterStudies WHERE Id=$id", ("$id", Key(id)));
        return cmd.ExecuteScalar() is string json ? ResearchJson.Read<FilterReport>(json) : null;
    }

    internal FilterReport EvaluateFilter(Guid id, DateTimeOffset now)
    {
        if (FilterResult(id) is { } existing) return existing;
        var study = FilterStudies().Single(x => x.Id == id);
        var zone = TimeZoneInfo.FindSystemTimeZoneById(study.Zone);
        if (DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).Date) <= study.End)
            throw new InvalidOperationException("최종 거래일이 끝나면 동결된 구간을 검증할 수 있습니다.");
        using var db = Open();
        using var read = db.BeginTransaction(deferred: true);
        var historyStart = study.Instrument.Market == "Stock" ? study.Start.AddDays(-study.HistoryDays * 3 - 7) : study.Start;
        var from = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(historyStart.ToDateTime(TimeOnly.MinValue), zone));
        var to = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(study.End.AddDays(1).ToDateTime(TimeOnly.MinValue), zone));
        var target = new (string, object?)[] { ("$m", study.Instrument.Market), ("$s", study.Instrument.Symbol), ("$a", Ticks(from)), ("$b", Ticks(to)) };
        using var tape = Command(db, read, """
            SELECT EventAt,Seen,Price,Cumulative,EventKey FROM FilterTape WHERE Market=$m AND Symbol=$s AND Seen>=$a AND Seen<$b
            ORDER BY Seen,EventAt,Cumulative,EventKey
            """, target);
        IEnumerable<StudyTick> TicksInOrder()
        {
            using var rows = tape.ExecuteReader();
            while (rows.Read()) yield return new(At(rows.GetInt64(0)), At(rows.GetInt64(1)), rows.GetDouble(2), rows.GetInt64(3), rows.GetString(4));
        }
        var report = FilterAnalysis.EvaluateOrdered(study, TicksInOrder(),
            at => BookAt(db, read, study.Instrument.Market, study.Instrument.Symbol, at), now);
        using var gaps = Command(db, read, """
            SELECT COALESCE(SUM(Lost),0) FROM PerformanceFeedGaps WHERE Market=$m AND Symbol=$s AND Ended>=$a AND Started<$b
            """, target);
        var lost = Convert.ToInt64(gaps.ExecuteScalar());
        if (lost > 0)
            report = report with
            {
                Status = "자료 부족",
                LostObservations = lost,
                Splits = report.Splits.Select(s => s with { Status = "수집 누락" }).ToArray()
            };
        read.Commit();
        using var save = Command(db, null, "UPDATE FilterStudies SET Report=$r WHERE Id=$id AND Report IS NULL",
            ("$id", Key(id)), ("$r", ResearchJson.Write(report)));
        return save.ExecuteNonQuery() == 1 ? report : FilterResult(id)!;
    }
}
