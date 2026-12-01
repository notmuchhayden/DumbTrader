using DumbTrader.Models;
using Microsoft.Data.Sqlite;

namespace DumbTrader.Services;

internal sealed partial class ResearchStore
{
    internal static void CreateDatedTermsSchema(SqliteConnection db, SqliteTransaction tx)
    {
        using var cmd = Command(db, tx, """
            CREATE TABLE IF NOT EXISTS DatedExecutionTerms(
                Market TEXT NOT NULL, Symbol TEXT NOT NULL, Day INTEGER NOT NULL, Body TEXT NOT NULL,
                PRIMARY KEY(Market,Symbol,Day));
            """);
        cmd.ExecuteNonQuery();
    }

    internal FeeTerm[] FeeTerms(StrategyInstrument? target = null)
    {
        using var db = Open();
        return ReadFeeTerms(db, null, target);
    }

    private static FeeTerm[] ReadFeeTerms(SqliteConnection db, SqliteTransaction? tx, StrategyInstrument? target)
    {
        using var cmd = Command(db, tx, """
            SELECT Body FROM DatedExecutionTerms WHERE $market IS NULL OR
                (Market=$market AND (Symbol='' OR Symbol=$symbol)) ORDER BY Market,Symbol,Day
            """, ("$market",target?.Market), ("$symbol",target?.Symbol.ToUpperInvariant()));
        using var rows = cmd.ExecuteReader();
        var result = new List<FeeTerm>();
        while (rows.Read()) result.Add(ResearchJson.Read<FeeTerm>(rows.GetString(0)));
        return result.ToArray();
    }

    internal void SaveFeeTerm(FeeTerm term)
    {
        if (term.Market is not ("Stock" or "OFuture") || term.Effective == default || term.Symbol.Length > 64)
            throw new InvalidOperationException("시장, 종목 코드와 적용일을 확인하세요.");
        StrategyEvolutionOptions.ValidateCosts(term.Fees);
        term = term with { Symbol = term.Symbol.Trim().ToUpperInvariant() };
        using var db = Open();
        using var cmd = Command(db, null, """
            INSERT INTO DatedExecutionTerms VALUES($m,$s,$day,$body)
            ON CONFLICT(Market,Symbol,Day) DO UPDATE SET Body=excluded.Body
            """, ("$m",term.Market), ("$s",term.Symbol), ("$day",term.Effective.DayNumber), ("$body",ResearchJson.Write(term)));
        cmd.ExecuteNonQuery();
    }

    internal void RemoveFeeTerm(FeeTerm term)
    {
        using var db = Open();
        using var cmd = Command(db, null, "DELETE FROM DatedExecutionTerms WHERE Market=$m AND Symbol=$s AND Day=$day AND Body=$body",
            ("$m",term.Market), ("$s",term.Symbol), ("$day",term.Effective.DayNumber), ("$body",ResearchJson.Write(term)));
        if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException("일정이 변경되었습니다. 창을 다시 열어 확인하세요.");
    }
}
