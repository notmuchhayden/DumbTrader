using DumbTrader.Models;

namespace DumbTrader.Services;

internal static class StockEntrySignal
{
    // A new bar is needed once the original recovery is stale or has lost
    // half its original room to the protective price. Never move the stop down.
    internal static string? Reject(string strategy,SupervisorBar signal,DateTimeOffset now,decimal price,
        decimal? stop,SupervisorBar? minute)
    {
        if (strategy is not ("vwap-reclaim" or "minute-breakout")) return null;
        var age=now-signal.ClosedAt;
        if (age<TimeSpan.Zero || age>=TimeSpan.FromSeconds(strategy=="minute-breakout"?60:120))
            return "진입 신호 기한 경과 · 새 완성봉 대기";
        if (price<=0 || signal.Close<=0 || stop is not >0 || stop>=signal.Close)
            return "진입 신호 가격·보호선 미확인";
        var floor=Math.Max(signal.Close*0.99m,(signal.Close+stop.Value)/2m);
        if (price<floor) return "신호 종가 대비 하락 · 진입 보류";
        if (age<TimeSpan.FromMinutes(1)) return null;
        if (minute==null || minute.ClosedAt<=signal.ClosedAt || minute.ClosedAt>now ||
            now-minute.ClosedAt>=TimeSpan.FromMinutes(1) || minute.Volume<=0)
            return "진입 재확인용 최신 1분봉 대기";
        if (minute.Close<floor || minute.Low<=stop || minute.Close<minute.Open && price<minute.Close)
            return "1분봉 지지 이탈 · 새 신호 대기";
        return null;
    }
}

internal sealed record StockDepth(long Epoch, DateTimeOffset? ObservedAt, DateTimeOffset ReceivedAt,
    decimal Bid, decimal Ask, long BidSize, long AskSize)
{
    internal decimal? SpreadPercent => Bid > 0 ? (Ask - Bid) * 100m / Bid : null;

    internal string? Reject(DateTimeOffset now, decimal limit, long quantity)
    {
        if (ObservedAt is not { } at || at > ReceivedAt || ReceivedAt > now || now-at > TimeSpan.FromSeconds(3))
            return "진입 호가 시각 미확인 또는 3초 초과";
        if (Bid <= 0 || Ask <= Bid || BidSize <= 0 || AskSize <= 0) return "진입 양방향 호가·잔량 미확인";
        if (SpreadPercent > 0.5m) return "전송 전 스프레드 0.5% 초과";
        if (Ask > limit) return "최우선 매도호가가 매수 지정가 초과";
        if (quantity > DepthLimit) return "전송 전 매도 잔량 감소";
        return null;
    }

    internal long DepthLimit => AskSize / 4;
}

internal sealed record StockSlice(int Number, long Target, long Before, long Quantity, long VolumeLimit)
{
    internal long Cumulative => Before + Quantity;
    internal decimal? FilledPercent(long filled) => Target>0 && filled>=0 && filled<=Quantity
        ? Math.Round(100m*(Before+filled)/Target,2) : null;

    internal sealed record Review(string Strategy, int Number, decimal FilledPercent, bool CanReassess);

    // Supply only a bounded summary to the analyst. Order numbers, account IDs,
    // quantities and the original target stay in the execution journal.
    internal static Review? ReviewFor(SupervisorSubmission? order, SupervisorPlan? plan, long held,
        bool pending, DateTimeOffset observed, DateTimeOffset now)
    {
        if (order is not { Opening:true, Slice: { Target:>0 } slice, StrategyId:{ } strategy } ||
            order.At>observed || observed>now || MarketTime.KoreaDay(order.At)!=MarketTime.KoreaDay(now) ||
            held<=0 || order.KnownFilled<0 || order.KnownFilled>slice.Quantity ||
            slice.Before+order.KnownFilled!=held) return null;
        var ready = !pending && plan is { Selection.Direction:"buy", NeedsBarRefresh:false } &&
            plan.Selection.StrategyId==strategy && plan.ExpiresAt>now &&
            order.AccountKey==plan.AccountKey && order.InstrumentId==plan.Selection.InstrumentId &&
            CanContinue(order,held,plan.IssuedAt,strategy,now,plan.BuySince);
        return new(strategy,slice.Number,slice.FilledPercent(order.KnownFilled)!.Value,ready);
    }

    internal static bool CanContinue(SupervisorSubmission? previous, long held, DateTimeOffset issued,
        string strategy, DateTimeOffset now, DateTimeOffset? buySince=null) =>
        previous is { State:"reconciled", Opening:true, Slice: { Number: 1 or 2 } slice } &&
        !string.IsNullOrWhiteSpace(previous.BrokerNumber) && previous.LastOrderIssue == null &&
        previous.Order.Side == SupervisorOrderSide.Buy && previous.KnownFilled == previous.Order.Quantity &&
        previous.Order.Quantity == slice.Quantity && slice.Cumulative == held && held > 0 && held < slice.Target &&
        previous.PlanIssuedAt is { } prior && prior >= (buySince ?? issued) && prior <= issued &&
        issued <= now && previous.StrategyId == strategy &&
        MarketTime.KoreaDay(previous.At) == MarketTime.KoreaDay(now);

    internal static StockSlice? Create(long budget, StockDepth depth, SupervisorBar[] bars, int interval,
        DateTimeOffset now, StockSlice? previous)
    {
        // Bound each child by displayed supply and 5% of mean one-minute volume.
        if (depth.DepthLimit <= 0 || interval <= 0 || bars.Length < 3 || bars[^1].ClosedAt > now ||
            now-bars[^1].ClosedAt > TimeSpan.FromMinutes(interval+2)) return null;
        var recent = bars[^3..];
        for (int i=0; i<recent.Length; i++)
            if (recent[i].Volume <= 0 || recent[i].ClosedAt != recent[^1].ClosedAt.AddMinutes((i-2)*interval) ||
                MarketTime.KoreaDay(recent[i].ClosedAt) != MarketTime.KoreaDay(now)) return null;
        var volumeLimit = (long)(recent.Sum(b => (decimal)b.Volume) / (60m * interval));
        var before = previous?.Cumulative ?? 0;
        var capacity = Math.Min(volumeLimit,depth.DepthLimit);
        // Freeze the initial liquidity ceiling across all three slices. A larger
        // later quote cannot increase the plan or bypass the current child cap.
        var target = Math.Min(previous?.Target ?? (long)Math.Min(long.MaxValue,3m*capacity),budget);
        var quantity = Math.Min(target-before,capacity);
        return quantity <= 0 || previous?.Number >= 3 ? null :
            new((previous?.Number ?? 0)+1,target,before,quantity,volumeLimit);
    }
}
