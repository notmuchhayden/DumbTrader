using System.Diagnostics;

namespace DumbTrader.Services;

// Invocation context flows through Task.Run and continuations. A shared provider
// read retains the first owner's trace. Late consumers keep their own logical IDs.
internal sealed class MarketRequestTrace : IDisposable
{
    private static readonly AsyncLocal<MarketRequestTrace?> Slot = new();
    private readonly MarketRequestTrace? _prior;
    internal static MarketRequestTrace? Current => Slot.Value;
    internal readonly Guid Id = Guid.NewGuid();
    internal readonly MarketUse Purpose;
    internal int Rank => Purpose switch
    {
        MarketUse.LiveAnalysis => 2,
        MarketUse.Chart => 3,
        MarketUse.Research => 4,
        MarketUse.Preview => 5,
        MarketUse.Prepare => 6,
        _ => 7
    };

    internal MarketRequestTrace(MarketUse purpose)
    {
        _prior = Slot.Value;
        Purpose = purpose;
        Slot.Value = this;
    }

    internal void Linked(Guid? owner)
    {
        if (owner != null && owner != Id)
            Trace.TraceInformation("Market {0:N} shared request {1:N}",Id,owner);
    }

    public void Dispose() => Slot.Value = _prior;
}

internal sealed class MarketReadMetrics
{
    private long _calls, _memory, _db, _partial, _errors, _misses;
    private string? _reason;
    internal void Record(MarketDataResult<MarketBar> result)
    {
        Interlocked.Increment(ref _calls);
        if (result.Status == MarketStatus.Complete)
        {
            if (result.Source=="Memory") Interlocked.Increment(ref _memory);
            else if (result.Source=="DB") Interlocked.Increment(ref _db);
        }
        else
        {
            if (result.Status==MarketStatus.Partial) Interlocked.Increment(ref _partial);
            else if (result.Status==MarketStatus.Empty) Interlocked.Increment(ref _misses);
            else Interlocked.Increment(ref _errors);
            Volatile.Write(ref _reason,result.Reason);
        }
    }

    internal string Summary(MarketUse purpose)
    {
        var n=Interlocked.Read(ref _calls);
        if (n==0) return "";
        var memory=Interlocked.Read(ref _memory);
        var db=Interlocked.Read(ref _db);
        return $"\n{purpose} {n}회 · 메모리 {memory/(double)n:P0} · DB {db/(double)Math.Max(1,n-memory):P0}" +
            $" · 부분 {Interlocked.Read(ref _partial)} · 빈 결과 {Interlocked.Read(ref _misses)} · 실패 {Interlocked.Read(ref _errors)} {Volatile.Read(ref _reason)}";
    }
}
