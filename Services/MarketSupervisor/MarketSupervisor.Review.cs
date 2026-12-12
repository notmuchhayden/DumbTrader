using System.Collections.Concurrent;
using System.Text.Json;
using DumbTrader.Models;

namespace DumbTrader.Services;
internal sealed partial class SupervisorStore
{
    internal bool SaveReviewedPlan(SupervisorPlan next, SupervisorPlan? expected, DateTimeOffset eventAt, string cause)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        var key = next.Selection.InstrumentId;
        using var read = Sql(db, "SELECT Body FROM SupervisorPlans WHERE Account=$a AND Instrument=$i", ("$a", next.AccountKey), ("$i", key));
        read.Transaction = tx;
        var body = read.ExecuteScalar() as string;
        var old = body is null ? null : JsonSerializer.Deserialize<SupervisorPlan>(body);
        if (old?.IssuedAt != expected?.IssuedAt)
            return false;
        using var log = Sql(db, "INSERT OR IGNORE INTO SupervisorReviewLog VALUES($a,$i,$p,$e,$b)", ("$a", next.AccountKey), ("$i", key), ("$p", expected?.IssuedAt.UtcTicks ?? 0), ("$e", eventAt.UtcTicks), ("$b", $"{key} · {cause} → {next.Selection.Direction} · {next.Selection.Reason}"));
        log.Transaction = tx;
        if (log.ExecuteNonQuery() != 1)
            return false;
        using var write = Sql(db, "INSERT OR REPLACE INTO SupervisorPlans VALUES($a,$i,$b)", ("$a", next.AccountKey), ("$i", key), ("$b", JsonSerializer.Serialize(next)));
        write.Transaction = tx;
        write.ExecuteNonQuery();
        tx.Commit();
        return true;
    }

    internal string[] ResearchStatus(string account, DateTimeOffset now)
    {
        var rows = Plans(account).Where(p => p.Selection.Recheck is not null).Select(p =>
        {
            var c = p.Selection.Recheck!;
            var expiry = ReviewExpiry(p);
            return $"{p.Selection.InstrumentId} · {p.Selection.Reason} · {c.IntervalMinutes}분봉 · 스프레드 ≤ {c.MaxSpreadTicks?.ToString() ?? "—"}틱 · 거래량 ≥ {c.MinVolume?.ToString() ?? "—"} · {(expiry <= now ? "만료" : "관찰")} {expiry.ToLocalTime():HH:mm}";
        }).ToList();
        using var db = Open();
        using var sql = Sql(db, "SELECT Body FROM SupervisorReviewLog WHERE Account=$a ORDER BY Event DESC LIMIT 20", ("$a", account));
        using var r = sql.ExecuteReader();
        while (r.Read())
            rows.Add(r.GetString(0));
        return rows.ToArray();
    }

    internal static DateTimeOffset ReviewExpiry(SupervisorPlan p) => new(Math.Min(p.ExpiresAt.UtcTicks, p.IssuedAt.AddMinutes(p.Selection.Recheck!.ExpiresMinutes).UtcTicks), TimeSpan.Zero);
}

internal sealed partial class MarketSupervisor
{
    private sealed record Review(Settings Settings, SupervisorAccount Account, SupervisorInstrument Instrument, SupervisorPlan? Previous, DateTimeOffset EventAt, string Cause, bool Conditional);
    private readonly ConcurrentDictionary<(string Account, string Id), Review> _reviewQueue = new();
    private readonly ConcurrentDictionary<(string Account, string Id), Review> _conditions = new();
    private readonly ConcurrentDictionary<(string Account, string Id), DateTimeOffset> _reviewTimes = new();
    private readonly ConcurrentDictionary<(string Account, string Id), DateTimeOffset> _requestedBars = new();
    private bool HasRecheck(Settings config, SupervisorAccount account, SupervisorPlan plan) =>
        config.Analysis is { } run && plan.IssuedAt >= run.StartedAt && plan.AccountKey == account.Key &&
        plan.Selection.Recheck is { Valid: true } && SupervisorStore.ReviewExpiry(plan) > _clock.GetUtcNow();
    private void UpdateRecheck(Settings config, SupervisorAccount account, SupervisorPlan plan, SupervisorUniverse universe)
    {
        var key = (account.Key, plan.Selection.InstrumentId);
        if (HasRecheck(config, account, plan) && universe.Instruments.TryGetValue(key.InstrumentId, out var item))
            _conditions[key] = new(config, account, item, plan, default, "", true);
        else
            _conditions.TryRemove(key, out _);
    }

    private void ObserveRechecks(Settings config, string market, string symbol, int minutes, SupervisorBar bar)
    {
        var now = _clock.GetUtcNow();
        foreach (var row in _conditions.Values)
        {
            var p = row.Previous!;
            var c = p.Selection.Recheck!;
            if (!ReferenceEquals(row.Settings.Analysis, config.Analysis) || row.Instrument.Market != market || row.Instrument.Symbol != symbol || c.IntervalMinutes != minutes || bar.ClosedAt <= p.IssuedAt || bar.ClosedAt <= config.Analysis!.StartedAt || bar.ClosedAt > now || now - bar.ClosedAt > TimeSpan.FromMinutes(1) || SupervisorStore.ReviewExpiry(p) <= now)
                continue;
            var key = (row.Account.Key, row.Instrument.Id);
            if (_requestedBars.GetValueOrDefault(key) >= bar.ClosedAt) continue;
            if (bar.Volume < c.MinVolume)
            {
                Monitoring.Checked(row.Account, p, bar.ClosedAt, $"거래량 {bar.Volume:N0} · 미충족");
                continue;
            }
            var tick = market == "Stock" ? SupervisorOrderRules.StockTick(bar.Close, row.Instrument.IsEtf) : row.Instrument.MasterTick;
            var book = _feedCoordinator?.RecheckBook(market, symbol);
            if (c.MaxSpreadTicks.HasValue && (book is not { } b || b.At > now || now - b.At > TimeSpan.FromSeconds(5) || b.Bid <= 0 || b.Ask < b.Bid || tick <= 0))
            {
                Monitoring.Checked(row.Account, p, bar.ClosedAt, "호가 지연·시각 미확인으로 보류");
                continue;
            }
            if (c.MaxSpreadTicks is { } max && book is { } pair && (pair.Ask - pair.Bid) / tick > max)
            {
                Monitoring.Checked(row.Account, p, bar.ClosedAt, "스프레드 미충족");
                continue;
            }
            // Keep the claim even after dequeue, so a corrected copy of the same bar
            // cannot start another analysis while the first request is in flight.
            if (!_requestedBars.TryAdd(key, bar.ClosedAt) &&
                (!_requestedBars.TryGetValue(key, out var last) || last >= bar.ClosedAt ||
                 !_requestedBars.TryUpdate(key, bar.ClosedAt, last))) continue;
            Monitoring.Checked(row.Account, p, bar.ClosedAt, "조건 충족 · 재분석 요청");
            QueueReview(config, row.Account, row.Instrument, p, bar.ClosedAt, $"{minutes}분봉 종가 {bar.Close}, 거래량 {bar.Volume}, 매수/매도 {book?.Bid}/{book?.Ask}");
        }
    }

    private void QueueReview(Settings config, SupervisorAccount account, SupervisorInstrument item, SupervisorPlan? p, DateTimeOffset at, string cause)
    {
        var key = (account.Key, item.Id);
        if (p is null && at - _reviewTimes.GetValueOrDefault(key) < TimeSpan.FromMinutes(2))
            return;
        var review = new Review(config, account, item, p, at, cause, p is not null);
        _reviewQueue.AddOrUpdate(key, review, (_, old) => old.Conditional && ReferenceEquals(old.Settings.Analysis, config.Analysis) ? old : review);
    }

    private async Task ProcessNextReviewAsync(Settings config, CancellationToken token)
    {
        var next = _reviewQueue.OrderByDescending(p => p.Value.Conditional).ThenBy(p => p.Value.EventAt).FirstOrDefault();
        if (next.Value is null || !_reviewQueue.TryRemove(next))
            return;
        var work = next.Value;
        if (!ReferenceEquals(config.Analysis, work.Settings.Analysis) || !IsAnalysisCurrent(config))
            return;
        var now = _clock.GetUtcNow();
        var previous = _store.Plans(work.Account.Key).FirstOrDefault(p => p.Selection.InstrumentId == work.Instrument.Id);
        if (work.Conditional && (previous?.IssuedAt != work.Previous!.IssuedAt || SupervisorStore.ReviewExpiry(work.Previous) <= now))
            return;
        var universe = Volatile.Read(ref _universe);
        if (universe is null || !universe.Instruments.ContainsKey(work.Instrument.Id))
            return;
        using var run = CancellationTokenSource.CreateLinkedTokenSource(token, config.Analysis!.Token);
        Monitoring.UpdateStage(work.Account.Market, "재분석 중");
        Monitoring.Record(work.Account, work.Instrument.Id, "재분석", work.Conditional ? "조건 충족 후 검토 시작" : "가격 변동 검토 시작");
        try
        {
            await AnalyzeReviewAsync(config, work, universe, previous, run.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested) { }
        catch (Exception ex) when (IsAnalysisCurrent(config))
        {
            Monitoring.UpdateStage(work.Account.Market, "재분석 실패");
            Monitoring.Record(work.Account, work.Instrument.Id, "재분석 실패", "직전 발표 유지");
            Report($"{work.Account.Market} 재분석", ex);
        }
    }

    private async Task AnalyzeReviewAsync(Settings config, Review work, SupervisorUniverse universe,
        SupervisorPlan? previous, CancellationToken token)
    {
        var state = await _broker.ReadAccountAsync(work.Account, token).ConfigureAwait(false);
        var target = work.Instrument;
        var limited = new SupervisorUniverse(new Dictionary<string, SupervisorInstrument> { { target.Id, target } }, universe.Candidates.Where(c => c.Instrument.Id == target.Id).ToArray(), universe.Status)
        {
            ScannedAt = universe.ScannedAt,
            ReadMonitoring = Monitoring.Context,
            ReviewContext = $"{target.Id} 재확인 · {work.Cause} · 직전 판단 {previous?.Selection.Reason} · 근거 {string.Join(", ", previous?.Evidence.Select(e => e.Title) ?? [])}"};
        // Include a watched instrument even if no longer ranked in the latest scan.
        var result = await _analyst.PlanAsync(state, limited, token).ConfigureAwait(false);
        if (!IsAnalysisCurrent(config)) return;
        var plan = result.SingleOrDefault(p => p.Selection.InstrumentId == target.Id);
        var publications = plan is null ? [] : Monitoring.Prepare(state, limited, [plan]);
        lock (_settingsGate)
        {
            if (!IsAnalysisCurrent(config)) return;
            Monitoring.UpdateStage(work.Account.Market, "재분석 종료 · 새 판단 없음");
            if (plan is null || plan.AccountKey != work.Account.Key || plan.ExpiresAt <= _clock.GetUtcNow()
                || plan.IssuedAt < config.Analysis!.StartedAt || plan.IssuedAt < previous?.IssuedAt
                || work.Conditional && SupervisorStore.ReviewExpiry(work.Previous!) <= _clock.GetUtcNow())
                return;
            if (_store.SaveReviewedPlan(plan, previous, work.EventAt, work.Cause))
            {
                _reviewTimes[(work.Account.Key, target.Id)] = work.EventAt;
                UpdateRecheck(config, work.Account, plan, universe);
                Monitoring.SetActive(work.Account, plan);
                Monitoring.Publish(work.Account.Market, publications);
                WakeExecution();
            }
        }
    }
}
