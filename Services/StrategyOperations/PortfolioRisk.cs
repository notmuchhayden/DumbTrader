using DumbTrader.Models;

namespace DumbTrader.Services;

internal sealed record RiskAccount(string Owner, string Alias)
{
    public string Label => Owner.Length == 0 ? Alias : $"{Alias} · {Owner[..Math.Min(8, Owner.Length)]}";
}
internal sealed record ExposureCap(double Gross, double Net, double Stress);
internal sealed record PortfolioPolicy(string Group, string BaseCurrency, ExposureCap Cap,
    double GapMultiplier, int QuoteAgeMinutes, int FxAgeMinutes);
internal sealed record RiskInstrumentRule(string InstrumentId, string Sector, string Underlying, double StopDistance);
internal sealed record PortfolioFx(string Currency, string BaseCurrency, double Rate, DateTimeOffset ObservedAtUtc);
internal sealed record ScopedCap(string Dimension, string Name, ExposureCap Cap);
internal sealed record RiskExposure(string Dimension, string Name, double Gross, double Net, double Stress,
    double StopLoss, double Margin, double Pending, ExposureCap? Limit)
{
    public bool StopKnown { get; init; } = true;
    [System.Text.Json.Serialization.JsonIgnore] public double? KnownStopLoss => StopKnown ? StopLoss : null;
    [System.Text.Json.Serialization.JsonIgnore] public double? KnownStress => StopKnown ? Stress : null;
}
internal sealed record PortfolioDecision(DateTimeOffset AtUtc, string Group, string BaseCurrency, string InstrumentId,
    Guid OrderId, long Requested, long Allowed, string Status, string Reason, PortfolioPolicy Policy,
    RiskExposure[] Before, PortfolioFx[] Rates, double ReferencePrice, RiskInstrumentRule? Rule,
    ScopedCap[] AppliedLimits, DateTimeOffset QuoteAtUtc, double ReservationPrice,
    DateTimeOffset? BookAtUtc, double? Bid, double? Ask);
internal sealed record PortfolioView(RiskAccount Account, PortfolioPolicy? Policy, double? Equity, double? Profit,
    RiskExposure[] Exposures, RiskInstrumentRule[] Rules, ScopedCap[] Limits, PortfolioFx[] Rates,
    string[] Issues, PortfolioDecision[] Decisions, string[] Instruments, bool ExposureComplete = true);

internal sealed class PortfolioValuation(PortfolioPolicy policy, Dictionary<string, RiskInstrumentRule> rules,
    Dictionary<string, PortfolioFx> rates, IReadOnlyList<ScopedCap> caps, DateTimeOffset now)
{
    private readonly Dictionary<(string Dimension, string Name), RiskExposure> _rows = new();
    private readonly HashSet<string> _issues = new(StringComparer.Ordinal);
    private double _equity, _profit;
    private bool _equityComplete = true;
    internal bool ExposureComplete { get; private set; } = true;
    internal double? Equity => _equityComplete ? _equity : null;
    internal double? Profit => _equityComplete ? _profit : null;
    internal string[] Issues => _issues.Order().ToArray();
    internal RiskExposure[] Exposures => _rows.Values.OrderBy(r => r.Dimension != "전체").ThenBy(r => r.Dimension).ThenBy(r => r.Name).ToArray();

    internal void AddCapital(string currency, double capital)
    {
        if (Rate(currency) is double rate) _equity += capital * rate;
        else _equityComplete = false;
    }

    internal void AddRun(StrategyRun run, PerformanceBook? quote)
    {
        var cp = run.Checkpoint;
        var definition = run.Definition;
        var instrument = definition.Target.Instrument;
        var position = cp.Position ?? new();
        // Older checkpoints didn't persist the source timestamp of a mark. A fresh mark restores eligibility.
        var markAt = position.MarkAtUtc;
        var mark = position.MarkPrice ?? position.AveragePrice;
        if (quote is not null && (markAt is null || quote.ObservedAt > markAt))
        {
            mark = position.Quantity > 0 ? quote.Bids[0] : position.Quantity < 0 ? quote.Asks[0]
                : cp.Order?.Action == "SELL" ? quote.Bids[0] : quote.Asks[0];
            markAt = quote.ObservedAt;
            cp = cp with { Position = position with { MarkPrice = mark, MarkAtUtc = markAt } };
        }
        if (position.Quantity != 0 && !Fresh(markAt, policy.QuoteAgeMinutes))
        {
            _issues.Add($"{instrument.Symbol} 보유 시세 기한 초과");
            _equityComplete = false;
        }
        var nativeProfit = PaperExecution.Funds(definition, cp);
        if (nativeProfit.Realized != 0 || nativeProfit.Unrealized != 0)
        {
            if (Rate(instrument.Currency) is double rate)
            {
                var pnl = rate * (nativeProfit.Realized + nativeProfit.Unrealized);
                _equity += pnl;
                _profit += pnl;
            }
            else _equityComplete = false;
        }
        if (position.Quantity != 0)
            AddLots(definition, position.Quantity, mark, pending: false);
        if (cp.Order is { ExitOnly: false, Remaining: > 0 } order)
        {
            var reservationAt = markAt > order.BarClosedAtUtc ? markAt : order.BarClosedAtUtc;
            if (!Fresh(reservationAt, policy.QuoteAgeMinutes))
                _issues.Add($"{instrument.Symbol} 예약 시세 기한 초과");
            // A worsening mark must not make an outstanding order look smaller than its reservation.
            var reference = order.ReservationPrice ?? order.ReferencePrice;
            if (Math.Abs(mark) > Math.Abs(reference)) reference = mark;
            if (quote is not null)
            {
                var executable = order.Action == "BUY" ? quote.Asks[0] : quote.Bids[0];
                if (Math.Abs(executable) > Math.Abs(reference)) reference = executable;
            }
            AddLots(definition, order.Action == "BUY" ? order.Remaining : -order.Remaining, reference, pending: true);
        }
    }

    internal (long Size, string Reason) Size(StrategyRunDefinition definition, PaperOrder order, double price,
        DateTimeOffset? priceAt)
    {
        if (!Fresh(priceAt, policy.QuoteAgeMinutes)) _issues.Add($"{definition.Target.Instrument.Symbol} 주문 시세 기한 초과");
        var unit = Unit(definition, price, order.Action == "BUY" ? 1 : -1);
        if (_issues.Count != 0 || unit is null) return (0, string.Join(" · ", Issues));
        var allowed = order.Remaining;
        var reason = "한도 내";
        foreach (var (dim, name) in Groups(definition, rules[definition.Target.InstrumentId]))
        {
            var row = Row(dim, name);
            if (row.Limit is not { } limit) continue;
            Check(limit.Gross - row.Gross, unit.Value.Notional, $"{name} 총노출");
            Check(limit.Net - Math.Sign(unit.Value.Net) * row.Net, Math.Abs(unit.Value.Net), $"{name} 순노출");
            Check(limit.Stress - row.Stress, unit.Value.Stress, $"{name} 갭 손실");
        }
        return (allowed, reason);

        void Check(double room, double cost, string label)
        {
            if (cost <= 0) return;
            var lots = Math.Floor((room + 1e-8) / cost);
            if (lots >= allowed) return;
            allowed = lots > 0 ? (long)lots : 0;
            reason = $"{label} 한도";
        }
    }

    private void AddLots(StrategyRunDefinition run, long quantity, double price, bool pending)
    {
        if (Unit(run, price, Math.Sign(quantity)) is not { } unit)
        {
            ExposureComplete = false;
            return;
        }
        var lots = Math.Abs((double)quantity);
        var rule = rules.GetValueOrDefault(run.Target.InstrumentId);
        foreach (var (dimension, name) in Groups(run, rule))
        {
            var row = Row(dimension, name);
            _rows[(dimension, name)] = row with { Gross = row.Gross + lots * unit.Notional, Net = row.Net + lots * unit.Net,
                StopLoss = row.StopLoss + lots * unit.Stop, Stress = row.Stress + lots * unit.Stress,
                Margin = row.Margin + lots * unit.Margin, Pending = row.Pending + (pending ? lots * unit.Notional : 0),
                StopKnown = row.StopKnown && rule is not null };
        }
    }

    private RiskExposure Row(string dim, string name) => _rows.GetValueOrDefault((dim, name))
        ?? new RiskExposure(dim, name, 0, 0, 0, 0, 0, 0, dim == "전체" ? policy.Cap : caps.FirstOrDefault(c => c.Dimension == dim && c.Name == name)?.Cap);

    private (double Notional, double Net, double Stop, double Stress, double Margin)? Unit(
        StrategyRunDefinition run, double price, int direction)
    {
        var i = run.Target.Instrument;
        if (!rules.TryGetValue(run.Target.InstrumentId, out var rule))
            _issues.Add($"{i.Symbol} 손절 거리·위험 그룹 미설정");
        if (Rate(i.Currency) is not double fx) return null;
        var multiple = i.Market == "Stock" ? 1 : i.TickValue / i.TickSize;
        var notional = Math.Abs(price) * multiple * fx;
        var stopMove = (rule?.StopDistance ?? 0) * multiple * fx;
        var costs = run.Policy.CostsAt(i, now);
        var cost = fx * (StrategyLedger.CostPerUnit(i, costs, price, direction) + StrategyLedger.CostPerUnit(i, costs, price, -direction));
        var stress = stopMove * policy.GapMultiplier + cost;
        if (!double.IsFinite(notional) || !double.IsFinite(stress) || multiple <= 0 || (i.Market == "Stock" && price <= 0))
        {
            _issues.Add($"{i.Symbol} 가격·틱 규격 오류");
            return null;
        }
        return (notional, direction * notional, stopMove + cost, stress, i.Market == "Stock" ? 0 : i.Margin * fx);
    }

    private double? Rate(string currency)
    {
        if (string.Equals(currency, policy.BaseCurrency, StringComparison.OrdinalIgnoreCase)) return 1;
        if (rates.TryGetValue(currency, out var rate) && Fresh(rate.ObservedAtUtc, policy.FxAgeMinutes)) return rate.Rate;
        _issues.Add($"{currency}/{policy.BaseCurrency} 환율 누락 또는 기한 초과");
        return null;
    }

    private bool Fresh(DateTimeOffset? at, int minutes) => at is { } observed && observed <= now &&
        now - observed <= TimeSpan.FromMinutes(minutes);

    private static IEnumerable<(string Dimension, string Name)> Groups(StrategyRunDefinition run, RiskInstrumentRule? rule)
    {
        yield return ("전체", "포트폴리오");
        yield return ("종목", run.Target.InstrumentId);
        yield return ("업종", rule?.Sector ?? "미분류");
        yield return ("기초자산", rule?.Underlying ?? "미분류");
        yield return ("통화", run.Target.Instrument.Currency.ToUpperInvariant());
    }
}
