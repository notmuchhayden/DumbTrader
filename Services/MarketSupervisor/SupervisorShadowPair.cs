using System.Text.Json;
using DumbTrader.Models;

namespace DumbTrader.Services;

internal sealed record ShadowSide(string? Strategy, string? SourceHash, int Direction, DateTimeOffset? Bar,
    decimal? Entry = null, decimal? Net = null, decimal? Stop = null);

internal sealed record SupervisorShadowPair(string Account, string Instrument, long Issued, string Market, string Currency,
    DateTimeOffset SignalAt, DateTimeOffset ValidUntil, decimal Tick, decimal TickValue, decimal Budget,
    decimal RiskFraction, StrategyCosts Costs, ShadowSide Rule, ShadowSide Ai, string State = "signal", DateTimeOffset? Opened = null,
    DateTimeOffset? Closed = null)
{
    // Both alternatives get the same one-unit opportunity. Missed observations are never counted as losses.
    internal SupervisorShadowPair Advance(SupervisorQuote? quote, DateTimeOffset now)
    {
        if (State is not ("signal" or "open")) return this;
        var entering = State == "signal";
        var due = entering ? SignalAt : Opened!.Value.AddMinutes(30);
        if (now > due.AddMinutes(2) || entering && now >= ValidUntil)
            return this with { State = "missing" };
        if (now < due || quote is not { Tradable: true, BookObservedAt: { } at } || at <= SignalAt ||
            at < due || at > now || now - at > TimeSpan.FromSeconds(5) ||
            quote.BestBid <= 0 || quote.BestAsk < quote.BestBid ||
            entering && !SupervisorOrderRules.FutureBookAllowsEntry(quote, now)) return this;

        ShadowSide Fill(ShadowSide leg)
        {
            if (leg.Direction == 0) return leg with { Net = 0 };
            var buy = entering == (leg.Direction > 0);
            var price = buy ? quote.BestAsk : quote.BestBid;
            if (entering)
            {
                var unitCost = Market == "Stock" ? price : quote.EntryMargin;
                var distance = (price - leg.Stop.GetValueOrDefault()) * leg.Direction;
                if (unitCost <= 0 || unitCost > Budget || leg.Stop.HasValue &&
                    (distance <= 0 || decimal.Ceiling(distance / Tick) * TickValue > Budget * RiskFraction))
                    return leg with { Direction = 0, Net = 0 };
                return leg with { Entry = price };
            }
            var entry = leg.Entry!.Value;
            var sell = buy ? entry : price;
            var fees = 2m * (decimal)Costs.Commission + (entry + price) * (decimal)Costs.CommissionRate +
                sell * (decimal)Costs.SellTaxRate + 2m * (decimal)Costs.SlippageTicks * TickValue;
            return leg with { Net = (price - entry) * leg.Direction * TickValue / Tick - fees };
        }

        return this with { Rule = Fill(Rule), Ai = Fill(Ai), State = entering ? "open" : "closed",
            Opened = entering ? at : Opened, Closed = entering ? null : at };
    }
}

internal sealed partial class SupervisorStore
{
    internal SupervisorShadowPair[] OpenShadowPairs(string account)
    {
        using var db = Open();
        using var cmd = Sql(db, "SELECT Body FROM SupervisorShadowPairs WHERE Account=$a AND State IN ('signal','open')", ("$a", account));
        using var rows = cmd.ExecuteReader();
        var pairs = new List<SupervisorShadowPair>();
        while (rows.Read()) pairs.Add(JsonSerializer.Deserialize<SupervisorShadowPair>(rows.GetString(0))!);
        return pairs.ToArray();
    }

    internal void SaveShadow(SupervisorShadowPair p, string? previous = null)
    {
        using var db = Open();
        using var cmd = Sql(db, previous is null
            ? "INSERT OR IGNORE INTO SupervisorShadowPairs VALUES($a,$i,$t,$s,$b)"
            : "UPDATE SupervisorShadowPairs SET State=$s,Body=$b WHERE Account=$a AND Instrument=$i AND Issued=$t AND State=$previous",
            ("$a",p.Account), ("$i",p.Instrument), ("$t",p.Issued), ("$s",p.State), ("$b",JsonSerializer.Serialize(p)));
        if (previous is not null) cmd.Parameters.AddWithValue("$previous", previous);
        cmd.ExecuteNonQuery();
    }

    internal string[] ShadowSummary(string account)
    {
        using var db = Open();
        using var cmd = Sql(db, """
            WITH observations AS (
                SELECT *, json_extract(Body,'$.Currency') AS currency,
                    CASE WHEN State='closed' THEN json_extract(Body,'$.Rule.Net') ELSE 0 END AS baseline,
                    CASE WHEN State='closed' THEN json_extract(Body,'$.Ai.Net') ELSE 0 END AS ai,
                    json_extract(Body,'$.Closed') AS closedAt
                FROM SupervisorShadowPairs WHERE Account=$a
            ), equity AS (
                SELECT *, SUM(baseline) OVER w AS ruleEquity, SUM(ai) OVER w AS aiEquity FROM observations
                WINDOW w AS (PARTITION BY currency ORDER BY closedAt,Instrument,Issued ROWS UNBOUNDED PRECEDING)
            ), peaks AS (
                SELECT *, MAX(ruleEquity) OVER w AS rulePeak, MAX(aiEquity) OVER w AS aiPeak FROM equity
                WINDOW w AS (PARTITION BY currency ORDER BY closedAt,Instrument,Issued ROWS UNBOUNDED PRECEDING)
            )
            SELECT json_extract(Body,'$.Market'), json_extract(Body,'$.Currency'), COUNT(*),
              SUM(State='missing'), SUM(State='closed'),
              SUM(CASE WHEN State='closed' THEN json_extract(Body,'$.Rule.Direction')<>0 ELSE 0 END),
              SUM(CASE WHEN State='closed' THEN json_extract(Body,'$.Rule.Net')>0 ELSE 0 END),
              SUM(CASE WHEN State='closed' THEN json_extract(Body,'$.Rule.Net') ELSE 0 END),
              SUM(CASE WHEN State='closed' THEN json_extract(Body,'$.Ai.Direction')<>0 ELSE 0 END),
              SUM(CASE WHEN State='closed' THEN json_extract(Body,'$.Ai.Net')>0 ELSE 0 END),
              SUM(CASE WHEN State='closed' THEN json_extract(Body,'$.Ai.Net') ELSE 0 END)
              , SUM(State='closed' AND baseline<0 AND json_extract(Body,'$.Ai.Direction')=0),
                SUM(State='closed' AND baseline>0 AND json_extract(Body,'$.Ai.Direction')=0),
                MAX(MAX(0,rulePeak)-ruleEquity), MAX(MAX(0,aiPeak)-aiEquity)
            FROM peaks GROUP BY 1,2 ORDER BY 1,2
            """, ("$a",account));
        using var r = cmd.ExecuteReader();
        var lines = new List<string>();
        while (r.Read())
        {
            string Leg(int col)
            {
                var trades = r.GetInt64(col);
                var wins = r.GetInt64(col + 1);
                var rate = trades == 0 ? "—" : $"{(double)wins/trades:P1}";
                var perSignal = r.GetInt64(4) == 0 ? "—" : $"{r.GetDouble(col + 2)/r.GetInt64(4):N2}";
                return $"{wins}/{trades}승 ({rate}) · 신호당 {perSignal} {r.GetString(1)}";
            }
            lines.Add($"{r.GetString(0)} · 완료 {r.GetInt64(4)}쌍 / 전체 {r.GetInt64(2)}쌍 · 관측 누락 {r.GetInt64(3)}\n규칙 {Leg(5)}    AI {Leg(8)}\nAI 관망으로 피한 손실 {r.GetInt64(11)}건 · 놓친 이익 {r.GetInt64(12)}건 · 확정손익 최대낙폭(규칙/AI) {r.GetDouble(13):N2} / {r.GetDouble(14):N2} {r.GetString(1)}");
        }
        return lines.ToArray();
    }
}

