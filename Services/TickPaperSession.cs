using DumbTrader.Models;

namespace DumbTrader.Services;

// One ordered tick stream per watchlist symbol. Only the host owns the ledger and pending signal.
internal sealed class TickPaperSession
{
    internal string Strategy { get; }
    private readonly StrategyInstrument _instrument;
    private readonly PaperJournal _journal;
    private readonly int _reset;
    private PaperAccount _account;
    internal bool Current => _reset == _journal.Generation(_account.Key);

    internal TickPaperSession(StrategyInstrument instrument, string strategy, PaperJournal journal)
    {
        Strategy = strategy;
        _instrument = instrument;
        _journal = journal;
        _reset = journal.Generation(PaperJournal.Key(_instrument.Symbol, Strategy));
        _account = journal.Open(_instrument, Strategy);
        if (_account.Snapshot is { } saved)
        {
            _last = saved.Time;
            _volume = saved.Volume;
            _exitMinute = saved.ExitBucket ?? default;
        }
    }
    private readonly Guid _runId = Guid.NewGuid();
    private readonly Dictionary<string, object> _context = new();
    private StrategyLedger? _ledger;
    private double _seed;
    private int _maximum;
    private DateTime _last;
    private long _volume;
    private long _generation;
    private DateTime _exitMinute;
    private ExecutionOrder? _pending;
    private StrategyCosts _costs = new();
    private FeeTerm[] _terms = [];

    internal async Task<(StrategyExecutionResult Result, IReadOnlyList<OFutureChartEvent> Events)> EvaluateAsync(
        double price, long size, long volume, DateTime time, DateTimeOffset at, long generation, ManualRiskPolicy policy,
        Func<StrategyInstrument, (StrategyCosts, FeeTerm[])> loadCosts,
        Func<Dictionary<string, object>, double, long, Task<StrategyExecutionResult>> run,
        CancellationToken cancellationToken = default)
    {
        var stock = _instrument.Market == "Stock";
        var seed = stock ? policy.StockPaperCapital : policy.PaperCapital;
        var maximum = stock ? int.MaxValue : policy.Contracts;
        if (time < _last || time.Date == _last.Date && volume > 0 && volume <= _volume)
            return (new(false, "STALE", null, null), []);

        if (_ledger is null || time.Date != _last.Date)
        {
            (_costs, _terms) = loadCosts(_instrument);
            _pending = null;
            if (time.Date != _last.Date) _volume = 0;
        }
        if (_ledger is null || _seed != seed || _maximum != maximum)
        {
            var next = new StrategyLedger(_instrument, _costs, seed, maximum);
            if ((_ledger?.Save() ?? _account.Snapshot?.Ledger) is { } state) next.Restore(state);
            _ledger = next;
            _seed = seed;
            _maximum = maximum;
        }

        if (generation != _generation) _pending = null;
        _generation = generation;
        _last = time;
        if (volume > 0) _volume = volume;
        var minute = time.AddSeconds(-time.Second);
        var bar = new ExecutionBar(at, at, price, price, price, price, size);
        List<OFutureChartEvent>? events = null;
        if (_pending is { } pending)
        {
            _pending = null;
            var fill = BarExecution.Fill(_ledger, _instrument, _costs, pending, bar, _terms,
                manual: policy, capital: _seed + _ledger.Realized);
            if (fill.Filled > 0)
            {
                if (fill.After == 0) _exitMinute = minute;
                (events ??= []).Add(new(Guid.NewGuid(), time, price, fill.Filled, fill.Action,
                    fill.Before == 0 ? OFutureChartEventKind.Entry : OFutureChartEventKind.Exit,
                    _instrument.Symbol, Strategy, "페이퍼", fill.SignalId,
                    $"체결 비용 {fill.Costs:N2} · 실현손익 {_ledger.Realized:N2} {_instrument.Currency}")
                {
                    RunId = _runId, PositionBefore = fill.Before, PositionAfter = fill.After,
                    PublishedAtUtc = DateTime.UtcNow
                });
            }
        }

        var capital = _seed + _ledger.Realized;
        _context["HasPosition"] = _ledger.Position != 0;
        _context["PositionQuantity"] = Math.Abs(_ledger.Position);
        _context["AvailableCapital"] = Math.Max(0, capital);
        _context["PaperEntryPrice"] = _ledger.Position == 0 ? 0d : _ledger.EntryPrice;
        new ScriptRiskSettings(policy, _instrument, _costs, capital,
            _ledger.Position == 0 ? 0 : _ledger.EntryPrice).Attach(_context);
        var result = await run(_context, capital, _ledger.Position).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var decision = policy.Decide(result.MainResult ?? new(false, "HOLD", 0),
            _ledger, _instrument, _costs, capital, price, minute == _exitMinute);
        if (decision.Message is "BUY" or "SELL")
        {
            _pending = BarExecution.Signal(bar, _instrument, decision.Message, decision.Count)
                with { SignalId = Guid.NewGuid() };
            (events ??= []).Add(new(_pending.SignalId, time, price, decision.Count, decision.Message,
                OFutureChartEventKind.Signal, _instrument.Symbol, Strategy, "페이퍼", Detail: "다음 체결 틱 대기")
                { RunId = _runId, PublishedAtUtc = DateTime.UtcNow });
        }
        if (events is not null)
            _account = _journal.Commit(_account, new(_ledger.Save(), time, _volume, _exitMinute), events);
        return (result with { Success = decision.Success, Action = decision.Message, MainResult = decision }, events ?? []);
    }
}
