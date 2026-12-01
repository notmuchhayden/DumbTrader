using System.Globalization;
using DumbTrader.Charts;
using DumbTrader.Models;
using DumbTrader.Services;
using DumbTrader.StrategyWorker;

namespace DumbTrader.ViewModels;

internal static class ResearchChartDataAdapter
{
    internal static ChartData Validation(ResearchStrategyDraft draft, ResearchDataset dataset, ResearchWindowResult window)
    {
        var bars = dataset.Bars.Where(b => b.OpensAtUtc >= window.FromUtc && b.ClosesAtUtc <= window.ThroughUtc).ToArray();
        var strategy = $"연구 {draft.Id:N}";
        var byOpen = bars.ToDictionary(b => b.OpensAtUtc);
        var byClose = bars.ToDictionary(b => b.ClosesAtUtc);
        var markers = new List<ChartMarker>();
        foreach (var signal in window.Candidate.Events)
        {
            if (byClose.TryGetValue(signal.SignalUtc, out var bar))
                markers.Add(Signal(strategy, bar, signal.Action, signal.Requested));
            if (signal.FillUtc is { } fill && signal.FillPrice is { } price && byOpen.TryGetValue(fill, out bar))
                markers.Add(new ChartMarker(Key(bar.OpensAtUtc), price,
                    signal.Before == 0 ? ChartMarkerKind.Entry : ChartMarkerKind.Exit,
                    $"검증 체결 · {fill:u} · {signal.Action} {Math.Abs(signal.After - signal.Before)}") { Strategy = strategy });
        }
        var traces = window.Candidate.Traces.SelectMany(row => Points(strategy, row.OpensAtUtc, row.Values));
        return Build(draft.Instrument, draft.Interval, bars, markers, traces);
    }

    internal static ChartData Operation(StrategyRunReport report)
    {
        var definition = report.Run.Definition;
        var strategy = $"{(definition.Mode == "paper" ? "모의" : "그림자")} {definition.DraftId:N}";
        var observed = report.Events.Where(e => e.Kind == "signal" && e.Candle is not null)
            .OrderBy(e => e.Candle!.OpensAtUtc).ToArray();
        var bars = observed.Select(e => e.Candle!).ToArray();
        var markers = observed.Where(e => e.Action is "BUY" or "SELL")
            .Select(e => Signal(strategy, e.Candle!, e.Action!, e.Quantity)).ToList();
        foreach (var fill in report.Events.Where(e => e.Kind == "fill"))
        {
            var bar = bars.FirstOrDefault(b => b.OpensAtUtc <= fill.AtUtc && fill.AtUtc < b.ClosesAtUtc);
            if (bar is null || fill.Price is not { } price || fill.PositionAfter is not { } after) continue;
            var entry = Math.Sign(after) == (fill.Action == "BUY" ? 1 : -1);
            markers.Add(new ChartMarker(Key(bar.OpensAtUtc), price, entry ? ChartMarkerKind.Entry : ChartMarkerKind.Exit,
                $"모의 체결 · {fill.AtUtc:u} · {fill.Action} {fill.Quantity}") { Strategy = strategy });
        }
        var traces = observed.SelectMany(e => Points(strategy, e.Candle!.OpensAtUtc, e.Traces ?? []));
        return Build(definition.Target.Instrument, definition.Target.Interval, bars, markers, traces);
    }

    private static ChartMarker Signal(string strategy, WorkerBar bar, string action, long quantity) =>
        new(Key(bar.OpensAtUtc), bar.Close, action == "BUY" ? ChartMarkerKind.BuySignal : ChartMarkerKind.SellSignal,
            $"완성봉 신호 · {bar.ClosesAtUtc:u} · {action} {quantity}") { Strategy = strategy };

    private static IEnumerable<ChartTracePoint> Points(string strategy, DateTimeOffset open, WorkerTrace[] values) =>
        values.Select(value => new ChartTracePoint(Key(open), strategy, value.Series, value.Kind switch
        {
            WorkerTraceKind.Line => ChartTraceKind.Line, WorkerTraceKind.Step => ChartTraceKind.Step,
            WorkerTraceKind.Condition => ChartTraceKind.Condition, WorkerTraceKind.Band => ChartTraceKind.Band,
            _ => throw new ArgumentOutOfRangeException(nameof(values))
        }, value.Value, value.Detail));

    private static BarKey Key(DateTimeOffset open) => new(DateOnly.FromDateTime(open.UtcDateTime), open.UtcDateTime);

    private static ChartData Build(StrategyInstrument instrument, string interval, WorkerBar[] bars,
        IReadOnlyList<ChartMarker> markers, IEnumerable<ChartTracePoint> traces)
    {
        var tick = instrument.TickSize.ToString("0.########", CultureInfo.InvariantCulture);
        var decimals = tick.Contains('.') ? tick.Length - tick.IndexOf('.') - 1 : 0;
        var display = new ChartInstrument(instrument.Symbol, instrument.ContractName ?? instrument.Symbol,
            instrument.Market, $"{interval} · UTC", instrument.Currency, decimals, ShowTime: interval != "1d");
        return new(display, bars.Select(b => new ChartBar(Key(b.OpensAtUtc), b.Open, b.High, b.Low, b.Close, b.Volume)),
            markers: markers, traces: traces);
    }
}
