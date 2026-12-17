namespace DumbTrader.Services;

// One counter per analysis. Prefetch consumes both its own allowance and the parent allowance.
internal sealed class ResearchQueryBudget(string label, int limit, Func<bool>? parent = null)
{
    internal const int AnalysisLimit = 10;
    internal const int PrefetchLimit = 4;
    private readonly object _gate = new();
    private int _used;
    internal int Used => Volatile.Read(ref _used);

    internal bool Reserve()
    {
        lock (_gate)
        {
            if (_used >= limit)
                throw new XingQueryException("budget_exhausted", $"[{label}] 조회 예산 소진 ({_used}/{limit}건)");
            if (parent != null && !parent()) return false;
            _used++;
            return true;
        }
    }

    // A coalesced request needs only one active caller with credit.
    internal static bool ReserveAny(IEnumerable<Func<bool>> callers)
    {
        HashSet<string>? reasons = null;
        foreach (var reserve in callers)
        {
            try
            {
                if (reserve()) return true;
            }
            catch (XingQueryException ex) when (ex.Code == "budget_exhausted")
            {
                (reasons ??= []).Add(ex.Message);
            }
        }
        if (reasons != null) throw new XingQueryException("budget_exhausted", string.Join(" · ", reasons));
        return false;
    }
}
