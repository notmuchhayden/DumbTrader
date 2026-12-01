using DumbTrader.Models;

namespace DumbTrader.Services;

internal sealed record PerformanceBook(string Market, string Symbol, DateTimeOffset ObservedAt,
    double[] Bids, double[] Asks, long[] BidSizes, long[] AskSizes)
{
    internal bool Usable => Bids.Length > 0 && Asks.Length > 0 && Bids.All(double.IsFinite) &&
        Asks.All(double.IsFinite) && Asks[0] >= Bids[0] &&
        (Market == "Stock" ? Bids[0] > 0 : BidSizes.FirstOrDefault() > 0 && AskSizes.FirstOrDefault() > 0);
}

internal sealed record StudyTick(DateTimeOffset Time, DateTimeOffset Received, double Price, long Volume, string Key);

internal sealed record FilterStudy(Guid Id, StrategyInstrument Instrument, string Zone, string Hypothesis,
    DateOnly Start, DateOnly Forward, DateOnly SecondForward, DateOnly Final, DateOnly End,
    double[] Thresholds, int HistoryDays, int HoldMinutes, int MinTrades, double MaxDayShare,
    double InitialCapital, StrategyCosts Costs, DateTimeOffset Registered)
{
    public double MinimumCoverage { get; init; } = .8;
    // Calendar weekdays are a conservative coverage proxy. The tape cannot distinguish a holiday from an outage.
    public double MinimumWeekdayCoverage { get; init; } = .8;
    public int MaximumSignalGapMinutes { get; init; } = 15;
    public int MaximumExecutionGapMinutes { get; init; } = 5;
    public FeeTerm[] FeeTerms { get; init; } = [];
    public string Display => $"{Instrument.Symbol}   ·   {Start:yy.MM.dd} – {End:yy.MM.dd}";
    public string Rule => Instrument.Market == "Stock" ? "시초 5분 고점 돌파 · 동시간 상대 거래량" : "직전 20분 고점 돌파 · 최우선 호가 스프레드";
    internal void Validate()
    {
        if (Id == Guid.Empty || string.IsNullOrWhiteSpace(Instrument.Symbol) || Instrument.Market is not ("Stock" or "OFuture") ||
            string.IsNullOrWhiteSpace(Hypothesis) || !(Start < Forward && Forward < SecondForward && SecondForward < Final && Final <= End) ||
            End.DayNumber - Start.DayNumber > 730 || HistoryDays is < 1 or > 120 || HoldMinutes is < 1 or > 240 ||
            MinTrades < 2 || !double.IsFinite(MaxDayShare) || MaxDayShare is <= 0 or > 1 || Thresholds.Length is 0 or > 32 ||
            Thresholds.Distinct().Count() != Thresholds.Length || Thresholds.Any(x => !double.IsFinite(x) || x < 0) ||
            !double.IsFinite(MinimumCoverage) || MinimumCoverage is <= 0 or > 1 ||
            !double.IsFinite(MinimumWeekdayCoverage) || MinimumWeekdayCoverage is <= 0 or > 1 ||
            MaximumSignalGapMinutes is < 1 or > 60 || MaximumExecutionGapMinutes is < 1 or > 60 ||
            !double.IsFinite(InitialCapital) || InitialCapital <= 0 ||
            !double.IsFinite(Instrument.Margin) || Instrument.Market == "OFuture" && Instrument.Margin <= 0 ||
            new[] { Instrument.TickSize, Instrument.TickValue }.Any(v => !double.IsFinite(v) || v <= 0) ||
            new[] { Costs.Commission, Costs.CommissionRate, Costs.SellTaxRate, Costs.SlippageTicks }.Any(v => !double.IsFinite(v) || v < 0))
            throw new ArgumentException("기간 순서, 틱 규격, 비용, 임계값 및 최소 표본을 확인하세요.");
        _ = TimeZoneInfo.FindSystemTimeZoneById(Zone);
    }
}

internal sealed record FilterSignal(DateOnly Day, DateTimeOffset At, double Reference, double? Feature, string Evidence,
    DateTimeOffset? EntryAt, double? Entry, DateTimeOffset? ExitAt, double? Exit, double? Net, double? Stress)
{
    // Chronological turning points preserve every peak/trough for either arm's actual capital.
    public double[]? Marks { get; init; }
    public string? ObservationGap { get; init; }
    public string OutcomeLabel => ObservationGap is not null ? "관측 공백" : ExitAt.HasValue ? "청산 완료" : EntryAt.HasValue ? "미청산" : "미체결";
}
internal sealed record FilterTrace(FilterSignal Signal, string Split, double? Threshold, bool Allowed)
{
    public string Decision => !Threshold.HasValue ? "학습 미선정" : Allowed ? "허용" : Signal.Feature is null ? "관측 부족" : "제외";
}
internal sealed record StudyMetrics(int Trades, int Signals, int Allowed, double AllowRate, double WinRate,
    double MeanWin, double MeanLoss, double MeanNet, double Net, double Drawdown, double WorstDay, int IdleDays, double StressNet);
internal sealed record FilterSplit(string Name, StudyMetrics Baseline, StudyMetrics Filtered, double? Lower,
    double? Upper, double MaxDayShare, int TradingDays, string Status)
{
    public double FeatureCoverage { get; init; }
    public int CoveredWeekdays { get; init; }
    public int CalendarWeekdays { get; init; }
    public int ExecutionGaps { get; init; }
    public string? CoverageReason { get; init; }
}
internal sealed record FilterAttempt(double Threshold, double TrainingNet, int Trades, string Status);
internal sealed record FilterReport(Guid Study, string Status, double? Threshold, FilterAttempt[] Attempts,
    FilterSplit[] Splits, FilterTrace[] Traces, DateTimeOffset Evaluated, int Observations)
{
    public long LostObservations { get; init; }
}
