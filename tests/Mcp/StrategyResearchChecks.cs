using DumbTrader.Services;
using DumbTrader.StrategyWorker;

internal static partial class StrategyResearchChecks
{
    internal static async Task VerifyWorkerAsync()
    {
        using var time = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = time.Token;
        var workers = new IsolatedStrategyWorkerFactory();
        using var worker = await workers.OpenAsync(token);
        var invalid = await worker.CompileAsync("""return new ScriptResult(true, Environment.NewLine, 0);""", token);
        Check(!invalid.Ok && invalid.Diagnostics.Any(text => text.Contains("1행")), "out-of-contract API is rejected");
        var nondeterministic = await worker.CompileAsync("""
            return new ScriptResult(true, DateTimeOffset.UtcNow.Hour > 0 ? "BUY" : "HOLD", 0);
            """, token);
        Check(!nondeterministic.Ok, "the system clock is outside the strategy contract");
        var open = new DateTimeOffset(2026, 11, 24, 1, 0, 0, TimeSpan.Zero);
        var bar = new WorkerBar(open, open.AddMinutes(10), 100, 104, 99, 103, 1);
        var source = """
            if (Position < 0)
                return new ScriptResult(true, "HOLD", 0, [new WorkerTrace("보유", WorkerTraceKind.Band, 2)]);
            if (Position == 0 && Bar.Close > Bar.Open)
                return new ScriptResult(true, "BUY", 1);
            return new ScriptResult(true, "HOLD", 0, [
                new WorkerTrace("손절", WorkerTraceKind.Step, Bar.Open, "해당 봉의 기준가"),
                new WorkerTrace("보유", WorkerTraceKind.Band, Position > 0 ? 1 : 0)]);
            """;
        var compiled = await worker.CompileAsync(source, token);
        Check(compiled.Ok, string.Join(Environment.NewLine, compiled.Diagnostics));
        Check(await worker.StepAsync(new(bar, [], 0), token) is { Message: "BUY", Count: 1 }, "isolated C# signal");
        Check(await worker.StepAsync(new(bar, [], 1), token) is { Message: "HOLD",
            Traces: [{ Series: "손절", Kind: WorkerTraceKind.Step, Value: 100 }, { Series: "보유", Value: 1 }] },
            "isolated worker returns declared chart values even for HOLD");
        try
        {
            await worker.StepAsync(new(bar, [], -1), token);
            throw new Exception("A band outside the boolean range should have failed validation.");
        }
        catch (InvalidOperationException error) { Check(error.Message.Contains("차트 출력"), "invalid chart output is diagnosed"); }
        var next = bar with { OpensAtUtc = open.AddMinutes(10), ClosesAtUtc = open.AddMinutes(20), Open = 101 };
        var draft = new ResearchStrategyDraft(Guid.NewGuid(), null, null, "OFuture/TEST/X", new("X", "USD", 1, 1, 100),
            "10m", open, open, new("fixture", "fixture", 0, "fixture", "fixture"), "fixture", "", "fixture.cs", null, null);
        var input = new ResearchDataset(Guid.NewGuid(), "", draft.Id, next.ClosesAtUtc, [bar, next],
            new(1000, new(), 1, 1, .10), null, null);
        var result = await ResearchReplay.RunAsync(draft, input, new("fixture", 0, 2, false),
            input.Policy.Costs, worker.StepAsync, token);
        Check(result.Events.Single() is { SignalUtc: var signal, FillUtc: var fill, FillPrice: 101 }
            && signal == bar.ClosesAtUtc && fill == next.OpensAtUtc, "real isolated signal flows to next-open replay");
        Check(result.Traces is [{ OpensAtUtc: var observed, Values: [{ Value: 101 }, { Value: 1 }] }] &&
            observed == next.OpensAtUtc, "stored HOLD observations reference the actual second bar and filled position");
        try
        {
            await worker.StepAsync(new(bar, [bar], 0), token);
            throw new Exception("Future candles must be rejected.");
        }
        catch (InvalidOperationException error)
        {
            Check(error.Message.Contains("준비 데이터"), "future input is not passed to script");
        }
        using var infinite = await workers.OpenAsync(token);
        var loop = await infinite.CompileAsync("""
            while (true) { }
            """, token);
        Check(loop.Ok, "non-terminating fixture compiled inside the AppContainer");
        try
        {
            await infinite.StepAsync(new(bar, [], 0), token);
            throw new Exception("The worker should time out.");
        }
        catch (TimeoutException) { }
        Console.WriteLine("AppContainer strategy worker checks passed.");
    }

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException(label);
    }
}
