namespace DumbTrader.Charts;

internal sealed class ChartViewport
{
    public double Left { get; private set; }
    public double Span { get; private set; } = 1;
    public double Right => Left + Span;
    public bool AtLatest { get; private set; } = true;

    public void Reset(int count, int initialBars) => Set(count, count, Math.Min(count, initialBars));

    public void Latest(int count) => Set(count, count, Span);

    public void Restore(int count, double left, bool follow) => Set(count, follow ? count : left, Span);

    public void Pan(int count, double left) => Set(count, left, Span);

    public void Zoom(int count, double fraction, double factor)
    {
        fraction = Math.Clamp(fraction, 0, 1);
        var span = LimitSpan(count, Span * factor);
        Set(count, Left + fraction * (Span - span), span);
    }

    public double Position(double fraction) => Left + fraction * Span;
    public double Fraction(double position) => (position - Left) / Span;
    public int Nearest(double fraction, int count) => Math.Clamp((int)Math.Floor(Position(fraction)), 0, count - 1);

    public (int First, int Last) Visible(int count) =>
        (Math.Max(0, (int)Math.Floor(Left)), Math.Min(count - 1, (int)Math.Ceiling(Right) - 1));

    private static double LimitSpan(int count, double span) =>
        Math.Clamp(span, Math.Min(5, Math.Max(count, 1)), Math.Max(count, 1));

    private void Set(int count, double left, double span)
    {
        Span = LimitSpan(count, span);
        var max = Math.Max(0, count - Span);
        Left = Math.Clamp(left, 0, max);
        AtLatest = max - Left < 0.000001;
    }
}
