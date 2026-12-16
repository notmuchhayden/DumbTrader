using System.Collections.Concurrent;

namespace DumbTrader.Services;

internal sealed class SupervisorAccountReader(ISupervisorBroker broker, TimeProvider clock)
{
    private sealed class Entry
    {
        internal readonly SemaphoreSlim Gate = new(1);
        internal SupervisorAccountState? Snapshot;
    }

    private readonly ConcurrentDictionary<string, Entry> entries = new();
    internal void Clear() => entries.Clear();
    internal void Invalidate(string key) => entries.TryRemove(key, out _);

    // Replace the entry so a queued routine read can never hold up preflight.
    internal async Task<(SupervisorAccountState State, Func<bool> StillCurrent)> PreflightAsync(
        SupervisorAccount account, CancellationToken token)
    {
        var entry = new Entry();
        await entry.Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            entries[account.Key] = entry;
            var state = await broker.ReadAccountAsync(account, token).ConfigureAwait(false);
            entry.Snapshot = state;
            bool Current() => entries.GetValueOrDefault(account.Key) == entry && state.Epoch == broker.Epoch &&
                state.ConnectionGeneration == broker.ConnectionGeneration &&
                state.Account.Key == account.Key && Day(state.ObservedAt) == Day(clock.GetUtcNow());
            return (state, Current);
        }
        finally { entry.Gate.Release(); }
    }

    private static DateTime Day(DateTimeOffset at) => at.ToOffset(TimeSpan.FromHours(9)).Date;

    internal async Task<SupervisorAccountState> ReadAsync(SupervisorAccount account, CancellationToken token,
        bool execution = false, bool unresolved = false)
    {
        while (true)
        {
            var entry = entries.GetOrAdd(account.Key, _ => new());
            await entry.Gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (entries.GetValueOrDefault(account.Key) != entry) continue;
                var last = entry.Snapshot;
                var now = clock.GetUtcNow();
                var valid = last != null && last.Epoch == broker.Epoch && last.Account == account &&
                    last.ConnectionGeneration == broker.ConnectionGeneration &&
                    Day(last.ObservedAt) == Day(now) && last.ObservedAt <= now;
                var idle = valid && !unresolved && !last!.Positions.Values.Any(p => p.LongQuantity != 0 || p.ShortQuantity != 0)
                    && !last.Orders.Any(o => o.Remaining > 0);
                // Only analysis can reuse an exposed account. Execution always refreshes it.
                if (valid && !unresolved && (idle || !execution) &&
                    now - last!.ObservedAt < TimeSpan.FromSeconds(idle ? 45 : 8)) return last;

                SupervisorAccountState state;
                if (idle)
                {
                    // Bound the entire multi-page refresh, including the wait for protected capacity.
                    using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
                    budget.CancelAfter(TimeSpan.FromSeconds(7));
                    state = await broker.ReadRoutineAccountAsync(account, budget.Token).ConfigureAwait(false);
                }
                else state = await broker.ReadAccountAsync(account, token).ConfigureAwait(false);
                if (entries.GetValueOrDefault(account.Key) != entry) continue;
                if (state.Epoch != broker.Epoch || state.ConnectionGeneration != broker.ConnectionGeneration || state.Account.Key != account.Key ||
                    Day(state.ObservedAt) != Day(clock.GetUtcNow()))
                    throw new InvalidOperationException("계좌 조회 중 로그인 또는 기준일 변경");
                return entry.Snapshot = state;
            }
            finally { entry.Gate.Release(); }
        }
    }
}
