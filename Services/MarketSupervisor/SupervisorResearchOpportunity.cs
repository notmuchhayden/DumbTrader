using System.Text.Json;
using DumbTrader.Models;

namespace DumbTrader.Services;
internal sealed record ResearchArm(string Direction, string? Strategy, string Reason, string[] Evidence, DateTimeOffset Available, decimal? Entry = null, decimal? Exit = null, decimal? Net = null, string? Outcome = null);
internal sealed record ResearchOpportunity(string Id, string Account, SupervisorInstrument Instrument, DateTimeOffset Started, string Session, string? Model, string? Effort, int Rounds, int Sends, int Hits, StrategyCosts Costs, ResearchArm Basic, ResearchArm Research)
{
    public string InvestmentHorizon { get; init; } = "기존 방식";
    public string TradingStyle { get; init; } = "기존 기록";
    public string BookQuality { get; init; } = "미기록";

    internal static ResearchArm Measure(ResearchArm arm, SupervisorInstrument item, StrategyCosts costs, PerformanceBook[] tape)
    {
        int side = arm.Direction switch
        {
            "buy" => 1,
            "short" when item.Market == "OFuture" => -1,
            _ => 0
        };
        if (side == 0)
            return arm with
            {
                Net = 0,
                Outcome = "관망"
            };
        PerformanceBook? After(DateTimeOffset t) => tape.FirstOrDefault(b => b.Usable && b.ObservedAt > t && b.ObservedAt <= t.AddMinutes(2));
        var a = After(arm.Available);
        var b = a is null ? null : After(a.ObservedAt.AddMinutes(30));
        if (a is null || b is null)
            return arm with
            {
                Outcome = "호가 누락"
            };
        var entry = (decimal)(side > 0 ? a.Asks[0] : a.Bids[0]);
        var exit = (decimal)(side > 0 ? b.Bids[0] : b.Asks[0]);
        var tick = item.Market == "Stock" ? SupervisorOrderRules.StockTick(entry, item.IsEtf) : item.MasterTick;
        var value = item.Market == "Stock" ? tick : item.TickValue;
        if (tick <= 0 || value <= 0)
            return arm with
            {
                Outcome = "규격 누락"
            };
        var fees = (decimal)costs.Commission * 2 + (decimal)costs.CommissionRate * (entry + exit) + (decimal)costs.SellTaxRate * (side > 0 ? exit : entry) + 2 * (decimal)costs.SlippageTicks * value;
        return arm with
        {
            Entry = entry,
            Exit = exit,
            Net = (exit - entry) * side * value / tick - fees,
            Outcome = "완료"
        };
    }
}

internal sealed partial class SupervisorStore
{
    internal void SaveOpportunities(IEnumerable<ResearchOpportunity> items)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        foreach (var i in items)
        {
            using var sql = Sql(db, "INSERT OR IGNORE INTO SupervisorResearchPairs VALUES($id,$a,$due,0,$body)", ("$id", i.Id), ("$a", i.Account), ("$due", Math.Max(i.Basic.Available.UtcTicks, i.Research.Available.UtcTicks) + TimeSpan.FromMinutes(34).Ticks), ("$body", JsonSerializer.Serialize(i)));
            sql.Transaction = tx;
            sql.ExecuteNonQuery();
        }

        tx.Commit();
    }

    internal void SettleResearch(string account, ResearchStore market, DateTimeOffset now)
    {
        using var db = Open();
        using var read = Sql(db, "SELECT Body FROM SupervisorResearchPairs WHERE Account=$a AND Done=0 AND Due<=$now ORDER BY Due LIMIT 32", ("$a", account), ("$now", now.UtcTicks));
        var list = new List<ResearchOpportunity>();
        using (var r = read.ExecuteReader())
            while (r.Read())
                list.Add(JsonSerializer.Deserialize<ResearchOpportunity>(r.GetString(0))!);
        foreach (var i in list)
        {
            var tape = market.ResearchBooks(i.Instrument.Market, i.Instrument.Symbol, i.Started, now < i.Started.AddHours(1) ? now : i.Started.AddHours(1));
            var next = i with
            {
                Basic = ResearchOpportunity.Measure(i.Basic, i.Instrument, i.Costs, tape),
                Research = ResearchOpportunity.Measure(i.Research, i.Instrument, i.Costs, tape)
            };
            using var put = Sql(db, "UPDATE SupervisorResearchPairs SET Done=1,Body=$b WHERE Id=$id AND Done=0", ("$b", JsonSerializer.Serialize(next)), ("$id", i.Id));
            put.ExecuteNonQuery();
        }
    }

    internal string[] OpportunityStatus(string account)
    {
        using var db = Open();
        using var cmd = Sql(db, "SELECT Body FROM SupervisorResearchPairs WHERE Account=$a AND Done=1 ORDER BY Due,Id", ("$a", account));
        using var r = cmd.ExecuteReader();
        var list = new List<ResearchOpportunity>();
        while (r.Read())
            list.Add(JsonSerializer.Deserialize<ResearchOpportunity>(r.GetString(0))!);
        return SummarizeOpportunities(list);
    }

    internal static string[] SummarizeOpportunities(IEnumerable<ResearchOpportunity> list) =>
        list.GroupBy(i => (i.Instrument.Market, i.Instrument.Currency, Month: MarketTime.KoreaDay(i.Started).ToString("yyyy-MM"),
            i.Session, i.TradingStyle, i.InvestmentHorizon, i.BookQuality)).Select(g =>
        {
            var runs = g.DistinctBy(i => i.Id.Split('/')[0]).ToArray();
            var valid = g.Where(i => i.Basic.Net.HasValue && i.Research.Net.HasValue).ToArray();
            string Metrics(IEnumerable<ResearchArm> arms)
            {
                var a = arms.ToArray();
                var n = a.Count(p => p.Entry.HasValue);
                decimal eq = 0, peak = 0, dd = 0;
                foreach (var p in a)
                {
                    eq += p.Net ?? 0;
                    peak = Math.Max(eq, peak);
                    dd = Math.Max(dd, peak - eq);
                }

                if (a.Length == 0) return "비교 가능한 표본 없음";
                return $"거래 {n} · 승률 {(n == 0 ? "—" : ((decimal)a.Count(p => p.Net > 0) / n).ToString("P1"))} · 비용 차감 순손익 {eq:N2} · 신호당 {eq / a.Length:N2} · 확정 최대낙폭 {dd:N2}";
            }

            var delta = valid.Length == 0 ? "—" : valid.Sum(i => i.Research.Net!.Value - i.Basic.Net!.Value).ToString("N2");
            return $"{g.Key.Month} {g.Key.Market} {g.Key.Currency} {g.Key.Session} · {g.Key.TradingStyle} · {g.Key.InvestmentHorizon} · 사전 호가 {g.Key.BookQuality}\n" +
                $"기본 / 추가 조사 유효 {valid.Length}, 누락 {g.Count() - valid.Length} · 순손익 차이(조사 − 기본) {delta}\n" +
                $"기본 {Metrics(valid.Select(i => i.Basic))}\n조사 {Metrics(valid.Select(i => i.Research))}\n" +
                $"판단 변경 {valid.Count(i => i.Basic.Direction != i.Research.Direction)} · 피한 손실 {valid.Count(i => i.Basic.Net < 0 && i.Research.Outcome == "관망")} · 놓친 이익 {valid.Count(i => i.Basic.Net > 0 && i.Research.Outcome == "관망")} · 평균 모델 {runs.Average(i => i.Rounds):F1}라운드 · TR 전송 {runs.Sum(i => i.Sends)} · 캐시 {runs.Sum(i => i.Hits)} · 평균 조사 지연 {g.Average(i => (i.Research.Available - i.Started).TotalSeconds):F1}초";
        }).ToArray();
}
