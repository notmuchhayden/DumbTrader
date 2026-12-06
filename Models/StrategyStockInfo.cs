
namespace DumbTrader.Models
{
    public class StrategyInfo 
    {
        // 전략 : 주식을 매수/매도할지 결정하는 핵심 전략
        public string MainStrategyPath { get; set; } = string.Empty; // 전략 C# 소스 파일 경로
    }
    // 전략 및 부가정보가 포함된 관심 주식 모델
    public class StrategyStockInfo
    {
        public StockInfo Stock { get; set; } = new StockInfo();
        public StrategyInfo Strategy { get; set; } = new StrategyInfo();
    }

    public sealed record ScriptResult(bool Success, string Message, int Count)
    {
        public OFuturePriceLevels? FuturePriceLevels { get; init; }
        public IReadOnlyList<StockStrategyPriceLevel> StockPriceLevels { get; init; } = Array.Empty<StockStrategyPriceLevel>();
        public IReadOnlyList<StrategyTraceValue> Traces { get; init; } = [];
    }

    public sealed record StockStrategyPriceLevel(string Label, double Price);

    public sealed record StrategyExecutionResult(
        bool Success,
        string Action,
        ScriptResult? MainResult,
        ScriptResult? OrderResult)
    {
        internal IEnumerable<StrategyTraceFrame> ChartTraces(StrategyStockInfo assignment, DateTime time)
        {
            if (MainResult is { Success: true, Traces.Count: > 0 } main)
                yield return new(assignment.Stock.shcode, assignment.Strategy.MainStrategyPath, time, main.Traces.ToArray());
        }
    }
}
