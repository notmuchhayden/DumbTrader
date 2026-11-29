namespace DumbTrader.Charts;

internal readonly record struct Indicators(double? Ema20, double? Sma50, double? Sma200,
    double? Macd, double? Signal)
{
    public double? Histogram => Macd - Signal;
}

internal sealed class ChartSeries
{
    private readonly record struct Row(Indicators Values, double? Ema12, double? Ema26, double CloseSum);
    private readonly List<ChartBar> _bars = [];
    private readonly List<Row> _rows = [];
    private ChartBenchmark? _benchmark;
    private int? _baseIndex;
    private double _basePrice;
    private double _baseBenchmark;

    public IReadOnlyList<ChartBar> Bars => _bars;
    public DateOnly? ComparisonBaseDay => _baseIndex is int index ? _bars[index].Key.TradingDay : null;
    public Indicators At(int index) => _rows[index].Values;

    public void Replace(IReadOnlyList<ChartBar> bars, ChartBenchmark? benchmark)
    {
        var first = 0;
        while (first < _bars.Count && first < bars.Count && _bars[first] == bars[first])
            first++;
        var benchmarkChanged = !ReferenceEquals(_benchmark, benchmark);
        _benchmark = benchmark;
        if (first < _bars.Count || first < bars.Count)
        {
            _bars.RemoveRange(first, _bars.Count - first);
            for (var i = first; i < bars.Count; i++)
                _bars.Add(bars[i]);
            Recalculate(first);
            RefreshComparison(first, benchmarkChanged);
        }
        else if (benchmarkChanged)
            RefreshComparison(first, true);
    }

    public void Upsert(IReadOnlyList<ChartBar> updates)
    {
        var first = _bars.Count;
        foreach (var bar in updates)
        {
            var index = LowerBound(bar.Key);
            if (index < _bars.Count && _bars[index].Key == bar.Key)
            {
                if (_bars[index] == bar) continue;
                _bars[index] = bar;
            }
            else
                _bars.Insert(index, bar);
            first = Math.Min(first, index);
        }
        if (first == _bars.Count) return;
        Recalculate(first);
        RefreshComparison(first, false);
    }

    public int LowerBound(BarKey key)
    {
        var low = 0;
        var high = _bars.Count;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (_bars[middle].Key.CompareTo(key) < 0)
                low = middle + 1;
            else
                high = middle;
        }
        return low;
    }

    public double? ComparisonAt(int index)
    {
        if (_baseIndex is not int start || index < start) return null;
        var bar = _bars[index];
        if (!double.IsFinite(bar.Close) || !_benchmark!.Closes.TryGetValue(bar.Key.TradingDay, out var close)
            || !double.IsFinite(close)) return null;
        return 100 * (bar.Close / _basePrice - close / _baseBenchmark);
    }

    private void RefreshComparison(int first, bool benchmarkChanged)
    {
        if (_benchmark is null)
        {
            _baseIndex = null;
            return;
        }
        if (!benchmarkChanged && _baseIndex is int index && index < first) return;
        // With no base, the unchanged prefix has already been checked.
        var start = benchmarkChanged ? 0 : first;
        _baseIndex = null;
        for (var i = start; i < _bars.Count; i++)
        {
            var bar = _bars[i];
            if (bar.Close == 0 || !double.IsFinite(bar.Close)
                || !_benchmark.Closes.TryGetValue(bar.Key.TradingDay, out var close) || close == 0
                || !double.IsFinite(close)) continue;
            _baseIndex = i;
            _basePrice = bar.Close;
            _baseBenchmark = close;
            break;
        }
    }

    private void Recalculate(int first)
    {
        _rows.RemoveRange(first, _rows.Count - first);
        for (var i = first; i < _bars.Count; i++)
        {
            var previous = i == 0 ? default : _rows[i - 1];
            var close = _bars[i].Close;
            var sum = previous.CloseSum + close;
            double? Sma(int period)
            {
                if (i + 1 < period) return null;
                return (sum - (i < period ? 0 : _rows[i - period].CloseSum)) / period;
            }
            double? Ema(int period, double? last) => last is double value
                ? value + (close - value) * (2.0 / (period + 1))
                : Sma(period);

            var ema12 = Ema(12, previous.Ema12);
            var ema26 = Ema(26, previous.Ema26);
            var macd = ema12 - ema26;
            double? signal = null;
            if (previous.Values.Signal is double lastSignal)
                signal = lastSignal + (macd - lastSignal) * 0.2;
            else if (i == 33)
            {
                var seed = macd!.Value;
                for (var j = 25; j < i; j++)
                    seed += _rows[j].Values.Macd!.Value;
                signal = seed / 9;
            }
            var values = new Indicators(Ema(20, previous.Values.Ema20), Sma(50), Sma(200), macd, signal);
            _rows.Add(new(values, ema12, ema26, sum));
        }
    }
}
