using System.Threading.Channels;
using System.Collections.Concurrent;
using DumbTrader.Models;

namespace DumbTrader.Services;

internal sealed record MarketSample(string Market, string Symbol, StudyTick? Tick, PerformanceBook? Book);
internal sealed record MarketGap(string Market, string Symbol, DateTimeOffset From, DateTimeOffset Through, long Lost);

internal sealed class PerformanceMarketRecorder(ResearchStore store, LoggingService log) : IDisposable
{
    private readonly Channel<MarketSample> _queue = Channel.CreateBounded<MarketSample>(16384);
    private sealed record Targets(HashSet<(string, string)> Studies, HashSet<(string, string)> Books);
    private Targets _targets = new([], []);
    private readonly Dictionary<(string, string), long> _bookSeconds = [];
    private Task? _writer;
    private readonly ConcurrentDictionary<(string, string), MarketGap> _gaps = new();

    internal void Watch(IEnumerable<StrategyInstrument> studies, IEnumerable<StrategyInstrument> instruments)
    {
        Volatile.Write(ref _targets, new(studies.Select(i => (i.Market, i.Symbol)).ToHashSet(),
            instruments.Select(i => (i.Market, i.Symbol)).ToHashSet()));
    }

    private HashSet<(string,string)> _researchBooks = [];
    internal void WatchResearch(IEnumerable<SupervisorInstrument> instruments) => Volatile.Write(ref _researchBooks,instruments.Select(i=>(i.Market,i.Symbol)).ToHashSet());

    internal void RecordTrade(OperationTrade trade)
    {
        if (Volatile.Read(ref _targets).Studies.Contains((trade.Market, trade.Symbol)))
            Queue(new(trade.Market, trade.Symbol, new(trade.TradeAtUtc, trade.ReceivedAtUtc, trade.Price, trade.CumulativeVolume, trade.EventKey), null));
    }

    internal void RecordBook(PerformanceBook book)
    {
        var key = (book.Market, book.Symbol);
        if ((!Volatile.Read(ref _targets).Books.Contains(key) && !Volatile.Read(ref _researchBooks).Contains(key)) || !book.Usable) return;
        var second = book.ObservedAt.ToUnixTimeSeconds();
        lock (_bookSeconds)
        {
            if (_bookSeconds.TryGetValue(key, out var previous) && previous >= second) return;
            if (Queue(new(book.Market, book.Symbol, null, book))) _bookSeconds[key] = second;
        }
    }

    private bool Queue(MarketSample sample)
    {
        lock (_queue) _writer ??= Task.Run(WriteAsync);
        if (_queue.Writer.TryWrite(sample)) return true;
        MarkLost(sample);
        return false;
    }

    private void MarkLost(MarketSample sample)
    {
        var at = sample.Tick?.Received ?? sample.Book!.ObservedAt;
        Merge(new(sample.Market, sample.Symbol, at, at, 1));
    }

    private void Merge(MarketGap gap) => _gaps.AddOrUpdate((gap.Market, gap.Symbol), gap, (_, old) =>
        gap with { From = gap.From < old.From ? gap.From : old.From, Through = gap.Through > old.Through ? gap.Through : old.Through, Lost = gap.Lost + old.Lost });

    private async Task WriteAsync()
    {
        var batch = new List<MarketSample>(2048);
        while (await _queue.Reader.WaitToReadAsync().ConfigureAwait(false))
        {
            await Task.Delay(50).ConfigureAwait(false);
            batch.Clear();
            while (batch.Count < 2048 && _queue.Reader.TryRead(out var sample)) batch.Add(sample);
            WriteBatch(batch);
        }
        if (!_gaps.IsEmpty) WriteBatch([]);
    }

    private void WriteBatch(List<MarketSample> batch)
    {
        var gaps = new List<MarketGap>();
        foreach (var key in _gaps.Keys)
            if (_gaps.TryRemove(key, out var gap)) gaps.Add(gap);
        try
        {
            store.SaveMarketObservations(batch, gaps);
            if (gaps.Count > 0) log.Log($"검증 시세 수집 누락 {gaps.Sum(g => g.Lost)}건을 기록했습니다.");
        }
        catch (Exception ex)
        {
            foreach (var gap in gaps) Merge(gap);
            foreach (var sample in batch) MarkLost(sample);
            log.Log($"검증 시세 저장 실패 ({batch.Count}건): {ex.Message}");
        }
    }

    public void Dispose()
    {
        _queue.Writer.TryComplete();
        _writer?.GetAwaiter().GetResult();
    }
}
