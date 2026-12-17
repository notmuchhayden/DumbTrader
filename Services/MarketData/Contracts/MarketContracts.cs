using DumbTrader.Models;

namespace DumbTrader.Services;

internal enum MarketUse { Preview, Chart, Research, LiveAnalysis, Prepare, Replay, LocalOnly }
internal enum MarketStatus { Complete, Partial, Empty, Unavailable }
internal enum MarketFreshness { Unknown, Historical, LastSession, Live }
internal enum MarketMode { Legacy, Compare, Enabled }

internal sealed record MarketReadContext(MarketUse Purpose, DateTimeOffset AsOfUtc,
    DateTimeOffset? KnownAtUtc = null, Func<bool>? Reserve = null, Func<bool>? Authorized = null,
    CancellationToken Lifetime = default)
{
    internal bool AllowsRemote => KnownAtUtc == null &&
        Purpose is MarketUse.Chart or MarketUse.Research or MarketUse.Prepare or MarketUse.LiveAnalysis;
    internal void Check()
    {
        Lifetime.ThrowIfCancellationRequested();
        if (Authorized?.Invoke() == false) throw new OperationCanceledException("시장 조회 세션 변경", Lifetime);
        if (Purpose == MarketUse.Replay && KnownAtUtc == null)
            throw new ArgumentException("재생 기준 수신 시각이 필요합니다.");
    }
}

internal readonly record struct MarketRange(DateTimeOffset FromUtc, DateTimeOffset ToUtc);
internal sealed record BarQuery(SupervisorInstrument Item, int Minutes, int Count = 90,
    MarketRange? Range = null, int? LastSessions = null)
{
    internal Guid? MinutePairId { get; init; }
}
internal sealed record SeriesQuery(SupervisorInstrument Item, string Metric, int Minutes, int Count = 90,
    string? Sector = null);
internal sealed record MarketBar(DateTimeOffset OpenUtc, DateTimeOffset ClosedUtc, decimal Open, decimal High,
    decimal Low, decimal Close, long Volume, string Source, DateTimeOffset? ReceivedUtc = null,
    long Revision = 0, bool DateOnly = false)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public long? Turnover { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ChangeSign { get; init; }
    internal SupervisorBar ToSupervisor() => new(ClosedUtc, Open, High, Low, Close, Volume);
    internal MonitoringBar ToChart() => new(ClosedUtc, Open, High, Low, Close, Volume);
    internal bool Valid => OpenUtc < ClosedUtc && High >= Math.Max(Open, Close) &&
        Low <= Math.Min(Open, Close) && Volume >= 0;
}
internal sealed record MarketPoint(DateTimeOffset AtUtc, decimal Value, DateTimeOffset? ReceivedUtc,
    string Source, string Unit, bool ReceiptOnly = false, long Revision = 0);
internal sealed record MarketDataResult<T>(T[] Items, MarketStatus Status, string Source,
    string? Reason = null, MarketRange[]? MissingRanges = null,
    MarketFreshness Freshness = MarketFreshness.Unknown, bool Persisted = true,
    DateTimeOffset? RetryAfterUtc = null)
{
    public MarketRange[] CoveredRanges { get; init; } = [];
    public MarketRange? RequestedRange { get; init; }
    public DateTimeOffset? LastEventUtc { get; init; }
    public string? SessionId { get; init; }
    public bool RefreshPending { get; init; }
}
internal sealed record MarketAvailability(int Count, DateTimeOffset? FirstUtc, DateTimeOffset? LastUtc,
    string? Reason, MarketRange[] MissingRanges);

internal interface IMarketDataService
{
    Task<MarketDataResult<InvestorDay>> GetInvestorDaysAsync(SupervisorInstrument item,string? start,
        string? end,MarketReadContext context,CancellationToken token);
    Task<MarketDataResult<MarketBar>> GetBarsAsync(BarQuery query, MarketReadContext context, CancellationToken token);
    Task<MarketDataResult<MarketPoint>> GetSeriesAsync(SeriesQuery query, MarketReadContext context, CancellationToken token);
    Task<MarketAvailability> GetAvailabilityAsync(BarQuery query, MarketReadContext context, CancellationToken token);
    Task<MarketDataResult<MonitoringDepth>> GetOrderBookAsync(SupervisorInstrument item, MarketReadContext context, CancellationToken token);
    Task<MarketDataResult<MarketPoint>> GetQuotesAsync(SupervisorInstrument item, MarketReadContext context, CancellationToken token);
}
