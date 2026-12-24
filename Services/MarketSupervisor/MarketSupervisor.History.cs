using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;

namespace DumbTrader.Services;

internal sealed partial class MarketSupervisor
{
    private readonly ConcurrentDictionary<(string Account,DateOnly Day),(string Key,DateTimeOffset Until)> _historyRetry = new();
    private readonly ConcurrentDictionary<string,byte> _historyBusy = new();
    private readonly Channel<(Settings Config,SupervisorAccountState State)> _historyQueue =
        Channel.CreateUnbounded<(Settings,SupervisorAccountState)>(new() { SingleReader=true });

    private void ScheduleHistory(Settings config,SupervisorAccountState state)
    {
        if (state.Incomplete || state.Orders.Any(o=>o.Remaining>0) || !_historyBusy.TryAdd(state.Account.Key,0)) return;
        if (!_historyQueue.Writer.TryWrite((config,state))) _historyBusy.TryRemove(state.Account.Key,out _);
    }

    private async Task ConsumeHistoryAsync(CancellationToken token)
    {
        await foreach (var (config,state) in _historyQueue.Reader.ReadAllAsync(token))
        {
            try { await RecoverHistoryAsync(config,state,false,token).ConfigureAwait(false); }
            catch (OperationCanceledException) when(token.IsCancellationRequested) { return; }
            catch (Exception ex) { XingDiagnostics.Write($"future_history stage=worker error={ex.GetType().Name}"); }
            finally { _historyBusy.TryRemove(state.Account.Key,out _); }
        }
    }

    internal async Task<string> RecheckFutureAsync(SupervisorAccount account,CancellationToken token)
    {
        var config=Volatile.Read(ref _settings);
        if (account.Market!="OFuture" || !IsCurrent(config) || !config.Accounts.Contains(account))
            return "로그인 후 선택한 해외선물 계좌를 적용하세요.";
        if (!_historyBusy.TryAdd(account.Key,0)) return "해외선물 원장 대사 진행 중입니다.";
        using var budget=CancellationTokenSource.CreateLinkedTokenSource(token,_stop.Token);
        budget.CancelAfter(TimeSpan.FromSeconds(90));
        try
        {
            var pending=_store.UnresolvedOrders(account.Key);
            if (pending.Length==0) return "해외선물 미확정 주문이 없습니다.";
            var state=await _accounts.ReadAsync(account,budget.Token,execution:true,unresolved:true).ConfigureAwait(false);
            foreach (var item in pending) _riskLogs.TryRemove((account.Key,item.InstrumentId),out _);
            await RecoverHistoryAsync(config,state,true,budget.Token).ConfigureAwait(false);
            var left=_store.UnresolvedOrders(account.Key);
            return $"해외선물 대사 · 종결 {pending.Count(p=>!left.Any(o=>o.Bar==p.Bar && o.InstrumentId==p.InstrumentId))}건 · 미확정 {left.Length}건" +
                string.Concat(left.Select(o=>$"\n{o.TradingDay} {SupervisorOrderRules.FutureSymbol(o)} · " +
                    (_riskLogs.GetValueOrDefault((account.Key,o.InstrumentId)).Reason ?? "현재 잔고·미체결 또는 주문 식별 확인 대기")));
        }
        finally { _historyBusy.TryRemove(account.Key,out _); }
    }

    // Broker calls are page-paced. Do not hold the account lock across the
    // ledger reads or share their deadline with the live protection loop.
    private async Task RecoverHistoryAsync(Settings config,SupervisorAccountState initial,bool manual,CancellationToken token)
    {
        var account=initial.Account.Key;
        bool Current()=>IsCurrent(config) && config.Accounts.Contains(initial.Account) &&
            _broker.Epoch==initial.Epoch && _broker.ConnectionGeneration==initial.ConnectionGeneration;
        if (!Current() || initial.Incomplete || initial.Orders.Any(o=>o.Remaining>0))
        {
            XingDiagnostics.Write("future_history stage=skip reason=session_or_working_order");
            return;
        }
        var pending=_store.UnresolvedOrders(account)
            .Where(o=>initial.ObservedAt-o.At>=TimeSpan.FromSeconds(45) && o.BrokerNumber!=null)
            .GroupBy(o=>o.TradingDay);
        foreach (var group in pending)
        {
            if (!DateOnly.TryParseExact(group.Key,"yyyyMMdd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var day) ||
                day>initial.TradeDay) { XingDiagnostics.Write("future_history stage=skip reason=invalid_day"); continue; }
            var key=(account,day);
            SupervisorPosition? Position(SupervisorSubmission o,SupervisorAccountState state)=>
                SupervisorOrderRules.FutureSymbol(o) is { } sym ? state.Positions.GetValueOrDefault(sym) : null;
            bool Held(SupervisorSubmission o,SupervisorAccountState state)=>o.Opening && Position(o,state)!=null;
            var fingerprint=$"{initial.Epoch}/{initial.ConnectionGeneration}/"+string.Join(",",group.Select(o=>
                $"{o.Bar}/{o.State}/{o.KnownFilled}/{o.BrokerNumber}/{Position(o,initial)}"));
            if (!manual && _historyRetry.TryGetValue(key,out var last) && last.Key==fingerprint && last.Until>_clock.GetUtcNow()) continue;
            var stage="orders";
            using var budget=CancellationTokenSource.CreateLinkedTokenSource(token);
            budget.CancelAfter(TimeSpan.FromSeconds(80)); // Shared limit, including optional next-day evidence.
            var ct=budget.Token;
            var start=group.Min(o=>SupervisorOrderRules.ExecutionStart(o,day));
            try
            {
                if (!Current()) return;
                XingDiagnostics.Write($"future_history stage=start day={day:yyyyMMdd} orders={group.Count()} manual={manual}");
                var history=day<initial.TradeDay ? await _broker.ReadPastOrdersAsync(initial,day,ct).ConfigureAwait(false) : initial.Orders;
                stage="previous";
                SupervisorBrokerOrder[] previous=[];
                if (day<initial.TradeDay && start<day && group.Any(o=>!Held(o,initial) && o.Opening &&
                    (o.KnownFilled==0 || o.QuantityBeforeScalpOrder==0) && SupervisorOrderRules.ExecutionStart(o,day)<day))
                    previous=await _broker.ReadPastOrdersAsync(initial,start,ct).ConfigureAwait(false);
                if (!Current()) throw new OperationCanceledException();
                var ledger=history.Concat(previous).ToArray();
                SupervisorSubmission Direct(SupervisorSubmission o,SupervisorAccountState state)
                {
                    if (day==state.TradeDay) return o;
                    var result=SupervisorOrderRules.ReconcileFuture(o,state,history);
                    return result==o && previous.Length>0
                        ? SupervisorOrderRules.RecoverOvernightCancellation(o,state,day,history,previous) : result;
                }
                stage="details";
                FutureLedger? details=null;
                if (group.Any(o=>Held(o,initial) || day<initial.TradeDay && o.Opening &&
                    o.QuantityBeforeScalpOrder==0 && Direct(o,initial)==o))
                    details=await _broker.ReadFutureLedgerAsync(initial,start,day,ct).ConfigureAwait(false);
                var following = details==null || initial.TradeDay.DayNumber-day.DayNumber<=1 ? [] :
                    group.Where(o=>!Held(o,initial) && Direct(o,initial)==o &&
                        SupervisorOrderRules.NeedsFollowingLedger(o,day,details.Fills)).ToArray();
                SupervisorBrokerOrder[] extendedOrders=[];
                FutureExecution[] extendedFills=[];
                if (following.Length>0 && details!=null)
                {
                    if (!Current()) throw new OperationCanceledException();
                    stage="next_day";
                    var next=day.AddDays(1);
                    var nextOrders=await _broker.ReadPastOrdersAsync(initial,next,ct).ConfigureAwait(false);
                    if (!Current()) throw new OperationCanceledException();
                    var nextDetails=await _broker.ReadFutureLedgerAsync(initial,next,next,ct).ConfigureAwait(false);
                    extendedOrders=[..ledger,..nextOrders];
                    extendedFills=[..details.Fills,..nextDetails.Fills];
                    XingDiagnostics.Write($"future_history stage=next_day day={next:yyyyMMdd} orders={nextOrders.Length} fills={nextDetails.Fills.Length}");
                }
                XingDiagnostics.Write($"future_history stage=loaded day={day:yyyyMMdd} orders={history.Count} prior={previous.Length} fills={details?.Fills.Length??0} zero={details?.ZeroFills.Length??0}");
                if (!Current()) throw new OperationCanceledException();
                stage="balance";
                var fresh=await _accounts.ReadAsync(initial.Account,ct,execution:true,unresolved:true).ConfigureAwait(false);
                var gate=AccountLock(account);
                await gate.WaitAsync(ct).ConfigureAwait(false);
                bool changed=false;
                try
                {
                    stage="validate";
                    if (!Current() || !_accounts.IsCurrent(fresh) || fresh.Incomplete || fresh.TradeDay!=initial.TradeDay ||
                        fresh.Orders.Any(o=>o.Remaining>0) || _clock.GetUtcNow()-fresh.ObservedAt>TimeSpan.FromSeconds(10))
                        throw new OperationCanceledException();
                    var stillPending=_store.UnresolvedOrders(account);
                    foreach (var o in group)
                    {
                        var live=stillPending.FirstOrDefault(v=>v.Bar==o.Bar && v.InstrumentId==o.InstrumentId);
                        if (live==null || JsonSerializer.Serialize(live)!=JsonSerializer.Serialize(o) ||
                            Position(o,initial)!=Position(o,fresh) || !_accounts.IsCurrent(fresh)) throw new OperationCanceledException();
                        var result=o;
                        var reason="당일 주문 또는 종결 증빙 확인 대기";
                        if (Held(o,fresh) && details!=null)
                            result=SupervisorOrderRules.RecoverFutureEntry(o,fresh,details.Fills,out reason,day==fresh.TradeDay?fresh.Orders:history);
                        else if (day<fresh.TradeDay)
                        {
                            result=Direct(o,fresh);
                            if (result==o && details!=null && o.Opening && o.QuantityBeforeScalpOrder==0)
                            {
                                result=SupervisorOrderRules.RecoverTerminalStatus(o,fresh,day,ledger,details.Fills,out var terminal,details.ZeroFills);
                                if (result==o)
                                {
                                    result=following.Contains(o)
                                        ? SupervisorOrderRules.RecoverClosedEntry(o,fresh,day,extendedFills,extendedOrders,out reason,day.AddDays(1))
                                        : SupervisorOrderRules.RecoverClosedEntry(o,fresh,day,details.Fills,ledger,out reason);
                                    reason=$"{terminal} · {reason}";
                                }
                            }
                        }
                        var matches=ledger.Where(v=>v.Number.TrimStart('0')==o.BrokerNumber!.TrimStart('0')).ToArray();
                        int same=matches.Count(v=>v.Symbol==SupervisorOrderRules.FutureSymbol(o));
                        var row=matches.FirstOrDefault(v=>v.Symbol==SupervisorOrderRules.FutureSymbol(o));
                        var mismatch=matches.Length==0?"number":row==null?"symbol":same>1?"duplicate":
                            row.Side!=o.Order.Side?"side":
                            row.Quantity!=o.Order.Quantity?"quantity":row.Price!=o.Order.LimitPrice?"price":"none";
                        if (result!=o)
                        {
                            ct.ThrowIfCancellationRequested();
                            if (!Current() || !_accounts.IsCurrent(fresh)) throw new OperationCanceledException();
                            _store.RecordOrder(result);
                            changed=true;
                        }
                        RiskLog(account,o.InstrumentId,$"과거 주문 {day:yyyyMMdd} · 원장 일치 {same}건 · 비교 {mismatch} · "+
                            (result==o?reason:$"종결 {result.State} · 체결 {result.KnownFilled}" +
                                (result.State=="reconciled" && !Held(o,fresh) && o.Opening ? $" · {reason}" : "")));
                    }
                    _historyRetry[key]=(fingerprint,_clock.GetUtcNow().AddSeconds(day<fresh.TradeDay && !group.Any(o=>Held(o,fresh)) ? 180 : 30));
                }
                finally
                {
                    if (changed) { _accounts.Invalidate(account); WakeExecution(); }
                    gate.Release();
                }
            }
            catch (Exception ex)
            {
                var error=budget.IsCancellationRequested ? token.IsCancellationRequested?"cancelled":"timeout" :
                    ex is OperationCanceledException?"stale":ex.Message switch
                    {
                        "해외선물 체결 식별 정보 불일치"=>"execution_identity",
                        "해외선물 체결 조회 계좌 또는 기간 불일치"=>"account_or_date",
                        "CIDBQ01800 연속 조회가 완료되지 않았습니다." or
                        "CIDBQ02400 연속 조회가 완료되지 않았습니다."=>"incomplete_pages",
                        _=>ex.GetType().Name
                    };
                XingDiagnostics.Write($"future_history stage={stage} error={error} day={day:yyyyMMdd}");
                token.ThrowIfCancellationRequested();
                _historyRetry[key]=(fingerprint,_clock.GetUtcNow().AddSeconds(30));
                foreach (var o in group) RiskLog(account,o.InstrumentId,$"과거 주문 {day:yyyyMMdd} · 대사 보류 {stage} · {error}");
            }
        }
    }
}
