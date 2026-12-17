using System.Globalization;
using DumbTrader.Models;
using Microsoft.EntityFrameworkCore;

namespace DumbTrader.Services;

internal sealed class OFutureCompletedBarStrategy(
    OFutureStrategyService strategies, OFutureStrategyAssignment assignment, int interval, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Guid _sessionId = Guid.NewGuid();
    private readonly Dictionary<string, object> _context = new();
    private readonly StrategyInstrument _instrument = MarketSnapshotBuilder.Instrument(assignment.Contract);
    private StrategyLedger? _ledger;
    private readonly PaperJournal _journal = strategies.RiskStore.Journal;
    private readonly string _key = PaperJournal.Key(assignment.Contract.Symbol, assignment.MainStrategyPath, interval);
    private readonly int _reset = strategies.RiskStore.Journal.Generation(
        PaperJournal.Key(assignment.Contract.Symbol, assignment.MainStrategyPath, interval));
    private PaperAccount? _account;
    private bool _failed;
    internal bool Current => !_failed && _reset == _journal.Generation(_key);
    private (double Capital, int Contracts) _limits;
    private readonly OFutureStrategyAssignment _assignment = new()
    {
        Contract = assignment.Contract, MainStrategyPath = assignment.MainStrategyPath
    };
    private DateTime? _firstEligible;
    private DateTime _processedThrough;
    private DateTime? _exitBucket;
    private DateTime _bucket;
    private DateTime _rolloverUtc;
    private DateTime _retryAfterUtc;
    private string? _code;
    private string? _sourceHash;

    public bool Matches(OFutureStrategyAssignment current) =>
        Current &&
        _assignment.Contract.Symbol == current.Contract.Symbol &&
        _assignment.MainStrategyPath == current.MainStrategyPath;

    public DateTime Bucket => _bucket;
    public OFuturePriceGuide? PriceGuide { get; private set; }

    public async Task<IReadOnlyList<OFutureChartEvent>> EvaluateAsync(
        OFutureRealData quote, CancellationToken cancellationToken, ICollection<StrategyTraceFrame>? traces = null)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        if (quote.ReceivedAtUtc < now.AddMinutes(-1)
            || !double.IsFinite(quote.Price) || quote.Price <= 0 || quote.TradeQuantity <= 0
            || !TryTimestamp(quote.OverseasDate, quote.TradeTime, out var timestamp))
            return [];

        var bucket = interval == 0 ? timestamp.Date :
            timestamp.Date.AddMinutes((int)timestamp.TimeOfDay.TotalMinutes / interval * interval);
        if (bucket < _bucket || (bucket == _bucket && now < _retryAfterUtc)) return [];
        if (bucket > _bucket)
        {
            _firstEligible ??= interval == 0 ? bucket : bucket.AddMinutes(interval);
            _bucket = bucket;
            _rolloverUtc = quote.ReceivedAtUtc;
        }
        _retryAfterUtc = now.AddSeconds(interval == 0 ? 15 : 2);

        _code ??= await strategies.LoadMainScriptAsync(_assignment, cancellationToken).ConfigureAwait(false);
        _sourceHash ??= RoslynScriptRunner.ComputeHash(_code);
        await using var db = await strategies.CreateBarContextAsync(cancellationToken).ConfigureAwait(false);
        var symbol = _assignment.Contract.Symbol;
        var start = (_processedThrough == default ? bucket.AddYears(-1) : _processedThrough).ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var end = bucket.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var bars = new List<StrategyBar>();
        if (interval == 0)
        {
            var rows = await LocalMarketReader.FutureDays(db,symbol).Where(row => string.Compare(row.TradeDate, start) >= 0 && string.Compare(row.TradeDate, end) < 0)
                .OrderBy(row => row.TradeDate).ToListAsync(cancellationToken).ConfigureAwait(false);
            foreach (var row in rows)
            {
                if (TryTimestamp(row.TradeDate, "000000", out var date)
                    && (date < _firstEligible || row.ReceivedAtUtc >= _rolloverUtc))
                    bars.Add(new(date, row.Open, row.High, row.Low, row.Close, row.Volume));
            }
        }
        else
        {
            var rows = await LocalMarketReader.FutureMinutes(db,symbol,interval).Where(row => string.Compare(row.TradeDate, start) >= 0 && string.Compare(row.TradeDate, end) <= 0)
                .OrderBy(row => row.TradeDate).ThenBy(row => row.TradeTime)
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            foreach (var row in rows)
                if (TryTimestamp(row.TradeDate, row.TradeTime, out var time))
                    bars.Add(new(time, row.Open, row.High, row.Low, row.Close, row.Volume));
        }

        var completed = bars.Where(bar => bar.Time > _processedThrough && bar.Time < bucket
            && bar.IsValid && bar.Open > 0 && bar.Low > 0 && bar.Volume > 0
            // The first observed intraday bucket can contain a partial OVC history.
            && (interval == 0 || bar.Time != _firstEligible!.Value.AddMinutes(-interval))).ToArray();
        var events = new List<OFutureChartEvent>();
        if (completed.Length == 0 || !Current) return events;
        var policy = strategies.RiskStore.Current;
        var (costs, terms) = strategies.PaperCosts(_instrument);
        var fillCosts = FeeTerm.At(terms, _instrument, MarketReadState.AsUtc(quote.ReceivedAtUtc))?.Fees ?? costs;
        if (_ledger is null || _limits != (policy.PaperCapital, policy.Contracts))
        {
            _account ??= _journal.Open(_instrument, _assignment.MainStrategyPath, interval);
            if (_ledger is null) _exitBucket = _account.Snapshot?.ExitBucket;
            // Reconfigure without clearing an open trade, its original fees or realized P&L.
            var next = new StrategyLedger(_instrument, costs, policy.PaperCapital, policy.Contracts);
            if ((_ledger?.Save() ?? _account.Snapshot?.Ledger) is { } state) next.Restore(state);
            _ledger = next;
            _limits = (policy.PaperCapital, policy.Contracts);
        }
        foreach (var bar in completed)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Advance before execution so redispatch cannot duplicate a script step.
            _processedThrough = bar.Time;
            // Replay old candles only to rebuild indicators. Never execute them against the restored position.
            var historical = _account!.Snapshot is { } saved && bar.Time <= saved.Time;
            var capital = policy.PaperCapital + (historical ? 0 : _ledger.Realized);
            new ScriptRiskSettings(policy, _instrument, costs, capital,
                historical || _ledger.Position == 0 ? 0 : _ledger.EntryPrice).Attach(_context);
            var result = await strategies.RunCompletedBarAsync(_code, _assignment.Contract, bar, interval,
                db, _context, capital, historical ? 0 : _ledger.Position, cancellationToken).ConfigureAwait(false);
            if (!Current) return [];
            if (!result.Success) throw new InvalidOperationException($"완성 봉 전략 실행 실패 ({symbol}, {bar.Time:g})");
            if (result.MainResult?.FuturePriceLevels is { } levels)
                PriceGuide = new(levels, _ledger.Position) { Strategy = _assignment.MainStrategyPath };
            if (historical || bar.Time < _firstEligible) continue;
            if (result.MainResult?.Traces is { Count: > 0 } values)
                traces?.Add(new(symbol, _assignment.MainStrategyPath, bar.Time, values.ToArray())
                    { IntervalMinutes = interval });
            var decision = policy.Decide(result.MainResult!, _ledger, _instrument, costs,
                capital, bar.Close, _exitBucket == bar.Time);
            if (_ledger.Position == 0 && decision.Message is "BUY" or "SELL")
            {
                var quantity = policy.Limit(_instrument, fillCosts, capital, quote.Price,
                    decision.Message == "BUY" ? 1 : -1, decision.Count);
                decision = decision with { Count = quantity, Message = quantity > 0 ? decision.Message : "HOLD" };
            }
            result = result with { Action = decision.Message, MainResult = decision };
            if (result.Action is not ("BUY" or "SELL"))
            {
                strategies.LogCompletedBarResult(_assignment, interval, bar.Time, result, _sourceHash, _clock.GetUtcNow());
                continue;
            }

            var firstEvent = events.Count;
            var before = _ledger.Position;
            var canFill = bar == completed[^1] && (interval == 0 || bar.Time.AddMinutes(interval) == bucket)
                && quote.ReceivedAtUtc >= _clock.GetUtcNow().UtcDateTime.AddMinutes(-1);
            if (canFill)
                _ledger.Fill(new StrategySignal(result.Action == "BUY" ? StrategyAction.Buy : StrategyAction.Sell,
                    result.MainResult?.Count ?? 0, "완성 봉", 0), quote.Price, fillCosts);
            var filled = before != _ledger.Position;
            if (filled && _ledger.Position == 0) _exitBucket = bucket;
            if (filled && PriceGuide is not null)
                PriceGuide = PriceGuide with { Position = _ledger.Position };
            var signal = new OFutureChartEvent(Guid.NewGuid(), bar.Time, bar.Close, result.MainResult?.Count ?? 0,
                result.Action, OFutureChartEventKind.Signal, symbol, _assignment.MainStrategyPath, "페이퍼",
                Detail: filled ? null : canFill ? "페이퍼 미체결" : "페이퍼 미체결 · 과거 봉")
                { IntervalMinutes = interval, RunId = _sessionId, PublishedAtUtc = quote.ReceivedAtUtc };
            events.Add(signal);
            if (filled)
                events.Add(new OFutureChartEvent(Guid.NewGuid(), timestamp, quote.Price,
                    Math.Abs(_ledger.Position - before), result.Action,
                    before == 0 ? OFutureChartEventKind.Entry : OFutureChartEventKind.Exit,
                    symbol, _assignment.MainStrategyPath, "페이퍼", signal.Id)
                {
                    RunId = _sessionId, PublishedAtUtc = quote.ReceivedAtUtc,
                    PositionBefore = before, PositionAfter = _ledger.Position,
                    Detail = $"실현손익 {_ledger.Realized:N2} {_instrument.Currency}"
                });
            try
            {
                _account = _journal.Commit(_account, new(_ledger.Save(), bar.Time, 0, _exitBucket),
                    events.Skip(firstEvent));
            }
            catch
            {
                _failed = true;
                throw;
            }
            strategies.LogCompletedBarResult(_assignment, interval, bar.Time, result, _sourceHash, _clock.GetUtcNow());
        }
        return events;
    }

    private static bool TryTimestamp(string date, string time, out DateTime timestamp) =>
        DateTime.TryParseExact(date + time, "yyyyMMddHHmmss", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out timestamp);
}
