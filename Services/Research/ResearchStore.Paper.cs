namespace DumbTrader.Services;

internal sealed record ResearchPaperFill(Guid EventId, Guid RunId, string Market, string Symbol, string Strategy,
    DateTimeOffset ObservedAtUtc, DateTime MarketLocalTime, long Before, long After, double Price);

internal sealed partial class ResearchStore
{
    internal void RecordPaperFill(ResearchPaperFill fill)
    {
        using var db = Open();
        using var cmd = Command(db, null, """
            INSERT OR IGNORE INTO PaperFills VALUES($id,$run,$market,$symbol,$at,$body)
            """, ("$id", Key(fill.EventId)), ("$run", Key(fill.RunId)), ("$market", fill.Market),
            ("$symbol", fill.Symbol), ("$at", Ticks(fill.ObservedAtUtc)), ("$body", ResearchJson.Write(fill)));
        cmd.ExecuteNonQuery();
    }

    internal ResearchPaperFill[] PaperChanges(DateTimeOffset from, DateTimeOffset through)
    {
        using var db = Open();
        using var cmd = Command(db, null, """
            SELECT Body FROM (
                SELECT Body,Observed,rowid FROM PaperFills WHERE Observed >= $from AND Observed <= $through
                ORDER BY Observed DESC,rowid DESC LIMIT 100
            ) ORDER BY Observed,rowid
            """, ("$from", Ticks(from)), ("$through", Ticks(through)));
        using var reader = cmd.ExecuteReader();
        var lines = new List<ResearchPaperFill>();
        while (reader.Read()) lines.Add(ResearchJson.Read<ResearchPaperFill>(reader.GetString(0)));
        return lines.ToArray();
    }

    internal ResearchPaperFill[] PaperPositions(DateTimeOffset asOf)
    {
        using var db = Open();
        using var cmd = Command(db, null, """
            SELECT Body FROM (
                SELECT Body, Market, Symbol, ROW_NUMBER() OVER
                    (PARTITION BY RunId,Market,Symbol ORDER BY Observed DESC,rowid DESC) AS Rank
                FROM PaperFills WHERE Observed<=$at
            ) WHERE Rank=1 AND json_extract(Body,'$.after')<>0 ORDER BY Market,Symbol LIMIT 100
            """, ("$at", Ticks(asOf)));
        using var rows = cmd.ExecuteReader();
        var positions = new List<ResearchPaperFill>();
        while (rows.Read()) positions.Add(ResearchJson.Read<ResearchPaperFill>(rows.GetString(0)));
        return positions.ToArray();
    }
}
