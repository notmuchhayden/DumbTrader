using DumbTrader.Models;
using DumbTrader.StrategyWorker;

namespace DumbTrader.Services;

internal sealed record ResearchStrategySpec(string Entry, string Exit, int WarmupBars, string PositionRule, string StopCondition);
internal sealed record ResearchDraftPlan(ResearchStrategySpec Spec, string Code, string Summary);
internal sealed record StrategyCodeFinding(string Severity, int Line, string Impact, string Suggestion);
internal sealed record StrategyCodeFindings(StrategyCodeFinding[] Findings);
internal sealed record ResearchStrategyDraft(Guid Id, Guid? DecisionId, Guid? ParentId, string InstrumentId,
    StrategyInstrument Instrument, string Interval, DateTimeOffset CreatedAtUtc, DateTimeOffset InformationCutoffUtc,
    ResearchStrategySpec Spec, string Summary, string SourceHash, string FileName, string? Model, string? Effort);
internal sealed record DraftCodeReview(string SourceHash, DateTimeOffset ReviewedAtUtc, string[] Diagnostics,
    StrategyCodeFinding[] Findings, string? Error)
{
    public bool Passed => Diagnostics.Length == 0 && Error is null && Findings.All(item => item.Severity != "high");
}

internal sealed record ResearchReplayPolicy(double Capital, StrategyCosts Costs, int MaxQuantity, int MinimumTrades, double MaximumDrawdown)
{
    public FeeTerm[] FeeTerms { get; init; } = [];
    public StrategyCosts CostsAt(StrategyInstrument instrument, DateTimeOffset at) => FeeTerm.At(FeeTerms, instrument, at)?.Fees ?? Costs;
}
internal sealed record ResearchDataset(Guid Id, string Hash, Guid DraftId, DateTimeOffset AsOfUtc, WorkerBar[] Bars,
    ResearchReplayPolicy Policy, string? ChampionCode, Guid? ChampionId);
internal sealed record ResearchWindowPlan(string Name, int Start, int End, bool Sealed);
internal sealed record ResearchReplayEvent(DateTimeOffset SignalUtc, DateTimeOffset? FillUtc,
    string Action, int Requested, long Before, long After, double? FillPrice, string State)
{
    public ExecutionOrder? Order { get; init; }
}
internal sealed record ResearchBarTraces(DateTimeOffset OpensAtUtc, WorkerTrace[] Values);
internal sealed record ResearchReplayOutcome(int WarmupBars, int ExaminedBars, int Signals, int BlockedSignals,
    int ExposedBars, double TurnoverNotional, int ConsecutiveLosses, StrategyMetrics Metrics, ResearchReplayEvent[] Events)
{
    public ResearchBarTraces[] Traces { get; init; } = [];
}
internal sealed record ResearchWindowResult(string Name, DateTimeOffset FromUtc, DateTimeOffset ThroughUtc,
    ResearchReplayOutcome Candidate, StrategyMetrics Reference, StrategyMetrics? Champion, double CashNetProfit,
    double DoubleCostNetProfit, string Regime, string Currency);
internal sealed record ResearchValidation(Guid Id, Guid DraftId, Guid DatasetId, string DatasetHash, string SourceHash,
    DateTimeOffset CreatedAtUtc, string PolicyVersion, ResearchWindowResult[] Windows, string[] Failures)
{
    public bool Passed => Failures.Length == 0 && Windows.Any(row => row.Name == ResearchReplay.FinalWindowName);
}
