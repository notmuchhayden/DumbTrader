namespace DumbTrader.Services;

internal sealed partial class LiveOrderReviewService
{
    internal PendingPriceChange PreparePriceChange(ReviewedOrder order, string? session, decimal limit)
    {
        if (order.Proposal.Target.Instrument.Market != "OFuture" || session is null || order.State != "accepted" ||
            order.BrokerNumber is not { } number || order.Filled != 0 || order.Remaining != order.Proposal.Quantity ||
            limit <= 0 || limit == order.EffectiveLimitPrice)
            throw new MarketReadException("AMEND_CHANGED", "미체결 전량이 남은 해외선물 지정가 주문과 다른 지정가를 선택하세요.");
        var now = clock.GetUtcNow();
        var terms = new ReviewedPriceChange(Guid.NewGuid(), order.Proposal.Id, session, number, order.Remaining,
            order.EffectiveLimitPrice, limit, now, now.AddMinutes(2));
        return new(terms, RoslynScriptRunner.ComputeHash(ResearchJson.Write(terms)));
    }

    internal async Task<ReviewedOrder> ApprovePriceChangeAsync(IReviewedOrderBroker broker, ReviewedAccount account,
        PendingPriceChange reviewed, string password, Func<LiveOrderProposal, bool> currentEvidence, CancellationToken token)
    {
        var gate = _accounts.GetOrAdd(account.Key, static _ => new(1));
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var change = reviewed.Terms;
            var current = Require(change.IntentId, account, broker);
            var now = clock.GetUtcNow();
            if (account.Market != "OFuture" || RoslynScriptRunner.ComputeHash(ResearchJson.Write(change)) != reviewed.Hash ||
                reviewed.NewBrokerNumber is not null ||
                change.ReviewedAtUtc > now || change.ExpiresAtUtc <= now || change.ExpiresAtUtc > change.ReviewedAtUtc.AddMinutes(2) ||
                change.Session != broker.Session || current.State != "accepted" || current.Filled != 0 ||
                current.Remaining != change.Quantity || current.BrokerNumber != change.OriginalNumber ||
                current.EffectiveLimitPrice != change.BeforePrice || change.LimitPrice <= 0 ||
                change.LimitPrice == change.BeforePrice || !currentEvidence(current.Proposal))
                throw new MarketReadException("AMEND_CHANGED", "검토한 원주문, 잔량, 가격 또는 세션이 바뀌었습니다.");

            var proposal = current.Proposal;
            var snapshot = await broker.ReadAsync(account, proposal.Target, password, token).ConfigureAwait(false);
            if (snapshot.Orders.Count(order => order.Number == change.OriginalNumber && Matches(proposal, change.BeforePrice, order) &&
                    order.State != "unclassified" && order.Filled == 0 && order.Remaining == change.Quantity) != 1)
                throw new MarketReadException("AMEND_CHANGED", "증권사 내역의 원주문과 미체결 수량을 다시 대사하세요.");
            Check(proposal with { Session = change.Session, LimitPrice = change.LimitPrice, ExpiresAtUtc = change.ExpiresAtUtc },
                snapshot with { Orders = snapshot.Orders.Where(order => order.Number != change.OriginalNumber).ToArray() }, clock.GetUtcNow());
            if (!currentEvidence(proposal)) throw new MarketReadException("AMEND_CHANGED", "전송 직전 전략 또는 판단이 변경되었습니다.");
            var pending = current with { State = "amend_requested", ChangedAtUtc = clock.GetUtcNow(), PriceChange = reviewed,
                Detail = "지정가 정정 전송 대기" };
            if (!store.ChangeReviewedOrder(current, pending)) return Require(change.IntentId, account, broker);
            try
            {
                var freshUntil = FreshThrough(snapshot, change.ExpiresAtUtc);
                var receipt = await broker.AmendLimitAsync(account, proposal, change, password,
                    () => broker.Session == change.Session && clock.GetUtcNow() < freshUntil && currentEvidence(proposal), token)
                    .ConfigureAwait(false);
                if (!receipt.Attempted || receipt.Rejected)
                {
                    var reverted = pending with { State = current.State, PriceChange = null, ChangedAtUtc = clock.GetUtcNow(),
                        Detail = receipt.Rejected ? "증권사 정정 거절" : "정정 전송 전 조건 변경" };
                    return store.ChangeReviewedOrder(pending, reverted) ? reverted : Require(change.IntentId, account, broker);
                }
                var acknowledged = pending with
                {
                    PriceChange = reviewed with { NewBrokerNumber = receipt.Number }, ChangedAtUtc = clock.GetUtcNow(),
                    Detail = "지정가 정정 결과 대기 · 원주문과 정정주문을 대사하세요."
                };
                return store.ChangeReviewedOrder(pending, acknowledged) ? acknowledged : Require(change.IntentId, account, broker);
            }
            catch (Exception error) when (error is not OutOfMemoryException and not StackOverflowException)
            {
                return Finalize(pending, "amend_requested", "정정 결과를 확인할 수 없습니다. 원주문과 정정주문을 대사하세요.");
            }
        }
        finally { gate.Release(); }
    }

    private ReviewedOrder ReconcilePriceChange(IReviewedOrderBroker broker, ReviewedAccount account, ReviewedOrder current,
        BrokerOrderHistory snapshot, long? providedNumber)
    {
        if (current.PriceChange is not { } pending ||
            (pending.NewBrokerNumber ?? providedNumber) is not { } number) return current;
        var change = pending.Terms;
        var proposal = current.Proposal;
        var replacement = snapshot.Orders.SingleOrDefault(order => order.Number == number &&
            Matches(proposal, change.LimitPrice, order) && order.State is not ("unclassified" or "rejected") &&
            order.Filled >= 0 && order.Remaining >= 0 && order.Remaining <= order.Quantity - order.Filled);
        if (replacement is null) return current;
        if (number != change.OriginalNumber && (replacement.OriginalNumber != change.OriginalNumber ||
            !snapshot.Orders.Any(order => order.Number == change.OriginalNumber &&
                Matches(proposal, change.BeforePrice, order) && order.Filled == 0 && order.Remaining == 0))) return current;
        if (pending.NewBrokerNumber is null && (replacement.SubmittedAtUtc < change.ReviewedAtUtc.AddSeconds(-1) ||
            replacement.SubmittedAtUtc > change.ExpiresAtUtc))
            throw new MarketReadException("ORDER_LINK_MISMATCH", "제시한 정정 주문번호의 시간이 승인 범위와 일치하지 않습니다.");
        var state = replacement.Filled == replacement.Quantity ? "filled" :
            replacement.Remaining == 0 ? "cancelled" : replacement.Filled == 0 ? "accepted" : "partially_filled";
        var applied = current with
        {
            State = state, BrokerNumber = number, RevisedLimitPrice = change.LimitPrice, Filled = replacement.Filled,
            Remaining = replacement.Remaining, AveragePrice = replacement.AveragePrice, ChangedAtUtc = clock.GetUtcNow(),
            PriceChange = null, Detail = "증권사 원주문과 정정 지정가 대사 완료"
        };
        return store.ChangeReviewedOrder(current, applied) ? applied : Require(proposal.Id, account, broker);
    }

    private static bool Matches(LiveOrderProposal proposal, decimal price, LiveBrokerOrder order) =>
        order.Symbol == proposal.Target.Instrument.Symbol && order.Side == proposal.Side && order.Quantity == proposal.Quantity &&
        order.LimitPrice == price;
}
