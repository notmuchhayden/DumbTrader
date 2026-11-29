using DumbTrader.StrategyWorker;

namespace DumbTrader.Services;

internal sealed class LiveOrderPlanner(ResearchStore store, StrategyLabService lab, IStrategyWorkerFactory workers,
    MarketReadService market, StrategyCandidateRepository strategies, ResearchOptionsStore settings,
    LiveOrderReviewService review, TimeProvider clock)
{
    private sealed record Eligible(StrategyRun Run, ResearchStrategyDraft Draft, string Source, OperationAuthorization Authorization);

    internal async Task<ReviewedOrder> PrepareAsync(Guid paperRunId, IReviewedOrderBroker broker, ReviewedAccount account,
        string password, decimal? price, LiveOrderLimits limits, CancellationToken token)
    {
        var candidate = CheckPaper(paperRunId);
        var definition = candidate.Run.Definition;
        if (broker.Market != definition.Target.Instrument.Market || account.Market != broker.Market)
            throw new MarketReadException("TARGET_CHANGED", "검증된 시장과 계좌의 시장을 맞추세요.");
        var now = clock.GetUtcNow();
        var recent = await market.ReadOperationBarsAsync(definition.Target, now, token).ConfigureAwait(false);
        var latest = recent.LastOrDefault()?.Bar;
        if (latest is null || recent[^1].ReceivedAtUtc is null ||
            (definition.Target.Interval == "1d" ? now - latest.ClosesAtUtc > TimeSpan.FromDays(5)
                : now >= PaperExecution.Deadline(definition.Target, latest.ClosesAtUtc)))
            throw new MarketReadException("MARKET_DATA_REQUIRED", "시점이 확인된 최근 완성봉이 필요합니다.");
        var history = recent.Select(item => item.Bar).Where(bar => bar.ClosesAtUtc <= latest.OpensAtUtc)
            .TakeLast(WorkerProtocol.MaximumHistory).ToArray();
        if (history.Length < candidate.Draft.Spec.WarmupBars)
            throw new MarketReadException("MARKET_DATA_REQUIRED", "전략 준비 봉이 부족합니다.");
        using var worker = await workers.OpenAsync(token).ConfigureAwait(false);
        var compile = await worker.CompileAsync(candidate.Source, token).ConfigureAwait(false);
        if (!compile.Ok) throw new MarketReadException("SOURCE_CHANGED", "격리 워커에서 검증된 전략을 실행할 수 없습니다.");
        var snapshot = await broker.ReadAsync(account, definition.Target, password, token).ConfigureAwait(false);
        if (definition.Target.Interval == "1d" && DailyResearchMemory.KoreaDay(latest.ClosesAtUtc) >= snapshot.TradeDay)
            throw new MarketReadException("MARKET_DATA_REQUIRED", "다음 거래일에 해당 일봉 신호를 검토할 수 있습니다.");
        var signal = await worker.StepAsync(new WorkerInput(latest, history, snapshot.Position), token).ConfigureAwait(false);
        if (!signal.Success || signal.Message is not ("BUY" or "SELL") || signal.Count <= 0)
            throw new MarketReadException("NO_SIGNAL", "실제 계좌 수량을 입력한 전략이 현재 봉에서 매수·매도 의도를 내지 않았습니다.");
        if (definition.Target.Instrument.Market == "Stock" && signal.Message == "SELL" && snapshot.Sellable <= 0)
            throw new MarketReadException("RISK_LIMIT", "계좌에 현금 매도 가능 수량이 없습니다.");

        var quantity = Math.Min(signal.Count, Math.Min(limits.Quantity, definition.Policy.MaxQuantity));
        if (definition.Target.Instrument.Market == "Stock" && signal.Message == "SELL")
            quantity = Math.Min(quantity, snapshot.Sellable);
        else if (definition.Target.Instrument.Market == "OFuture" && LiveOrderReviewService.IsClosing(snapshot.Position, signal.Message))
            quantity = Math.Min(quantity, Math.Abs(snapshot.Position));
        var expiry = candidate.Authorization.ExpiresAtUtc;
        if (definition.Target.Interval != "1d" && PaperExecution.Deadline(definition.Target, latest.ClosesAtUtc) < expiry)
            expiry = PaperExecution.Deadline(definition.Target, latest.ClosesAtUtc);
        return review.Propose(account, definition.Target, snapshot, definition.ValidationId, definition.SourceHash,
            candidate.Authorization.DecisionId, latest.ClosesAtUtc, expiry, signal.Message, quantity, price ?? snapshot.Quote, limits, paperRunId);
    }

    internal bool IsCurrent(LiveOrderProposal proposal)
    {
        try
        {
            if (proposal.PaperProof is not { } id) return false;
            var candidate = CheckPaper(id);
            return candidate.Run.Definition.ValidationId == proposal.ValidationId &&
                candidate.Draft.SourceHash == proposal.SourceHash && candidate.Authorization.DecisionId == proposal.DecisionId &&
                candidate.Run.Definition.Target.InstrumentId == proposal.Target.InstrumentId;
        }
        catch (Exception ex) when (ex is MarketReadException or InvalidOperationException or System.IO.IOException) { return false; }
    }

    private Eligible CheckPaper(Guid id)
    {
        var report = store.RunReport(id);
        var options = strategies.LoadOptions();
        var now = clock.GetUtcNow();
        if (options.KillSwitch)
            throw new MarketReadException("RISK_LIMIT", "전략 위험 중지 설정이 켜져 있습니다.");
        if (report is null || report.Run.Definition.Mode != "paper" ||
            report.Run.Checkpoint.Position is not { RealizedNet: > 0, ClosedLots: > 0 } position ||
            position.Drawdown > report.Run.Definition.Policy.MaximumDrawdown ||
            report.Run.Checkpoint.Gaps > 0 || report.Fills < options.MinPaperTrades ||
            report.Run.Checkpoint.UpdatedAtUtc - report.Run.Definition.StartedAtUtc < TimeSpan.FromHours(options.MinPaperHours))
            throw new MarketReadException("PAPER_PROOF_REQUIRED", "모의 운용의 체결 표본, 순손익, 공백, 낙폭과 운용 시간을 확인하세요.");
        var definition = report.Run.Definition;
        var stored = store.Draft(definition.DraftId);
        if (stored is null || store.ValidationById(definition.ValidationId) is not { Passed: true } validation ||
            validation.SourceHash != definition.SourceHash || stored.Value.Draft.SourceHash != definition.SourceHash ||
            RoslynScriptRunner.ComputeHash(stored.Value.Source) != definition.SourceHash || !lab.SourceMatches(stored.Value.Draft))
            throw new MarketReadException("SOURCE_CHANGED", "검증과 모의 운용에서 사용한 같은 전략 판본이 필요합니다.");

        var selected = store.StrategicDecisions(now, localInputsOnly: !settings.Load().IncludeExternalEvidence)
            .Select(row => (row.DecisionId, Judgment: ResearchJson.Read<ResearchAnalysisResult>(row.Body).Judgments
                .FirstOrDefault(judgment => judgment.InstrumentId == definition.Target.InstrumentId)))
            .FirstOrDefault(pair => pair.Judgment is not null);
        if (selected.Judgment is not { Action: "select" or "maintain", MissingInputs.Length: 0 } authorization ||
            authorization.ValidUntilUtc <= now)
            throw new MarketReadException("AUTHORIZATION_REQUIRED", "선택 또는 유지로 분류한 최신 유효 시장 판단이 필요합니다.");
        return new(report.Run, stored.Value.Draft, stored.Value.Source, new(selected.DecisionId, authorization.ValidUntilUtc));
    }
}
