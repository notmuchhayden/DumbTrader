namespace DumbTrader.Services;

internal sealed record ReviewedAccount(string Number, string Alias, string Market)
{
    internal string Key => RoslynScriptRunner.ComputeHash(Market + "/" + Number.Trim());
}

internal sealed record LiveOrderLimits(long Quantity, decimal OrderNotional, decimal DailyNotional, decimal MaximumPriceMove,
    string Version)
{
    internal bool IsValid => Quantity > 0 && OrderNotional > 0 && DailyNotional >= OrderNotional &&
        MaximumPriceMove is >= 0 and <= 1 && Version.Length > 0;
}

internal sealed record LiveOrderProposal(Guid Id, string Cause, string AccountKey, string AccountAlias, string Session,
    RunTarget Target, Guid ValidationId, string SourceHash, Guid DecisionId, string Side, long Quantity,
    decimal LimitPrice, decimal QuotePrice, decimal MaximumExposure, LiveOrderLimits Limits,
    DateOnly TradeDay, DateTimeOffset CreatedAtUtc, DateTimeOffset ExpiresAtUtc, DateTimeOffset BarClosedAtUtc,
    long PositionAtReview = 0, Guid? PaperProof = null)
{
    internal string SignalKey => $"{Target.InstrumentId}/{SourceHash}/{BarClosedAtUtc.UtcTicks}/{Side}";
}

internal sealed record ReviewedOrder(LiveOrderProposal Proposal, string Hash, string State, DateTimeOffset ChangedAtUtc,
    long? BrokerNumber = null, long Filled = 0, long Remaining = 0, decimal? AveragePrice = null, string? Detail = null,
    DateTimeOffset? ApprovedAtUtc = null, decimal? RevisedLimitPrice = null, PendingPriceChange? PriceChange = null)
{
    internal decimal EffectiveLimitPrice => RevisedLimitPrice ?? Proposal.LimitPrice;
}

internal sealed record ReviewedPriceChange(Guid Id, Guid IntentId, string Session, long OriginalNumber, long Quantity,
    decimal BeforePrice, decimal LimitPrice, DateTimeOffset ReviewedAtUtc, DateTimeOffset ExpiresAtUtc);

internal sealed record PendingPriceChange(ReviewedPriceChange Terms, string Hash, long? NewBrokerNumber = null);

internal sealed record ReviewedOrderEvent(DateTimeOffset AtUtc, string State, long Filled, long Remaining,
    long? BrokerNumber, string? Detail, PendingPriceChange? PriceChange = null);

internal sealed record LiveBrokerOrder(long Number, string Symbol, string Side, long Quantity, decimal LimitPrice,
    long Filled, long Remaining, decimal? AveragePrice, DateTimeOffset SubmittedAtUtc, string State, long? OriginalNumber = null);

internal sealed record LiveBrokerSnapshot(string Session, DateOnly TradeDay, DateTimeOffset ObservedAtUtc, bool Complete,
    bool TradingAllowed, decimal Cash, long Position, long Sellable, decimal Quote, DateTimeOffset QuoteAtUtc,
    decimal TickSize, decimal ExposurePerUnit, LiveBrokerOrder[] Orders, decimal? LowerLimit = null, decimal? UpperLimit = null,
    bool Fund = false, string? Currency = null, decimal ContractMultiplier = 0, decimal MarginPerUnit = 0,
    DateTimeOffset? MarginAtUtc = null, DateTimeOffset? VenueClosesAtUtc = null);

internal sealed record LiveBrokerReceipt(bool Attempted, long? Number, bool Rejected = false);
internal sealed record BrokerOrderHistory(string Session, DateOnly TradeDay, DateTimeOffset ObservedAtUtc,
    bool Complete, LiveBrokerOrder[] Orders);

internal interface IReviewedOrderBroker
{
    string Market { get; }
    string? Session { get; }
    ReviewedAccount[] Accounts() => [];
    Task<LiveBrokerSnapshot> ReadAsync(ReviewedAccount account, RunTarget target, string password, CancellationToken token);
    async Task<BrokerOrderHistory> ReadHistoryAsync(ReviewedAccount account, RunTarget target, DateOnly day,
        string password, CancellationToken token)
    {
        var snapshot = await ReadAsync(account, target, password, token).ConfigureAwait(false);
        return new(snapshot.Session, snapshot.TradeDay, snapshot.ObservedAtUtc, snapshot.Complete, snapshot.Orders);
    }
    Task<LiveBrokerReceipt> SendAsync(ReviewedAccount account, LiveOrderProposal order, string password,
        Func<bool> stillValid, CancellationToken token);
    Task<LiveBrokerReceipt> CancelAsync(ReviewedAccount account, LiveOrderProposal order, long brokerNumber, long remaining,
        string password, Func<bool> stillValid, CancellationToken token) => Task.FromResult(new LiveBrokerReceipt(false, null));
    Task<LiveBrokerReceipt> AmendLimitAsync(ReviewedAccount account, LiveOrderProposal order, ReviewedPriceChange change,
        string password, Func<bool> stillValid, CancellationToken token) => Task.FromResult(new LiveBrokerReceipt(false, null));
    Task RecordReconciliationAsync(Guid id, LiveBrokerOrder order) => Task.CompletedTask;
}
