using DumbTrader.Models;

namespace DumbTrader.Services;

internal sealed partial class MarketSupervisor
{
    private readonly Dictionary<(string Account, string Id), (long Plan, DateTimeOffset Retry)> _shadowChecks = new();

    private async Task<SupervisorQuote> ReadSupervisorQuoteAsync(SupervisorInstrument instrument, int interval, CancellationToken token)
    {
        if (_feedCoordinator is not null && _feedCoordinator.TryBuildLiveQuote(instrument, interval, _clock.GetUtcNow(), out var live))
            return live;
        var quote = await _broker.ReadQuoteAsync(instrument, interval, token).ConfigureAwait(false);
        if (IsManual(instrument)) return quote;
        _feedCoordinator?.SeedQuote(quote, interval);
        return _feedCoordinator?.WithLatestBook(quote) ?? quote;
    }

    private void AdvanceShadow(SupervisorShadowPair pair, SupervisorQuote? quote)
    {
        var next = pair.Advance(quote, _clock.GetUtcNow());
        if (next.State != pair.State) _store.SaveShadow(next, pair.State);
    }

    private async Task ObserveShadowAsync(Settings config, SupervisorAccountState account, SupervisorInstrument item,
        SupervisorPlan? plan, SupervisorShadowPair? pending, CancellationToken token)
    {
        var now = _clock.GetUtcNow();
        if (pending is not null)
        {
            var due = pending.Opened?.AddMinutes(30) ?? pending.SignalAt;
            if (now < due) return;
            if (now > due.AddMinutes(2) || now >= pending.ValidUntil && pending.State == "signal")
                AdvanceShadow(pending, null);
            else
            {
                var quote = await ReadSupervisorQuoteAsync(item, 5, token).ConfigureAwait(false);
                if (IsCurrent(config)) AdvanceShadow(pending, quote);
            }
            return;
        }

        if (plan is null || plan.IssuedAt < config.Analysis!.StartedAt || plan.ExpiresAt <= now ||
            account.Positions.TryGetValue(item.Symbol, out var held) && (held.LongQuantity > 0 || held.ShortQuantity > 0) ||
            account.Orders.Any(o => o.Symbol == item.Symbol && o.Remaining > 0)) return;
        var key = (account.Account.Key, item.Id);
        var issued = plan.IssuedAt.UtcTicks;
        if (_shadowChecks.TryGetValue(key, out var check) && check.Plan == issued && check.Retry > now) return;
        _shadowChecks[key] = (issued, now.AddSeconds(45));

        var aiId = plan.Selection.Direction is "buy" or "short" ? plan.Selection.StrategyId : null;
        var quotes = new Dictionary<int, SupervisorQuote>();
        async Task<ShadowSide> EvaluateAsync(string? id, string? direction)
        {
            if (!IsCurrent(config) || IsManual(item) || id is null || !_catalog.Strategies.TryGetValue(id, out var strategy) ||
                !strategy.Directions.Any(d => d is "buy" or "short")) return new(id, null, 0, null);
            if (!quotes.TryGetValue(strategy.IntervalMinutes, out var quote))
                quotes[strategy.IntervalMinutes] = quote = await ReadSupervisorQuoteAsync(item, strategy.IntervalMinutes, token).ConfigureAwait(false);
            if (!IsCurrent(config) || IsManual(item)) return new(id, null, 0, null);
            var bar = quote.Bars.LastOrDefault();
            // A missing input invalidates the observation for both alternatives.
            var at = _clock.GetUtcNow();
            if (bar is null || bar.ClosedAt > at || at - bar.ClosedAt > TimeSpan.FromMinutes(strategy.IntervalMinutes + 2) ||
                !quote.Tradable || at - quote.ObservedAt > TimeSpan.FromMinutes(2))
                throw new InvalidOperationException("모의 비교용 완성봉·시세 대기");
            var assignment = await _catalog.AssignAsync(account.Account.Key, item.Id, strategy, at, token).ConfigureAwait(false);
            var input = new SupervisorScriptInput(quote.Bars, quote.LastPrice, quote.TickSize, 0, 0, 0, 0, 0, 0,
                direction == "buy" || direction is null && strategy.Directions.Contains("buy"),
                direction == "short" || direction is null && strategy.Directions.Contains("short"))
            { Market = item.Market, Symbol = item.Symbol, BestBid = quote.BestBid, BestAsk = quote.BestAsk };
            var order = await _catalog.EvaluateAsync(assignment, input, token).ConfigureAwait(false);
            var side = order is null || item.Market == "OFuture" && order.StopLossPrice is not > 0
                ? 0 : order.Side == SupervisorOrderSide.Buy ? 1 : -1;
            return new(id, assignment.SourceHash, side, bar.ClosedAt, Stop: order?.StopLossPrice);
        }

        var rule = await EvaluateAsync(plan.RuleStrategyId, null).ConfigureAwait(false);
        var ai = aiId is not null && aiId == rule.Strategy && _catalog.Strategies[aiId].Directions.Count(d => d is "buy" or "short") == 1
            ? rule : await EvaluateAsync(aiId, plan.Selection.Direction).ConfigureAwait(false);
        if (rule.Direction == 0 && ai.Direction == 0) return;
        var snapshot = quotes.Values.First();
        var value = item.Market == "Stock" ? snapshot.TickSize : snapshot.TickValue;
        if (snapshot.TickSize <= 0 || value <= 0) return;
        var budget = account.Funds.GetValueOrDefault(snapshot.Currency);
        if (budget <= 0) return;
        var at = _clock.GetUtcNow();
        if (!IsCurrent(config) || at >= plan.ExpiresAt || !_store.Plans(account.Account.Key).Any(p =>
            p.Selection.InstrumentId == item.Id && p.IssuedAt == plan.IssuedAt)) return;
        var instrument = new StrategyInstrument(item.Symbol, snapshot.Currency, (double)snapshot.TickSize, (double)value,
            (double)snapshot.EntryMargin, item.Market);
        var options = _costOptions?.LoadOptions() ?? new StrategyEvolutionOptions();
        var costs = FeeTerm.At(_research?.FeeTerms(instrument) ?? [], instrument, at)?.Fees ??
            (item.Market == "Stock" ? options.StockCosts : options.Costs);
        var pair = new SupervisorShadowPair(account.Account.Key, item.Id, issued, item.Market, snapshot.Currency,
            at, plan.ExpiresAt, snapshot.TickSize, value, budget, RiskSettings.MaxRiskPerTradePercent, costs, rule, ai);
        _store.SaveShadow(pair);
        _shadowChecks[key] = (issued, plan.ExpiresAt);
    }
}

