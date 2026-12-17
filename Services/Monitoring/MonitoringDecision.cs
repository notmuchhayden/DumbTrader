namespace DumbTrader.Services;

// Persist only explicitly projected, typed fields. No raw tool payload, account state or prompt.
internal sealed record MonitoringObservation(
    string ObservationId, string TrCode, string Block, string Field, string Unit, decimal Value,
    DateTimeOffset? AsOfUtc, DateTimeOffset ReceivedAtUtc, int IntervalMinutes = 0,
    string Quality = "조회값")
{
    public string? TradingDay { get; init; }
    public string? SourceField { get; init; }
}

internal sealed record MonitoringEvidence(
    string EvidenceId, string Title, string? InstrumentId, string Role, string Hypothesis,
    string Panel, string Series, DateTimeOffset ReceivedAtUtc, DateTimeOffset? FromUtc,
    DateTimeOffset? ToUtc, MonitoringObservation[] Observations);

internal sealed record MonitoringDecision(
    string DecisionId, string AnalysisSessionId, string AccountKey, string AccountAlias,
    SupervisorInstrument Instrument, DateTimeOffset StartedAtUtc, DateTimeOffset DataCutoffUtc,
    DateTimeOffset PublishedAtUtc, DateTimeOffset ExpiresAtUtc,
    string Direction, string? StrategyId, string Summary, string Holding, string Change,
    RecheckCondition? Recheck, string Invalidation, MonitoringEvidence[] Evidence)
{
    public TradingProfile? Profile { get; init; }
    public string Market => Instrument.Market;
    public string InstrumentId => Instrument.Id;
    public string? ContractMonth => Instrument.ContractMonth;
    public string DirectionLabel => Direction switch
    {
        "buy" when Profile?.Horizon == "Scalp" => "롱 감시",
        "short" when Profile?.Horizon == "Scalp" => "숏 감시",
        "buy" when Market == "OFuture" => "롱 진입 검토",
        "buy" => "매수 검토",
        "short" when Market == "OFuture" => "숏 진입 검토",
        "sell" when Market == "OFuture" && Holding == "롱 보유" => "롱 청산 검토",
        "sell" when Market == "OFuture" && Holding == "숏 보유" => "숏 청산 검토",
        "sell" => "축소·청산 검토",
        "hold" => "보유 유지",
        _ => "관망"
    };
}
