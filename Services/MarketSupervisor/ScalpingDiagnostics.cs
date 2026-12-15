using DumbTrader.Models;

namespace DumbTrader.Services;

// Keep account identifiers and the broker's raw reply out of the monitoring tape.
internal sealed record SignalCheck(Guid Generation, long Transition, DateTimeOffset? Preflight,
    DateTimeOffset? Dispatch, DateTimeOffset Completed, string Outcome);

internal sealed partial class MarketSupervisor
{
    internal string RealtimeReport() => RealtimeDiagnostics + "\n\n" +
        ScalpingDiagnostics.Report(_store.ReadSamples(),_store.ReadSignalChecks(),
            _costOptions?.LoadOptions() ?? new StrategyEvolutionOptions());
}

internal static class ScalpingDiagnostics
{
    private static readonly ScalpingPolicy Policy = ScalpingPolicy.Observation;

    internal static string Percentiles(IEnumerable<TimeSpan> durations)
    {
        var ordered = durations.Select(t=>t.TotalMilliseconds).Where(d=>d>=0).Order().ToArray();
        if (ordered.Length == 0) return "표본 없음";
        double At(double p) => ordered[(int)Math.Ceiling(ordered.Length*p)-1];
        return $"{At(.5):F1} / {At(.95):F1} / {At(.99):F1} ms ({ordered.Length}건)";
    }

    // Fixed horizon liquidity diagnostic. Use only later executable quotes, never the signal's own quote.
    internal static decimal? Markout(RecordedTick[] rows,int index,StrategyCosts costs)
    {
        var signal = rows[index];
        if (signal is not { Outcome: "관찰" or "모의 검사", Decision: { Triggered: true } edge,
                EntryUntil: { } cutoff, Flatten: { } flatten, Tick: > 0, TickValue: > 0 } ||
            edge.Direction == 0 || edge.ValidUntil == null || string.IsNullOrWhiteSpace(signal.Currency)) return null;
        var buy = edge.Direction > 0;
        var until = edge.ValidUntil.Value < cutoff ? edge.ValidUntil.Value : cutoff;
        decimal? entry = null;
        DateTimeOffset due = default;
        for (var i = index + 1; i < rows.Length; i++)
        {
            var r = rows[i];
            var s = r.Sample;
            if (r.Generation != signal.Generation || r.Sequence != rows[i-1].Sequence+1 ||
                r.Session != signal.Session || r.PolicyHash != signal.PolicyHash || r.Tick != signal.Tick ||
                r.Instrument != signal.Instrument || r.Gap || s.Invalid || s.Received >= flatten ||
                s.Received < rows[i-1].Sample.Received || s.Received >= until) return null;
            if (s.Trade || s.Received <= edge.At || s.Received < due) continue;
            if (s.EventAt is not { } at || at > s.Received || s.Received-at > Policy.MaxBookAge ||
                s.BidSize <= 0 || s.AskSize <= 0 || s.Bid <= 0 || s.Ask <= s.Bid ||
                s.Ask % r.Tick != 0 || s.Bid % r.Tick != 0 || s.Ask-s.Bid > Policy.MaxSpreadTicks*r.Tick) return null;
            if (entry == null)
            {
                if (buy ? s.Ask > edge.Ask : s.Bid < edge.Bid) return null;
                entry = buy ? s.Ask : s.Bid;
                due = s.Received.AddSeconds(30);
                until = due + Policy.MaxBookAge;
                continue;
            }
            var exit = buy ? s.Bid : s.Ask;
            var fees = 2m * (decimal)costs.Commission + (entry.Value + exit) * (decimal)costs.CommissionRate +
                (buy ? exit : entry.Value) * (decimal)costs.SellTaxRate + 2m * (decimal)costs.SlippageTicks * signal.TickValue;
            return (exit-entry.Value) * edge.Direction * signal.TickValue / signal.Tick - fees;
        }
        return null;
    }

    internal static string Report(RecordedTick[] tape,SignalCheck[] checks,StrategyEvolutionOptions costs)
    {
        var lines = new List<string> { $"단타 저장 표본 {tape.Length:N0}건 · 지연 p50 / p95 / p99" };
        var results = checks.ToDictionary(c=>(c.Generation,c.Transition));
        foreach (var market in tape.GroupBy(r=>r.Sample.Market))
        {
            var edges = market.Where(r=>r.Decision?.Triggered == true).ToArray();
            var paired = edges.Select(e=>(Edge:e.Decision!,Check:results.GetValueOrDefault((e.Generation,e.Decision!.Transition))))
                .Where(p=>p.Check != null).ToArray();
            var expired = paired.Count(p=>p.Check!.Outcome == "신호 만료");
            var expiry = paired.Length == 0 ? "표본 없음" : $"{(double)expired/paired.Length:P1}";
            var groups = market.GroupBy(r=>r.Generation).Select(g=>g.ToArray()).ToArray();
            var gaps = groups.Sum(g=>g.Zip(g.Skip(1),(a,b)=>Math.Max(0,b.Sequence-a.Sequence-1)).Sum());
            lines.Add($"{market.Key} · 신호 {edges.Length}건 · 누락 {gaps}건 · 초기화 {market.Count(r=>r.Gap)}건 · 모의 검사 만료율 {expiry}");
            lines.Add(string.Join(" · ",edges.GroupBy(e=>e.Strategy).Select(g=>
                $"{RealtimeStrategies.Find(g.Key)?.Label ?? "기존"} {g.Count()}건 (청산 {g.Count(s=>s.Holding != null)}건)")));
            lines.Add("수신 → 신호  " + Percentiles(edges.Select(e=>e.Evaluated-e.Sample.Received)));
            lines.Add("신호 → 모의 전송 호출  " + Percentiles(paired.Where(p=>p.Check!.Dispatch != null)
                .Select(p=>p.Check!.Dispatch!.Value-p.Edge.At)));
            lines.Add(string.Join(" · ",paired.GroupBy(p=>p.Check!.Outcome).Select(g=>$"{g.Key} {g.Count()}건")));
            var samples = new List<(string Currency,decimal? Net)>();
            foreach (var group in groups)
                for (int i=0;i<group.Length;i++)
                    if (group[i].Outcome is "관찰" or "모의 검사")
                        samples.Add((group[i].Currency ?? "미확인",Markout(group,i,market.Key == "Stock" ? costs.StockCosts : costs.Costs)));
            foreach (var currency in samples.GroupBy(p=>p.Currency))
            {
                var usable = currency.Where(p=>p.Net.HasValue).ToArray();
                var net = usable.Length > 0 ? $"{usable.Average(p=>p.Net):F2} {currency.Key}" : "표본 없음";
                lines.Add($"30초 후 1단위 가상 손익 평균 {net} · 비용 반영 · 유효 {usable.Length}/{currency.Count()}건");
            }
        }
        return string.Join("\n",lines);
    }
}
