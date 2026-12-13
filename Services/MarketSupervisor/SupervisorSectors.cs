namespace DumbTrader.Services;
internal sealed record SectorMapping(string Sector, DateTimeOffset ObservedAt, string Source = "t3320");
internal sealed partial class SupervisorStore
{
    internal Dictionary<string, SectorMapping> SectorsAt(DateTimeOffset at)
    {
        using var db = Open();
        using var sql = Sql(db, "SELECT Instrument,Sector,MAX(Seen) FROM SupervisorSectors WHERE Seen<=$at GROUP BY Instrument", ("$at", at.UtcTicks));
        using var r = sql.ExecuteReader();
        var result = new Dictionary<string, SectorMapping>(StringComparer.Ordinal);
        while (r.Read())
            result[r.GetString(0)] = new(r.GetString(1), new(r.GetInt64(2), TimeSpan.Zero));
        return result;
    }

    internal void SaveSector(string id, string sector, DateTimeOffset at)
    {
        using var db = Open();
        using var sql = Sql(db, "INSERT OR IGNORE INTO SupervisorSectors VALUES($i,$t,$s)", ("$i", id), ("$t", at.UtcTicks), ("$s", sector));
        sql.ExecuteNonQuery();
    }
}

internal sealed partial class CodexSupervisorAnalyst
{
    private async Task<string?> ReadSectorAsync(string id, Func<bool> reserve, Func<bool> current, CancellationToken token, Action<BrokerQueryResult>? count = null)
    {
        var now = clock.GetUtcNow();
        var cached = store.SectorsAt(now).GetValueOrDefault(id);
        if (cached is not null && MarketTime.KoreaDay(cached.ObservedAt) == MarketTime.KoreaDay(now))
            return cached.Sector;
        try
        {
            if (_tools.Service is {BackfillEnabled:false}) return cached?.Sector;
            var result = await _tools.SectorAsync(id,reserve,current,token);
            count?.Invoke(result);
            if (result.Status == "ok" && result.ReceivedAtUtc is { } seen && result.Rows.FirstOrDefault()?.GetValueOrDefault("sector")is string name && !string.IsNullOrWhiteSpace(name))
            {
                store.SaveSector(id, name, seen);
                return name;
            }
        }
        catch (XingQueryException)
        {
        }

        return null;
    }
}
