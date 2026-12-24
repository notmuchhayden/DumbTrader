using System.Collections.Concurrent;

namespace DumbTrader.Services;

internal sealed class OrderReadDeferredException() : InvalidOperationException("미체결 주문 재조회 대기 중");

internal sealed class SupervisorAccountReader(ISupervisorBroker broker, TimeProvider clock)
{
    private static readonly TimeSpan IdleLifetime = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan DispatchReserve = TimeSpan.FromSeconds(3);

    private sealed class Entry
    {
        internal readonly SemaphoreSlim Gate = new(1);
        internal volatile SupervisorAccountState? Snapshot;
        internal int PriorityReads;
        internal int FlatChecks;
        internal DateTimeOffset NextFlatCheck;
        internal string? RiskCause;
        internal DateTimeOffset NextRiskCheck;
        internal int Failures;
        internal DateTimeOffset RetryAt;
        internal long? FailedEpoch;
        internal long FailedGeneration;
    }

    private readonly ConcurrentDictionary<string, Entry> entries = new();
    internal void Clear() => entries.Clear();
    internal void Invalidate(string key) => entries.TryRemove(key, out _);
    internal bool IsCurrent(SupervisorAccountState state) =>
        ReferenceEquals(entries.GetValueOrDefault(state.Account.Key)?.Snapshot, state) &&
        state.Epoch == broker.Epoch && state.ConnectionGeneration == broker.ConnectionGeneration;

    // Monitoring only. Entry and exit decisions still need a fresh broker check.
    internal SupervisorAccountState? RecentHolding(SupervisorAccount account)
    {
        if (!entries.TryGetValue(account.Key, out var entry) ||
            entry.Gate.CurrentCount == 0 || entry.Snapshot is not
                { Incomplete: false, EntryRestricted: false } state)
            return null;
        var now = clock.GetUtcNow();
        return state.Account == account && state.Epoch == broker.Epoch &&
            state.ConnectionGeneration == broker.ConnectionGeneration &&
            (account.Market == "OFuture" ? state.TradeDay != default :
                account.Market == "Stock" && state.StockOrdersVerified && state.TradeDay == DateOnly.FromDateTime(Day(now))) &&
            Day(state.ObservedAt) == Day(now) &&
            state.ObservedAt <= now && now - state.ObservedAt < TimeSpan.FromSeconds(3) &&
            state.Positions.Values.Any(p => p.LongQuantity > 0 || p.ShortQuantity > 0) && !state.Orders.Any(o => o.Remaining > 0) &&
            entries.GetValueOrDefault(account.Key) == entry ? state : null;
    }

    internal static bool CanExitHolding(SupervisorAccountState prior, SupervisorAccountState fresh,
        SupervisorPosition position, out bool exposureChanged)
    {
        exposureChanged = false;
        if (fresh.Incomplete || fresh.Account.Market != "OFuture" && !fresh.StockOrdersVerified ||
            fresh.Account != prior.Account || fresh.Epoch != prior.Epoch ||
            fresh.ConnectionGeneration != prior.ConnectionGeneration || fresh.TradeDay != prior.TradeDay) return false;

        bool Working(SupervisorBrokerOrder order) => order.Symbol == position.Symbol && order.Remaining > 0;
        var changed = fresh.Positions.GetValueOrDefault(position.Symbol) != position;
        var pending = fresh.Orders.Any(Working);
        // Invalid snapshots still block dispatch. Only verified new information
        // should wake the execution loop ahead of its next scheduled poll.
        exposureChanged = fresh.ObservedAt >= prior.ObservedAt && (changed || pending && !prior.Orders.Any(Working));
        return !changed && !pending;
    }

    // Replace the entry so a queued routine read can never hold up preflight.
    internal async Task<(SupervisorAccountState State, Func<bool> StillCurrent, bool ReusedBalance)> PreflightAsync(
        SupervisorAccount account, CancellationToken token, bool fastDemo = false, bool exit = false)
    {
        var entry = new Entry();
        await entry.Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            // A verified flat demo balance may cover multiple signals. Every signal still
            // needs a fresh order history and the original balance expires even after a recheck.
            var old = entries.GetValueOrDefault(account.Key);
            var recent = old?.Snapshot;
            var now = clock.GetUtcNow();
            var reuse = !exit && fastDemo && account.Market == "Stock" &&
                recent is { Incomplete: false, EntryRestricted: false, StockOrdersVerified: true, StockEquity: > 0 } &&
                recent.Account == account && recent.Epoch == broker.Epoch && broker.CanSubmitScalp(account, recent.Epoch) &&
                recent.ConnectionGeneration == broker.ConnectionGeneration && recent.ObservedAt <= now &&
                now - recent.ObservedAt <= IdleLifetime - DispatchReserve && Day(recent.ObservedAt) == Day(now) &&
                recent.TradeDay == DateOnly.FromDateTime(Day(now)) && recent.Funds.GetValueOrDefault("KRW") > 0 &&
                recent.Positions.Count == 0 && !recent.Orders.Any(o => o.Remaining > 0) &&
                old!.Gate.CurrentCount != 0 && entries.TryUpdate(account.Key, entry, old);
            if (!reuse) entries[account.Key] = entry;
            var state = await (reuse ? broker.RecheckEntryAsync(recent!,token) :
                exit ? broker.ReadRiskAccountAsync(account, token) :
                broker.ReadAccountAsync(account, token)).ConfigureAwait(false);
            entry.Snapshot = state;
            bool Current() => entries.GetValueOrDefault(account.Key) == entry && state.Epoch == broker.Epoch &&
                (!reuse || !state.Incomplete && state.StockOrdersVerified && state.ObservedAt == recent!.ObservedAt &&
                    clock.GetUtcNow() >= state.ObservedAt && clock.GetUtcNow() - state.ObservedAt < IdleLifetime &&
                    broker.CanSubmitScalp(account, state.Epoch)) &&
                state.ConnectionGeneration == broker.ConnectionGeneration &&
                state.Account.Key == account.Key && Day(state.ObservedAt) == Day(clock.GetUtcNow());
            return (state, Current, reuse);
        }
        finally { entry.Gate.Release(); }
    }

    private static DateTime Day(DateTimeOffset at) => at.ToOffset(TimeSpan.FromHours(9)).Date;

    internal async Task<SupervisorAccountState> ReadAsync(SupervisorAccount account, CancellationToken token,
        bool execution = false, bool unresolved = false, bool agedFuture = false, string? riskCause = null)
    {
        while (true)
        {
            var entry = entries.GetOrAdd(account.Key, _ => new());
            var beforeWait = Volatile.Read(ref entry.PriorityReads);
            await entry.Gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (entries.GetValueOrDefault(account.Key) != entry) continue;
                var last = entry.Snapshot;
                var now = clock.GetUtcNow();
                if (entry.RetryAt > now && entry.FailedEpoch == broker.Epoch &&
                    entry.FailedGeneration == broker.ConnectionGeneration)
                    throw new OrderReadDeferredException();
                var valid = last != null && !last.Incomplete && !last.EntryRestricted && last.Epoch == broker.Epoch && last.Account == account &&
                    last.ConnectionGeneration == broker.ConnectionGeneration &&
                    Day(last.ObservedAt) == Day(now) && last.ObservedAt <= now;
                var idle = valid && !unresolved && !last!.Positions.Values.Any(p => p.LongQuantity != 0 || p.ShortQuantity != 0)
                    && !last.Orders.Any(o => o.Remaining > 0);
                // Only a verified flat snapshot may defer an old unresolved order. New notices
                // replace the entire entry. An active order, exposure or urgent wake always wins.
                var retry = agedFuture && execution && unresolved && account.Market == "OFuture";
                var flatRetry = retry && valid && last!.TradeDay != default && last.Positions.Count == 0 &&
                    !last.Orders.Any(o => o.Remaining > 0);
                if (flatRetry && now < entry.NextFlatCheck) return last!;
                // Only suppress identical polls of an old entry with no working order.
                // Never use this snapshot to submit an exit. Notices invalidate the entry.
                if (riskCause != null && execution && unresolved && account.Market == "OFuture" &&
                    valid && last!.Positions.Count > 0 && last.TradeDay != default &&
                    !last.Orders.Any(o => o.Remaining > 0) && entry.RiskCause == riskCause &&
                    now < entry.NextRiskCheck) return last;
                if (!flatRetry && execution) entry.FlatChecks = 0;
                // Concurrent callers can share a priority read that finished while waiting.
                // Never promote a background refresh, stale session or unresolved order.
                if (valid && !unresolved && entry.PriorityReads != beforeWait &&
                    now - last!.ObservedAt < TimeSpan.FromSeconds(3)) return last;
                // Only analysis can otherwise reuse an exposed account.
                if (valid && !unresolved && (idle || !execution) &&
                    now - last!.ObservedAt < (idle ? IdleLifetime : TimeSpan.FromSeconds(8))) return last;

                SupervisorAccountState state;
                if (idle)
                {
                    // Bound the entire multi-page refresh, including the wait for protected capacity.
                    using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
                    budget.CancelAfter(TimeSpan.FromSeconds(7));
                    state = await broker.ReadRoutineAccountAsync(account, budget.Token).ConfigureAwait(false);
                }
                else if (unresolved && !flatRetry) state = await broker.ReadRiskAccountAsync(account, token).ConfigureAwait(false);
                else state = await broker.ReadAccountAsync(account, token).ConfigureAwait(false);
                if (entries.GetValueOrDefault(account.Key) != entry && !(execution && unresolved)) continue;
                if (state.Epoch != broker.Epoch || state.ConnectionGeneration != broker.ConnectionGeneration || state.Account.Key != account.Key ||
                    Day(state.ObservedAt) != Day(clock.GetUtcNow()))
                    throw new InvalidOperationException("계좌 조회 중 로그인 또는 기준일 변경");
                // A burst of partial fills must not starve cancellation by restarting
                // the full account read indefinitely. Never use this snapshot for orders.
                if (entries.GetValueOrDefault(account.Key) != entry) return state with { Incomplete=true };
                if (!idle) Interlocked.Increment(ref entry.PriorityReads);
                entry.RiskCause = riskCause;
                entry.NextRiskCheck = clock.GetUtcNow().AddSeconds(15);
                if (retry && !state.Incomplete && !state.EntryRestricted && state.TradeDay != default &&
                    state.Positions.Count == 0 && !state.Orders.Any(o => o.Remaining > 0))
                {
                    entry.NextFlatCheck = clock.GetUtcNow().AddSeconds(Math.Min(45, 3 << entry.FlatChecks));
                    entry.FlatChecks = Math.Min(4, entry.FlatChecks + 1);
                }
                else
                {
                    entry.FlatChecks = 0;
                    entry.NextFlatCheck = default;
                }
                entry.Failures = 0;
                entry.RetryAt = default;
                return entry.Snapshot = state;
            }
            catch (XingQueryException ex) when (ex.InnerException is StockOrderIdentityException)
            {
                // Never serve an earlier balance after an unidentified open order.
                entry.Snapshot = null;
                entry.FailedEpoch = broker.Epoch;
                entry.FailedGeneration = broker.ConnectionGeneration;
                entry.Failures = Math.Min(4, entry.Failures + 1);
                entry.RetryAt = clock.GetUtcNow().AddSeconds(1 << entry.Failures);
                throw;
            }
            finally { entry.Gate.Release(); }
        }
    }
}
