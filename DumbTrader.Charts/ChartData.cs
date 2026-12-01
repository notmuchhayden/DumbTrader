namespace DumbTrader.Charts;

public enum PriceAdjustment { Unspecified, Unadjusted, Adjusted }
public enum ChartMarkerKind { BuySignal, SellSignal, Entry, Exit }
public enum ChartPriceGuideKind { Default, Short, Exit }
public enum ChartTraceKind { Line, Step, Condition, Band }

public readonly record struct BarKey(DateOnly TradingDay, DateTime StartTime) : IComparable<BarKey>
{
    public static BarKey Daily(DateOnly day) => new(day, day.ToDateTime(TimeOnly.MinValue));

    public int CompareTo(BarKey other)
    {
        var dateOrder = TradingDay.CompareTo(other.TradingDay);
        return dateOrder == 0 ? StartTime.CompareTo(other.StartTime) : dateOrder;
    }
}

public readonly record struct ChartBar(BarKey Key, double Open, double High, double Low, double Close, long Volume);
public readonly record struct BenchmarkClose(DateOnly TradingDay, double Close);
public sealed record ChartInstrument(string Symbol, string Name, string Market, string Period,
    string PriceUnit, int PriceDecimals = 0, bool ShowTime = false);
public sealed record ChartMetadata(string Label, string Value, DateOnly AsOf);
public sealed record ChartMarker(BarKey Key, double Price, ChartMarkerKind Kind, string Detail)
{
    public string? Strategy { get; init; }
}
public sealed record ChartPriceGuide(double Price, string Label, ChartPriceGuideKind Kind = ChartPriceGuideKind.Default)
{
    public string? Strategy { get; init; }
}
public sealed record ChartTracePoint(BarKey Key, string Strategy, string Series, ChartTraceKind Kind,
    double? Value, string? Detail = null);

public sealed class ChartBenchmark
{
    public ChartBenchmark(string name, IEnumerable<BenchmarkClose> closes,
        PriceAdjustment adjustment = PriceAdjustment.Unspecified)
    {
        Name = name;
        Adjustment = adjustment;
        Closes = closes.ToDictionary(item => item.TradingDay, item => item.Close);
    }

    public string Name { get; }
    public PriceAdjustment Adjustment { get; }
    internal IReadOnlyDictionary<DateOnly, double> Closes { get; }
}

public sealed class ChartData
{
    public ChartData(ChartInstrument instrument, IEnumerable<ChartBar> bars,
        PriceAdjustment adjustment = PriceAdjustment.Unspecified, ChartBenchmark? benchmark = null,
        IEnumerable<ChartMetadata>? metadata = null, IEnumerable<ChartMarker>? markers = null,
        IEnumerable<ChartPriceGuide>? priceGuides = null, IEnumerable<ChartTracePoint>? traces = null)
    {
        Instrument = instrument;
        Adjustment = adjustment;
        if (benchmark is not null && benchmark.Adjustment != adjustment)
            throw new ArgumentException("Use the same price adjustment for the instrument and benchmark.", nameof(benchmark));
        Benchmark = benchmark;
        // Stable ordering gives the last supplied observation precedence for duplicate keys.
        Bars = Array.AsReadOnly(bars.GroupBy(bar => bar.Key).Select(group => group.Last())
            .OrderBy(bar => bar.Key).ToArray());
        Metadata = Array.AsReadOnly(metadata?.ToArray() ?? []);
        Markers = Array.AsReadOnly(markers?.Where(marker => double.IsFinite(marker.Price)).ToArray() ?? []);
        PriceGuides = Array.AsReadOnly(priceGuides?.Where(guide => double.IsFinite(guide.Price)).ToArray() ?? []);
        Traces = Array.AsReadOnly(traces?.Where(point => !string.IsNullOrWhiteSpace(point.Strategy) &&
            !string.IsNullOrWhiteSpace(point.Series) && Enum.IsDefined(point.Kind))
            .Select(point => point.Value is double value && (!double.IsFinite(value) ||
                (point.Kind == ChartTraceKind.Band && value is not (0 or 1))) ? point with { Value = null } : point)
            .ToArray() ?? []);
    }

    public ChartInstrument Instrument { get; }
    public IReadOnlyList<ChartBar> Bars { get; }
    public PriceAdjustment Adjustment { get; }
    public ChartBenchmark? Benchmark { get; }
    public IReadOnlyList<ChartMetadata> Metadata { get; }
    public IReadOnlyList<ChartMarker> Markers { get; }
    public IReadOnlyList<ChartPriceGuide> PriceGuides { get; }
    public IReadOnlyList<ChartTracePoint> Traces { get; }
}
