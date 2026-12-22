namespace DumbTrader.Services;

public sealed partial class XingTrQuerySchedulerService
{
    internal enum RateMode { Legacy, PerTrInterval, Independent }
    private volatile RateMode _configuredMode;
    private volatile bool _quotaFallback;
    internal RateMode Mode => _quotaFallback ? RateMode.Legacy : _configuredMode;

    internal static RateMode SelectMode(string? host, string? setting) =>
        host is not ("demo.ebestsec.co.kr" or "hts.ebestsec.co.kr") ? RateMode.Legacy : setting?.Trim().ToLowerInvariant() switch
        {
            null or "" or "independent" => RateMode.Independent,
            "interval" => RateMode.PerTrInterval,
            _ => RateMode.Legacy
        };

    internal void BeginSession(RateMode mode)
    {
        lock (_stateLock)
        {
            // Keep actual attempts across reconnects. Policies belong to the current server only.
            _knownRates.Clear();
            _configuredMode = mode;
            _lastRateVerified = false;
            _queueRevision++;
        }
        Wake();
    }

    internal void PrimeRate(string code, ServerRateCounters? counters, long generation)
    {
        if (counters is not { HasPolicy: true }) return;
        lock (_stateLock)
            if ((Guard?.Generation ?? 0) == generation)
                _knownRates.TryAdd(code, counters);
    }

    private string ModeText => _quotaFallback ? "쿼터 초과 · 전역 제한 복구" : Mode switch
    {
        RateMode.Independent => "TR별 한도",
        RateMode.PerTrInterval => "TR별 간격",
        _ => "전역 제한"
    };

    internal string CapacityText
    {
        get
        {
            var waiting = PendingCount;
            lock (_sentAt)
            {
                var delay = GetGlobalDelay(_clock.GetTimestamp(), pace: Mode == RateMode.Legacy);
                var remaining = Math.Max(0, WindowLimit - _sentAt.Count);
                var summary = $"{ModeText} · 최근 10분 TR {_sentAt.Count}회 · 대기 {waiting}건";
                if (Mode == RateMode.Independent) return summary + " · 미검증 요청은 전역 제한";
                return summary + $" · 전체 잔여 {remaining}회 · 일반 조회 가능 {Math.Max(0, remaining - ProtectedTransmissions)}회" +
                    (delay > TimeSpan.Zero ? $" · 전역 대기 {delay.TotalSeconds:F1}초" : "");
            }
        }
    }

    // Called under _stateLock. Display local usage separately from the broker's last sample.
    private string PolicySummary()
    {
        var now = _clock.GetTimestamp();
        var rows = new List<string> { $"{ModeText} · 한도 확인 {_knownRates.Count}종" };
        foreach (var (code, history) in _sentAtByTr.OrderBy(x => x.Key))
        {
            var used = history.Count(t => _clock.GetElapsedTime(t, now) < Window);
            if (used == 0) continue;
            if (!_knownRates.TryGetValue(code, out var rate)) rows.Add($"{code} {used}회 · 한도 미확인");
            else rows.Add($"{code} {rate.PerSec}건/{rate.BaseSec}초 · 최근 10분 로컬 {used}회 · " +
                (rate.Limit == 0 ? "10분 제한 없음" : $"로컬 잔여 {Math.Max(0, rate.Limit - used)}회" +
                    (rate.Requests < 0 ? " · 서버 사용량 미확인" : $" · 직전 서버 {rate.Requests}/{rate.Limit}")));
        }
        return string.Join("\n", rows);
    }

    internal Capacity ResearchCapacity(string? code = null, bool quote = false, int plannedAhead = 0)
    {
        lock (_stateLock)
        {
            var now = _clock.GetTimestamp();
            var rate = code == null ? null : _knownRates.GetValueOrDefault(code);
            var mode = Mode;
            var relaxed = mode != RateMode.Legacy && rate?.CanSchedule(mode) == true;
            var independent = relaxed && mode == RateMode.Independent;
            var waiting = plannedAhead + _queue.Count(r => (!quote || r.Priority <= XingRequestPriority.AnalysisQuote) &&
                (!relaxed || string.Equals(r.TrCode, code, StringComparison.OrdinalIgnoreCase)));
            var remaining = int.MaxValue;
            var delay = TimeSpan.Zero;
            if (!independent)
            {
                lock (_sentAt)
                {
                    var ceiling = WindowLimit - ProtectedTransmissions;
                    delay = GetGlobalDelay(now, ceiling, pace: !relaxed);
                    remaining = Math.Max(0, ceiling - _sentAt.Count);
                }
            }
            if (code != null && rate != null)
            {
                // Cached server usage can be stale. Only a fresh sample may veto a dispatch.
                var trDelay = CalculateDelay(code, null, now).Delay;
                if (trDelay > delay) delay = trDelay;
                if (rate.Limit > 0 && _sentAtByTr.TryGetValue(code, out var history))
                    remaining = Math.Min(remaining, Math.Max(0, rate.Limit -
                        history.Count(t => _clock.GetElapsedTime(t, now) < Window)));
                if (relaxed)
                    delay += TimeSpan.FromSeconds((double)rate.BaseSec / rate.PerSec) * waiting;
            }
            if (!relaxed) delay += MinimumInterval * waiting;
            return new(waiting, remaining, delay);
        }
    }

    internal bool CanRotate(string code)
    {
        lock (_stateLock)
        {
            if (ChartPaused || _queue.Count!=0 || _inFlight.Count!=0 ||
                _quotaRejectedAt is long at && _clock.GetElapsedTime(at)<Window) return false;
            var capacity = ResearchCapacity(code);
            return capacity.Remaining>ProtectedTransmissions && capacity.Earliest<TimeSpan.FromSeconds(1);
        }
    }

    // One second is reserved for the response. Planned 1/5-minute reads share a TR.
    internal TimeSpan BarPreparationBudget(string code, int plannedAhead, TimeSpan elapsed)
    {
        if (code is "t8412" or "o3103" && ChartPaused) return TimeSpan.Zero;
        var baseline = TimeSpan.FromSeconds(3);
        if (Mode != RateMode.Independent)
            return CanQueueResearch(TimeSpan.FromSeconds(2), out _, code: code) ? baseline : TimeSpan.Zero;
        var capacity = ResearchCapacity(code, plannedAhead: plannedAhead);
        if (capacity.Remaining <= capacity.Waiting || elapsed + capacity.Earliest >= TimeSpan.FromSeconds(5))
            return TimeSpan.Zero;
        return TimeSpan.FromSeconds(Math.Min(6, baseline.TotalSeconds + elapsed.TotalSeconds + capacity.Earliest.TotalSeconds));
    }

    internal TimeSpan QuoteBudget(string code) =>
        EstimateQuoteBudget(ResearchCapacity(code, quote: true).Earliest, 0);

    internal static TimeSpan EstimateQuoteBudget(TimeSpan delay, int ahead) =>
        TimeSpan.FromSeconds(Math.Clamp(Math.Ceiling((delay + MinimumInterval * ahead).TotalSeconds + 2), 3, 7));

    internal bool CanQueueResearch(TimeSpan budget, out string reason, bool quote = false, string? code = null)
    {
        var capacity = ResearchCapacity(code, quote);
        var allowed = capacity.Remaining > capacity.Waiting && capacity.Earliest < budget;
        reason = allowed ? "" : $"혼잡으로 추가 TR 보류 · {capacity} · 조회 기한 {budget.TotalSeconds:F0}초";
        return allowed;
    }
}
