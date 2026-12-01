using System.Collections.Concurrent;
using System.Threading.Channels;
using DumbTrader.Models;

namespace DumbTrader.Services;

internal sealed class ResearchRuntime(ResearchOptionsStore settings, ResearchStore store, DailyResearchMemory memory,
    MarketSourceCollector collector, ResearchPlanner planner, ResearchAnalysis analysis, MarketReadState market,
    PaperTradingService paper, StrategyLabService lab, LoggingService log, TimeProvider clock,
    AutomatedStrategyPlanner? automation = null) : IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly Channel<ObservedSignal> _signals = Channel.CreateBounded<ObservedSignal>(new BoundedChannelOptions(128)
    {
        FullMode = BoundedChannelFullMode.Wait, SingleReader = true
    });
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _running = new();
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _backtests = new();
    private readonly Channel<ResearchPaperFill> _paperFills = Channel.CreateBounded<ResearchPaperFill>(new BoundedChannelOptions(256)
    {
        FullMode = BoundedChannelFullMode.Wait, SingleReader = true
    });
    private readonly ConcurrentDictionary<(string Market, string Symbol, string Mode), (long Period, string Version)> _lastSignal = new();
    private Task? _lifetime;
    private int _acceptsSignals;
    private int _recordsPaper;
    private int _droppedSignals;
    private int _disposed;

    internal int DroppedSignals => Volatile.Read(ref _droppedSignals);
    internal int DroppedPaperFills => Volatile.Read(ref _droppedPaperFills);
    private int _droppedPaperFills;

    internal void Start()
    {
        if (_lifetime is not null) return;
        market.SignalRecorded += OnSignal;
        paper.ActiveStockChartEvent += OnStockPaper;
        paper.ActiveFutureChartEvent += OnFuturePaper;
        _lifetime = Task.WhenAll(
            Task.Run(() => LoopAsync("계획", TimeSpan.FromSeconds(15), PlanAsync, _stop.Token)),
            Task.Run(() => ReadSignalsAsync(_stop.Token)),
            Task.Run(ReadPaperAsync),
            Task.Run(() => LoopAsync("수집", TimeSpan.FromMinutes(1), collector.PollAsync, _stop.Token)),
            Task.Run(() => LoopAsync("분석", TimeSpan.FromSeconds(5), DispatchAsync, _stop.Token)),
            Task.Run(() => LoopAsync("전략 재생", TimeSpan.FromSeconds(5), DispatchBacktestAsync, _stop.Token)),
            automation is null ? Task.CompletedTask :
                Task.Run(() => LoopAsync("모의 운용 승격", TimeSpan.FromSeconds(15), automation.StepAsync, _stop.Token)));
    }

    private void OnStockPaper(object? sender, OFutureChartEvent marker) => OnPaperFill("Stock", marker);
    private void OnFuturePaper(object? sender, OFutureChartEvent marker) => OnPaperFill("OFuture", marker);

    private void OnPaperFill(string marketName, OFutureChartEvent marker)
    {
        if (Volatile.Read(ref _recordsPaper) == 0 || marker.Kind == OFutureChartEventKind.Signal
            || marker.PositionBefore is not { } before || marker.PositionAfter is not { } after
            || before == after || marker.PublishedAtUtc == default)
            return;
        if (!_paperFills.Writer.TryWrite(new(marker.Id, marker.RunId, marketName, marker.Symbol, marker.Strategy,
                MarketReadState.AsUtc(marker.PublishedAtUtc), marker.Timestamp, before, after, marker.Price)))
            Interlocked.Increment(ref _droppedPaperFills);
    }

    private async Task ReadPaperAsync()
    {
        await foreach (var fill in _paperFills.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try { store.RecordPaperFill(fill); }
            catch (Exception ex)
            {
                Interlocked.Increment(ref _droppedPaperFills);
                log.Log($"AI 운용 모의 체결 기록 실패 ({ex.GetType().Name})");
            }
        }
    }

    internal void SetAnalysisEnabled(bool enabled)
    {
        Volatile.Write(ref _acceptsSignals, enabled ? 1 : 0);
        if (enabled) return;
        foreach (var run in _running.Values)
        {
            try { run.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    internal bool Cancel(Guid id)
    {
        var cancelled = store.Cancel(id);
        if (cancelled && (_running.TryGetValue(id, out var running) || _backtests.TryGetValue(id, out running)))
        {
            try { running.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        return cancelled;
    }

    private void OnSignal(ObservedSignal signal)
    {
        if (Volatile.Read(ref _acceptsSignals) == 0) return;
        var key = (signal.Market, signal.Symbol, signal.Mode);
        var entry = (Period: ResearchPlanner.SignalPeriod(signal), Version: signal.StrategyVersion);
        while (true)
        {
            if (!_lastSignal.TryGetValue(key, out var previous))
            {
                if (_lastSignal.TryAdd(key, entry)) break;
                continue;
            }
            if (previous == entry || previous.Period > entry.Period) return;
            if (_lastSignal.TryUpdate(key, entry, previous)) break;
        }
        if (_signals.Writer.TryWrite(signal)) return;
        _lastSignal.TryRemove(new KeyValuePair<(string, string, string), (long, string)>(key, entry));
        Interlocked.Increment(ref _droppedSignals);
    }

    private async Task PlanAsync(ResearchOptions options, CancellationToken token)
    {
        Volatile.Write(ref _acceptsSignals, options.Analyze ? 1 : 0);
        Volatile.Write(ref _recordsPaper, options.Collect || options.Analyze ? 1 : 0);
        if (!options.Collect && !options.Analyze) return;
        var now = clock.GetUtcNow();
        memory.Synchronize(now);
        if (options.Analyze)
        {
            await planner.ScheduleBriefingAsync(options, now, token).ConfigureAwait(false);
            // Durable original signals recover after a crash between ledger commit and the in-memory notification.
            foreach (var signal in store.RecentPairSignals(now))
                await planner.ScheduleSignalAsync(signal, options, token).ConfigureAwait(false);
        }
    }

    private async Task ReadSignalsAsync(CancellationToken token)
    {
        try
        {
            await foreach (var signal in _signals.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                try
                {
                    var options = settings.Load();
                    if (options.Analyze) await planner.ScheduleSignalAsync(signal, options, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                catch (Exception ex) { log.Log($"AI 운용 신호 접수 오류 ({ex.GetType().Name})"); }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task DispatchAsync(ResearchOptions options, CancellationToken token)
    {
        if (!options.Analyze) return;
        var now = clock.GetUtcNow();
        var start = DailyResearchMemory.Start(DailyResearchMemory.KoreaDay(now));
        if (store.LeaseNext(now, TimeSpan.FromMinutes(5), start, options.DailyAnalysisCalls,
                automatePaper: options.AutomatePaper && automation is not null) is not { } lease) return;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        _running.TryAdd(lease.Job.Id, lifetime);
        try
        {
            if (lease.Job.Request.Kind is "auto_draft" or "auto_review")
                await automation!.RunModelJobAsync(lease, options.IncludeExternalEvidence, lifetime.Token).ConfigureAwait(false);
            else await analysis.RunAsync(lease, options, lifetime.Token).ConfigureAwait(false);
        }
        finally { _running.TryRemove(lease.Job.Id, out _); }
    }

    private async Task DispatchBacktestAsync(ResearchOptions options, CancellationToken token)
    {
        var now = clock.GetUtcNow();
        if (store.LeaseNext(now, TimeSpan.FromMinutes(3), now, 0, backtest: true,
                automatePaper: options.Analyze && options.AutomatePaper && automation is not null) is not { } lease) return;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var until = (lease.Job.LeaseUntilUtc ?? lease.Job.Request.ExpiresAtUtc) - now;
        lifetime.CancelAfter(until);
        _backtests.TryAdd(lease.Job.Id, lifetime);
        try
        {
            var input = ResearchJson.Read<BacktestJobInput>(lease.Job.Request.InputJson);
            if (lab.RequireDraft(input.DraftId).SourceHash != input.SourceHash)
                throw new InvalidOperationException("전략 원본 해시가 작업 입력과 일치하지 않습니다.");
            if (store.FindJob(lease.Job.Id)?.State != "running") return;
            var report = await lab.BacktestAsync(input.DraftId, input.DatasetId, lifetime.Token,
                lease.Job.Request.AsOfUtc).ConfigureAwait(false);
            store.CompleteBacktest(lease, report, clock.GetUtcNow());
        }
        catch (OperationCanceledException)
        {
            var at = clock.GetUtcNow();
            store.Fail(lease, at, at, token.IsCancellationRequested, "전략 재생이 중지됐습니다.");
        }
        catch (Exception ex)
        {
            var at = clock.GetUtcNow();
            store.Fail(lease, at, at, false, ex is InvalidOperationException or TimeoutException ? ex.Message : "전략 재생을 완료하지 못했습니다.");
        }
        finally { _backtests.TryRemove(lease.Job.Id, out _); }
    }

    private async Task LoopAsync(string name, TimeSpan interval, Func<ResearchOptions, CancellationToken, Task> step,
        CancellationToken token)
    {
        using var timer = new PeriodicTimer(interval, clock);
        try
        {
            do
            {
                try { await step(settings.Load(), token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                catch (Exception ex) { log.Log($"AI 운용 {name} 오류 ({ex.GetType().Name})"); }
            }
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        market.SignalRecorded -= OnSignal;
        paper.ActiveStockChartEvent -= OnStockPaper;
        paper.ActiveFutureChartEvent -= OnFuturePaper;
        _signals.Writer.TryComplete();
        _paperFills.Writer.TryComplete();
        _stop.Cancel();
        _lifetime?.GetAwaiter().GetResult();
        _stop.Dispose();
    }
}
