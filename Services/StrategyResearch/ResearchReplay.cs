using DumbTrader.Models;
using DumbTrader.StrategyWorker;
using WorkerSignal = DumbTrader.StrategyWorker.ScriptResult;

namespace DumbTrader.Services;

internal static class ResearchReplay
{
    internal const string FinalWindowName = "최종 보류 구간";
    internal const string PolicyVersion = "chronological-next-open-v1";
    internal const int MinimumHoldoutBars = 90;

    internal static ResearchWindowPlan[] Plan(ResearchStrategyDraft draft, ResearchDataset data)
    {
        var bars = data.Bars;
        if (data.DraftId != draft.Id || bars.Length > 424 || bars.Any(bar =>
            !double.IsFinite(bar.Open) || !double.IsFinite(bar.Low) || !double.IsFinite(bar.High) || !double.IsFinite(bar.Close) ||
            bar.High < Math.Max(bar.Open, bar.Close) || bar.Low > Math.Min(bar.Open, bar.Close) || bar.Volume < 0 ||
            bar.OpensAtUtc >= bar.ClosesAtUtc || bar.ClosesAtUtc > data.AsOfUtc)
            || bars.Zip(bars.Skip(1)).Any(pair => pair.First.ClosesAtUtc > pair.Second.OpensAtUtc))
            throw new InvalidOperationException("검증 봉의 형식 또는 시간 순서가 잘못되었습니다.");
        var start = Array.FindIndex(bars, bar => bar.OpensAtUtc >= draft.InformationCutoffUtc);
        if (start == -1) return [];
        var count = bars.Length - start;
        if (count < MinimumHoldoutBars) return [];
        var first = start + count / 3;
        var second = start + count * 2 / 3;
        return [new("워크포워드 1", start, first, false), new("워크포워드 2", first, second, false),
            new(FinalWindowName, second, bars.Length, true)];
    }

    internal static async Task<ResearchReplayOutcome> RunAsync(ResearchStrategyDraft draft, ResearchDataset dataset,
        ResearchWindowPlan window, StrategyCosts costs, Func<WorkerInput, CancellationToken, Task<WorkerSignal>> evaluator,
        CancellationToken token, bool recordEvents = true)
    {
        var bars = dataset.Bars;
        var spec = draft.Spec;
        var policy = dataset.Policy;
        var ledger = new StrategyLedger(draft.Instrument, costs, policy.Capital, policy.MaxQuantity);
        var history = new Queue<WorkerBar>();
        var warmStart = Math.Max(0, window.Start - WorkerProtocol.MaximumHistory);
        for (var index = warmStart; index < window.Start; index++) history.Enqueue(bars[index]);
        var warmup = history.Count;
        var events = new List<ResearchReplayEvent>();
        var signals = 0;
        var blocked = 0;
        var exposed = 0;
        var lossStreak = 0;
        var maximumLosses = 0;
        var turnover = 0d;
        int i;
        WorkerSignal? pending = null;
        for (i = window.Start; i < window.End; i++)
        {
            token.ThrowIfCancellationRequested();
            var bar = bars[i];
            if (pending is not null)
            {
                var before = ledger.Save();
                if (draft.Instrument.Market != "Stock" || bar.Open > 0)
                    ledger.Fill(new(pending.Message == "BUY" ? StrategyAction.Buy : StrategyAction.Sell, pending.Count, "", 0), bar.Open);
                var after = ledger.Save();
                if (before.Position == after.Position) blocked++;
                else
                {
                    var multiplier = draft.Instrument.Market == "Stock" ? 1 : draft.Instrument.TickValue / draft.Instrument.TickSize;
                    turnover += Math.Abs(after.Position - before.Position) * Math.Abs(bar.Open) * multiplier;
                    if (after.Trades > before.Trades)
                    {
                        lossStreak = after.TradePnl < before.TradePnl ? lossStreak + 1 : 0;
                        maximumLosses = Math.Max(maximumLosses, lossStreak);
                    }
                }
                if (recordEvents)
                    events.Add(new(bars[i - 1].ClosesAtUtc, before.Position == after.Position ? null : bar.OpensAtUtc,
                        pending.Message, pending.Count, before.Position, after.Position,
                        before.Position == after.Position ? null : bar.Open, before.Position == after.Position ? "position_or_margin" : "filled"));
            }
            ledger.Mark(bar.Close);
            if (ledger.Position != 0) exposed++;
            pending = null;
            if (history.Count >= spec.WarmupBars)
            {
                var signal = await evaluator(new(bar, history.ToArray(), ledger.Position), token).ConfigureAwait(false);
                if (signal.Message is "BUY" or "SELL")
                {
                    signals++;
                    pending = signal;
                }
            }
            if (history.Count == WorkerProtocol.MaximumHistory) history.Dequeue();
            history.Enqueue(bar);
        }
        if (pending is not null)
        {
            blocked++;
            if (recordEvents) events.Add(new(bars[i - 1].ClosesAtUtc, null, pending.Message, pending.Count,
                ledger.Position, ledger.Position, null, "no_next_bar"));
        }
        return new(warmup, window.End - window.Start, signals, blocked, exposed, turnover, maximumLosses, ledger.Metrics, events.ToArray());
    }

    internal static Func<WorkerInput, CancellationToken, Task<WorkerSignal>> MovingAverage() => (input, _) =>
    {
        if (input.History.Length < 20) return Task.FromResult(new WorkerSignal(true, "HOLD", 0));
        var average = input.History.TakeLast(20).Average(bar => bar.Close);
        var action = input.Position == 0 && input.Bar.Close > average ? "BUY" :
            input.Position > 0 && input.Bar.Close < average ? "SELL" : "HOLD";
        return Task.FromResult(new WorkerSignal(true, action, action == "HOLD" ? 0 : 1));
    };

    internal static Func<WorkerInput, CancellationToken, Task<WorkerSignal>> Champion(string code, StrategyCompiler compiler)
    {
        var strategy = compiler.Compile(code);
        var runner = new StrategySignalRunner(strategy);
        var warmed = false;
        return (input, _) =>
        {
            if (!warmed)
            {
                foreach (var bar in input.History) runner.Run(Bar(bar), 0);
                warmed = true;
            }
            var signal = runner.Run(Bar(input.Bar), input.Position);
            return Task.FromResult(new WorkerSignal(true, signal.Action.ToString().ToUpperInvariant(), signal.QuantityHint));
        };
    }

    private static StrategyBar Bar(WorkerBar bar) => new(bar.OpensAtUtc.UtcDateTime, bar.Open, bar.High,
        bar.Low, bar.Close, bar.Volume);
}
