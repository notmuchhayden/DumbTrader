using System.Collections.Concurrent;
using DumbTrader.Models;

namespace DumbTrader.Services;

internal sealed class SupervisorOrderManager(SupervisorStore store, LoggingService log)
{
    private readonly ConcurrentDictionary<(string AccountKey, DateOnly Day, string Currency), decimal> _dayBaselineEquity = new();
    private readonly ConcurrentDictionary<(string AccountKey, DateOnly Day), bool> _killSwitchTripped = new();

    public bool IsKillSwitchActive(SupervisorAccountState account, SupervisorRiskSettings rawSettings)
    {
        var settings = rawSettings.Normalize();
        var key = (account.Account.Key, account.TradeDay);
        if (_killSwitchTripped.TryGetValue(key, out var already) && already)
            return true;

        var currency = account.Account.Market == "Stock" ? "KRW" : account.Funds.Keys.FirstOrDefault() ?? "USD";
        if (!account.Funds.TryGetValue(currency, out var cash) || cash <= 0)
            return false;

        var currentEquity = account.Account.Market == "Stock"
            ? cash + account.Positions.Values.Sum(p => (p.LongQuantity + p.ShortQuantity) * p.AveragePrice)
            : cash;

        if (currentEquity <= 0)
            return false;

        var baseKey = (account.Account.Key, account.TradeDay, currency);
        var baseline = _dayBaselineEquity.GetOrAdd(baseKey, currentEquity);
        if (currentEquity > baseline)
        {
            // 장중 입금 또는 초기 미반영 잔고 상승 보정
            _dayBaselineEquity[baseKey] = baseline = currentEquity;
        }

        if (baseline > 0 && (baseline - currentEquity) / baseline >= settings.DailyLossLimitPercent)
        {
            if (_killSwitchTripped.TryAdd(key, true))
                log.Log($"[AI 운용 킬스위치] {account.Account.Label} 일일 손실 한도({settings.DailyLossLimitPercent:P1}) 도달 · 신규 진입 자동 차단");
            return true;
        }

        return false;
    }

    public void ResetKillSwitch(string accountKey)
    {
        foreach (var k in _killSwitchTripped.Keys.Where(x => x.AccountKey == accountKey).ToArray())
            _killSwitchTripped.TryRemove(k, out _);
        foreach (var k in _dayBaselineEquity.Keys.Where(x => x.AccountKey == accountKey).ToArray())
            _dayBaselineEquity.TryRemove(k, out _);
    }

    public void RecordEntryProtection(string accountKey, string instrumentId, decimal entryPrice,
        SupervisorScriptOrder order, DateTimeOffset now)
    {
        if (order.StopLossPrice is null && order.TrailingStopPercent is null)
            return;

        store.SaveProtection(new SupervisorPositionProtection(
            accountKey,
            instrumentId,
            order.StopLossPrice,
            order.TrailingStopPercent,
            PeakPrice: entryPrice,
            TroughPrice: entryPrice,
            UpdatedAt: now));
    }

    public SupervisorPositionProtection? UpdateAndGetProtection(string accountKey, string instrumentId,
        SupervisorPosition position, decimal currentPrice, DateTimeOffset now)
    {
        if (position.LongQuantity <= 0 && position.ShortQuantity <= 0)
        {
            store.RemoveProtection(accountKey, instrumentId);
            return null;
        }

        var existing = store.LoadProtection(accountKey, instrumentId);
        if (existing is null)
        {
            // 기존 수동 보유분 또는 재시작 후 보호 기준 미등록 포지션에 기본 방어선 부여
            var defaultStop = position.AveragePrice > 0
                ? position.LongQuantity > 0
                    ? position.AveragePrice * 0.97m
                    : position.AveragePrice * 1.03m
                : (decimal?)null;
            existing = new SupervisorPositionProtection(
                accountKey,
                instrumentId,
                defaultStop,
                TrailingStopPercent: 2.5m,
                PeakPrice: Math.Max(position.AveragePrice, currentPrice),
                TroughPrice: position.AveragePrice > 0 ? Math.Min(position.AveragePrice, currentPrice) : currentPrice,
                UpdatedAt: now);
            store.SaveProtection(existing);
            return existing;
        }

        if (currentPrice <= 0)
            return existing;

        var newPeak = Math.Max(existing.PeakPrice, currentPrice);
        var newTrough = existing.TroughPrice > 0 ? Math.Min(existing.TroughPrice, currentPrice) : currentPrice;
        if (newPeak != existing.PeakPrice || newTrough != existing.TroughPrice)
        {
            existing = existing with { PeakPrice = newPeak, TroughPrice = newTrough, UpdatedAt = now };
            store.SaveProtection(existing);
        }
        return existing;
    }

    public SupervisorScriptOrder? CheckProtectiveStop(
        SupervisorPosition position,
        SupervisorPositionProtection? protection,
        decimal currentPrice,
        decimal tickSize)
    {
        if (protection is null || currentPrice <= 0 || tickSize <= 0)
            return null;

        if (position.LongQuantity > 0 && position.SellableQuantity > 0)
        {
            var hardStop = protection.StopLossPrice is > 0 and var s && currentPrice <= s;
            var trailStop = protection.TrailingStopPercent is > 0 and var pct &&
                            protection.PeakPrice > position.AveragePrice &&
                            currentPrice <= protection.PeakPrice * (1m - pct / 100m);

            if (hardStop || trailStop)
            {
                var sellLimit = decimal.Ceiling(currentPrice / tickSize) * tickSize;
                return new SupervisorScriptOrder(SupervisorOrderSide.Sell, position.SellableQuantity, sellLimit)
                {
                    Tag = hardStop ? "hard-stop-loss" : "trailing-stop"
                };
            }
        }
        else if (position.ShortQuantity > 0)
        {
            var hardStop = protection.StopLossPrice is > 0 and var s && currentPrice >= s;
            var trailStop = protection.TrailingStopPercent is > 0 and var pct &&
                            protection.TroughPrice > 0 &&
                            (position.AveragePrice <= 0 || protection.TroughPrice < position.AveragePrice) &&
                            currentPrice >= protection.TroughPrice * (1m + pct / 100m);

            if (hardStop || trailStop)
            {
                var buyLimit = decimal.Floor(currentPrice / tickSize) * tickSize;
                return new SupervisorScriptOrder(SupervisorOrderSide.Buy, position.ShortQuantity, buyLimit)
                {
                    Tag = hardStop ? "hard-stop-loss" : "trailing-stop"
                };
            }
        }

        return null;
    }

    public async Task<(SupervisorSubmission? UpdatedOrder, string? ActionStatus)> ManageUnfilledOrderAsync(
        ISupervisorBroker broker,
        SupervisorAccountState account,
        SupervisorInstrument instrument,
        SupervisorPosition position,
        SupervisorBrokerOrder[] symbolOrders,
        SupervisorSubmission? storedOrder,
        SupervisorRiskSettings rawSettings,
        DateTimeOffset now,
        Func<bool> stillCurrent,
        CancellationToken token, bool deadline = false)
    {
        if (storedOrder is null || symbolOrders.Length == 0)
            return (storedOrder, null);

        var matched = SupervisorOrderRules.Match(storedOrder, symbolOrders, instrument.Symbol)
            ?? symbolOrders.FirstOrDefault(o => storedOrder.BrokerNumber is not null && o.Number == storedOrder.BrokerNumber);
        if (matched is null || matched.Remaining <= 0)
            return (storedOrder, null);

        var settings = rawSettings.Normalize();
        var ageSeconds = (now - (matched.SubmittedAt ?? storedOrder.At)).TotalSeconds;
        var isEntry = storedOrder.Opening || position.LongQuantity == 0 && position.ShortQuantity == 0;

        if (isEntry)
        {
            if (!deadline && ageSeconds < settings.UnfilledEntryCancelSeconds)
                return (storedOrder, null);

            var cancelled = await broker.CancelAsync(account, instrument, matched, stillCurrent, token).ConfigureAwait(false);
            if (!cancelled)
                return (storedOrder, null);

            var updated = storedOrder with { State = "cancelled", BrokerNumber = matched.Number };
            store.RecordOrder(updated);
            log.Log($"[AI 운용 미체결 정리] {instrument.Name}({instrument.Symbol}) 신규 진입 미체결({ageSeconds:N0}초 경과) 자동 취소 · 주문번호 {matched.Number}");
            return (updated, "미체결 진입 주문 시간초과 자동 취소");
        }

        // 보유 청산·방어 미체결 주문은 호가 정정으로 빠른 체결 유도
        if (ageSeconds >= settings.UnfilledExitReplaceSeconds && storedOrder.ReplaceAttempts < 3)
        {
            var quote = await broker.ReadQuoteAsync(instrument, 5, token).ConfigureAwait(false);
            if (!quote.Tradable || quote.TickSize <= 0)
                return (storedOrder, null);

            var targetRaw = matched.Side == SupervisorOrderSide.Sell
                ? (quote.BestBid > 0 ? quote.BestBid : quote.LastPrice)
                : (quote.BestAsk > 0 ? quote.BestAsk : quote.LastPrice);
            var tick = instrument.Market == "Stock" ? SupervisorOrderRules.StockTick(targetRaw, quote.IsFund) : quote.TickSize;
            if (tick <= 0) return (storedOrder, null);

            var snapped = matched.Side == SupervisorOrderSide.Sell
                ? decimal.Floor(targetRaw / tick) * tick
                : decimal.Ceiling(targetRaw / tick) * tick;
            if (quote.Floor > 0 && snapped < quote.Floor) snapped = quote.Floor;
            if (quote.Ceiling > 0 && snapped > quote.Ceiling) snapped = quote.Ceiling;

            if (snapped > 0 && snapped != matched.Price)
            {
                var mod = await broker.ModifyAsync(account, quote, matched, snapped, stillCurrent, token).ConfigureAwait(false);
                if (mod.Attempted)
                {
                    if (string.IsNullOrWhiteSpace(mod.BrokerNumber))
                    {
                        var unconfirmed = storedOrder with { ReplaceAttempts = storedOrder.ReplaceAttempts + 1, At = now };
                        store.RecordOrder(unconfirmed);
                        return (unconfirmed, "청산 정정 미확인 · 미체결 재조회 대기");
                    }
                    var previous = matched.Number.TrimStart('0');
                    var updated = storedOrder with
                    {
                        BrokerNumber = mod.BrokerNumber,
                        PriorNumbers = previous != mod.BrokerNumber.TrimStart('0') && !storedOrder.PriorNumbers.Contains(previous)
                            ? [..storedOrder.PriorNumbers, previous] : storedOrder.PriorNumbers,
                        Order = storedOrder.Order with { LimitPrice = snapped },
                        ReplaceAttempts = storedOrder.ReplaceAttempts + 1,
                        At = now,
                        State = "accepted"
                    };
                    store.RecordOrder(updated);
                    log.Log($"[AI 운용 청산 정정] {instrument.Name}({instrument.Symbol}) 미체결 청산가 정정 ({matched.Price} → {snapped})");
                    return (updated, $"청산 미체결 호가 정정 ({snapped:G8})");
                }
            }
        }

        return (storedOrder, null);
    }
}
