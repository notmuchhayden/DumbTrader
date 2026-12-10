using DumbTrader.Models;

namespace DumbTrader.Services;

internal sealed record SupervisorRiskSettings(
    decimal MaxPositionPercent = 0.20m,
    int MaxConcurrentPositions = 5,
    decimal MaxRiskPerTradePercent = 0.015m,
    decimal DailyLossLimitPercent = 0.03m,
    int UnfilledEntryCancelSeconds = 75,
    int UnfilledExitReplaceSeconds = 20)
{
    public static SupervisorRiskSettings Default { get; } = new();

    public SupervisorRiskSettings Normalize() => new(
        MaxPositionPercent: Math.Clamp(MaxPositionPercent, 0.02m, 1.0m),
        MaxConcurrentPositions: Math.Clamp(MaxConcurrentPositions, 1, 30),
        MaxRiskPerTradePercent: Math.Clamp(MaxRiskPerTradePercent, 0.002m, 0.20m),
        DailyLossLimitPercent: Math.Clamp(DailyLossLimitPercent, 0.005m, 0.30m),
        UnfilledEntryCancelSeconds: Math.Clamp(UnfilledEntryCancelSeconds, 15, 600),
        UnfilledExitReplaceSeconds: Math.Clamp(UnfilledExitReplaceSeconds, 10, 300));
}

internal static class PositionSizer
{
    public static (SupervisorScriptOrder? Order, string? RejectionReason) SizeOrder(
        SupervisorAccountState account,
        SupervisorQuote quote,
        SupervisorScriptInput input,
        SupervisorScriptOrder order,
        SupervisorRiskSettings? rawSettings = null)
    {
        var settings = (rawSettings ?? SupervisorRiskSettings.Default).Normalize();
        if (!SupervisorOrderRules.IsEntry(input, order))
            return (order, null);

        var activePositionCount = account.Positions.Values.Count(p => p.LongQuantity > 0 || p.ShortQuantity > 0);
        var hasCurrentSymbol = account.Positions.TryGetValue(quote.Instrument.Symbol, out var existing)
            && (existing.LongQuantity > 0 || existing.ShortQuantity > 0);

        if (!hasCurrentSymbol && activePositionCount >= settings.MaxConcurrentPositions)
            return (null, $"최대 동시 보유 종목 수({settings.MaxConcurrentPositions}개) 도달로 신규 진입 보류");


        var availableCash = account.Funds.GetValueOrDefault(quote.Currency);
        var unitCost = quote.Instrument.Market == "Stock" ? order.LimitPrice : quote.EntryMargin;
        if (unitCost <= 0 || availableCash < unitCost)
            return (null, "가용 현금 또는 증거금이 부족합니다.");

        // 총 추정 운용 자산 = 가용 현금 + 동일 시장 보유 평가금(평균단가 기준 보수 추정)
        var holdingsEstimate = quote.Instrument.Market == "Stock"
            ? account.Positions.Values.Sum(p => (p.LongQuantity + p.ShortQuantity) * p.AveragePrice)
            : 0m;
        var totalEquity = Math.Max(availableCash, availableCash + holdingsEstimate);

        var weight = Math.Clamp(order.AllocationHint ?? 1.0m, 0.1m, 2.0m);
        var allocationBudget = Math.Min(availableCash, totalEquity * settings.MaxPositionPercent * weight);
        var maxAffordableQty = (long)decimal.Floor(availableCash / unitCost);
        if (maxAffordableQty <= 0)
            return (null, "가용 현금 또는 증거금이 부족합니다.");

        var sizedByBudget = (long)decimal.Floor(allocationBudget / unitCost);

        // 소액 계좌 또는 선물 1계약 증거금이 비중 한도를 소폭 초과하더라도 가용 현금 내 1단위는 허용
        if (sizedByBudget <= 0)
            sizedByBudget = 1;

        var finalQty = Math.Min(maxAffordableQty, sizedByBudget);

        if (!order.AutoSize && order.Quantity > 1)
            finalQty = Math.Min(finalQty, order.Quantity);
        var riskCap = RiskQuantity(quote.Instrument.Market, order, quote.TickSize, quote.TickValue,
            totalEquity * settings.MaxRiskPerTradePercent);
        finalQty = Math.Min(finalQty, riskCap);
        if (finalQty <= 0)
            return (null, "손절가·틱 가치 미확인 또는 1단위 예상 손실이 한도를 초과합니다.");
        return (order with { Quantity = finalQty }, null);
    }

    private static long RiskQuantity(string market, SupervisorScriptOrder order, decimal tick, decimal value, decimal budget)
    {
        if (order.StopLossPrice is not > 0)
            return market == "OFuture" ? 0 : long.MaxValue;
        var distance = (order.LimitPrice - order.StopLossPrice.Value) * (order.Side == SupervisorOrderSide.Buy ? 1 : -1);
        if (distance <= 0 || market == "OFuture" && (tick <= 0 || value <= 0)) return 0;
        var risk = market == "OFuture" ? decimal.Ceiling(distance / tick) * value : distance;
        return (long)Math.Min(long.MaxValue, decimal.Floor(budget / risk));
    }

    public static long SizeSimulationEntry(
        StrategyInstrument instrument,
        double currentEquity,
        double price,
        int maxQuantity,
        SupervisorScriptOrder order,
        SupervisorRiskSettings? rawSettings = null)
    {
        var settings = (rawSettings ?? SupervisorRiskSettings.Default).Normalize();
        if (currentEquity <= 0 || price <= 0 || maxQuantity <= 0)
            return 0;

        var weight = (double)Math.Clamp(order.AllocationHint ?? 1.0m, 0.1m, 2.0m);
        var unitRequirement = instrument.Market == "OFuture" && instrument.Margin > 0
            ? instrument.Margin
            : price;
        if (unitRequirement <= 0 || currentEquity < unitRequirement)
            return 0;

        var budget = currentEquity * (double)settings.MaxPositionPercent * weight;
        var qty = (long)Math.Floor(budget / unitRequirement);
        if (qty <= 0 && currentEquity >= unitRequirement)
            qty = 1;
        var cap = RiskQuantity(instrument.Market, order, (decimal)instrument.TickSize, (decimal)instrument.TickValue,
            (decimal)currentEquity * settings.MaxRiskPerTradePercent);
        return Math.Min(cap, Math.Clamp(qty, 0L, maxQuantity));
    }
}
