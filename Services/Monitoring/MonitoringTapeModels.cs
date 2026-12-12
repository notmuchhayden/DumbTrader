using System.Text.Json.Serialization;

namespace DumbTrader.Services;

// AtUtc is the last observation in a candle (including the candle still forming).
// ReceivedAtUtc is independent and must also be <= the replay cursor.
internal sealed record MonitoringCandle(
    DateTimeOffset AtUtc, DateTimeOffset ReceivedAtUtc, decimal Open, decimal High, decimal Low, decimal Close,
    long Volume, decimal? Vwap, long? Cvd, decimal? FlowPercent, bool Complete);

internal sealed record MonitoringDepth(
    DateTimeOffset? AtUtc, DateTimeOffset ReceivedAtUtc, decimal[] BidPrices, decimal[] AskPrices,
    long[] BidSizes, long[] AskSizes, decimal? ImbalancePercent, decimal? SpreadTicks)
{
    [JsonIgnore] public long BidSize => BidSizes.Sum();
    [JsonIgnore] public long AskSize => AskSizes.Sum();
    [JsonIgnore] public decimal? TopImbalancePercent =>
        MonitoringTape.Ratio(BidSizes.FirstOrDefault(), AskSizes.FirstOrDefault());
    [JsonIgnore] public decimal? DepthImbalancePercent => MonitoringTape.Ratio(BidSize, AskSize);
    public bool IsFresh(DateTimeOffset now) =>
        AtUtc is { } at && at <= now && ReceivedAtUtc <= now && at >= now.AddSeconds(-5) &&
        ReceivedAtUtc >= now.AddSeconds(-5) && SpreadTicks.HasValue && ImbalancePercent.HasValue;
}

internal sealed record MonitoringVolume(decimal Price, long Volume);

internal sealed record MonitoringSnapshot
{
    public MonitoringCandle[] Candles { get; init; } = [];
    [JsonIgnore] public MonitoringCandle[] FiveMinuteCandles { get; init; } = [];
    public DateTimeOffset? OpenedUtc { get; init; }
    public DateTimeOffset? ClosedUtc { get; init; }
    public MonitoringDepth[] Books { get; init; } = [];
    public MonitoringVolume[] Profile { get; init; } = [];
    public DateTimeOffset? StartedUtc { get; init; }
    public string Session { get; init; } = "";
    public string Status { get; init; } = "";
    public string BookStatus { get; init; } = "";
    public decimal? VolumeMultiple { get; init; }
    public long? TotalVolume { get; init; }
    [JsonIgnore] public MonitoringDepth? Book => Books.LastOrDefault();
    [JsonIgnore] public MonitoringCandle? Latest => Candles.LastOrDefault();
    public MonitoringDepth? BookAt(DateTimeOffset cursor) =>
        Books.LastOrDefault(x => x.ReceivedAtUtc <= cursor && (x.AtUtc is null || x.AtUtc <= cursor));
}

internal sealed record MonitoringComparison(decimal? CalendarSpread, decimal? FarVolumePercent,
    decimal? Correlation, int Samples, DateTimeOffset? AtUtc);

internal sealed record MonitoringMetric(DateTimeOffset AtUtc, DateTimeOffset ReceivedAtUtc,
    decimal Value, decimal? Second = null, int Samples = 0);
