using System.IO;
using DumbTrader.Charts;
using DumbTrader.Models;

namespace DumbTrader.ViewModels;

internal static class EvolutionChartDataAdapter
{
    public static ChartData Create(StrategyCandidate candidate, StrategySnapshot snapshot,
        StrategyWindow window, StrategyReplayWindow replay)
    {
        if (window.Name != replay.Name || replay.Points.Count != window.Bars || window.Bars == 0
            || replay.StartIndex < 0 || replay.StartIndex > snapshot.Bars.Length - window.Bars
            || snapshot.Bars[replay.StartIndex].Time != window.From
            || snapshot.Bars[replay.StartIndex + window.Bars - 1].Time != window.Through)
            throw new InvalidDataException("평가 구간과 저장된 차트 기록이 일치하지 않습니다.");

        var source = snapshot.Instrument;
        var period = snapshot.IntervalMinutes == 0 ? "일봉" : $"{snapshot.IntervalMinutes}분봉";
        var precision = source.TickSize.ToString("0.########", System.Globalization.CultureInfo.InvariantCulture)
            .Split('.').ElementAtOrDefault(1)?.Length ?? 0;
        var instrument = new ChartInstrument(source.Symbol, source.ContractName ?? source.Symbol,
            source.Market == "Stock" ? "국내주식" : "해외선물", period, source.Currency,
            precision, ShowTime: snapshot.IntervalMinutes != 0);
        var strategy = candidate.Id.ToString();
        var bars = new List<ChartBar>(window.Bars);
        var points = new List<ChartTracePoint>(window.Bars * 2);
        var markers = new List<ChartMarker>();
        long previousPosition = 0;
        for (var i = 0; i < window.Bars; i++)
        {
            var bar = snapshot.Bars[replay.StartIndex + i];
            var sample = replay.Points[i];
            var key = new BarKey(DateOnly.FromDateTime(bar.Time), bar.Time);
            bars.Add(new(key, bar.Open, bar.High, bar.Low, bar.Close, bar.Volume));
            points.Add(new(key, strategy, "Fast (SMA 5)", ChartTraceKind.Line, sample.Fast));
            points.Add(new(key, strategy, "Slow (SMA 20)", ChartTraceKind.Line, sample.Slow));
            if (sample.PositionAfterOpen != previousPosition)
            {
                var quantity = sample.PositionAfterOpen - previousPosition;
                var kind = previousPosition == 0 ? ChartMarkerKind.Entry : ChartMarkerKind.Exit;
                var direction = quantity > 0 ? "매수" : "매도";
                markers.Add(new(key, bar.Open, kind,
                    $"{window.Name} · 모의 체결 · {direction} {Math.Abs(quantity)} · 시가 {bar.Open:G}")
                    { Strategy = strategy });
                previousPosition = sample.PositionAfterOpen;
            }
            if (sample.SignedQuantity != 0)
            {
                var buy = sample.SignedQuantity > 0;
                markers.Add(new(key, bar.Close, buy ? ChartMarkerKind.BuySignal : ChartMarkerKind.SellSignal,
                    $"{window.Name} · {(buy ? "매수" : "매도")} 신호 {Math.Abs((long)sample.SignedQuantity)} · 종가 {bar.Close:G}")
                    { Strategy = strategy });
            }
        }
        return new(instrument, bars, markers: markers, traces: points);
    }
}
