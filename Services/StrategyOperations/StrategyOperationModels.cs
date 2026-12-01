using DumbTrader.Models;
using DumbTrader.StrategyWorker;

namespace DumbTrader.Services;

internal sealed record RunTarget(string InstrumentId, StrategyInstrument Instrument, string Interval);
internal sealed record OperationAuthorization(Guid DecisionId, DateTimeOffset ExpiresAtUtc);
internal sealed record StrategyRunDefinition(Guid Id, Guid DraftId, Guid ValidationId, string Account, string Mode,
    RunTarget Target, string SourceHash, int WarmupBars, ResearchReplayPolicy Policy, DateTimeOffset StartedAtUtc,
    string? ChampionCode, Guid? ChampionId, Guid? Owner = null, OperationAuthorization? InitialAuthorization = null)
{
    public PairMembership? Pair { get; init; }
}
internal sealed record PairMembership(Guid ExperimentId, string Arm, Guid ControlRunId, DateTimeOffset ThroughUtc,
    Guid? DraftDecisionId);
internal sealed record PaperPosition(long Quantity = 0, double AveragePrice = 0, double OpenCost = 0,
    double RealizedNet = 0, double PaidCosts = 0, long ClosedLots = 0, double PeakEquity = 0, double Drawdown = 0,
    double? MarkPrice = null, double DayStartEquity = 0, DateOnly? RiskDay = null)
{
    public DateTimeOffset? MarkAtUtc { get; init; }
}
internal sealed record PaperOrder(Guid Id, string Action, long Remaining, bool ExitOnly, DateTimeOffset SignalAtUtc,
    DateTimeOffset BarClosedAtUtc, DateTimeOffset DeadlineUtc, double ReferencePrice, OperationAuthorization? Authorization = null)
{
    public double? ReservationPrice { get; init; }
    public Guid? OriginId { get; init; }
    public string? GateState { get; init; }
}
internal sealed record StrategyRunCheckpoint(string State = "running", WorkerBar? LastBar = null,
    PaperPosition? Position = null, PaperOrder? Order = null, int Bars = 0, int Signals = 0, int Agreement = 0,
    int Differences = 0, int Gaps = 0, string? Detail = null, DateTimeOffset? UpdatedAtUtc = null,
    StrategyRunDefinition? Next = null, DateTimeOffset? LastTradeUtc = null, OperationAuthorization? Authorization = null)
{
    public PaperOrder? AwaitingDecision { get; init; }
}
internal sealed record StrategyRun(StrategyRunDefinition Definition, int Revision, StrategyRunCheckpoint Checkpoint);

internal sealed record OperationTrade(string Market, string Symbol, DateTimeOffset TradeAtUtc, DateTimeOffset ReceivedAtUtc,
    double Price, long Size, string EventKey, string? ExchangeDate = null, string? ExchangeTime = null,
    long CumulativeVolume = 0);
internal sealed record OperationCandle(WorkerBar Bar, DateTimeOffset? ReceivedAtUtc);
internal sealed record OperationAudit(Guid Id, string Key, string Kind, DateTimeOffset AtUtc, DateTimeOffset? BarAtUtc,
    string? Action, string Status, long Quantity = 0, double? Price = null, double? Cost = null, double? Realized = null,
    long? PositionAfter = null, Guid? OrderId = null, string? Detail = null, DateTimeOffset? ObservedAtUtc = null,
    Guid? DecisionId = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public WorkerBar? Candle { get; init; }
    public long? TradeVolume { get; init; }
    public double? ClosedLotNet { get; init; }
    public DateTimeOffset? AvailableAtUtc { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public WorkerTrace[]? Traces { get; init; }
    public Guid? OriginId { get; init; }
    public DateTimeOffset? DecisionCompletedUtc { get; init; }
}

internal sealed record PaperAccountFunds(string Alias, string Currency, double Capital, double Realized,
    double Unrealized, double Locked, double Reserved)
{
    public double Available => Capital + Realized - Locked - Reserved;
    public double Equity => Capital + Realized + Unrealized;
}

internal sealed record StrategyRunReport(StrategyRun Run, int Fills, OperationAudit[] Events, PaperAccountFunds? Account = null)
{
    internal bool ShadowQualified => Run.Definition.Mode == "shadow" &&
        Run.Checkpoint.Bars >= 10 && Run.Checkpoint.Signals >= 2 && Run.Checkpoint.Differences == 0 &&
        Run.Checkpoint.Gaps == 0 && Run.Checkpoint.Agreement == Run.Checkpoint.Bars &&
        Run.Checkpoint.UpdatedAtUtc - Run.Definition.StartedAtUtc >= TimeSpan.FromHours(24);
}
