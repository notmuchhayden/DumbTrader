namespace DumbTrader.Services;

internal sealed record MonitoringBar(DateTimeOffset AtUtc, decimal Open, decimal High, decimal Low,
    decimal Close, decimal Volume);
internal sealed record MonitoringPoint(DateTimeOffset AtUtc, decimal Value, DateTimeOffset? ReceivedAtUtc = null);
internal sealed record MonitoringSector(string Code, string Name, decimal? ChangePercent,
    decimal? BreadthPercent, int Count, bool Partial, DateTimeOffset? ReceivedAtUtc = null);
internal sealed record MonitoringSource(string TrCode, string Scope, string Quality,
    DateTimeOffset? ReceivedAtUtc, bool Partial, string? Reason = null)
{
    // These are read-only context, never same-instrument entry evidence.
    public bool SupportsEntry => false;
}

internal sealed record MonitoringResearchSnapshot(string InstrumentId, int IntervalMinutes)
{
    public DateTimeOffset? ReceivedAtUtc { get; init; }
    public string Status { get; init; } = "";
    public string TradingStatus { get; init; } = "";
    public string MarketSummary { get; init; } = "";
    public string InstrumentSummary { get; init; } = "";
    public string Details { get; init; } = "";
    public MonitoringBar[] Bars { get; init; } = [];
    public MonitoringPoint[] Program { get; init; } = [];
    public MonitoringPoint[] TradeFlow { get; init; } = [];
    public MonitoringPoint[] TradeStrength { get; init; } = [];
    public MonitoringPoint[] InvestorForeign { get; init; } = [];
    public MonitoringPoint[] InvestorInstitution { get; init; } = [];
    public MonitoringPoint[] InvestorIndividual { get; init; } = [];
    public MonitoringPoint[] Arbitrage { get; init; } = [];
    public MonitoringPoint[] NonArbitrage { get; init; } = [];
    public MonitoringPoint[] Index { get; init; } = [];
    public MonitoringPoint[] Breadth { get; init; } = [];
    public MonitoringPoint[] RelativeStrength { get; init; } = [];
    public MonitoringSector[] Sectors { get; init; } = [];
    public MonitoringSector[] SectorOptions { get; init; } = [];
    public MonitoringSource[] Sources { get; init; } = [];
    public decimal? BestBid { get; init; }
    public decimal? BestAsk { get; init; }
    public decimal? MarketBreadthPercent { get; init; }
    public decimal? SectorBreadthPercent { get; init; }
    public DateTimeOffset? BookReceivedAtUtc { get; init; }
    public DateTimeOffset? BookAsOfUtc { get; init; }
    public DateTimeOffset? SessionOpenedUtc { get; init; }
    public DateTimeOffset? SessionClosedUtc { get; init; }
}
