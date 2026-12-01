namespace DumbTrader.Models;

public enum StrategyTraceKind { Line, Step, Condition, Band }

/// <summary>Line/Step values are prices, Condition is an occurrence at a price, Band is 0 or 1.</summary>
public sealed record StrategyTraceValue(string Series, StrategyTraceKind Kind, double? Value, string? Detail = null)
{
    internal bool IsValid => !string.IsNullOrWhiteSpace(Series) && Enum.IsDefined(Kind)
        && (Value is null || double.IsFinite(Value.Value))
        && (Kind != StrategyTraceKind.Band || Value is null or 0 or 1);
}

public sealed record StrategyTraceFrame(string Symbol, string Strategy, DateTime Timestamp,
    IReadOnlyList<StrategyTraceValue> Values)
{
    // Null is a tick, zero is a completed daily candle.
    public int? IntervalMinutes { get; init; }
}

/// <summary>Session history at the finest dashboard resolution. Keep individual condition occurrences.</summary>
internal sealed class StrategyTraceHistory(int capacity = 20_000)
{
    private readonly record struct SampleKey(string Symbol, string Strategy, DateTime Minute, int? Interval,
        string Series, StrategyTraceKind Kind);
    private sealed record Sample(SampleKey Key, DateTime Timestamp, StrategyTraceValue Value);
    private readonly LinkedList<Sample> _samples = new();
    private readonly Dictionary<SampleKey, LinkedListNode<Sample>> _current = new();

    public void Add(StrategyTraceFrame frame)
    {
        if (string.IsNullOrWhiteSpace(frame.Symbol) || string.IsNullOrWhiteSpace(frame.Strategy)) return;
        var minute = frame.Timestamp.AddTicks(-(frame.Timestamp.Ticks % TimeSpan.TicksPerMinute));
        foreach (var value in frame.Values)
        {
            if (value is null || !value.IsValid) continue;
            var key = new SampleKey(frame.Symbol, frame.Strategy, minute, frame.IntervalMinutes, value.Series, value.Kind);
            bool isEvent = value.Kind == StrategyTraceKind.Condition;
            if (isEvent && value.Value is null) continue;
            if (!isEvent && _current.TryGetValue(key, out var previous))
            {
                if (previous.Value.Timestamp > frame.Timestamp) continue;
                _samples.Remove(previous);
            }
            var node = _samples.AddLast(new Sample(key, frame.Timestamp, value));
            if (!isEvent) _current[key] = node;
            if (_samples.Count > capacity)
            {
                var oldest = _samples.First!.Value.Key;
                _samples.RemoveFirst();
                if (oldest.Kind != StrategyTraceKind.Condition) _current.Remove(oldest);
            }
        }
    }

    public IEnumerable<StrategyTraceFrame> ForSymbol(string? symbol) =>
        _samples.Where(s => s.Key.Symbol == symbol)
            .GroupBy(s => (s.Key.Symbol, s.Key.Strategy, s.Timestamp, s.Key.Interval))
            .Select(g => new StrategyTraceFrame(g.Key.Symbol, g.Key.Strategy, g.Key.Timestamp,
                g.Select(s => s.Value).ToArray()) { IntervalMinutes = g.Key.Interval });

    public void Clear()
    {
        _samples.Clear();
        _current.Clear();
    }
}
