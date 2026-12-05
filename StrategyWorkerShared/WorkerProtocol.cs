namespace DumbTrader.StrategyWorker;

public sealed record WorkerBar(DateTimeOffset OpensAtUtc, DateTimeOffset ClosesAtUtc, double Open,
    double High, double Low, double Close, long Volume);
public enum WorkerTraceKind { Line, Step, Condition, Band }
public sealed record WorkerTrace(string Series, WorkerTraceKind Kind, double? Value, string? Detail = null);
