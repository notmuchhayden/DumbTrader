namespace DumbTrader.Services;

internal sealed class AutomatedStrategyPlanner(ResearchStore store, StrategyLabService lab, StrategyOperationsService operations,
    TimeProvider clock, LoggingService log)
{
    private static readonly Guid Owner = Guid.Parse("aee51880-a4a9-4307-b799-572442946275");
    private const string Account = "AUTO-RESEARCH";
    private sealed record Selection(ResearchDecision Decision, ResearchJudgment Judgment)
    {
        internal OperationAuthorization Authorization => new(Decision.DecisionId, Judgment.ValidUntilUtc);
        internal bool AllowsEntry(DateTimeOffset now) => Judgment.ValidUntilUtc > now &&
            Judgment.Action is "select" or "maintain" && Judgment.MissingInputs.Length == 0;
    }

    internal async Task StepAsync(ResearchOptions options, CancellationToken token)
    {
        var now = clock.GetUtcNow();
        var open = store.Runs(activeOnly: true).Where(run => run.Definition.Owner == Owner).ToArray();
        if (!options.Analyze || !options.AutomatePaper)
        {
            foreach (var run in open) operations.Stop(run.Definition.Id);
            return;
        }

        var recent = store.StrategicDecisions(now, !options.IncludeExternalEvidence);
        var latest = Latest(recent);
        foreach (var run in open.Where(run => run.Definition.Mode == "paper"))
        {
            if (!latest.TryGetValue(run.Definition.Target.InstrumentId, out var selection)) continue;
            if (!selection.AllowsEntry(now))
            {
                if (selection.Judgment.ValidUntilUtc > now) operations.Stop(run.Definition.Id);
                continue;
            }
            operations.RenewAuthorization(run, selection.Authorization);
        }

        foreach (var plan in store.StrategyPlans(now))
        {
            token.ThrowIfCancellationRequested();
            latest.TryGetValue(plan.InstrumentId, out var selection);
            try { await ProgressAsync(plan, selection, now, token).ConfigureAwait(false); }
            catch (MarketReadException ex) when (ex.Code is "BUSY" or "PAPER_RUN_EXISTS")
            {
                Update(plan, now.AddMinutes(2), plan.State, ex.Message);
            }
            catch (MarketReadException ex) when (ex.Code is "SOURCE_CHANGED" or "VALIDATION_REQUIRED" or "TARGET_CHANGED" or "DATASET_CHANGED")
            {
                Update(plan, now, "failed", ex.Message);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
            {
                log.Log($"자동 전략 작업 {plan.Id:N} 실패 ({ex.GetType().Name})");
                Update(plan, now.AddMinutes(15), plan.State, Short(ex.Message));
            }
        }

        if (recent.FirstOrDefault() is not { } briefing || store.FindJob(briefing.JobId) is not { } inputJob) return;
        var source = ResearchJson.Read<ResearchAnalysisInput>(inputJob.Request.InputJson);
        foreach (var market in source.Instruments.GroupBy(item => item.InstrumentId.Split('/')[0]))
        {
            var choice = market.FirstOrDefault(candidate => latest.TryGetValue(candidate.InstrumentId, out var current)
                && current.Decision.DecisionId == briefing.DecisionId && current.Judgment.Action == "select"
                && current.AllowsEntry(now) && candidate.Quality == "ready");
            if (choice is not null) store.AdmitStrategyPlan(briefing.DecisionId, choice.InstrumentId, choice.Interval, now);
        }
    }

    internal async Task RunModelJobAsync(ResearchLease lease, bool includeExternalEvidence, CancellationToken token)
    {
        var now = clock.GetUtcNow();
        try
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
            var remaining = (lease.Job.LeaseUntilUtc ?? lease.Job.Request.ExpiresAtUtc) - now;
            if (remaining <= TimeSpan.Zero) throw new TimeoutException("자동 전략 작업의 임대가 끝났습니다.");
            lifetime.CancelAfter(remaining);
            var id = ResearchJson.Read<Guid>(lease.Job.Request.InputJson);
            var plan = store.StrategyPlan(id) ?? throw new InvalidOperationException("자동 전략 계획이 없습니다.");
            switch (lease.Job.Request.Kind)
            {
                case "auto_draft" when plan.State == "draft":
                    var recent = Latest(store.StrategicDecisions(now, !includeExternalEvidence));
                    if (!recent.TryGetValue(plan.InstrumentId, out var choice) ||
                        choice.Decision.DecisionId != plan.DecisionId || !choice.AllowsEntry(now))
                        throw new InvalidOperationException("초안 생성에 사용한 판단이 변경되었거나 만료되었습니다.");
                    await lab.GenerateAsync(plan.DecisionId, plan.InstrumentId, lifetime.Token, plan.Id, lease).ConfigureAwait(false);
                    break;
                case "auto_review" when plan.State == "review":
                    await lab.ReviewAsync(plan.Id, lifetime.Token, lease).ConfigureAwait(false);
                    break;
            }
            store.CompleteResearchTask(lease, clock.GetUtcNow());
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or InvalidOperationException
                                    or System.ComponentModel.Win32Exception)
        {
            var at = clock.GetUtcNow();
            store.Fail(lease, at, at.AddSeconds(20), ex is OperationCanceledException or TimeoutException, Short(ex.Message));
        }
    }

    private async Task ProgressAsync(AutomatedStrategyPlan plan, Selection? latest, DateTimeOffset now, CancellationToken token)
    {
        var retry = now.AddSeconds(30);
        switch (plan.State)
        {
            case "draft":
                if (store.Draft(plan.Id) is not null)
                    Update(plan, now, "review", "코드 검토 대기");
                else if (latest is null || latest.Decision.DecisionId != plan.DecisionId || !latest.AllowsEntry(now))
                    Update(plan, now, "closed", "초안 생성 전 선정 판단 만료 또는 교체");
                else
                    AwaitJob(plan, "auto_draft", retry, now, latest.Judgment.ValidUntilUtc, plan.Id);
                break;
            case "review":
                if (store.DraftReview(plan.Id) is { } review)
                    Update(plan, now, review.Passed ? "samples" : "failed", review.Passed
                        ? "정보 기준 시각 이후 검증 봉 대기" : Short(review.Error ?? "코드 검토 기준 미달"));
                else
                    AwaitJob(plan, "auto_review", retry, now, plan.CreatedAtUtc.AddDays(3), plan.Id);
                break;
            case "samples":
            {
                var (ready, count) = await lab.ReadyDatasetAsync(plan.Id, now, token).ConfigureAwait(false);
                if (ready is null)
                    Update(plan, now.AddMinutes(15), plan.State, $"검증 표본 {count}/{ResearchReplay.MinimumHoldoutBars}개");
                else
                {
                    var draft = lab.RequireDraft(plan.Id);
                    var job = store.Enqueue(new(Cause(plan, "auto_backtest"), "auto_backtest", plan.InstrumentId,
                        now, now.AddHours(6), ResearchJson.Write(new BacktestJobInput(draft.Id, draft.SourceHash, ready.Id))), now);
                    if (job is not null) Update(plan, retry, "validation", $"시간순 검증 대기 · 자료 {ready.Id:D}");
                    else Update(plan, retry, plan.State, "시간순 검증 큐 대기");
                }
                break;
            }
            case "validation":
            {
                var job = store.FindJobByCause(Cause(plan, "auto_backtest"))!;
                if (TerminalFailure(job)) Update(plan, now, "failed", job.Error ?? job.State);
                else if (store.BacktestResult(job.Id) is { } result)
                    Update(plan, now, result.Passed ? "shadow" : "failed",
                        result.Passed ? "그림자 운용 시작 대기" : Short(string.Join(" · ", result.Failures)), validation: result.Id);
                else Update(plan, retry, plan.State, "시간순 검증 " + job.State);
                break;
            }
            case "shadow":
                AdvanceShadow(plan, latest, now, retry);
                break;
            case "replacement":
                if (ActivePaper(plan.InstrumentId) is { } active && active.Definition.ValidationId == plan.ValidationId)
                    Update(plan, now, "paper", "모의 운용 중", paper: active.Definition.Id);
                else if (plan.ReplacementFor is { } prior && store.Run(prior)?.Checkpoint.Next?.ValidationId == plan.ValidationId)
                    Update(plan, retry, plan.State, "이전 판본의 보유분 청산 대기");
                else Update(plan, retry, "shadow", "교체 조건 재확인");
                break;
            case "paper":
                if (plan.PaperId is not { } paper || store.Run(paper)?.Checkpoint.State is null or "stopped")
                    Update(plan, now, "closed", "모의 운용 종료");
                else Update(plan, retry, plan.State, latest?.AllowsEntry(now) == true
                    ? "모의 운용 중" : "새 유효 판단 대기 · 신규 진입 제한");
                break;
        }
    }

    private void AdvanceShadow(AutomatedStrategyPlan plan, Selection? latest, DateTimeOffset now, DateTimeOffset retry)
    {
        var validation = plan.ValidationId!.Value;
        var shadow = plan.ShadowId is { } id ? store.Run(id) : null;
        if (shadow is null)
        {
            shadow = operations.Start(validation, Account, "shadow", plan.InstrumentId, Owner);
            Update(plan, retry, plan.State, "그림자 표본 관측 중", shadow: shadow.Definition.Id);
            return;
        }
        var checkpoint = shadow.Checkpoint;
        if (checkpoint.Gaps > 0 || checkpoint.Differences > 0)
        {
            operations.Stop(shadow.Definition.Id);
            Update(plan, now, "failed", "그림자 자료 공백 또는 재평가 불일치");
        }
        else if (!new StrategyRunReport(shadow, 0, []).ShadowQualified)
            Update(plan, retry, checkpoint.State == "stopped" ? "closed" : plan.State,
                $"그림자 완성봉 {checkpoint.Bars}개 · 신호 {checkpoint.Signals}건");
        else if (latest is null || !latest.AllowsEntry(now))
        {
            operations.Stop(shadow.Definition.Id);
            Update(plan, retry, plan.State, "그림자 조건 충족 · 현재 유효한 선정 판단 대기");
        }
        else
        {
            operations.Stop(shadow.Definition.Id);
            if (ActivePaper(plan.InstrumentId) is { } existing && existing.Definition.ValidationId != validation)
            {
                operations.ScheduleReplacement(existing.Definition.Id, validation, latest.Authorization);
                Update(plan, retry, "replacement", "이전 판본의 보유분 청산 대기", replace: existing.Definition.Id);
                return;
            }
            var paper = operations.Start(validation, Account, "paper", plan.InstrumentId, Owner, authorization: latest.Authorization);
            Update(plan, retry, "paper", "모의 운용 중", paper: paper.Definition.Id);
        }
    }

    private void AwaitJob(AutomatedStrategyPlan plan, string kind, DateTimeOffset retry, DateTimeOffset now,
        DateTimeOffset expires, Guid input)
    {
        var job = store.FindJobByCause(Cause(plan, kind)) ??
            store.Enqueue(new(Cause(plan, kind), kind, plan.InstrumentId, now, expires, ResearchJson.Write(input)), now);
        if (expires <= now || job is not null && TerminalFailure(job))
            Update(plan, now, "failed", job?.Error ?? "작업 유효기간 만료");
        else Update(plan, retry, plan.State, job is null ? "작업 큐 대기" : plan.Detail);
    }

    private StrategyRun? ActivePaper(string instrumentId) => store.Runs(activeOnly: true).FirstOrDefault(run =>
        run.Definition.Owner == Owner && run.Definition.Mode == "paper" && run.Definition.Target.InstrumentId == instrumentId);

    private void Update(AutomatedStrategyPlan plan, DateTimeOffset due, string state, string detail, Guid? validation = null,
        Guid? shadow = null, Guid? paper = null, Guid? replace = null) =>
        store.UpdateStrategyPlan(plan, plan with { State = state, DueUtc = due, Detail = detail,
            ValidationId = validation ?? plan.ValidationId, ShadowId = shadow ?? plan.ShadowId,
            PaperId = paper ?? plan.PaperId, ReplacementFor = replace ?? plan.ReplacementFor });

    private static string Cause(AutomatedStrategyPlan plan, string kind) => $"automation/{plan.Id:N}/{kind}";
    private static Dictionary<string, Selection> Latest(ResearchDecision[] decisions) => decisions
        .SelectMany(decision => ResearchJson.Read<ResearchAnalysisResult>(decision.Body).Judgments
            .Select(judgment => new Selection(decision, judgment)))
        .DistinctBy(item => item.Judgment.InstrumentId)
        .ToDictionary(item => item.Judgment.InstrumentId, StringComparer.Ordinal);
    private static bool TerminalFailure(ResearchJob job) => job.State is "failed" or "expired" or "cancelled";
    private static string Short(string message) => message.Length <= 240 ? message : message[..240];
}
