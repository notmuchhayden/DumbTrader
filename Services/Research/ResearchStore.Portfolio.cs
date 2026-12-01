using Microsoft.Data.Sqlite;

namespace DumbTrader.Services;

internal sealed partial class ResearchStore
{
    internal static void InitializePortfolioSql(SqliteConnection db, SqliteTransaction tx)
    {
        using var sql = Command(db, tx, """
            CREATE TABLE IF NOT EXISTS PortfolioMembers(Owner TEXT NOT NULL,Alias TEXT NOT NULL,GroupId TEXT NOT NULL,
                PRIMARY KEY(Owner,Alias));
            CREATE TABLE IF NOT EXISTS PortfolioPolicies(Owner TEXT NOT NULL,GroupId TEXT NOT NULL,Body TEXT NOT NULL,
                PRIMARY KEY(Owner,GroupId));
            CREATE TABLE IF NOT EXISTS PortfolioInstrumentRules(Owner TEXT NOT NULL,GroupId TEXT NOT NULL,Instrument TEXT NOT NULL,Body TEXT NOT NULL,
                PRIMARY KEY(Owner,GroupId,Instrument));
            CREATE TABLE IF NOT EXISTS PortfolioCaps(Owner TEXT NOT NULL,GroupId TEXT NOT NULL,Dimension TEXT NOT NULL,Name TEXT NOT NULL,Body TEXT NOT NULL,
                PRIMARY KEY(Owner,GroupId,Dimension,Name));
            CREATE TABLE IF NOT EXISTS PortfolioFx(Currency TEXT NOT NULL,BaseCurrency TEXT NOT NULL,Observed INTEGER NOT NULL,Body TEXT NOT NULL,
                PRIMARY KEY(Currency,BaseCurrency,Observed));
            CREATE TABLE IF NOT EXISTS PortfolioDecisions(RunId TEXT NOT NULL,EventKey TEXT NOT NULL,Owner TEXT NOT NULL,Alias TEXT NOT NULL,
                GroupId TEXT NOT NULL,At INTEGER NOT NULL,Body TEXT NOT NULL,PRIMARY KEY(RunId,EventKey));
            CREATE INDEX IF NOT EXISTS IX_PortfolioDecisionGroup ON PortfolioDecisions(Owner,GroupId,At);
            """);
        sql.ExecuteNonQuery();
    }

    internal RiskAccount[] RiskAccounts()
    {
        using var db = Open();
        using var sql = Command(db, null, "SELECT Owner, Alias FROM PaperAccounts UNION SELECT Owner,Alias FROM PortfolioMembers ORDER BY Alias,Owner");
        using var rows = sql.ExecuteReader();
        var accounts = new List<RiskAccount>();
        while (rows.Read()) accounts.Add(new(rows.GetString(0), rows.GetString(1)));
        return accounts.ToArray();
    }

    internal void SavePortfolioPolicy(RiskAccount account, PortfolioPolicy policy)
    {
        if (string.IsNullOrWhiteSpace(account.Alias) || !ValidRiskName(policy.Group) || !CurrencyCode(policy.BaseCurrency)
            || !ValidCap(policy.Cap) || !double.IsFinite(policy.GapMultiplier) || policy.GapMultiplier < 1
            || policy.QuoteAgeMinutes is < 1 or > 10080 || policy.FxAgeMinutes is < 1 or > 43200)
            throw new ArgumentException("양수인 한도, 1 이상 갭 배수, 통화 코드와 유효 시간을 입력하세요.");
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        using var member = Command(db, tx, "INSERT OR REPLACE INTO PortfolioMembers VALUES($owner,$alias,$group)",
            ("$owner", account.Owner), ("$alias", account.Alias), ("$group", policy.Group));
        member.ExecuteNonQuery();
        using var put = Command(db, tx, "INSERT OR REPLACE INTO PortfolioPolicies VALUES($owner,$group,$body)",
            ("$owner", account.Owner), ("$group", policy.Group), ("$body", ResearchJson.Write(policy)));
        put.ExecuteNonQuery();
        tx.Commit();
    }

    internal void SaveRiskInstrument(RiskAccount account, RiskInstrumentRule rule)
    {
        if (!ValidRiskName(rule.InstrumentId) || !ValidRiskName(rule.Sector) || !ValidRiskName(rule.Underlying)
            || !Positive(rule.StopDistance)) throw new ArgumentException("종목 ID, 업종, 기초자산과 양수인 손절 거리를 입력하세요.");
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        var group = RequiredGroup(db, tx, account);
        using var put = Command(db, tx, "INSERT OR REPLACE INTO PortfolioInstrumentRules VALUES($owner,$group,$instrument,$body)",
            ("$owner", account.Owner), ("$group", group), ("$instrument", rule.InstrumentId), ("$body", ResearchJson.Write(rule)));
        put.ExecuteNonQuery();
        tx.Commit();
    }

    internal void SaveRiskCap(RiskAccount account, ScopedCap cap)
    {
        if (cap.Dimension is not ("종목" or "업종" or "기초자산" or "통화") || !ValidRiskName(cap.Name) || !ValidCap(cap.Cap))
            throw new ArgumentException("위험 분류와 한도 값을 확인하세요.");
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        var group = RequiredGroup(db, tx, account);
        using var sql = Command(db, tx, "INSERT OR REPLACE INTO PortfolioCaps VALUES($owner,$group,$dim,$name,$body)",
            ("$owner", account.Owner), ("$group", group), ("$dim", cap.Dimension), ("$name", cap.Name), ("$body", ResearchJson.Write(cap)));
        sql.ExecuteNonQuery();
        tx.Commit();
    }

    internal void SaveRiskFx(PortfolioFx fx)
    {
        if (!CurrencyCode(fx.BaseCurrency) || !CurrencyCode(fx.Currency) || fx.Currency == fx.BaseCurrency ||
            !Positive(fx.Rate) || fx.ObservedAtUtc == default)
            throw new ArgumentException("환율은 외화 1단위에 대한 기준 통화 금액과 관측 시각을 입력하세요.");
        using var db = Open();
        using var put = Command(db, null, "INSERT INTO PortfolioFx VALUES($currency,$base,$at,$body) ON CONFLICT DO NOTHING",
            ("$currency", fx.Currency), ("$base", fx.BaseCurrency), ("$at", Ticks(fx.ObservedAtUtc)), ("$body", ResearchJson.Write(fx)));
        if (put.ExecuteNonQuery() != 1) throw new InvalidOperationException("해당 통화와 관측 시각의 환율은 이미 기록되었습니다.");
    }

    private static bool Positive(double number) => double.IsFinite(number) && number > 0;
    private static bool ValidRiskName(string value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 140;
    private static bool CurrencyCode(string value) => value is { Length: 3 } && value.All(c => c is >= 'A' and <= 'Z');
    private static bool ValidCap(ExposureCap cap) => Positive(cap.Gross) && Positive(cap.Net) && Positive(cap.Stress);
    private static string RequiredGroup(SqliteConnection db, SqliteTransaction tx, RiskAccount account) =>
        RiskPolicy(db, tx, account)?.Group ?? throw new InvalidOperationException("먼저 이 계정에 포트폴리오 정책을 저장하세요.");

    private static PortfolioPolicy? RiskPolicy(SqliteConnection db, SqliteTransaction tx, RiskAccount account)
    {
        using var sql = Command(db, tx, """
            SELECT p.Body FROM PortfolioMembers m JOIN PortfolioPolicies p ON m.Owner=p.Owner AND m.GroupId=p.GroupId
            WHERE m.Owner=$owner AND m.Alias=$alias
            """, ("$owner", account.Owner), ("$alias", account.Alias));
        return sql.ExecuteScalar() is string json ? ResearchJson.Read<PortfolioPolicy>(json) : null;
    }

    private static T[] RiskRows<T>(SqliteConnection db, SqliteTransaction tx, string query,
        params (string Key, object? Value)[] args)
    {
        using var sql = Command(db, tx, query, args);
        using var rows = sql.ExecuteReader();
        var result = new List<T>();
        while (rows.Read()) result.Add(ResearchJson.Read<T>(rows.GetString(0)));
        return result.ToArray();
    }

    private sealed record PortfolioBook(PortfolioValuation Valuation, Dictionary<string,RiskInstrumentRule> Rules,
        Dictionary<string,PortfolioFx> Rates, ScopedCap[] Caps, string[] Instruments);

    // Use only a quote already received by the evaluation time and visible to the same SQLite transaction.
    private static PerformanceBook? PortfolioQuote(SqliteConnection db, SqliteTransaction tx,
        DumbTrader.Models.StrategyInstrument instrument, DateTimeOffset at, int maxAgeMinutes)
    {
        using var sql = Command(db, tx, """
            SELECT Body FROM PerformanceBooks WHERE Market=$market AND Symbol=$symbol AND Seen BETWEEN $from AND $through
            ORDER BY Seen DESC LIMIT 1
            """, ("$market", instrument.Market), ("$symbol", instrument.Symbol),
            ("$from", Ticks(at.AddMinutes(-maxAgeMinutes))), ("$through", Ticks(at)));
        return sql.ExecuteScalar() is string json && ResearchJson.Read<PerformanceBook>(json) is { Usable: true } book ? book : null;
    }

    private static PortfolioBook ReadPortfolioBook(SqliteConnection db, SqliteTransaction tx, RiskAccount account,
        PortfolioPolicy policy, DateTimeOffset at, StrategyRun? replace = null)
    {
        var owner = ("$owner", (object?)account.Owner);
        var group = ("$group", (object?)policy.Group);
        var rules = RiskRows<RiskInstrumentRule>(db, tx,
            "SELECT Body FROM PortfolioInstrumentRules WHERE Owner=$owner AND GroupId=$group", owner, group)
            .ToDictionary(r => r.InstrumentId, StringComparer.Ordinal);
        var caps = RiskRows<ScopedCap>(db, tx, "SELECT Body FROM PortfolioCaps WHERE Owner=$owner AND GroupId=$group", owner, group);
        var rates = RiskRows<PortfolioFx>(db, tx, """
            SELECT Body FROM (SELECT Body,row_number() OVER(PARTITION BY Currency ORDER BY Observed DESC) AS n
                FROM PortfolioFx WHERE BaseCurrency=$base AND Observed<=$at) WHERE n=1
            """, ("$base",policy.BaseCurrency), ("$at",Ticks(at))).ToDictionary(r => r.Currency, StringComparer.OrdinalIgnoreCase);
        var valuation = new PortfolioValuation(policy, rules, rates, caps, at);
        var aliases = new HashSet<string>(StringComparer.Ordinal);
        using (var members = Command(db, tx, "SELECT Alias FROM PortfolioMembers WHERE Owner=$owner AND GroupId=$group", owner, group))
        using (var rows = members.ExecuteReader())
            while (rows.Read()) if (SameBook(account.Alias, rows.GetString(0))) aliases.Add(rows.GetString(0));
        using (var capital = Command(db, tx, """
            SELECT a.Alias,a.Currency,a.Capital FROM PaperAccounts a JOIN PortfolioMembers m ON a.Owner=m.Owner AND a.Alias=m.Alias
            WHERE m.Owner=$owner AND m.GroupId=$group
            """, owner, group))
        using (var rows = capital.ExecuteReader())
            while (rows.Read()) if (aliases.Contains(rows.GetString(0))) valuation.AddCapital(rows.GetString(1), rows.GetDouble(2));
        var instruments = new HashSet<string>(StringComparer.Ordinal);
        var liveQuotes = new Dictionary<string, PerformanceBook?>(StringComparer.Ordinal);
        using (var runs = Command(db, tx, $"""
            SELECT {RunColumns} FROM StrategyRuns r JOIN PortfolioMembers m ON r.Account=m.Alias
                AND coalesce(json_extract(r.Definition,'$.owner'),'')=m.Owner
            WHERE r.Mode='paper' AND m.Owner=$owner AND m.GroupId=$group
            """, owner, group))
        using (var rows = runs.ExecuteReader())
            while (rows.Read())
            {
                var run = ReadRun(rows);
                if (!aliases.Contains(run.Definition.Account)) continue;
                if (run.Definition.Id == replace?.Definition.Id) run = replace;
                var id = run.Definition.Target.InstrumentId;
                instruments.Add(id);
                if ((run.Checkpoint.Position?.Quantity ?? 0) != 0 || run.Checkpoint.Order is { ExitOnly: false })
                {
                    if (!liveQuotes.ContainsKey(id)) liveQuotes[id] = PortfolioQuote(db, tx, run.Definition.Target.Instrument, at, policy.QuoteAgeMinutes);
                    valuation.AddRun(run, liveQuotes[id]);
                }
                else valuation.AddRun(run, null);
            }
        return new(valuation, rules, rates, caps, instruments.Order().ToArray());
    }

    // Paired accounts may use identical policy settings but never consume each other's risk budget.
    private static bool SameBook(string a, string b) => a == b || !(IsPairAlias(a) || IsPairAlias(b));
    private static bool IsPairAlias(string a) => a.Length == 23 &&
        (a.StartsWith("PA-", StringComparison.Ordinal) || a.StartsWith("PB-", StringComparison.Ordinal))
        && a[3..].All(Uri.IsHexDigit);

    internal PortfolioView Portfolio(RiskAccount account, DateTimeOffset now)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: true);
        var policy = RiskPolicy(db, tx, account);
        if (policy is null)
            return new(account, null, null, null, [], [], [], [], [], [], []);
        var book = ReadPortfolioBook(db, tx, account, policy, now);
        var decisions = RiskRows<PortfolioDecision>(db, tx, """
            SELECT Body FROM PortfolioDecisions WHERE Owner=$owner AND Alias=$alias ORDER BY At DESC,rowid DESC LIMIT 80
            """, ("$owner", account.Owner), ("$alias", account.Alias));
        return new(account, policy, book.Valuation.Equity, book.Valuation.Profit, book.Valuation.Exposures,
            book.Rules.Values.OrderBy(r => r.InstrumentId).ToArray(), book.Caps, book.Rates.Values.OrderBy(r => r.Currency).ToArray(),
            book.Valuation.Issues, decisions, book.Instruments, book.Valuation.ExposureComplete);
    }
}
