using DumbTrader.Models;

namespace DumbTrader.Services;

internal sealed record SupervisorAccount(string Number, string Label, string Market)
{
    internal string Key { get; init; } = "";
    public override string ToString() => Label;
}

internal sealed record SupervisorInstrument(string Id, string Market, string Symbol, string Name,
    string Exchange, string? ContractMonth)
{
    public decimal MasterTick { get; init; }
    internal string DisplayLabel => string.IsNullOrWhiteSpace(Name) || Name == Symbol ? Symbol : $"{Name}({Symbol})";
    public decimal TickValue { get; init; }
    public decimal Margin { get; init; }
    public string Currency { get; init; } = "";
    public bool IsEtf { get; init; }
    public string? BaseProductCode { get; init; }
    internal bool IsWatchlist { get; init; }
}

internal sealed record SupervisorPosition(string Symbol, long LongQuantity, long ShortQuantity,
    long SellableQuantity, decimal AveragePrice);

internal sealed record SupervisorBrokerOrder(string Symbol, string Number, SupervisorOrderSide Side, long Quantity,
    decimal Price, long Remaining, DateTimeOffset? SubmittedAt)
{
    internal long Executed { get; init; }
    internal DateOnly? ConfirmedDay { get; init; }
    internal long Cancelled { get; init; }
    internal long Rejected { get; init; }
    internal string? OriginalNumber { get; init; }
    internal string? TerminalStatus { get; init; }
    internal long Modified { get; init; }
    internal long? ExecutionAmount { get; init; }
}

internal sealed record FutureLedger(FutureExecution[] Fills, SupervisorBrokerOrder[] ZeroFills);

internal sealed record FutureExecution(DateOnly Day, string OrderNumber, string ExecutionNumber,
    string Symbol, SupervisorOrderSide Side, long OrderQuantity, decimal LimitPrice, long Quantity, decimal Price,
    DateTime? SentLocal = null, DateTime? FilledLocal = null)
{
    internal string OriginalNumber { get; init; } = "";
}

internal sealed record SupervisorAccountState(SupervisorAccount Account, long Epoch, DateTimeOffset ObservedAt,
    IReadOnlyDictionary<string, SupervisorPosition> Positions, IReadOnlyList<SupervisorBrokerOrder> Orders)
{
    internal long ConnectionGeneration { get; init; }
    internal decimal? StockEquity { get; init; }
    internal bool StockOrdersVerified { get; init; }
    internal bool Incomplete { get; init; }
    internal bool EntryRestricted { get; init; }
    internal DateOnly TradeDay { get; init; }
    internal IReadOnlyDictionary<string, decimal> Funds { get; init; } = new Dictionary<string, decimal>();
}

internal sealed record SupervisorCandidate(SupervisorInstrument Instrument, decimal? LastPrice,
    decimal? ChangePercent, long? Volume)
{
    public DateTimeOffset? ObservedUtc { get; init; }
    public decimal? TradingValue { get; init; }
    public decimal? VolumeSurgePercent { get; init; }
    public decimal? DayOpen { get; init; }
    public decimal? DayHigh { get; init; }
    public decimal? DayLow { get; init; }
    public decimal? BestBid { get; init; }
    public decimal? BestAsk { get; init; }
    public string[] Sources { get; init; } = [];
    public bool IsWatchlist { get; init; }
}

internal sealed record SupervisorUniverse(IReadOnlyDictionary<string, SupervisorInstrument> Instruments,
    IReadOnlyList<SupervisorCandidate> Candidates, string Status)
{
    internal DateTimeOffset ScannedAt { get; init; }
    internal bool CompareResearch { get; init; }
    internal Func<SupervisorInstrument, DateTimeOffset, SupervisorEvidence[]>? ReadMonitoring { get; init; }
    internal Func<SupervisorInstrument,DateTimeOffset,FeedContext[]>? FeedContextFor { get; init; }
    internal string? ReviewContext { get; init; }
    internal string AnalysisKind { get; init; } = "정기 분석";
    internal DateTimeOffset? RequestedAt { get; init; }
    internal Action<SupervisorPlan[]>? OnPlansReady { get; init; }
    internal Action<string[]>? OnSelectionsExcluded { get; init; }
    internal int RawScannedCount { get; init; }

    internal SupervisorUniverse ExcludingManual(MarketReadState? watchlists)
    {
        var blocked = Candidates.Where(c => c.IsWatchlist || c.Instrument.IsWatchlist)
            .Select(c => c.Instrument.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var item in Instruments.Values)
            if (item.IsWatchlist || watchlists?.IsManual(item.Market, item.Symbol) == true)
                blocked.Add(item.Id);
        if (blocked.Count == 0) return this;

        var candidates = Candidates.Where(c => !blocked.Contains(c.Instrument.Id)).ToArray();
        return this with
        {
            Instruments = Instruments.Where(pair => !blocked.Contains(pair.Key)).ToDictionary(),
            Candidates = candidates,
            RawScannedCount = Math.Max(candidates.Length, RawScannedCount - (Candidates.Count - candidates.Length))
        };
    }

    internal SupervisorUniverse? ForMarkets(IReadOnlySet<string> markets)
    {
        if (markets.Count == 0) return null;
        var candidates = Candidates.Where(c => markets.Contains(c.Instrument.Market)).ToArray();
        return this with
        {
            Instruments = Instruments.Where(pair => markets.Contains(pair.Value.Market)).ToDictionary(),
            Candidates = candidates, RawScannedCount = candidates.Length, Status = "운용 시장 변경 · 다시 조회 중"
        };
    }
}

internal sealed record SupervisorQuote(SupervisorInstrument Instrument, DateTimeOffset ObservedAt, decimal LastPrice,
    decimal TickSize, string Currency, decimal Floor, decimal Ceiling, SupervisorBar[] Bars)
{
    internal bool Tradable { get; init; }
    internal bool IsFund { get; init; }
    internal DateOnly? FinalTradeDay { get; init; }
    internal DateTimeOffset? SessionOpen { get; init; }
    internal DateTimeOffset? SessionClose { get; init; }
    internal decimal EntryMargin { get; init; }
    internal decimal TickValue { get; init; }
    internal DateTimeOffset? BookReceivedAt { get; init; }
    internal long AskDepth { get; init; }
    internal long BidDepth { get; init; }
    internal DateTimeOffset? BookObservedAt { get; init; }
    internal decimal BestBid { get; init; }
    internal decimal BestAsk { get; init; }
}

internal sealed record SupervisorDispatch(bool Attempted, string? BrokerNumber, string? Reason = null);
internal sealed record SupervisorCancel(bool Success, string? Reason = null);

internal sealed record SupervisorStrategy(string Id, string File, string Label, string Regime, string[] Markets,
    int IntervalMinutes, string[] Directions, string[] HoldingSides,
    string? EntryRule = null, string? ExitRule = null, string? BestFor = null, string? AvoidWhen = null)
{
    public string[] AllowedHorizons { get; init; } = ["Auto"];
    public string Trigger { get; init; } = "ClosedBar";
    public string? EvaluatorId { get; init; }
    public string[] RequiredFeeds { get; init; } = [];
    public string[] OptionalFeeds { get; init; } = [];
}

internal sealed record SupervisorSelection(string InstrumentId, string Direction, string? StrategyId,
    string Reason, string[] EvidenceIds)
{
    public string? Horizon { get; init; }
    public int? HoldingSessions { get; init; }
    public decimal? TargetR { get; init; }
    public RecheckCondition? Recheck { get; init; }
    public SupervisorRationale? Rationale { get; init; }
}

internal sealed record SupervisorRationale(string Hypothesis, string[] Support, string[] Oppose,
    string? Invalidation);

internal sealed record RecheckCondition(int IntervalMinutes, decimal? MaxSpreadTicks, decimal? MinVolume, int ExpiresMinutes)
{
    internal bool Valid => IntervalMinutes is 1 or 5 or 10 && ExpiresMinutes is >= 1 and <= 120 &&
        (MaxSpreadTicks.HasValue || MinVolume.HasValue) && MaxSpreadTicks is not (<= 0 or > 100) && MinVolume is not < 0;
}

internal sealed record SupervisorPlan(string AccountKey, SupervisorSelection Selection, DateTimeOffset IssuedAt,
    DateTimeOffset ExpiresAt, SupervisorEvidence[] Evidence)
{
    public TradingProfile? Profile { get; init; }
    public string? RealtimeSource { get; init; }
    public string? PolicyHash { get; init; }
    public string? RuleStrategyId { get; init; }
    // Only the validated analyst response is eligible for publication, never a restored execution plan.
    internal Guid? AnalysisSessionId { get; init; }
    internal DateTimeOffset? DataCutoffUtc { get; init; }
    internal bool Omitted { get; init; }
    public bool NeedsBarRefresh { get; init; }
    // Only uninterrupted, unexpired confirmations of the same buy can carry a slice.
    public DateTimeOffset? BuySince { get; init; }
    internal SupervisorPlan ContinueBuy(SupervisorPlan? prior, DateTimeOffset now)
    {
        var same = prior != null && AccountKey==prior.AccountKey &&
            Selection.InstrumentId.StartsWith("Stock/",StringComparison.Ordinal) &&
            Selection.InstrumentId==prior.Selection.InstrumentId &&
            Selection.Direction=="buy" && prior.Selection.Direction=="buy" &&
            Selection.StrategyId!=null && Selection.StrategyId==prior.Selection.StrategyId &&
            PolicyHash==prior.PolicyHash && Profile==prior.Profile && !NeedsBarRefresh && !prior.NeedsBarRefresh &&
            !Omitted && !prior.Omitted && prior.IssuedAt<=IssuedAt && prior.ExpiresAt>now &&
            prior.ExpiresAt>IssuedAt && MarketTime.KoreaDay(prior.IssuedAt)==MarketTime.KoreaDay(IssuedAt);
        return this with { BuySince=same ? prior!.BuySince ?? prior.IssuedAt : null };
    }
    internal bool Armed => Profile?.Horizon != "Scalp" && Selection.Direction is "buy" or "short" &&
        Selection.StrategyId != null;
}

internal sealed record SupervisorAssignment(string AccountKey, string InstrumentId, string StrategyId,
    string Source, string SourceHash, DateTimeOffset AppliedAt)
{
    public TradingProfile? Profile { get; init; }
    public string? PolicyHash { get; init; }
    public string? ScalpTradeId { get; init; }
    public decimal? ProfitTarget { get; init; }
    public decimal? EntryLevel { get; init; }
    public DateTimeOffset? FirstFill { get; init; }
    public DateTimeOffset? ExitBy { get; init; }
    public string? SessionId { get; init; }
}

internal sealed record SupervisorEvidence(string Id, string Title, string? Url, DateTimeOffset? PublishedAt,
    DateTimeOffset ReceivedAt, string Data)
{
    public string? InstrumentId { get; init; }
    public bool SupportsEntry { get; init; }
    internal SupervisorBook? Book { get; init; }
    internal MonitoringObservation[] Observations { get; init; } = [];
}

internal sealed record SupervisorStatus(string InstrumentId, string InstrumentName, string AccountLabel, string Direction, string Reason,
    DateTimeOffset? ExpiresAt, string? Strategy, string State, string? LastOrder, string Holding,
    SupervisorEvidence[] Evidence)
{
    public bool ScalpMonitoring { get; init; }
    public bool Subscribed { get; init; }
    public string SubscriptionLabel => Subscribed ? "구독 중" : "미구독";
    public string DirectionLabel => Direction switch
    {
        "buy" when ScalpMonitoring => "롱 감시",
        "short" when ScalpMonitoring => "숏 감시",
        "buy" => "매수 조건 감시", "sell" => "축소·청산 우선", "short" => "매도 조건 감시",
        "hold" => "보유 유지", _ => "관망"
    };
    public decimal? StopLossPrice { get; init; }
    public decimal? TrailingStopPercent { get; init; }
    public decimal? LastPrice { get; init; }
    public string LastPriceText => LastPrice is > 0 and var p ? $"{p:G8}" : "—";
    public string ProtectionSummary => StopLossPrice is > 0 and var stop && TrailingStopPercent is > 0 and var trail
        ? $"손절 {stop:G8} · 트레일 {trail:G4}%"
        : StopLossPrice is > 0 and var s ? $"손절 {s:G8}"
        : TrailingStopPercent is > 0 and var t ? $"트레일 {t:G4}%"
        : "—";
}

internal sealed record SupervisorPipelineSummary(
    int ScannedCandidates,
    int TradableCandidates,
    int PlannedInstruments,
    int AssignedStrategies,
    int OpenPositions,
    int PendingOrders,
    bool KillSwitchActive,
    DateTimeOffset? NextAnalysisUtc);

// Test-only session clock. Xing demo orders use the broker login, contract and account checks.
internal interface IRealtimeSimulation
{
    TradingWindow? WindowFor(SupervisorInstrument item, DateTimeOffset now);
}

internal interface ISupervisorBroker
{
    long ConnectionGeneration => 0;
    bool CanSubmitScalp(SupervisorAccount account,long epoch) => this is IRealtimeSimulation && Epoch == epoch;
    Task<SupervisorQuote> ReadScalpQuoteAsync(SupervisorInstrument item,long epoch,CancellationToken token) =>
        ReadQuoteAsync(item,1,token);
    long? Epoch { get; }
    void ValidateCredentials(SupervisorAccount account) { }
    Func<string, string> PasswordRedactor(SupervisorAccount account) => static text => text;
    Task<SupervisorAccount[]> ListAccountsAsync(CancellationToken token);
    Task<SupervisorAccountState> ReadAccountAsync(SupervisorAccount account, CancellationToken token);
    Task<SupervisorAccountState> ReadRiskAccountAsync(SupervisorAccount account, CancellationToken token) =>
        ReadAccountAsync(account, token);
    Task<SupervisorBrokerOrder[]> ReadPastOrdersAsync(SupervisorAccountState state, DateOnly date, CancellationToken token) =>
        Task.FromResult(Array.Empty<SupervisorBrokerOrder>());
    Task<FutureExecution[]> ReadFutureExecutionsAsync(SupervisorAccountState state, DateOnly start, DateOnly date, CancellationToken token) =>
        Task.FromResult(Array.Empty<FutureExecution>());
    async Task<FutureLedger> ReadFutureLedgerAsync(SupervisorAccountState state,DateOnly start,DateOnly date,CancellationToken token) =>
        new(await ReadFutureExecutionsAsync(state,start,date,token).ConfigureAwait(false),[]);
    Task<SupervisorAccountState> RecheckEntryAsync(SupervisorAccountState recent, CancellationToken token) =>
        ReadAccountAsync(recent.Account,token);
    Task<SupervisorAccountState> ReadRoutineAccountAsync(SupervisorAccount account, CancellationToken token) =>
        ReadAccountAsync(account, token);
    Task<SupervisorUniverse> ReadUniverseAsync(IReadOnlySet<string> markets, CancellationToken token);
    Task<SupervisorCandidate[]> ReadAnalysisQuotesAsync(SupervisorInstrument[] items,
        Func<SupervisorInstrument[]> beforeSend, CancellationToken token) => ReadBatchQuotesAsync(beforeSend(), token);
    async Task<SupervisorCandidate[]> ReadBatchQuotesAsync(SupervisorInstrument[] items, CancellationToken token)
    {
        var rows = new List<SupervisorCandidate>();
        foreach (var item in items)
        {
            var quote = await ReadQuoteAsync(item, 1, token).ConfigureAwait(false);
            rows.Add(new(item, quote.LastPrice, null, null) { BestBid = quote.BestBid, BestAsk = quote.BestAsk });
        }
        return rows.ToArray();
    }
    Task<SupervisorQuote> ReadQuoteAsync(SupervisorInstrument instrument, int intervalMinutes, CancellationToken token);
    Task<SupervisorDispatch> SubmitAsync(SupervisorAccountState account, SupervisorQuote quote, SupervisorScriptOrder order,
        Func<bool> stillCurrent, CancellationToken token);
    Task<SupervisorCancel> CancelAsync(SupervisorAccountState account, SupervisorInstrument instrument, SupervisorBrokerOrder pendingOrder,
        Func<bool> stillCurrent, CancellationToken token) => Task.FromResult(new SupervisorCancel(false));
    Task<SupervisorDispatch> ModifyAsync(SupervisorAccountState account, SupervisorQuote quote, SupervisorBrokerOrder pendingOrder,
        decimal newLimitPrice, Func<bool> stillCurrent, CancellationToken token) => Task.FromResult(new SupervisorDispatch(false, null));
}
