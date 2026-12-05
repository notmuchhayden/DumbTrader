using DumbTrader.Models;

namespace DumbTrader.Services;

internal sealed record SupervisorAccount(string Number, string Label, string Market)
{
    internal string Key { get; init; } = "";
    internal string? Password { get; init; }
    public override string ToString() => Label;
}

internal sealed record SupervisorInstrument(string Id, string Market, string Symbol, string Name,
    string Exchange, string? ContractMonth);

internal sealed record SupervisorPosition(string Symbol, long LongQuantity, long ShortQuantity,
    long SellableQuantity, decimal AveragePrice);

internal sealed record SupervisorBrokerOrder(string Symbol, string Number, SupervisorOrderSide Side, long Quantity,
    decimal Price, long Remaining, DateTimeOffset? SubmittedAt);

internal sealed record SupervisorAccountState(SupervisorAccount Account, long Epoch, DateTimeOffset ObservedAt,
    IReadOnlyDictionary<string, SupervisorPosition> Positions, IReadOnlyList<SupervisorBrokerOrder> Orders)
{
    internal DateOnly TradeDay { get; init; }
    internal IReadOnlyDictionary<string, decimal> Funds { get; init; } = new Dictionary<string, decimal>();
}

internal sealed record SupervisorCandidate(SupervisorInstrument Instrument, decimal? LastPrice,
    decimal? ChangePercent, long? Volume);

internal sealed record SupervisorUniverse(IReadOnlyDictionary<string, SupervisorInstrument> Instruments,
    IReadOnlyList<SupervisorCandidate> Candidates, string Status);

internal sealed record SupervisorQuote(SupervisorInstrument Instrument, DateTimeOffset ObservedAt, decimal LastPrice,
    decimal TickSize, string Currency, decimal Floor, decimal Ceiling, SupervisorBar[] Bars)
{
    internal bool Tradable { get; init; }
    internal bool IsFund { get; init; }
    internal decimal EntryMargin { get; init; }
}

internal sealed record SupervisorDispatch(bool Attempted, string? BrokerNumber);

internal sealed record SupervisorStrategy(string Id, string File, string Label, string Regime, string[] Markets,
    int IntervalMinutes, string[] Directions, string[] HoldingSides);

internal sealed record SupervisorSelection(string InstrumentId, string Direction, string? StrategyId,
    string Reason, string[] EvidenceIds);

internal sealed record SupervisorPlan(string AccountKey, SupervisorSelection Selection, DateTimeOffset IssuedAt,
    DateTimeOffset ExpiresAt, SupervisorEvidence[] Evidence);

internal sealed record SupervisorAssignment(string AccountKey, string InstrumentId, string StrategyId,
    string Source, string SourceHash, DateTimeOffset AppliedAt);

internal sealed record SupervisorEvidence(string Id, string Title, string? Url, DateTimeOffset? PublishedAt,
    DateTimeOffset ReceivedAt, string Data)
{
    internal string? InstrumentId { get; init; }
    internal bool SupportsEntry { get; init; }
}

internal sealed record SupervisorStatus(string InstrumentId, string AccountLabel, string Direction, string Reason,
    DateTimeOffset? ExpiresAt, string? Strategy, string State, string? LastOrder, string Holding,
    SupervisorEvidence[] Evidence)
{
    public string DirectionLabel => Direction switch
    {
        "buy" => "매수 우선", "sell" => "축소·청산 우선", "short" => "신규 매도 우선",
        "hold" => "보유 유지", _ => "관망"
    };
}

internal interface ISupervisorBroker
{
    long? Epoch { get; }
    Task<SupervisorAccount[]> ListAccountsAsync(CancellationToken token);
    Task<SupervisorAccountState> ReadAccountAsync(SupervisorAccount account, CancellationToken token);
    Task<SupervisorUniverse> ReadUniverseAsync(CancellationToken token);
    Task<SupervisorQuote> ReadQuoteAsync(SupervisorInstrument instrument, int intervalMinutes, CancellationToken token);
    Task<SupervisorDispatch> SubmitAsync(SupervisorAccountState account, SupervisorQuote quote, SupervisorScriptOrder order,
        Func<bool> stillCurrent, CancellationToken token);
}
