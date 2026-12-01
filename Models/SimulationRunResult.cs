namespace DumbTrader.Models
{
    public sealed record SimulationRunResult(
        string StockCode,
        string StockName,
        long InitialCapital,
        double FinalCapital,
        double TotalProfit,
        double ProfitRate,
        double WinRate,
        int BuyCount,
        int SellCount,
        int TotalTrades,
        bool HasOpenPosition)
    {
        public ExecutionReport? Ledger { get; init; }
        public IReadOnlyList<StockChartData> ChartBars { get; init; } = [];
        public IReadOnlyList<OFutureChartEvent> ChartEvents { get; init; } = [];
        public IReadOnlyList<StrategyTraceFrame> ChartTraces { get; init; } = [];
    }
}
