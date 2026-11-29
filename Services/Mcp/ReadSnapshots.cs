using System.Text.Json;

namespace DumbTrader.Services;

internal sealed record CapturedMarketSnapshot(Guid Id, string InstrumentId, string Interval, DateTimeOffset AsOfUtc,
    JsonElement Evidence);

public sealed class ReadSnapshots(TimeProvider clock)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);
    private readonly Dictionary<Guid, Snapshot> _snapshots = new();
    private readonly object _gate = new();

    private sealed record Snapshot(Guid Owner, string Tool, DateTimeOffset Expires, int Count, int Limit,
        Func<int, string?, object> Page, string? Summary, CapturedMarketSnapshot? Captured);

    internal object Add(Guid owner, string tool, Guid id, int count, int limit,
        Func<int, string?, object> page, string? summary = null, CapturedMarketSnapshot? captured = null)
    {
        lock (_gate)
        {
            Prune();
            var internalRequest = owner == Guid.Empty;
            var samePool = _snapshots.Where(pair => (pair.Value.Owner == Guid.Empty) == internalRequest).ToArray();
            if (samePool.Length >= (internalRequest ? 8 : 24))
                _snapshots.Remove(samePool.MinBy(pair => pair.Value.Expires).Key);
            _snapshots.Add(id, new(owner, tool, clock.GetUtcNow() + Lifetime, count, limit, page, summary, captured));
            return page(0, count > limit ? Cursor(id, limit) : null);
        }
    }

    internal object Continue(Guid owner, string tool, string cursor)
    {
        var parts = cursor.Split('.');
        if (parts.Length != 2 || !Guid.TryParseExact(parts[0], "N", out var id) ||
            !int.TryParse(parts[1], out var offset) || offset <= 0)
            throw new MarketReadException("INVALID_CURSOR", "Use the nextCursor from the previous page.");
        lock (_gate)
        {
            Prune();
            if (!_snapshots.TryGetValue(id, out var snapshot) || snapshot.Owner != owner || snapshot.Tool != tool)
                throw new MarketReadException("SNAPSHOT_EXPIRED", "Start a new query to obtain a cursor.");
            if (offset >= snapshot.Count || offset % snapshot.Limit != 0)
                throw new MarketReadException("INVALID_CURSOR", "Use the nextCursor from the previous page.");
            var next = offset + snapshot.Limit;
            return snapshot.Page(offset, next < snapshot.Count ? Cursor(id, next) : null);
        }
    }

    public string? Describe(Guid id)
    {
        lock (_gate)
        {
            Prune();
            return _snapshots.TryGetValue(id, out var entry) ? entry.Summary : null;
        }
    }

    internal CapturedMarketSnapshot? FindEvidence(Guid id)
    {
        lock (_gate)
        {
            Prune();
            return _snapshots.TryGetValue(id, out var entry) ? entry.Captured : null;
        }
    }

    internal void RemoveOwner(Guid owner)
    {
        lock (_gate)
            foreach (var id in _snapshots.Where(pair => pair.Value.Owner == owner).Select(pair => pair.Key).ToArray())
                _snapshots.Remove(id);
    }

    private void Prune()
    {
        var now = clock.GetUtcNow();
        foreach (var id in _snapshots.Where(pair => pair.Value.Expires <= now).Select(pair => pair.Key).ToArray())
            _snapshots.Remove(id);
    }

    private static string Cursor(Guid id, int offset) => $"{id:N}.{offset}";
}
