using System.Globalization;
using Microsoft.Data.Sqlite;

namespace DumbTrader.Services;

internal sealed record PairArmMetrics(double Equity, double Return, double Drawdown, double WorstDay, double Exposure,
    int Completed, int Wins, double? Expectancy, double TransactionCosts, double Unrealized,
    int FilledOrigins, int PartialOrders, int FilledOrders, double? Slippage, int Approved, int Denied, int Expired, int Missing);
internal sealed record PairOpportunity(Guid OriginId, DateTimeOffset ConfirmedUtc, string Action, long Size, string Group,
    string A, string B, double? ANet, double? BNet, double? DelaySeconds, double? DelayCost, Guid? DecisionId)
{
    public OperationAudit[] EventsA { get; init; } = [];
    public OperationAudit[] EventsB { get; init; } = [];
}
internal sealed record PairDay(DateOnly Day, double EquityA, double EquityB, double ChangeA, double ChangeB, double? AiCost);
internal sealed record PairComparison(PaperPair Pair, PairArmMetrics A, PairArmMetrics B, PairOpportunity[] Opportunities,
    PairDay[] Days, double AvoidedLoss, double MissedProfit, double DelayCost, int UnpricedDays);

internal sealed partial class ResearchStore
{
    internal void SavePairCost(Guid pairId, DateOnly day, double? amount, DateTimeOffset now)
    {
        if (amount is { } value && (!double.IsFinite(value) || value < 0)) throw new ArgumentException("AI 비용은 0 이상이어야 합니다.");
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        var pair = ReadPair(db, tx, pairId) ?? throw new InvalidOperationException("선택한 실험이 없습니다.");
        var end = pair.EndedUtc is { } ended && ended < now ? ended : now;
        if (pair.ActivatedUtc is null || day < DailyResearchMemory.KoreaDay(pair.A.StartedAtUtc) || day > DailyResearchMemory.KoreaDay(end))
            throw new ArgumentException("실험이 실제 운용된 기간 안에서 날짜를 선택하세요.");
        using var save = amount is null
            ? Command(db, tx, "DELETE FROM PairAiCosts WHERE PairId=$id AND Day=$day", ("$id", Key(pairId)), ("$day", day.ToString("O")))
            : Command(db, tx, "INSERT OR REPLACE INTO PairAiCosts VALUES($id,$day,$amount)",
                ("$id", Key(pairId)), ("$day", day.ToString("O")), ("$amount", amount.Value));
        save.ExecuteNonQuery();
        tx.Commit();
    }

    internal PairComparison PairReport(Guid id, DateTimeOffset now)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: true);
        var pair = ReadPair(db, tx, id) ?? throw new InvalidOperationException("실험을 찾을 수 없습니다.");
        var a = PairEvents(db, tx, pair.A.Id, now);
        var b = PairEvents(db, tx, pair.B.Id, now);
        var end = now;
        if (pair.EndedUtc is { } ended && ended < now) end = ended;
        var startDay = DailyResearchMemory.KoreaDay(pair.A.StartedAtUtc);
        var lastDay = DailyResearchMemory.KoreaDay(end);
        var costs = new Dictionary<DateOnly, double>();
        using (var cmd = Command(db, tx, "SELECT Day,Amount FROM PairAiCosts WHERE PairId=$id", ("$id", Key(id))))
        using (var rows = cmd.ExecuteReader())
            while (rows.Read()) costs.Add(DateOnly.ParseExact(rows.GetString(0), "O", CultureInfo.InvariantCulture), rows.GetDouble(1));
        var capital = pair.A.Policy.Capital;
        var marksA = PairMarks(db, tx, pair.A.Id, now);
        var marksB = PairMarks(db, tx, pair.B.Id, now);
        var closesA = marksA.GroupBy(m => DailyResearchMemory.KoreaDay(m.At)).ToDictionary(g => g.Key, g => g.Last().Equity);
        var closesB = marksB.GroupBy(m => DailyResearchMemory.KoreaDay(m.At)).ToDictionary(g => g.Key, g => g.Last().Equity);
        var days = new List<PairDay>();
        double balanceA = capital, balanceB = capital, aiCosts = 0;
        for (var day = startDay; pair.ActivatedUtc.HasValue && day <= lastDay; day = day.AddDays(1))
        {
            var oldA = balanceA;
            var oldB = balanceB - aiCosts;
            balanceA = closesA.GetValueOrDefault(day, balanceA);
            balanceB = closesB.GetValueOrDefault(day, balanceB);
            double? cost = costs.TryGetValue(day, out var known) ? known : null;
            aiCosts += cost ?? 0;
            days.Add(new(day, balanceA, balanceB - aiCosts, balanceA - oldA, balanceB - aiCosts - oldB, cost));
        }
        var roundsA = PairRounds(a);
        var roundsB = PairRounds(b);
        var eventsA = EventsByOrigin(a);
        var eventsB = EventsByOrigin(b);
        var opportunities = new List<PairOpportunity>();
        foreach (var original in a.Where(e => e.Kind == "opportunity"))
        {
            var key = original.Id;
            var entryA = roundsA.GetValueOrDefault(key);
            var entryB = roundsB.GetValueOrDefault(key);
            var group = (entryA is not null, entryB is not null) switch { (true,true) => "양쪽 체결", (true,false) => "A만 체결",
                (false,true) => "B만 체결", _ => "양쪽 미체결" };
            var aEvents = eventsA.GetValueOrDefault(key) ?? [];
            var bEvents = eventsB.GetValueOrDefault(key) ?? [];
            var verdict = bEvents.LastOrDefault(e => e.Kind == "order" && e.DecisionId is not null &&
                e.Status is "ai_preapproved" or "ai_delayed" or "ai_denied") ??
                bEvents.LastOrDefault(e => e.Status.StartsWith("ai_", StringComparison.Ordinal) && e.DecisionId is not null);
            double? delay = verdict is { Status: "ai_delayed" or "ai_preapproved" } ?
                (verdict.Status == "ai_preapproved" ? 0 : (verdict.DecisionCompletedUtc.GetValueOrDefault(verdict.AtUtc) - original.AtUtc).TotalSeconds) : null;
            var factor = pair.A.Target.Instrument.TickValue / pair.A.Target.Instrument.TickSize;
            double? delayCost = entryA is not null && entryB is not null ?
                (entryB.Vwap - entryA.Vwap) * Math.Min(entryA.Size, entryB.Size) * factor * (original.Action == "BUY" ? 1 : -1) : null;
            opportunities.Add(new(key, original.AtUtc, original.Action!, original.Quantity, group,
                LastOutcome(aEvents), LastOutcome(bEvents), entryA?.CompletedNet, entryB?.CompletedNet,
                delay, delayCost, verdict?.DecisionId) {
                    EventsA = [..aEvents, ..(entryA?.Exits ?? [])], EventsB = [..bEvents, ..(entryB?.Exits ?? [])] });
        }
        // A closed trade is attributable only when B no longer has a chance to enter from this signal.
        var onlyA = opportunities.Where(o => o.Group == "A만 체결" && o.ANet.HasValue &&
            o.EventsB.Any(e => e.Status is "ai_denied" or "ai_expired" or "ai_missing" or "expired" or "unavailable"
                or "risk_cancelled" or "account_limit" or "entry_stopped" or "portfolio_rejected" or "pair_gap")).ToArray();
        var armA = Metrics(pair.A, a, marksA, days, roundsA, false, eventsA);
        var armB = Metrics(pair.B, b, marksB, days, roundsB, true, eventsB);
        return new(pair, armA, armB, opportunities.ToArray(), days.ToArray(),
            -onlyA.Sum(o => Math.Min(o.ANet!.Value, 0)), onlyA.Sum(o => Math.Max(o.ANet!.Value, 0)),
            opportunities.Sum(o => o.DelayCost ?? 0), days.Count(d => d.AiCost is null));
    }

    private static string LastOutcome(OperationAudit[] events) => events.LastOrDefault(e => e.Kind != "opportunity")?.Status switch
    {
        "filled" => "체결", "partial" => "부분 체결", "ai_preapproved" => "사전 허용", "ai_delayed" => "지연 허용",
        "queued" => "주문 대기", "unavailable" => "보유·한도 제약", "ai_waiting" => "판단 대기", "ai_missing" => "응답 결측",
        "ai_wait_expired" or "ai_expired" => "판단 만료", "ai_denied" => "명시적 거절", "expired" => "주문 만료",
        "risk_cancelled" => "위험 한도 취소", "account_limit" => "자금 부족", "entry_stopped" => "실험 종료",
        "portfolio_rejected" => "포트폴리오 한도 거절", "portfolio_reduced" => "포트폴리오 한도 축소", "protective_cancel" => "보호 청산 전 잔량 취소",
        "pair_gap" => "공통 신호 관측 누락",
        null => "관측 대기", var text => text
    };

    private static Dictionary<Guid,OperationAudit[]> EventsByOrigin(OperationAudit[] events)
    {
        var orders = events.Where(e => e.OrderId.HasValue && e.OriginId.HasValue)
            .GroupBy(e => e.OrderId!.Value).ToDictionary(g => g.Key, g => g.First().OriginId!.Value);
        return events.Select(e => (Id: e.OriginId ?? (e.OrderId is { } id && orders.ContainsKey(id) ? orders[id] : (Guid?)null), Event:e))
            .Where(row => row.Id.HasValue).GroupBy(row => row.Id!.Value)
            .ToDictionary(g => g.Key, g => g.Select(row => row.Event).ToArray());
    }

    private sealed class PairRound
    {
        internal double Value, Net;
        internal long Size;
        internal bool Closed;
        internal List<OperationAudit> Exits { get; } = new();
        internal double Vwap => Value / Size;
        internal double? CompletedNet => Closed ? Net : null;
    }

    private static Dictionary<Guid, PairRound> PairRounds(OperationAudit[] events)
    {
        var rounds = new Dictionary<Guid, PairRound>();
        PairRound? open = null;
        foreach (var fill in events.Where(e => e.Kind == "fill"))
        {
            if (fill.OriginId is { } id)
            {
                if (!rounds.TryGetValue(id, out open)) rounds.Add(id, open = new());
                open.Size += fill.Quantity;
                open.Value += fill.Quantity * fill.Price!.Value;
            }
            if (open is null) continue;
            if (fill.OriginId is null) open.Exits.Add(fill);
            open.Net += fill.Realized ?? 0;
            if (fill.PositionAfter == 0) { open.Closed = true; open = null; }
        }
        return rounds;
    }

    private static PairArmMetrics Metrics(StrategyRunDefinition arm, OperationAudit[] events,
        List<(DateTimeOffset At,double Equity)> marks, List<PairDay> days, Dictionary<Guid,PairRound> rounds, bool ai,
        Dictionary<Guid,OperationAudit[]> byOrigin)
    {
        var capital = arm.Policy.Capital;
        var equity = days.Count == 0 ? capital : ai ? days[^1].EquityB : days[^1].EquityA;
        var peak = capital;
        double drawdown = 0, charged = 0;
        var marksByDay = marks.ToLookup(m => DailyResearchMemory.KoreaDay(m.At));
        foreach (var day in days)
        {
            foreach (var m in marksByDay[day.Day]) UpdatePeak(m.Equity - charged);
            if (ai) charged += day.AiCost ?? 0;
            UpdatePeak(ai ? day.EquityB : day.EquityA);
        }
        void UpdatePeak(double amount) { peak = Math.Max(peak, amount); drawdown = Math.Max(drawdown, (peak - amount) / peak); }
        var closed = rounds.Values.Where(r => r.Closed).ToArray();
        var fills = events.Where(e => e.Kind == "fill").ToArray();
        var quantity = fills.LastOrDefault()?.PositionAfter ?? 0;
        var lastPrice = events.LastOrDefault(e => e.Kind == "fill" || e.Candle is not null);
        var price = lastPrice?.Price ?? lastPrice?.Candle?.Close ?? 0;
        var factor = arm.Target.Instrument.TickValue / arm.Target.Instrument.TickSize;
        var exposure = Math.Abs(quantity * price * factor);
        var realized = fills.Sum(f => f.Realized ?? 0);
        var signalsByTime = events.Where(e => e.Candle is not null).ToLookup(e => e.BarAtUtc);
        double slippage = 0;
        long lots = 0;
        foreach (var group in byOrigin.Values)
        {
            var original = group.FirstOrDefault(e => e.Kind == "opportunity");
            var submitted = group.FirstOrDefault(e => e.Kind == "order" && e.Price.HasValue);
            var reference = submitted?.Price ?? (original is null ? null : signalsByTime[original.BarAtUtc].FirstOrDefault()?.Candle?.Close);
            if (reference is null) continue;
            foreach (var f in group.Where(e => e.Kind == "fill"))
            { slippage += (f.Price!.Value - reference.Value) * f.Quantity * factor * (f.Action == "BUY" ? 1 : -1); lots += f.Quantity; }
        }
        var orders = fills.GroupBy(f => f.OrderId).ToArray();
        return new(equity, equity / capital - 1, drawdown, days.Select(d => ai ? d.ChangeB : d.ChangeA).DefaultIfEmpty().Min(), exposure,
            closed.Length, closed.Count(r => r.Net > 0), closed.Length == 0 ? null : closed.Average(r => r.Net),
            fills.Sum(f => f.Cost ?? 0), equity + charged - capital - realized, rounds.Count, orders.Count(g => g.Any(f => f.Status == "partial")),
            orders.Length, lots > 0 ? slippage / lots : null, events.Count(e => e.Status is "ai_preapproved" or "ai_delayed"),
            events.Count(e => e.Status == "ai_denied"), events.Count(e => e.Status == "ai_expired"), events.Count(e => e.Status == "ai_missing"));
    }

    private static OperationAudit[] PairEvents(SqliteConnection db, SqliteTransaction tx, Guid id, DateTimeOffset now)
    {
        using var cmd = Command(db, tx, "SELECT Body FROM StrategyRunEvents WHERE RunId=$id AND At<=$now ORDER BY At,rowid",
            ("$id", Key(id)), ("$now", Ticks(now)));
        using var rows = cmd.ExecuteReader();
        var events = new List<OperationAudit>();
        while (rows.Read()) events.Add(ResearchJson.Read<OperationAudit>(rows.GetString(0)));
        return events.ToArray();
    }

    private static List<(DateTimeOffset At,double Equity)> PairMarks(SqliteConnection db, SqliteTransaction tx, Guid id, DateTimeOffset now)
    {
        using var cmd = Command(db, tx, "SELECT At,Equity FROM PairEquities WHERE RunId=$id AND At<=$now ORDER BY At,rowid",
            ("$id", Key(id)), ("$now", Ticks(now)));
        using var rows = cmd.ExecuteReader();
        var result = new List<(DateTimeOffset,double)>();
        while (rows.Read()) result.Add((new(rows.GetInt64(0), TimeSpan.Zero), rows.GetDouble(1)));
        return result;
    }
}
