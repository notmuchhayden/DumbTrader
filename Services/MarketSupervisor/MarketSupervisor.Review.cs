using System.Collections.Concurrent;
using System.Text.Json;
using DumbTrader.Models;

namespace DumbTrader.Services;
internal sealed partial class SupervisorStore
{
    internal bool SaveReviewedPlan(SupervisorPlan next, SupervisorPlan? expected, DateTimeOffset eventAt, string cause, DateTimeOffset? reviewedAt=null)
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
        next = next.ContinueBuy(old,reviewedAt ?? eventAt);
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
        config.Analysis is { } run && plan.IssuedAt >= run.StartedAt && plan.AccountKey == account.Key && CurrentProfile(plan,account.Market) &&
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
        if (item.Market=="Stock" && !StockScanAllowed(_clock.GetUtcNow(),false)) return;
        var key = (account.Key, item.Id);
        if (p is null && at - _reviewTimes.GetValueOrDefault(key) < TimeSpan.FromMinutes(2))
            return;
        var review = new Review(config, account, item, p, at, cause, p is not null);
        _reviewQueue.AddOrUpdate(key, review, (_, old) => old.Conditional && ReferenceEquals(old.Settings.Analysis, config.Analysis) ? old : review);
    }

    private async Task ReviewLoopAsync(CancellationToken token)
    {
        // One dispatcher owns reservations. A later event for a busy symbol stays queued.
        var running = new List<(Review[] Items, Task Task)>();
        while (!token.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(1), _clock, token).ConfigureAwait(false);
                running.RemoveAll(r => r.Task.IsCompleted);
                var config = Volatile.Read(ref _settings);
                var universe = Volatile.Read(ref _universe);
                if (universe is null || !IsAnalysisCurrent(config) || running.Count >= 2) continue;
                var busy = running.SelectMany(r => r.Items).Select(r => (r.Account.Key, r.Instrument.Id)).ToHashSet();
                var pending = _reviewQueue.ToArray().Where(p => !busy.Contains(p.Key))
                    .OrderByDescending(p => p.Value.Conditional).ThenBy(p => p.Value.EventAt)
                    .GroupBy(p => (p.Key.Account, p.Value.Conditional));
                foreach (var group in pending)
                {
                    // Allow a brief burst to coalesce without delaying completed-bar conditions.
                    if (!group.Key.Conditional && group.Count() < 6 &&
                        _clock.GetUtcNow() - group.First().Value.EventAt < TimeSpan.FromSeconds(1)) continue;
                    var batch = new List<Review>();
                    foreach (var pair in group.Take(6))
                    {
                        if (!_reviewQueue.TryRemove(pair)) continue;
                        var item = pair.Value;
                        if (item.Instrument.Market=="Stock" && !StockScanAllowed(_clock.GetUtcNow(),false)) continue;
                        if (!ReferenceEquals(config.Analysis, item.Settings.Analysis) ||
                            !universe.Instruments.ContainsKey(item.Instrument.Id)) continue;
                        if (!item.Conditional && item.EventAt - _reviewTimes.GetValueOrDefault(pair.Key) < TimeSpan.FromMinutes(2))
                            continue;
                        batch.Add(item);
                    }
                    if (batch.Count == 0) continue;
                    var items = batch.ToArray();
                    running.Add((items, RunReviewAsync(config, universe, items, token)));
                    if (running.Count >= 2) break;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            catch (Exception ex) { Report("재분석 대기열", ex); }
        }
        await Task.WhenAll(running.Select(r => r.Task)).ConfigureAwait(false);
    }

    // IssuedAt is the analysis start, not the time the response arrived.
    // At equal timestamps the event review wins regardless of delivery order.
    internal static string? PlanConflict(SupervisorPlan candidate, SupervisorPlan? prior, bool review,
        string symbol, SupervisorAccountState input, SupervisorAccountState? latest, long generation)
    {
        if (input.ConnectionGeneration!=generation) return "분석 중 연결 변경";
        if (latest!=null && latest.Epoch==input.Epoch && latest.Account==input.Account &&
            latest.ObservedAt>=input.ObservedAt && (latest.ConnectionGeneration!=generation ||
            latest.TradeDay!=input.TradeDay || latest.Positions.GetValueOrDefault(symbol)!=input.Positions.GetValueOrDefault(symbol)))
            return "분석 중 거래일·보유 상태 변경";
        if (prior!=null && (prior.IssuedAt>candidate.IssuedAt || !review && prior.IssuedAt==candidate.IssuedAt))
            return $"기존 {prior.Selection.Direction} 유지 · 기준 {prior.IssuedAt:O}";
        return null;
    }

    private bool CanApplyPlan(string kind, SupervisorPlan plan, SupervisorPlan? prior, bool review,
        SupervisorInstrument item, SupervisorAccountState state)
    {
        var reason=PlanConflict(plan,prior,review,item.Symbol,state,
            _lastAccountStates.GetValueOrDefault(state.Account.Key),_broker.ConnectionGeneration);
        if (reason==null) return true;
        var message=$"{kind} {plan.Selection.Direction} 제외 · 기준 {plan.IssuedAt:O} · {reason}";
        Monitoring.Record(state.Account,item.Id,"판단 충돌",message);
        _log.Log($"[AI 운용 판단 충돌] {item.Id} · {message}");
        return false;
    }

    private async Task RunReviewAsync(Settings config, SupervisorUniverse universe, Review[] batch, CancellationToken token)
    {
        var account = batch[0].Account;
        var profile = Profile(account.Market);
        var kind = batch[0].Conditional ? "재확인 조건 충족" : "가격 급변";
        using var run = CancellationTokenSource.CreateLinkedTokenSource(token, config.Analysis!.Token);
        try
        {
            if (!IsAnalysisCurrent(config)) return;
            var previous = _store.Plans(account.Key).ToDictionary(p => p.Selection.InstrumentId);
            bool Valid(Review work) => !work.Conditional ||
                previous.GetValueOrDefault(work.Instrument.Id)?.IssuedAt == work.Previous!.IssuedAt &&
                CurrentProfile(work.Previous,account.Market) &&
                SupervisorStore.ReviewExpiry(work.Previous) > _clock.GetUtcNow();
            var jobs = batch.Where(j => !IsManual(j.Instrument) && Valid(j)).ToArray();
            if (jobs.Length == 0) return;
            Monitoring.UpdateStage(account.Market, $"{kind} · {jobs.Length}종목 재분석");
            foreach (var job in jobs)
                Monitoring.Record(account, job.Instrument.Id, "재분석", $"{kind} · {job.Cause}");
            var state = await _accounts.ReadAsync(account, run.Token).ConfigureAwait(false);
            var quotes = await _broker.ReadBatchQuotesAsync(jobs.Select(j => j.Instrument).ToArray(), run.Token)
                .ConfigureAwait(false);
            if (state.Epoch != config.Epoch || !IsAnalysisCurrent(config)) return;
            var refreshed = _clock.GetUtcNow();
            var prices = quotes.Where(q => q.LastPrice > 0).DistinctBy(q => q.Instrument.Id).ToDictionary(q => q.Instrument.Id);
            var active = jobs.Where(Valid).Where(j => prices.ContainsKey(j.Instrument.Id)).ToDictionary(j => j.Instrument.Id);
            foreach (var job in jobs.Where(j => !prices.ContainsKey(j.Instrument.Id)))
                Monitoring.Record(account, job.Instrument.Id, "재분석 보류", "최신 시세 미수신 · 직전 발표 유지");
            if (active.Count == 0)
            {
                Monitoring.UpdateStage(account.Market, "재분석 보류 · 시세 또는 조건 확인 필요");
                return;
            }
            var limited = new SupervisorUniverse(active.ToDictionary(p => p.Key, p => p.Value.Instrument),
                active.Keys.Select(id => prices[id]).ToArray(), universe.Status)
            {
                AnalysisKind = kind,
                RequestedAt = active.Values.Min(j => j.EventAt),
                ScannedAt = refreshed,
                ReadMonitoring = Monitoring.Context,
                FeedContextFor = _controls.Context,
                ReviewContext = string.Join("\n", active.Select(p =>
                    $"{p.Key} 재확인 · {p.Value.Cause} (발생 {p.Value.EventAt:O}) · 갱신 현재가 {prices[p.Key].LastPrice} ({refreshed:O}) · 직전 판단 {previous.GetValueOrDefault(p.Key)?.Selection.Reason}"))
            };
            var result = await _analyst.PlanAsync(ForAnalysis(state), limited, run.Token).ConfigureAwait(false);
            var changed = false;
            lock (_settingsGate)
            {
                if (!IsAnalysisCurrent(config) || run.IsCancellationRequested || profile != Profile(account.Market)) return;
                var current = _store.Plans(account.Key).ToDictionary(p => p.Selection.InstrumentId);
                foreach (var plan in result)
                {
                    var id = plan.Selection.InstrumentId;
                    if (!CurrentProfile(plan, account.Market) || !active.TryGetValue(id, out var work) || plan.AccountKey != account.Key ||
                        plan.ExpiresAt <= _clock.GetUtcNow() || plan.IssuedAt < config.Analysis.StartedAt) continue;
                    var prior = current.GetValueOrDefault(id);
                    if (!CanApplyPlan(kind,plan,prior,true,work.Instrument,state) || work.Conditional &&
                        (prior?.IssuedAt != work.Previous!.IssuedAt || !Valid(work))) continue;
                    var publications = Monitoring.Prepare(state, limited, [plan]);
                    if (!_store.SaveReviewedPlan(plan, prior, work.EventAt, work.Cause,_clock.GetUtcNow())) continue;
                    _reviewTimes[(account.Key, id)] = work.EventAt;
                    UpdateRecheck(config, account, plan, universe);
                    Monitoring.SetActive(account, plan);
                    Monitoring.Publish(account.Market, publications);
                    changed = true;
                }
                if (!changed) Monitoring.UpdateStage(account.Market, "재분석 종료 · 새 판단 없음");
            }
            if (changed) WakeExecution();
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!IsAnalysisCurrent(config)) return;
            Monitoring.UpdateStage(account.Market, "재분석 실패");
            foreach (var work in batch) Monitoring.Record(account, work.Instrument.Id, "재분석 실패", "직전 발표 유지");
            Report($"{account.Market} 재분석", ex);
        }
    }
}
