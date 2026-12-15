using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DumbTrader.Services;

internal sealed record MonitoringPublication(MonitoringDecision Decision, byte[]? Snapshot);
internal sealed record MonitoringActivity(DateTimeOffset AtUtc, string InstrumentId, string AccountKey,
    string Kind, string Text);

internal sealed class MonitoringDecisionJournal(MarketSupervisor supervisor, SupervisorStore store, TimeProvider clock,
    ISupervisorBroker? broker)
{
    private readonly ConcurrentDictionary<string, string> _stages = new();
    private readonly ConcurrentDictionary<(string Account, string Id), DateTimeOffset> _active = new();
    private readonly ConcurrentDictionary<(string Account, string Id), (DateTimeOffset Issued, string Text)> _checks = new();
    private readonly ConcurrentDictionary<string, Queue<MonitoringActivity>> _events = new();
    private long _version;

    internal long Version => Interlocked.Read(ref _version);
    internal Func<SupervisorInstrument, DateTimeOffset, string?>? Capture { get; set; }
    internal MonitoringDecision[] History(string market, int limit = 200) => store.ReadMonitoringHistory(market, limit);
    internal MonitoringDecision? Latest(string market) => History(market, 1).FirstOrDefault();
    internal string? Snapshot(string decisionId) => store.ReadMonitoringSnapshot(decisionId);
    internal MonitoringValidationReport[] Evaluate(MonitoringDecision target) =>
        MonitoringValidation.Evaluate(store.ReadMonitoringHistory(target.Market, 2000, target), Snapshot);

    internal SupervisorEvidence[] Context(SupervisorInstrument item, DateTimeOffset cutoff)
    {
        try
        {
            if (Capture?.Invoke(item, cutoff) is { } json &&
                JsonSerializer.Deserialize<MonitoringFrame>(json) is { Tape: not null } frame)
                return MonitoringDecisionObservations.Context(item, frame, cutoff);
        }
        catch (Exception ex) { Trace.TraceWarning("관찰 자료 제외: {0}", ex.GetType().Name); }
        return [];
    }

    // Bounded, process-local activity. Only immutable publications are durable pins.
    internal MonitoringActivity[] Events(string market)
    {
        if (!_events.TryGetValue(market, out var queue)) return [];
        lock (queue) return queue.Reverse().ToArray();
    }

    internal void Record(SupervisorAccount account, string instrumentId, string kind, string text)
    {
        var queue = _events.GetOrAdd(account.Market, _ => new());
        var activity = new MonitoringActivity(clock.GetUtcNow(), instrumentId, Key(account), kind, text);
        lock (queue)
        {
            queue.Enqueue(activity);
            if (queue.Count > 240) queue.Dequeue();
        }
    }

    internal void Interrupted(IEnumerable<SupervisorAccount> accounts)
    {
        foreach (var account in accounts)
        {
            var key = Key(account);
            foreach (var pair in _active.Keys.Where(k => k.Account == key))
                Record(account, pair.Id, "분석 중지", "이전 판단 보존 · 재확인 중지");
        }
    }

    internal void UpdateStage(string market, string text) => _stages[market] = text;
    internal void Reset()
    {
        _stages.Clear();
        _active.Clear();
        _checks.Clear();
    }

    internal bool IsActive(MonitoringDecision item) =>
        _active.TryGetValue((item.AccountKey, item.InstrumentId), out var issued) && issued == item.StartedAtUtc;

    internal void ReplaceActive(SupervisorAccount account, IEnumerable<SupervisorPlan> plans)
    {
        var key = Key(account);
        foreach (var pair in _active.Keys.Where(k => k.Account == key)) _active.TryRemove(pair, out _);
        foreach (var plan in plans.Where(p => !p.Omitted)) _active[(key, plan.Selection.InstrumentId)] = plan.IssuedAt;
    }

    internal void SetActive(SupervisorAccount account, SupervisorPlan plan)
    {
        var key = (Key(account), plan.Selection.InstrumentId);
        if (plan.Omitted) _active.TryRemove(key, out _);
        else _active[key] = plan.IssuedAt;
    }

    internal string Stage(string market)
    {
        if (!supervisor.AnalysisEnabled || !supervisor.Accounts.Any(a => a.Market == market)) return "분석 중지";
        var stage = _stages.GetValueOrDefault(market, "분석 대기");
        if (stage != "분석 중" && stage != "재분석 중") return stage;
        // Report only the tool action, never raw model output or error payloads.
        var session = supervisor.GetReasoningLogsSnapshot().Sessions
            .FirstOrDefault(s => s.Market == market && s.CompletedAtUtc is null);
        return session?.Steps.LastOrDefault()?.Action switch
        {
            "compare_instruments" => "종목별 체결·호가 비교 중",
            "find_instruments" or "screen_candidates" => "후보 검토 중",
            "search_tr" or "describe_tr" or "run_tr" => "조회 자료 검토 중",
            "open_source" or "search_news" => "뉴스·공시 검토 중",
            "error" => "일부 자료 조회 실패 · 분석 중",
            _ => stage
        };
    }

    internal string Status(MonitoringDecision? decision, string market)
    {
        var stage = Stage(market);
        if (decision is null) return $"{stage} · 아직 발표된 판단 없음";
        var state = decision.ExpiresAtUtc <= clock.GetUtcNow() ? "판단 만료" :
            supervisor.IsMonitoringCurrent(decision) ? "판단 유효" : "이전 판단";
        var period = supervisor.PeriodStatus(decision.Instrument);
        return $"{stage} · {state}" + (period.Length == 0 ? "" : $" · {period}");
    }

    internal string RecheckStatus(MonitoringDecision decision)
    {
        if (decision.Recheck is not { } c) return "등록된 재확인 조건 없음";
        var now = clock.GetUtcNow();
        if (decision.ExpiresAtUtc <= now || decision.StartedAtUtc.AddMinutes(c.ExpiresMinutes) <= now)
            return "재확인 만료";
        if (!supervisor.IsMonitoringCurrent(decision)) return "재확인 중지";
        return _checks.TryGetValue((decision.AccountKey, decision.InstrumentId), out var check)
            && check.Issued == decision.StartedAtUtc ? check.Text : $"{c.IntervalMinutes}분봉 완성 대기";
    }

    internal void Checked(SupervisorAccount account, SupervisorPlan plan, DateTimeOffset at, string text)
    {
        var kst = TimeZoneInfo.ConvertTime(at, MarketTime.Seoul);
        _checks[(Key(account), plan.Selection.InstrumentId)] = (plan.IssuedAt, $"{kst:HH:mm:ss} · {text}");
        Record(account, plan.Selection.InstrumentId, "조건 검사", $"{kst:HH:mm:ss} 완성봉 · {text}");
    }

    internal static string Key(SupervisorAccount account) =>
        RoslynScriptRunner.ComputeHash($"{account.Market}/{(account.Key.Length == 0 ? account.Number : account.Key)}");

    internal MonitoringPublication[] Prepare(SupervisorAccountState state, SupervisorUniverse universe,
        SupervisorPlan[] plans)
    {
        var account = state.Account;
        var redact = broker?.PasswordRedactor(account) ?? (static text => text);
        var accountKey = Key(account);
        var alias = $"계좌 {accountKey[..6]}";
        var fallbackSession = Guid.NewGuid();
        var batch = new List<MonitoringPublication>();
        var now = clock.GetUtcNow();
        foreach (var plan in plans)
        {
            var selection = plan.Selection;
            if (plan.Omitted || plan.AccountKey != account.Key || plan.ExpiresAt <= now ||
                !universe.Instruments.TryGetValue(selection.InstrumentId, out var item) ||
                item.Market != account.Market || (selection.Direction == "short" && item.Market != "OFuture"))
                continue;

            var cutoff = plan.DataCutoffUtc ?? plan.IssuedAt;
            if (cutoff > now || cutoff < plan.IssuedAt) continue;
            var id = Guid.NewGuid().ToString("N");
            var evidence = plan.Evidence.Where(e => selection.EvidenceIds.Contains(e.Id)
                    && e.ReceivedAt <= cutoff && !(e.PublishedAt > cutoff))
                .DistinctBy(e => e.Id)
                .Select(e => Link(id, e, account, selection, cutoff, redact)).ToArray();
            var position = state.Positions.GetValueOrDefault(item.Symbol);
            var holding = (position?.LongQuantity > 0, position?.ShortQuantity > 0) switch
            {
                (true, true) => "롱·숏 보유",
                (true, false) => item.Market == "Stock" ? "보유 중" : "롱 보유",
                (false, true) => "숏 보유",
                _ => "보유 없음"
            };
            var invalidation = selection.Rationale?.Invalidation switch
            {
                "below_vwap" => "VWAP 하향 이탈",
                "above_vwap" => "VWAP 상향 이탈",
                "cvd_up" => "CVD 상승",
                "cvd_down" => "CVD 하락",
                _ => "미제시"
            };
            var decision = new MonitoringDecision(id, (plan.AnalysisSessionId ?? fallbackSession).ToString("N"),
                accountKey, alias, item, plan.IssuedAt.ToUniversalTime(), cutoff.ToUniversalTime(),
                default, plan.ExpiresAt.ToUniversalTime(), selection.Direction, selection.StrategyId,
                redact(Scrub(selection.Reason, account)), holding, "", selection.Recheck, invalidation, evidence) { Profile = plan.Profile };
            byte[]? snapshot = null;
            try { snapshot = SupervisorStore.CompressMonitoringSnapshot(Capture?.Invoke(item, cutoff)); }
            catch (Exception ex) { Trace.TraceWarning("판단 시세 고정 실패: {0}", ex.GetType().Name); }
            batch.Add(new(decision, snapshot));
        }
        return batch.ToArray();
    }

    private static string Scrub(string text, SupervisorAccount account)
    {
        if (!string.IsNullOrEmpty(account.Number))
        {
            text = text.Replace(account.Number, "••••", StringComparison.Ordinal);
            var number = account.Number.Replace("-", "", StringComparison.Ordinal);
            if (number.Length != 0) text = text.Replace(number, "••••", StringComparison.Ordinal);
        }
        return Regex.Replace(text, @"(?<!\d)(?:\d[- ]?){9,}\d(?!\d)", "••••");
    }

    private static MonitoringEvidence Link(string decisionId, SupervisorEvidence source,
        SupervisorAccount account, SupervisorSelection selection, DateTimeOffset cutoff, Func<string, string> redact)
    {
        var observations = source.Observations
            .Where(o => o.ReceivedAtUtc <= cutoff && !(o.AsOfUtc > cutoff))
            .Select((o, n) => o with { ObservationId = $"{decisionId}/{source.Id}/{n}" }).ToArray();
        var first = observations.FirstOrDefault();
        var (panel, series) = first?.TrCode switch
        {
            "t1511" => ("B", "breadth"),
            "t1516" => ("B", "relative"),
            "OVC" or "S3_" or "K3_" when first.Field is "flowPercent" or "cvd" => ("B", "flow"),
            "t1101" or "o3106" or "OVH" or "H1_" or "HA_" => ("C", "book"),
            "t1702" or "t1664" => ("C", "investor"),
            "t1637" => ("C", "program"),
            "t1302" => ("B", "flow"),
            null => ("", ""),
            _ => ("A", "price")
        };
        var rationale = selection.Rationale;
        var role = rationale is null ? "인용" : rationale.Support.Contains(source.Id) ? "지지"
            : rationale.Oppose.Contains(source.Id) ? "반대" : "배경";
        var hypothesis = rationale?.Hypothesis switch
        {
            "buy" => account.Market == "Stock" ? "매수 가설" : "롱 가설",
            "short" => "숏 가설",
            "sell" => "축소·청산 가설",
            "hold" => "보유 가설",
            _ => ""
        };
        var times = observations.Select(o => o.AsOfUtc).ToArray();
        return new(source.Id, redact(Scrub(source.Title, account)), source.InstrumentId, role, hypothesis, panel, series,
            source.ReceivedAt.ToUniversalTime(), times.Min() ?? source.PublishedAt,
            times.Max() ?? source.PublishedAt, observations);
    }

    internal void Publish(string market, MonitoringPublication[] batch)
    {
        try
        {
            var count = store.PublishDecisions(batch, clock);
            if (count != 0) Interlocked.Increment(ref _version);
            UpdateStage(market, count == 0 ? "분석 완료 · 새 판단 없음" : "분석 완료");
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("판단 이력 저장 실패: {0}", ex.GetType().Name);
            UpdateStage(market, "이력 저장 실패");
        }
    }
}
