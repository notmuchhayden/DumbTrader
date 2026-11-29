using System.Collections.Concurrent;

namespace DumbTrader.Services;

internal sealed partial class LiveOrderReviewService(ResearchStore store, TimeProvider clock)
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _accounts = new(StringComparer.Ordinal);

    internal ReviewedOrder Propose(ReviewedAccount account, RunTarget target, LiveBrokerSnapshot broker, Guid validationId,
        string sourceHash, Guid decisionId, DateTimeOffset bar, DateTimeOffset judgmentExpiry, string side, long quantity,
        decimal limit, LiveOrderLimits limits, Guid? paperProof = null)
    {
        var now = clock.GetUtcNow();
        if (!limits.IsValid || side is not ("BUY" or "SELL") || quantity <= 0 || limit <= 0 ||
            account.Market != target.Instrument.Market || bar > now || judgmentExpiry <= now)
            throw MarketReadArguments.Invalid("주문 조건, 위험 한도, 근거 시각을 확인하세요.");
        var expiry = Earliest(now.AddMinutes(2), judgmentExpiry, broker.VenueClosesAtUtc ?? judgmentExpiry);
        var exposure = RequiredFunds(target, broker, limit, quantity);
        var cause = RoslynScriptRunner.ComputeHash(ResearchJson.Write(new
        {
            account.Key, target.InstrumentId, broker.Session, validationId, sourceHash, decisionId, bar, side, quantity, limit,
            broker.Quote, broker.QuoteAtUtc, broker.Position, limits
        }));
        var proposal = new LiveOrderProposal(Guid.NewGuid(), cause, account.Key, account.Alias, broker.Session, target,
            validationId, sourceHash, decisionId, side, quantity, limit, broker.Quote, exposure, limits, broker.TradeDay, now, expiry,
            bar, broker.Position, paperProof);
        Check(proposal, broker, now);
        return store.SaveOrderProposal(proposal);
    }

    internal async Task<ReviewedOrder> ApproveAsync(IReviewedOrderBroker broker, ReviewedAccount account, Guid intentId,
        string hash, string password, Func<LiveOrderProposal, bool> currentEvidence, CancellationToken token)
    {
        var gate = _accounts.GetOrAdd(account.Key, static _ => new(1));
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var current = Require(intentId, account, broker);
            var proposal = current.Proposal;
            if (current.Hash != hash || RoslynScriptRunner.ComputeHash(ResearchJson.Write(proposal)) != hash)
                throw new MarketReadException("APPROVAL_MISMATCH", "화면에서 검토한 주문 본문과 저장된 주문 내용이 다릅니다.");
            if (current.State != "review") return current;
            var now = clock.GetUtcNow();
            if (now >= proposal.ExpiresAtUtc || broker.Session != proposal.Session || !currentEvidence(proposal))
                return Finalize(current, "expired", "세션, 전략 근거 또는 검토 기한 변경 · 다시 검토하세요.");

            var snapshot = await broker.ReadAsync(account, proposal.Target, password, token).ConfigureAwait(false);
            now = clock.GetUtcNow();
            try { Check(proposal, snapshot, now); }
            catch (MarketReadException ex) { return Finalize(current, ex.Code == "APPROVAL_EXPIRED" ? "expired" : "withheld", ex.Message); }
            if (broker.Session != proposal.Session || !currentEvidence(proposal))
                return Finalize(current, "expired", "전송 직전 세션 또는 판단이 변경되었습니다.");
            var submitting = current with { State = "submitting", ApprovedAtUtc = now, ChangedAtUtc = now, Remaining = proposal.Quantity };
            if (!store.ReserveReviewedOrder(current, submitting)) return Require(intentId, account, broker);
            try
            {
                var freshThrough = FreshThrough(snapshot, proposal.ExpiresAtUtc);
                var result = await broker.SendAsync(account, proposal, password,
                    () => clock.GetUtcNow() < freshThrough && broker.Session == proposal.Session && currentEvidence(proposal), token)
                    .ConfigureAwait(false);
                return result switch
                {
                    { Attempted: false } => Finalize(submitting, "withheld", "대기 중 조건이 바뀌어 전송을 중단했습니다."),
                    { Number: > 0 } => Finalize(submitting, "accepted", "접수번호 확인", brokerNumber: result.Number),
                    { Rejected: true } => Finalize(submitting, "rejected", "증권사 거부 확인"),
                    _ => Finalize(submitting, "unknown", "접수번호 미확인 · 주문 내역 대사 필요")
                };
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
            {
                return Finalize(submitting, "unknown", "전송 중 응답이 중단되었습니다. 주문 내역을 대사하세요.");
            }
        }
        finally { gate.Release(); }
    }

    internal ReviewedOrder Reject(ReviewedAccount account, IReviewedOrderBroker broker, Guid intentId)
    {
        var current = Require(intentId, account, broker);
        return current.State == "review" ? Finalize(current, "rejected", "운영자 거절") : current;
    }

    internal async Task<ReviewedOrder> CancelAsync(IReviewedOrderBroker broker, ReviewedAccount account, Guid intentId,
        long confirmedRemainder, string password, CancellationToken token)
    {
        var gate = _accounts.GetOrAdd(account.Key, static _ => new(1));
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var current = Require(intentId, account, broker);
            if (current.State is not ("accepted" or "partially_filled") || current.BrokerNumber is not { } number) return current;
            if (confirmedRemainder <= 0 || confirmedRemainder != current.Remaining)
                throw new MarketReadException("CANCEL_CHANGED", "다시 대사한 뒤 최신 잔량을 검토하세요.");
            var proposal = current.Proposal;
            var snapshot = await broker.ReadHistoryAsync(account, proposal.Target, proposal.TradeDay, password, token).ConfigureAwait(false);
            var now = clock.GetUtcNow();
            if (!snapshot.Complete || snapshot.Session != broker.Session || snapshot.TradeDay != proposal.TradeDay ||
                snapshot.ObservedAtUtc < now.AddSeconds(-15) ||
                snapshot.Orders.Count(row => row.Number == number && row.Symbol == proposal.Target.Instrument.Symbol &&
                    row.Side == proposal.Side && row.Quantity == proposal.Quantity && row.LimitPrice == current.EffectiveLimitPrice &&
                    row.Remaining == confirmedRemainder) != 1)
                throw new MarketReadException("CANCEL_CHANGED", "증권사에서 확인한 원주문과 잔량을 다시 대사하세요.");
            var requesting = current with { State = "cancel_requested", ChangedAtUtc = now, Detail = "잔량 취소 전송 대기" };
            if (!store.ChangeReviewedOrder(current, requesting)) return Require(intentId, account, broker);
            try
            {
                var receipt = await broker.CancelAsync(account, proposal, number, confirmedRemainder, password,
                    () => broker.Session == snapshot.Session && clock.GetUtcNow() < snapshot.ObservedAtUtc.AddSeconds(15),
                    token).ConfigureAwait(false);
                return receipt.Attempted
                    ? Finalize(requesting, requesting.State, "취소 요청 결과 대기 · 접수와 잔량을 대사하세요.")
                    : Finalize(requesting, current.State, "취소 전송 전 계좌 데이터가 변경되었습니다.");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
            {
                return Finalize(requesting, requesting.State, "취소 결과를 확인할 수 없습니다. 원주문 잔량을 대사하세요.");
            }
        }
        finally { gate.Release(); }
    }

    internal async Task<ReviewedOrder> ReconcileAsync(IReviewedOrderBroker broker, ReviewedAccount account, Guid intentId,
        string password, long? confirmedOrderNumber, CancellationToken token)
    {
        var gate = _accounts.GetOrAdd(account.Key, static _ => new(1));
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var current = Require(intentId, account, broker);
            if (current.State is not ("submitting" or "unknown" or "accepted" or "partially_filled" or "cancel_requested" or "amend_requested"))
                return current;
            if (current.State == "submitting")
                current = Finalize(current, "unknown", "전송 시점의 접수 응답을 확인할 수 없습니다.");
            var snapshot = await broker.ReadHistoryAsync(account, current.Proposal.Target, current.Proposal.TradeDay, password, token)
                .ConfigureAwait(false);
            if (!snapshot.Complete || snapshot.Session != broker.Session || snapshot.TradeDay != current.Proposal.TradeDay ||
                snapshot.ObservedAtUtc < clock.GetUtcNow().AddSeconds(-15)) return current;
            if (current.State == "amend_requested")
                return ReconcilePriceChange(broker, account, current, snapshot, confirmedOrderNumber);
            var orderNumber = current.BrokerNumber ?? confirmedOrderNumber;
            if (orderNumber is null) return current;
            var proposal = current.Proposal;
            var match = snapshot.Orders.SingleOrDefault(order => order.Number == orderNumber && order.Symbol == proposal.Target.Instrument.Symbol &&
                order.Side == proposal.Side && order.Quantity == proposal.Quantity && order.LimitPrice == current.EffectiveLimitPrice);
            if (match is null || match.State == "unclassified" || match.Filled < current.Filled || match.Filled < 0 ||
                match.Remaining < 0 || match.Remaining > match.Quantity - match.Filled) return current;
            if (current.BrokerNumber is null && (current.ApprovedAtUtc is not { } approved ||
                match.SubmittedAtUtc < approved.AddSeconds(-1) || match.SubmittedAtUtc > proposal.ExpiresAtUtc))
                throw new MarketReadException("ORDER_LINK_MISMATCH", "이 접수번호는 검토한 주문의 시간 범위와 일치하지 않습니다.");
            var state = match.State == "rejected" && match.Filled == 0 ? "rejected" :
                match.Filled == match.Quantity ? "filled" : match.Remaining == 0 ? "cancelled" :
                current.State == "cancel_requested" ? "cancel_requested" :
                match.Filled > 0 ? "partially_filled" : "accepted";
            var brokerState = state == "cancel_requested" ? match.Filled > 0 ? "partially_filled" : "accepted" : state;
            await broker.RecordReconciliationAsync(proposal.Id, match with { State = brokerState }).ConfigureAwait(false);
            if (current.State == state && current.BrokerNumber == match.Number && current.Filled == match.Filled &&
                current.Remaining == match.Remaining && current.AveragePrice == match.AveragePrice) return current;
            var reconciled = current with { BrokerNumber = match.Number, State = state, Filled = match.Filled,
                Remaining = match.Remaining, AveragePrice = match.AveragePrice, ChangedAtUtc = clock.GetUtcNow(), Detail = "증권사 주문 내역 대사" };
            return store.ChangeReviewedOrder(current, reconciled) ? reconciled : Require(intentId, account, broker);
        }
        finally { gate.Release(); }
    }

    private static void Check(LiveOrderProposal proposal, LiveBrokerSnapshot broker, DateTimeOffset now)
    {
        if (now >= proposal.ExpiresAtUtc || broker.Session != proposal.Session || broker.TradeDay != proposal.TradeDay)
            throw new MarketReadException("APPROVAL_EXPIRED", "검토 세션, 거래일 또는 승인 기한이 바뀌었습니다.");
        if (!broker.Complete || !broker.TradingAllowed || broker.Quote <= 0 || broker.TickSize <= 0 ||
            broker.Position != proposal.PositionAtReview ||
            broker.ObservedAtUtc > now.AddSeconds(1) || broker.QuoteAtUtc > now.AddSeconds(1) ||
            now - broker.ObservedAtUtc >= TimeSpan.FromSeconds(15) || now - broker.QuoteAtUtc >= TimeSpan.FromSeconds(10))
            throw new MarketReadException("RISK_LIMIT", "신선한 시세·계좌·주문 대사와 거래 가능 상태가 필요합니다.");
        var tick = proposal.Target.Instrument.Market == "Stock" ? StockPriceTick(proposal.LimitPrice, broker.Fund) : broker.TickSize;
        if (decimal.Abs(broker.Quote - proposal.QuotePrice) > proposal.QuotePrice * proposal.Limits.MaximumPriceMove ||
            decimal.Abs(proposal.LimitPrice - broker.Quote) > broker.Quote * proposal.Limits.MaximumPriceMove ||
            proposal.LimitPrice < broker.LowerLimit || proposal.LimitPrice > broker.UpperLimit || proposal.LimitPrice % tick != 0)
            throw new MarketReadException("RISK_LIMIT", "검토한 가격 범위 또는 호가 단위를 벗어났습니다.");
        var symbol = proposal.Target.Instrument.Symbol;
        if (broker.Orders.Any(item => item.Symbol == symbol && (item.Remaining > 0 || item.State == "unclassified")))
            throw new MarketReadException("RECONCILIATION_REQUIRED", "증권사 내역에 같은 종목의 미체결 주문이 있습니다.");
        var required = RequiredFunds(proposal.Target, broker, proposal.LimitPrice, proposal.Quantity);
        if (proposal.Quantity > proposal.Limits.Quantity || required > proposal.Limits.OrderNotional || required > proposal.MaximumExposure)
            throw new MarketReadException("RISK_LIMIT", "주문 한도, 가용 자금 또는 매도 가능 수량을 초과했습니다.");
        if (proposal.Target.Instrument.Market == "Stock")
        {
            if ((proposal.Side == "BUY" && broker.Cash < required) || (proposal.Side == "SELL" && broker.Sellable < proposal.Quantity))
                throw new MarketReadException("RISK_LIMIT", "가용 자금 또는 매도 가능 수량을 초과했습니다.");
            return;
        }
        if (broker.Currency != proposal.Target.Instrument.Currency || broker.ContractMultiplier <= 0 ||
            broker.MarginPerUnit <= 0 || broker.MarginAtUtc is not { } marginAt ||
            marginAt > now.AddSeconds(1) || now - marginAt >= TimeSpan.FromSeconds(15))
            throw new MarketReadException("RISK_LIMIT", "해당 계약 통화의 신선한 예탁금과 증거금 정보가 필요합니다.");
        if (IsClosing(broker.Position, proposal.Side))
        {
            if (Math.Abs(broker.Position) < proposal.Quantity)
                throw new MarketReadException("RISK_LIMIT", "해외선물은 기존 포지션의 청산과 반대 진입을 별도로 검토하세요.");
        }
        else if (broker.Position != 0 || broker.Cash < broker.MarginPerUnit * proposal.Quantity)
            throw new MarketReadException("RISK_LIMIT", "해외선물 증거금 잔액 또는 기존 포지션 한도에 걸렸습니다.");
    }

    private static decimal RequiredFunds(RunTarget target, LiveBrokerSnapshot broker, decimal limit, long quantity) =>
        Math.Max(target.Instrument.Market == "Stock" ? limit : limit * broker.ContractMultiplier, broker.ExposurePerUnit) * quantity;

    internal static bool IsClosing(long position, string side) => position > 0 && side == "SELL" || position < 0 && side == "BUY";

    internal static decimal StockPriceTick(decimal price, bool fund) => price switch
    {
        < 2_000 => 1, _ when fund => 5, < 5_000 => 5, < 20_000 => 10, < 50_000 => 50,
        < 200_000 => 100, < 500_000 => 500, _ => 1_000
    };

    private ReviewedOrder Require(Guid id, ReviewedAccount account, IReviewedOrderBroker broker)
    {
        var order = store.ReviewedOrder(id);
        if (order is null || order.Proposal.AccountKey != account.Key || account.Market != broker.Market)
            throw new MarketReadException("NOT_FOUND", "선택 계좌에서 검토할 주문을 찾지 못했습니다.");
        return order;
    }

    private ReviewedOrder Finalize(ReviewedOrder current, string state, string detail, long? brokerNumber = null)
    {
        var next = current with { State = state, ChangedAtUtc = clock.GetUtcNow(), Detail = detail,
            BrokerNumber = brokerNumber ?? current.BrokerNumber,
            Remaining = state is "withheld" or "rejected" or "expired" ? 0 : current.Remaining };
        return store.ChangeReviewedOrder(current, next) ? next : store.ReviewedOrder(current.Proposal.Id)!;
    }

    private static DateTimeOffset Earlier(DateTimeOffset left, DateTimeOffset right) => left < right ? left : right;
    private static DateTimeOffset Earliest(DateTimeOffset first, DateTimeOffset second, DateTimeOffset third) =>
        Earlier(first, Earlier(second, third));

    private static DateTimeOffset FreshThrough(LiveBrokerSnapshot snapshot, DateTimeOffset deadline)
    {
        var time = Earliest(deadline, snapshot.QuoteAtUtc.AddSeconds(10), snapshot.ObservedAtUtc.AddSeconds(15));
        if (snapshot.VenueClosesAtUtc is { } close) time = Earlier(time, close);
        if (snapshot.MarginAtUtc is { } margin) time = Earlier(time, margin.AddSeconds(15));
        return time;
    }
}
