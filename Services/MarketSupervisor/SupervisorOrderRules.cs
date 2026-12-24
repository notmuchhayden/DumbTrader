using DumbTrader.Models;

namespace DumbTrader.Services;

internal static class SupervisorOrderRules
{
    internal static decimal StockTick(decimal price, bool fund) => price switch
    {
        < 2_000 => 1, _ when fund => 5, < 5_000 => 5, < 20_000 => 10, < 50_000 => 50,
        < 200_000 => 100, < 500_000 => 500, _ => 1_000
    };

    internal static bool FutureBookAllowsEntry(SupervisorQuote quote, DateTimeOffset now) =>
        quote.Instrument.Market != "OFuture" || quote.BookObservedAt is { } at && at <= now &&
        now - at <= TimeSpan.FromSeconds(5) && quote.BestBid > 0 && quote.BestAsk >= quote.BestBid &&
        quote.TickSize > 0 && quote.BestAsk - quote.BestBid <= 2 * quote.TickSize;

    internal static bool DayExitBookReady(SupervisorQuote quote, SupervisorInstrument item, DateTimeOffset now) =>
        quote.Instrument.Id==item.Id && quote.Tradable && quote.BestBid>0 &&
        !(now<quote.SessionOpen || now>=quote.SessionClose) &&
        quote.BookObservedAt is { } book && book<=now.AddSeconds(2) && now-book<=TimeSpan.FromSeconds(5);

    internal static string? Reject(SupervisorAccountState account, SupervisorQuote quote, SupervisorScriptInput input,
        SupervisorScriptOrder order, DateTimeOffset now)
    {
        var tick = quote.Instrument.Market == "Stock" ? StockTick(order.LimitPrice, quote.IsFund) : quote.TickSize;
        if (!quote.Tradable || now - quote.ObservedAt > TimeSpan.FromMinutes(2) || quote.ObservedAt > now.AddSeconds(2))
            return "거래 시간 또는 최신 시세를 확인할 수 없습니다.";
        if (order.Quantity <= 0 || order.LimitPrice <= 0 || tick <= 0 || order.LimitPrice % tick != 0 ||
            quote.Floor > 0 && order.LimitPrice < quote.Floor || quote.Ceiling > 0 && order.LimitPrice > quote.Ceiling)
            return "주문 수량·가격·호가 단위가 유효하지 않습니다.";
        if (input.PendingBuy > 0 || input.PendingSell > 0)
            return "미체결 주문이 있습니다.";
        if (input.LongQuantity > 0 && input.ShortQuantity > 0)
            return "동일 계약의 매수·매도 보유분이 함께 있어 자동 주문을 보류합니다.";
        if (!IsEntry(input, order))
        {
            var closable = order.Side == SupervisorOrderSide.Buy ? input.ShortQuantity : input.SellableQuantity;
            return order.Quantity <= closable ? null : "현재 보유분을 초과하는 주문입니다.";
        }
        if (order.Side == SupervisorOrderSide.Buy ? !input.CanEnterLong : !input.CanEnterShort)
            return "현재 운용안에서 신규 진입을 허용하지 않습니다.";
        if (!FutureBookAllowsEntry(quote, now))
            return "최근 5초 양방향 호가 대기 또는 스프레드 2틱 초과";
        var required = quote.Instrument.Market == "Stock" ? order.LimitPrice : quote.EntryMargin;
        return required > 0 && account.Funds.GetValueOrDefault(quote.Currency) / order.Quantity >= required
            ? null : "가용 현금 또는 증거금이 부족합니다.";
    }

    internal static bool Reduces(SupervisorPosition position, SupervisorScriptOrder order) =>
        order.Quantity > 0 && (order.Side == SupervisorOrderSide.Buy
            ? position.LongQuantity == 0 && order.Quantity <= position.ShortQuantity
            : position.ShortQuantity == 0 && order.Quantity <= Math.Min(position.LongQuantity, position.SellableQuantity));

    internal static bool IsEntry(SupervisorScriptInput input, SupervisorScriptOrder order) =>
        order.Side == SupervisorOrderSide.Buy ? input.ShortQuantity == 0 : input.LongQuantity == 0;

    // SC1/TC3 can arrive before a broker balance query reflects the fill.
    internal static bool AwaitingScalpBalance(SupervisorSubmission order, SupervisorPosition position)
    {
        if (order.ScalpTradeId == null || order.QuantityBeforeScalpOrder is not { } before ||
            order.KnownFilled <= order.BalanceConfirmedFills) return false;
        var buy = order.Order.Side == SupervisorOrderSide.Buy;
        var quantity = buy == order.Opening ? position.LongQuantity : position.ShortQuantity;
        // Protect any visible position immediately, even on a partial entry.
        return order.Opening ? quantity == 0 : quantity > Math.Max(0, before - order.KnownFilled);
    }

    internal static bool InFlight(SupervisorSubmission? order) => order?.State is "pending" or "accepted" or "unknown";

    internal static string? FutureSymbol(SupervisorSubmission order) =>
        order.InstrumentId.Split('/') is ["OFuture", _, var contract] ? contract.Split('@')[0] : null;

    private static TimeZoneInfo? ExchangeZone(SupervisorSubmission order) =>
        order.InstrumentId.Split('/') is ["OFuture", var exchange, _] ? MarketTime.FutureZone(exchange) : null;

    internal static DateOnly ExecutionStart(SupervisorSubmission order, DateOnly day)
    {
        if (MarketTime.KoreaDay(order.At) != day || ExchangeZone(order) is not { } zone) return day;
        var exchangeDay = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(order.At, zone).Date);
        return day.DayNumber - exchangeDay.DayNumber == 1 ? exchangeDay : day;
    }

    // Raw detail timestamps carry no offset. Never discard another fill unless both
    // possible clocks place its execution strictly before this entry.
    private static bool EarlierFill(FutureExecution fill, SupervisorSubmission order) =>
        fill.FilledLocal is { } local && ExchangeZone(order) is { } zone &&
        MarketTime.TryUtc(local, zone, out var exchange) && MarketTime.TryUtc(local, MarketTime.Seoul, out var korea) &&
        exchange < order.At.AddSeconds(-2) && korea < order.At.AddSeconds(-2);

    private static bool MatchesSendTime(FutureExecution fill, SupervisorSubmission order)
    {
        if (fill.SentLocal is not { } sent || ExchangeZone(order) is not { } zone) return false;
        bool Near(TimeZoneInfo clock) => MarketTime.TryUtc(sent, clock, out var instant) &&
            instant >= order.At.AddSeconds(-2) && instant <= order.At.AddSeconds(30);
        return Near(MarketTime.Seoul) || Near(zone);
    }

    internal static SupervisorSubmission RecoverFutureEntry(SupervisorSubmission local, SupervisorAccountState state,
        FutureExecution[] executions, out string reason, IReadOnlyList<SupervisorBrokerOrder>? history = null)
    {
        reason = "진입 주문 식별 정보 부족";
        if (!local.Opening || !InFlight(local) || local.QuantityBeforeScalpOrder != 0 ||
            local.BrokerNumber?.TrimStart('0') is not { Length: > 0 } number || local.PriorNumbers.Length != 0 ||
            FutureSymbol(local) is not { } symbol || local.Order.Quantity <= 0 ||
            !DateOnly.TryParseExact(local.TradingDay,"yyyyMMdd",System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None,out var day)) return local;
        reason = "미체결 또는 주문 내역 충돌";
        var orders = state.Orders.Concat(history ?? []).Where(o => o.Symbol == symbol).Distinct().ToArray();
        var matching = orders.Where(o => o.Number.TrimStart('0') == number).ToArray();
        if (orders.Any(o => o.Remaining > 0) || matching.Length > 1) return local;
        var confirmed = matching.SingleOrDefault();
        if (confirmed != null && (confirmed.Quantity != local.Order.Quantity || confirmed.Side != local.Order.Side ||
            confirmed.Price != local.Order.LimitPrice || confirmed.Remaining != 0 ||
            confirmed.Cancelled < 0 || confirmed.Rejected < 0 || confirmed.Executed <= 0 ||
            (decimal)confirmed.Executed + confirmed.Cancelled + confirmed.Rejected != confirmed.Quantity)) return local;
        // Net balance and average price alone cannot distinguish a manual close and re-entry.
        reason = "동일 계약의 다른 체결 존재 · 보유분 귀속 확인 필요";
        if (executions.Any(e => e.Symbol == symbol && e.OrderNumber != number && !EarlierFill(e, local)) ||
            orders.Any(o => o.Executed > 0 &&
                o.Number.TrimStart('0') != number && (o.SubmittedAt == null || o.SubmittedAt >= local.At))) return local;
        var rows = executions.Where(e => e.OrderNumber == number && e.Symbol == symbol).Distinct().ToArray();
        reason = "주문번호와 종목이 일치하는 상세 체결 없음";
        if (rows.Length == 0) return local;
        var brokerDay = rows[0].Day;
        reason = "주문일 중복 또는 야간 주문 전송 시각 미확인";
        if (rows.Any(e => e.Day != brokerDay) ||
            brokerDay != day && (brokerDay != ExecutionStart(local, day) || rows.Any(e => !MatchesSendTime(e, local))))
            return local;
        reason = "체결번호 중복 또는 주문 조건 불일치";
        if (rows.Select(e => e.ExecutionNumber).Distinct().Count() != rows.Length ||
            rows.Any(e => e.Side != local.Order.Side || e.OrderQuantity != local.Order.Quantity ||
                e.LimitPrice != local.Order.LimitPrice || e.Quantity <= 0 || e.Price <= 0 ||
                (e.Side == SupervisorOrderSide.Buy ? e.Price > e.LimitPrice : e.Price < e.LimitPrice))) return local;
        reason = "체결 합계 또는 보유 평균가 불일치";
        // A partial fill requires independent confirmation that the entire remainder is terminal.
        var filled = confirmed?.Executed ?? local.Order.Quantity;
        if (confirmed != null && confirmed.ConfirmedDay != brokerDay ||
            rows.Sum(e => (decimal)e.Quantity) != filled || !state.Positions.TryGetValue(symbol, out var position) ||
            rows.Sum(e => e.Price * e.Quantity) / filled != position.AveragePrice) return local;
        reason = $"체결 {filled}계약 · 잔고 롱 {position.LongQuantity} 숏 {position.ShortQuantity}계약 · 귀속 확인 필요";
        if (position.LongQuantity + (decimal)position.ShortQuantity != filled) return local;
        var proof = confirmed ?? new SupervisorBrokerOrder(symbol, number, local.Order.Side, local.Order.Quantity,
            local.Order.LimitPrice, 0, local.At) { ConfirmedDay = brokerDay, Executed = filled };
        var candidate = local with { TradingDay = brokerDay.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture) };
        var result = ReconcileFuture(candidate, state, [proof]);
        reason = "보유 방향·수량 또는 계좌 불일치";
        if (result == candidate) return local;
        reason = $"상세 체결과 잔고 일치 · 주문일 {brokerDay:yyyyMMdd}";
        return result;
    }

    // Only for a prior trading day, after both the order ledger and the fill
    // ledger were read. A cancel request or a missing row is not a cancellation.
    internal static SupervisorSubmission RecoverTerminalStatus(SupervisorSubmission local, SupervisorAccountState state,
        DateOnly day, SupervisorBrokerOrder[] ledger, FutureExecution[] details, out string reason,
        SupervisorBrokerOrder[]? zeroFills=null)
    {
        reason = "원장에 일치하는 주문 없음";
        if (day>=state.TradeDay || !local.Opening || local.KnownFilled!=0 || local.PriorNumbers.Length!=0 ||
            local.TradingDay!=day.ToString("yyyyMMdd",System.Globalization.CultureInfo.InvariantCulture) ||
            local.BrokerNumber?.TrimStart('0') is not { Length:>0 } number || FutureSymbol(local) is not { } symbol) return local;
        var rows = ledger.Where(r=>r.Symbol==symbol && r.Number.TrimStart('0')==number).ToArray();
        var statuses=(zeroFills??[]).Where(r=>r.Symbol==symbol && r.Number.TrimStart('0')==number).ToArray();
        if (statuses.Length>0)
        {
            reason="주문 원장과 미체결 상세 상태 불일치";
            if (statuses.Length!=1 || statuses[0] is not { TerminalStatus:not null,Remaining:0,Executed:0,SubmittedAt:not null } statusRow ||
                Match(local,statuses,symbol)==null || !string.IsNullOrEmpty(statusRow.OriginalNumber)) return local;
            if (rows.Length==0) rows=[statusRow];
            else if (rows.Length==1 && rows[0].ConfirmedDay==statusRow.ConfirmedDay &&
                (rows[0].TerminalStatus==null || rows[0].TerminalStatus==statusRow.TerminalStatus) &&
                (rows[0].SubmittedAt==null || Math.Abs((rows[0].SubmittedAt!.Value-statusRow.SubmittedAt!.Value).TotalSeconds)<1))
                rows=[rows[0] with { TerminalStatus=statusRow.TerminalStatus,SubmittedAt=statusRow.SubmittedAt }];
            else return local;
        }
        if (rows.Length==0) return local;
        reason = "주문 중복·방향·수량·가격·일자 불일치";
        if (rows.Length!=1 || Match(local,rows,symbol) is not { } row ||
            row.ConfirmedDay!=day && row.ConfirmedDay!=ExecutionStart(local,day)) return local;
        reason = $"원장 수량 {row.Quantity} · 체결 {row.Executed} · 잔량 {row.Remaining} · 취소 {row.Cancelled} · 거부 {row.Rejected} · 정정 {row.Modified}";
        if (row.Modified!=0 || row.Executed!=0 || row.Remaining!=0 || row.Cancelled!=0 || row.Rejected!=0 ||
            !string.IsNullOrEmpty(row.OriginalNumber) || row.SubmittedAt==null ||
            details.Any(e=>e.Symbol==symbol && e.OrderNumber.TrimStart('0')==number)) return local;
        var linked = ledger.Where(o=>o.ConfirmedDay==row.ConfirmedDay && o.OriginalNumber==number).ToArray();
        var status = row.TerminalStatus;
        if (linked.Length>0)
        {
            // One separately numbered, confirmed full cancellation of this exact parent.
            if (linked.Length!=1 || linked[0] is not { TerminalStatus:"cancelled", Remaining:0, Executed:0,
                Modified:0, Rejected:0 } child || child.Cancelled!=row.Quantity || child.Quantity!=row.Quantity ||
                child.Symbol!=symbol || child.Side!=row.Side || status=="rejected" ||
                details.Any(e=>e.Symbol==symbol && e.OrderNumber.TrimStart('0')==child.Number.TrimStart('0'))) return local;
            status="cancelled";
        }
        if (status is not ("cancelled" or "expired" or "rejected")) return local;
        var proof = status=="rejected" ? row with { Rejected=row.Quantity } : row with { Cancelled=row.Quantity };
        if (row.ConfirmedDay!=day)
            return RecoverOvernightCancellation(local,state,day,[],[proof]);
        var sent = row.SubmittedAt.Value;
        if (sent<local.At.AddSeconds(-2) || sent>local.At.AddSeconds(30)) return local;
        return ReconcileFuture(local,state,[proof]);
    }

    // Absence from today's history, elapsed time and a flat balance are not terminal evidence.
    // CIDBQ01800 returns a wall clock parsed as KST. An exchange-day lookup is
    // admissible only for a unique terminal order whose exchange clock matches dispatch.
    internal static SupervisorSubmission RecoverOvernightCancellation(SupervisorSubmission local,
        SupervisorAccountState state, DateOnly day, IReadOnlyList<SupervisorBrokerOrder> history, SupervisorBrokerOrder[] previous)
    {
        var prior = ExecutionStart(local,day);
        if (prior>=day || day>=state.TradeDay || !local.Opening || local.KnownFilled!=0 ||
            local.TradingDay!=day.ToString("yyyyMMdd",System.Globalization.CultureInfo.InvariantCulture) ||
            FutureSymbol(local) is not { } symbol || ExchangeZone(local) is not { } zone ||
            local.BrokerNumber?.TrimStart('0') is not { Length:>0 } number) return local;
        bool Same(SupervisorBrokerOrder r) => r.Symbol==symbol && r.Number.TrimStart('0')==number;
        var rows = previous.Where(Same).ToArray();
        if (history.Any(Same) || state.Orders.Any(Same) || rows.Length!=1) return local;
        var row = rows[0];
        if (row.ConfirmedDay!=prior || row.SubmittedAt is not { } parsed ||
            row.Remaining!=0 || row.Executed!=0 || row.Cancelled<0 || row.Rejected<0 ||
            (decimal)row.Cancelled+row.Rejected!=row.Quantity ||
            !MatchesNightClock(parsed)) return local;
        bool MatchesNightClock(DateTimeOffset parsedTime)
        {
            // Trading date can precede the calendar date of the KST clock after midnight.
            var wall = TimeZoneInfo.ConvertTime(parsedTime,MarketTime.Seoul).DateTime;
            bool Near(DateTimeOffset value) => value >= local.At.AddSeconds(-2) && value <= local.At.AddSeconds(30);
            return MarketTime.TryUtc(wall,zone,out var sent) && Near(sent) ||
                MarketTime.TryUtc(day.ToDateTime(TimeOnly.FromDateTime(wall)),MarketTime.Seoul,out var korea) && Near(korea);
        }
        var corrected = local with { TradingDay=prior.ToString("yyyyMMdd",System.Globalization.CultureInfo.InvariantCulture) };
        var result = ReconcileFuture(corrected,state,[row]);
        return result==corrected ? local : result;
    }

    // The detail query covers the entire contract, often across two calendar dates.
    // Only discard trades provably before dispatch. Never pick a convenient subset
    // of the remaining trades to make the position balance.
    // An overnight order can carry the previous trading date after midnight.
    // This only authorizes a bounded history read, never a change of order state.
    internal static bool NeedsFollowingLedger(SupervisorSubmission local, DateOnly day, FutureExecution[] fills)
    {
        if (!local.Opening || local.QuantityBeforeScalpOrder!=0 || local.BrokerNumber==null ||
            FutureSymbol(local) is not { } symbol) return false;
        var trades=fills.Where(e=>e.Symbol==symbol && !EarlierFill(e,local)).OrderBy(e=>e.FilledLocal).ToArray();
        if (trades.Length<3 || trades[0].OrderNumber.TrimStart('0')!=local.BrokerNumber.TrimStart('0') ||
            trades.Any(e=>e.FilledLocal==null || e.Quantity<=0)) return false;
        decimal balance=0;
        DateTime? flat=null;
        foreach (var trade in trades)
        {
            if (flat!=null && trade.Side==local.Order.Side && trade.Day==day && trade.SentLocal>flat &&
                DateOnly.FromDateTime(trade.FilledLocal!.Value)>day) return true;
            balance+=trade.Side==local.Order.Side ? (decimal)trade.Quantity : -trade.Quantity;
            if (balance<0) return false;
            if (balance==0) flat=trade.FilledLocal;
        }
        return false;
    }

    // Verify each edge of a closing chain. Every link has its own nonzero fills,
    // a strictly smaller outstanding quantity and a strictly later send time.
    // The child is also checked as a parent if its remainder was amended again.
    private static bool ProvesReplacement(SupervisorBrokerOrder parent, ILookup<string,SupervisorBrokerOrder> ledger,
        ILookup<string,FutureExecution> details, DateTime? lastOpeningFill)
    {
        var parentId=parent.Number.TrimStart('0');
        var children=ledger.SelectMany(g=>g).Where(r=>r.OriginalNumber?.TrimStart('0')==parentId).ToArray();
        if (children.Length!=1 ||
            parent.Executed<=0 || parent.Cancelled!=0 || parent.Rejected!=0 ||
            parent.Modified<=0 || (decimal)parent.Executed+parent.Modified!=parent.Quantity) return false;
        var child=children[0];
        var childId=child.Number.TrimStart('0');
        if (childId.Length==0 || childId==parentId || ledger[childId].Count()!=1 ||
            child.Side!=parent.Side || child.ConfirmedDay!=parent.ConfirmedDay ||
            child.Quantity!=parent.Modified || child.Executed<=0 || child.Remaining!=0 ||
            child.Modified<0 || (decimal)child.Executed+child.Modified!=child.Quantity ||
            child.Cancelled!=0 || child.Rejected!=0 ||
            child.Modified==0 && ledger.SelectMany(g=>g).Any(r=>r.OriginalNumber?.TrimStart('0')==childId)) return false;
        var original=details[parentId].ToArray();
        var replaced=details[childId].ToArray();
        return original.Sum(e=>(decimal)e.Quantity)==parent.Executed &&
            replaced.Sum(e=>(decimal)e.Quantity)==child.Executed &&
            original.All(e=>e.OriginalNumber.TrimStart('0')==(parent.OriginalNumber?.TrimStart('0') ?? "") &&
                e.SentLocal>lastOpeningFill) &&
            replaced.All(e=>e.OriginalNumber.TrimStart('0')==parentId && e.SentLocal>original.Max(p=>p.FilledLocal));
    }

    // A flat balance by itself never resolves a missing order.
    internal static SupervisorSubmission RecoverClosedEntry(SupervisorSubmission local, SupervisorAccountState state,
        DateOnly day, FutureExecution[] executions, IEnumerable<SupervisorBrokerOrder> history, out string reason,
        DateOnly? through = null)
    {
        reason = "계좌·잔고·주문 식별 확인 대기";
        if (!local.Opening || local.QuantityBeforeScalpOrder!=0 || !InFlight(local) || local.PriorNumbers.Length!=0 ||
            day>=state.TradeDay || local.TradingDay!=day.ToString("yyyyMMdd",System.Globalization.CultureInfo.InvariantCulture) ||
            local.BrokerNumber?.TrimStart('0') is not { Length:>0 } number || FutureSymbol(local) is not { } symbol ||
            state.Incomplete || state.Account.Market!="OFuture" || state.Account.Key!=local.AccountKey ||
            state.ObservedAt<local.At || state.Positions.ContainsKey(symbol) || state.Orders.Any(o=>o.Symbol==symbol && o.Remaining>0)) return local;
        var fills = executions.Where(e=>e.Symbol==symbol).ToArray();
        var end=through ?? day;
        if (end<day || end.DayNumber-day.DayNumber>1 || end>=state.TradeDay) return local;
        var entry = fills.Where(e=>e.OrderNumber.TrimStart('0')==number).ToArray();
        var others = fills.Where(e=>e.OrderNumber.TrimStart('0')!=number).ToArray();
        var exit = others.Where(e=>!EarlierFill(e,local)).ToArray();
        var summary = $"상세 체결 {fills.Length}건 · 진입 일치 {entry.Length}건 · 이전 제외 {fills.Length-entry.Length-exit.Length}건 · 후속 후보 {exit.Length}건";
        var start = ExecutionStart(local,day);
        var qty = local.Order.Quantity;
        reason = $"{summary} · 체결 식별·일자·수량 또는 시각 불명";
        if (fills.Any(e=>e.Quantity<=0 || e.Price<=0 || e.FilledLocal==null || e.Day<start || e.Day>end ||
                string.IsNullOrWhiteSpace(e.ExecutionNumber.TrimStart('0')) || string.IsNullOrWhiteSpace(e.OrderNumber.TrimStart('0'))) ||
            fills.Select(e=>e.ExecutionNumber.TrimStart('0')).Distinct().Count()!=fills.Length) return local;
        reason = $"{summary} · 진입 조건·전송 시각 또는 전량 체결 불일치";
        if (qty<=0 || local.KnownFilled>qty || entry.Length==0 || entry.Sum(e=>(decimal)e.Quantity)!=qty ||
            entry.Any(e=>e.Day>day || e.Day!=entry[0].Day || e.OrderQuantity!=qty || e.LimitPrice!=local.Order.LimitPrice ||
                e.Side!=local.Order.Side || !MatchesSendTime(e,local) || e.FilledLocal<e.SentLocal ||
                (e.Side==SupervisorOrderSide.Buy ? e.Price>e.LimitPrice : e.Price<e.LimitPrice))) return local;
        var ledger = history.Where(o=>o.Symbol==symbol).ToLookup(o=>o.Number.TrimStart('0'));
        var rows = ledger[number].ToArray();
        reason = $"{summary} · 진입 원장과 상세 체결 불일치";
        if (rows.Length!=1 || Match(local,rows,symbol)==null || rows[0].ConfirmedDay!=entry[0].Day ||
            rows[0].Remaining!=0 || rows[0].Executed!=qty || rows[0].Cancelled!=0 || rows[0].Rejected!=0 ||
            rows[0].Modified!=0 || rows[0].OriginalNumber?.TrimStart('0').Length>0 ||
            entry.Any(e=>e.OriginalNumber.Length>0)) return local;
        var lastEntry = entry.Max(e=>e.FilledLocal);
        var laterDetails = exit.OrderBy(e=>e.FilledLocal).ToLookup(e=>e.OrderNumber.TrimStart('0'));
        var groups = laterDetails.ToArray();
        // Number groups locally. Do not log account, broker order or execution identifiers.
        string Describe(IGrouping<string,FutureExecution> group,int index)
        {
            var first = group.First();
            var orders = ledger[group.Key].ToArray();
            var detail = orders.Length==1 ? $"{orders[0].Side} {orders[0].Executed}/{orders[0].Quantity} 잔{orders[0].Remaining} 취{orders[0].Cancelled} 거{orders[0].Rejected} 정{orders[0].Modified}" :
                $"{orders.Length}건";
            var parent=orders.Length==1 ? orders[0].OriginalNumber?.TrimStart('0') : null;
            if (!string.IsNullOrEmpty(parent))
            {
                var source=Array.FindIndex(groups,g=>g.Key==parent);
                detail+=source<0 ? " · 정정 부모 미확인" : $" · 부모 #{source+1}";
                detail+=group.All(e=>e.OriginalNumber.TrimStart('0')==parent) ? " · 상세 일치" : " · 상세 연결 미확인";
            }
            return $"#{index+1} {first.Side} {first.Day:MMdd} 발송 {first.SentLocal:MMdd-HHmmss.fff} 체결 {first.FilledLocal:MMdd-HHmmss.fff}~{group.Last().FilledLocal:HHmmss.fff} {group.Sum(e=>(decimal)e.Quantity)}/{first.OrderQuantity} 원장 {detail}";
        }
        summary += $" · 진입 {local.Order.Side} {lastEntry:MMdd-HHmmss.fff} {qty}계약 · " +
            string.Join(" · ",groups.Take(8).Select(Describe));
        reason = $"{summary} · 후속 체결 없음";
        if (exit.Length==0) return local;
        reason = $"{summary} · 진입 이전·동시 체결 또는 발송/체결 순서 불일치";
        if (exit.Any(e=>e.FilledLocal<=lastEntry || e.FilledLocal<e.SentLocal || e.Day<entry[0].Day)) return local;
        var added = exit.Any(e=>e.Side==local.Order.Side);
        var allDetails = fills.ToLookup(e=>e.OrderNumber.TrimStart('0'));
        var modified = groups.Any(g=>ledger[g.Key].Any(r=>r.Modified!=0));
        var lastOpeningFill = added && modified ? exit.Where(e=>e.Side==local.Order.Side).Max(e=>e.FilledLocal) : lastEntry;
        var verifiedParents = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in groups)
        {
            var first = group.First();
            var executed = group.Sum(e=>(decimal)e.Quantity);
            reason = $"{summary} · 주문 내 방향·일자 충돌 또는 진입 전후 체결 혼재";
            if (allDetails[group.Key].Count()!=group.Count() ||
                group.Any(e=>e.Day!=first.Day || e.Side!=first.Side)) return local;
            var matches = ledger[group.Key].ToArray();
            if (matches.Length==0 && !added && groups.Length==1 && first.Day==entry[0].Day &&
                group.All(e=>e.OriginalNumber.Length==0) &&
                group.All(e=>e.OrderQuantity==executed && e.LimitPrice==first.LimitPrice)) continue;
            reason = $"{summary} · 후속 원장 누락·중복 또는 방향·일자 불일치";
            if (matches.Length!=1 || matches[0] is not { } proof ||
                proof.Side!=first.Side || proof.ConfirmedDay!=first.Day) return local;
            reason = $"{summary} · 후속 미종결 또는 체결 합계 불일치";
            if (proof.Remaining!=0 || proof.Cancelled<0 || proof.Rejected<0 || proof.Modified<0 ||
                proof.Executed!=executed || executed+proof.Cancelled+proof.Rejected+proof.Modified!=proof.Quantity) return local;
            var parent=proof.OriginalNumber?.TrimStart('0') ?? "";
            reason = $"{summary} · 정정 부모·자식 연결, 발송 순서 또는 잔량 증빙 부족";
            // Groups are ordered by first execution. A replacement cannot be
            // admitted until its sole parent and all of that parent's fills match.
            if (parent.Length>0 && !verifiedParents.Contains(parent) ||
                group.Any(e=>e.OriginalNumber.Length>0 && e.OriginalNumber.TrimStart('0')!=parent)) return local;
            if (proof.Modified>0)
            {
                if (proof.Side==local.Order.Side || !ProvesReplacement(proof,ledger,laterDetails,lastOpeningFill)) return local;
                verifiedParents.Add(group.Key);
            }
            // Subsequent executions of one order may omit its order fields. Require
            // at least one full match and never overwrite conflicting nonzero values.
            reason = $"{summary} · 후속 주문 수량·지정가 불일치";
            if (!group.Any(e=>e.OrderQuantity==proof.Quantity && e.LimitPrice==proof.Price) ||
                group.Any(e=>e.OrderQuantity!=0 && e.OrderQuantity!=proof.Quantity ||
                    e.LimitPrice!=0 && e.LimitPrice!=proof.Price)) return local;
        }
        if (added || modified)
        {
            reason = $"{summary} · 원장과 상세 체결 수량 불일치 또는 잔량 미종결";
            if (ledger.Any(g=>g.Any(o=>o.Remaining!=0) || g.Any(o=>o.Executed>0) &&
                    (g.Count()!=1 || g.First().Executed!=allDetails[g.Key].Sum(e=>(decimal)e.Quantity)))) return local;
        }
        if (added)
        {
            // A scale-in or a separate round trip needs the complete ledger.
            reason = $"{summary} · 추가 진입 전후 원장·상세 체결 귀속 불명";
            if (exit.Any(e=>e.SentLocal==null || e.SentLocal<=lastEntry) ||
                fills.Any(e=>!ledger[e.OrderNumber.TrimStart('0')].Any(o=>o.ConfirmedDay==e.Day && o.Side==e.Side))) return local;
            var net=fills.Sum(e=>e.Side==local.Order.Side ? (decimal)e.Quantity : -e.Quantity);
            if (net!=0)
            {
                reason=$"{summary} · {end:yyyyMMdd}까지 전체 순체결 {net}계약(진입 방향 기준) · 후속 종결 확인 필요";
                return local;
            }
        }
        decimal balance=qty;
        DateTime? flatAt=null;
        var independent=false;
        foreach (var at in exit.GroupBy(e=>e.FilledLocal).OrderBy(g=>g.Key))
        {
            reason = $"{summary} · 청산 후 재진입·방향 반전 또는 동시 양방향 체결";
            if (balance<0 || at.Any(e=>e.Side!=at.First().Side)) return local;
            if (balance==0)
            {
                // Only accept a separate trade when every later order was sent
                // after the flat boundary and the subsequent ledger closes too.
                reason=$"{summary} · 독립 재진입 발송 시각·후속 종결 증빙 부족";
                if (!added || independent || flatAt==null || at.First().Side!=local.Order.Side ||
                    exit.Where(e=>e.FilledLocal>=at.Key).Any(e=>e.SentLocal==null || e.SentLocal<=flatAt) ||
                    ledger.Any(g=>g.Any(o=>o.Modified!=0) && !verifiedParents.Contains(g.Key))) return local;
                independent=true;
            }
            balance += at.Sum(e=>e.Side==local.Order.Side ? (decimal)e.Quantity : -e.Quantity);
            if (balance==0) flatAt=at.Key;
        }
        // Do not infer that a scale-in and an amended exit belong to one trade.
        // Only an independently reopened, fully closed position admits both.
        reason = $"{summary} · 정정 청산 전 독립 거래 경계 미확인";
        if (added && modified && !independent) return local;
        reason = $"{summary} · 후속 체결 반영 후 잔량 {balance}계약";
        if (balance!=0) return local;
        reason = $"{summary} · 전량 진입·청산 및 잔고 확인" +
            (modified ? $" · 정정 연결 확인 {verifiedParents.Count}건" : "") +
            (independent ? " · 독립 거래 종결 확인" : "");
        return local with { State="reconciled", ReportedFilled=qty, BalanceConfirmedFills=qty, LastOrderIssue=null };
    }

    internal static SupervisorSubmission ReconcileFuture(SupervisorSubmission local, SupervisorAccountState state,
        IReadOnlyList<SupervisorBrokerOrder> history)
    {
        if (state.Incomplete || state.Account.Market != "OFuture" || local.AccountKey != state.Account.Key ||
            !InFlight(local) || local.TradingDay == null || state.ObservedAt < local.At ||
            local.InstrumentId.Split('/') is not ["OFuture", _, var contract]) return local;
        var symbol = contract.Split('@')[0];
        var row = Match(local, history, symbol);
        if (row == null || row.ConfirmedDay?.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture) != local.TradingDay ||
            row.Quantity <= 0 || row.Remaining < 0 || row.Cancelled < 0 || row.Rejected < 0 || row.Executed > row.Quantity || row.Executed < local.KnownFilled) return local;
        if (row.Remaining > 0)
            return row.ConfirmedDay == state.TradeDay
                ? local with { State = "accepted", BrokerNumber = row.Number, ReportedFilled = row.Executed }
                : local;

        // Never close a submission by time/price inference alone, or across a replacement chain.
        if (string.IsNullOrEmpty(local.BrokerNumber?.TrimStart('0')) || local.PriorNumbers.Length != 0 ||
            (decimal)row.Executed + row.Cancelled + row.Rejected != row.Quantity ||
            state.Orders.Any(o => o.Symbol == symbol && o.Remaining > 0)) return local;
        var position = state.Positions.GetValueOrDefault(symbol);
        var longSide = local.Opening == (local.Order.Side == SupervisorOrderSide.Buy);
        var visible = longSide ? position?.LongQuantity : position?.ShortQuantity;
        var opposite = longSide ? position?.ShortQuantity : position?.LongQuantity;
        var before = local.QuantityBeforeScalpOrder ?? (local.Opening ? 0 : (long?)null);
        if (before == null || opposite > 0 || (visible ?? 0) !=
            (local.Opening ? before + row.Executed : before - row.Executed)) return local;
        return local with
        {
            State = row.Rejected == row.Quantity ? "rejected" : row.Cancelled == row.Quantity ? "cancelled" : "reconciled",
            ReportedFilled = row.Executed, BalanceConfirmedFills = row.Executed,
            LastOrderIssue = row.Rejected > 0 ? "해외선물 주문 거부 수량 확인" : null
        };
    }

    internal static SupervisorBrokerOrder? Match(SupervisorSubmission local, IEnumerable<SupervisorBrokerOrder> orders,
        string symbol)
    {
        var candidates = orders.Where(row => row.Symbol == symbol && row.Side == local.Order.Side &&
            (row.Quantity == local.Order.Quantity ||
                !local.Opening && local.BrokerNumber != null && local.PriorNumbers.Length > 0 &&
                row.Quantity > 0 && row.Quantity < local.Order.Quantity) &&
            row.Price == local.Order.LimitPrice);
        if (local.BrokerNumber is { } number)
            return candidates.FirstOrDefault(row => row.Number.TrimStart('0') == number.TrimStart('0'));
        var matching = candidates.Where(row => row.SubmittedAt is { } at &&
            at >= local.At.AddSeconds(-2) && at <= local.At.AddSeconds(30)).Take(2).ToArray();
        return matching.Length == 1 ? matching[0] : null;
    }
}
