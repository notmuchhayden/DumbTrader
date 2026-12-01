using DumbTrader.Models;
using Microsoft.Data.Sqlite;

namespace DumbTrader.Services;

internal sealed record ExecutionChoice(string Kind, Guid Id, DateTimeOffset Created, string Symbol, string Origin)
{
    public string Display => $"{Created.ToLocalTime():yy.MM.dd HH:mm}   {Symbol}   ·   {Origin}";
}

internal sealed partial class ResearchStore
{
    internal static void CreateExecutionLedgerSchema(SqliteConnection db, SqliteTransaction tx)
    {
        using var cmd = Command(db, tx, """
            CREATE TABLE IF NOT EXISTS ExecutionReports(
                Id TEXT PRIMARY KEY, Created INTEGER NOT NULL, Symbol TEXT NOT NULL, Origin TEXT NOT NULL, Body TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS IX_ExecutionReports_Created ON ExecutionReports(Created DESC);
            """);
        cmd.ExecuteNonQuery();
    }

    internal void SaveExecutionReport(ExecutionReport report)
    {
        using var db = Open();
        using var cmd = Command(db, null, "INSERT INTO ExecutionReports VALUES($id,$at,$symbol,$origin,$body)",
            ("$id", Key(report.Id)), ("$at", Ticks(report.Created)), ("$symbol", report.Instrument.Symbol),
            ("$origin", report.Origin), ("$body", ResearchJson.Write(report)));
        cmd.ExecuteNonQuery();
    }

    internal ExecutionChoice[] ExecutionChoices()
    {
        using var db = Open();
        using var cmd = Command(db, null, """
            SELECT 'manual', Id, Created, Symbol, Origin FROM ExecutionReports
            UNION ALL SELECT 'research', v.Id, v.Created, d.InstrumentId, '연구 검증' FROM StrategyValidations v
                JOIN StrategyDrafts d ON d.Id=v.DraftId
            UNION ALL SELECT 'paper', Id, Created, InstrumentId, '관측 모의 · ' || Account FROM StrategyRuns WHERE Mode='paper'
            ORDER BY 3 DESC
            """);
        using var reader = cmd.ExecuteReader();
        var result = new List<ExecutionChoice>();
        while (reader.Read())
            result.Add(new(reader.GetString(0), Guid.Parse(reader.GetString(1)), new(reader.GetInt64(2), TimeSpan.Zero),
                reader.GetString(3), reader.GetString(4)));
        return result.ToArray();
    }

    internal ExecutionReport[] ExecutionReports(ExecutionChoice item)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: true);
        if (item.Kind == "manual")
        {
            using var cmd = Command(db, tx, "SELECT Body FROM ExecutionReports WHERE Id=$id", ("$id", Key(item.Id)));
            return cmd.ExecuteScalar() is string json ? [ResearchJson.Read<ExecutionReport>(json)] : [];
        }
        if (item.Kind == "research")
        {
            using var cmd = Command(db, tx, """
                SELECT v.Body,d.Body,b.Body FROM StrategyValidations v JOIN StrategyDrafts d ON d.Id=v.DraftId
                    JOIN StrategyDatasets b ON b.Id=v.DatasetId WHERE v.Id=$id
                """, ("$id", Key(item.Id)));
            using var row = cmd.ExecuteReader();
            if (!row.Read()) return [];
            var validation = ResearchJson.Read<ResearchValidation>(row.GetString(0));
            var draft = ResearchJson.Read<ResearchStrategyDraft>(row.GetString(1));
            var data = ResearchJson.Read<ResearchDataset>(row.GetString(2));
            return validation.Windows.Select(window =>
            {
                var bars = data.Bars.Where(b => b.OpensAtUtc >= window.FromUtc && b.ClosesAtUtc <= window.ThroughUtc)
                    .Select(BarExecution.From).ToArray();
                var orders = window.Candidate.Events.Select(e =>
                {
                    if (e.Order is not null) return e.Order;
                    var bar = bars.FirstOrDefault(b => b.CloseAt == e.SignalUtc);
                    return new ExecutionOrder(Guid.Empty, bar?.OpenAt ?? e.SignalUtc, e.SignalUtc, e.SignalUtc, e.Action,
                        bar?.Close, e.Requested) { Eligible = e.FillUtc, FillAt = e.FillUtc, Expected = e.FillPrice,
                        Filled = Math.Abs(e.After - e.Before), Approved = Math.Abs(e.After - e.Before), State = e.State,
                        Before = e.Before, After = e.After };
                }).ToArray();
                return new ExecutionReport(validation.Id, validation.CreatedAtUtc, window.Name, draft.FileName,
                    validation.SourceHash, validation.DatasetHash, validation.PolicyVersion, draft.Instrument, data.Policy.Costs,
                    data.Policy.MaxQuantity, data.Policy.Capital, data.Policy.Capital + window.Candidate.Metrics.NetProfit,
                    "UTC · 거래 세션", bars, orders) { FeeTerms = data.Policy.FeeTerms };
            }).ToArray();
        }
        using var get = Command(db, tx, $"SELECT {RunColumns} FROM StrategyRuns WHERE Id=$id", ("$id", Key(item.Id)));
        StrategyRun run;
        using (var row = get.ExecuteReader())
        {
            if (!row.Read()) return [];
            run = ReadRun(row);
        }
        using var events = Command(db, tx, "SELECT Body FROM StrategyRunEvents WHERE RunId=$id ORDER BY At,rowid",
            ("$id", Key(item.Id)));
        var audits = new List<OperationAudit>();
        using (var rows = events.ExecuteReader())
            while (rows.Read()) audits.Add(ResearchJson.Read<OperationAudit>(rows.GetString(0)));
        return [ObservedExecution(run, audits)];
    }

    private ExecutionReport ObservedExecution(StrategyRun run, List<OperationAudit> events)
    {
        var def = run.Definition;
        var instrument = def.Target.Instrument;
        var signals = events.Where(e => e.Kind == "signal" && e.Action is "BUY" or "SELL").ToArray();
        var bars = events.Where(e => e.Kind == "signal" && e.Candle != null).Select(e => BarExecution.From(e.Candle!)).ToArray();
        var orders = events.Where(e => e.Kind == "order").ToLookup(e => (e.BarAtUtc, e.Action));
        var byId = events.Where(e => e.OrderId.HasValue).ToLookup(e => e.OrderId);
        var output = new List<ExecutionOrder>();
        var included = new HashSet<Guid>();
        foreach (var signal in signals)
        {
            var available = signal.AvailableAtUtc ?? signal.Candle?.ClosesAtUtc ?? signal.AtUtc;
            var row = new ExecutionOrder(signal.Id, signal.BarAtUtc ?? signal.AtUtc, available, signal.AtUtc,
                signal.Action!, signal.Candle?.Close, signal.Quantity);
            var related = orders[(signal.BarAtUtc, signal.Action)]
                .Concat(orders[(signal.Candle?.ClosesAtUtc, signal.Action)])
                .Where(e => e.AtUtc >= signal.AtUtc && (e.OrderId is null || !included.Contains(e.OrderId.Value)))
                .DistinctBy(e => e.Id).ToArray();
            var order = related.FirstOrDefault(x => x.StateIsSubmission());
            if (order is null)
            {
                var reason = related.LastOrDefault();
                if (reason?.OrderId is { } blockedId) included.Add(blockedId);
                output.Add(row with { State = reason?.Status ?? "no_order" });
                continue;
            }
            if (order.OrderId is { } id) included.Add(id);
            AddFills(row, order);
        }
        // Protective orders and older runs can have fills without a stored signal candle.
        foreach (var group in byId.Where(g => g.Key.HasValue && !included.Contains(g.Key.Value)))
        {
            var first = group.FirstOrDefault(e => e.StateIsSubmission()) ?? group.First();
            if (first.Action is not ("BUY" or "SELL")) continue;
            AddFills(new(first.Id, first.BarAtUtc ?? first.AtUtc, first.AtUtc, first.AtUtc, first.Action,
                null, first.Quantity), first);
        }
        var position = run.Checkpoint.Position ?? new();
        var net = PaperExecution.Equity(instrument, def.Policy, position, position.MarkPrice ?? position.AveragePrice);
        return new(def.Id, def.StartedAtUtc, "관측 모의", def.Account, def.SourceHash,
            BarExecution.Hash(events), PaperExecution.PolicyVersion, instrument, def.Policy.Costs,
            def.Policy.MaxQuantity, def.Policy.Capital, net, "UTC · 수신 틱", bars, output.ToArray()) { FeeTerms = def.Policy.FeeTerms };

        void AddFills(ExecutionOrder row, OperationAudit submit)
        {
            var history = byId[submit.OrderId].Where(e => e.Id != submit.Id || submit.Kind == "fill").ToArray();
            DateTimeOffset? eligible = submit.AtUtc;
            var dailyStock = instrument.Market == "Stock" && def.Target.Interval == "1d";
            if (dailyStock)
            {
                // The daily paper engine admits ticks only in a later regular session. Its observed
                // fill identifies a real session even across exchange holidays.
                var firstFill = history.FirstOrDefault(e => e.Kind == "fill");
                eligible = firstFill is null ? null : DailyResearchMemory.Start(
                    DailyResearchMemory.KoreaDay(firstFill.AtUtc)).AddHours(9);
                if (eligible < submit.AtUtc) eligible = submit.AtUtc;
            }
            var book = eligible is { } at ? BookAt(instrument.Market, instrument.Symbol, at) : null;
            if (book is { Usable: true })
            {
                row = row with { BookAt = book.ObservedAt, Bid = book.Bids[0], Ask = book.Asks[0], PriceModel = "당시 호가 잔량",
                    Expected = BarExecution.DepthPrice(book, row.Action == "BUY", submit.Quantity) };
            }
            else if (dailyStock && bars.FirstOrDefault(b => b.OpenAt == eligible) is { } next)
                row = row with { Expected = next.Open, PriceModel = "다음 거래일 시가 추정" };
            else row = row with { Expected = row.Reference, PriceModel = "신호 기준 추정" };
            long remaining = submit.StateIsSubmission() || submit.Kind == "fill" ? submit.Quantity : 0;
            row = row with { Eligible = eligible, Approved = remaining, Remaining = remaining, State = submit.Status };
            var details = 0;
            foreach (var change in history)
            {
                if (change.Kind == "fill")
                {
                    remaining = Math.Max(0, remaining - change.Quantity);
                    var part = row with { FillAt = change.AtUtc, Observed = change.Price, Filled = change.Quantity,
                        Remaining = remaining, Volume = change.TradeVolume, ClosedProfit = change.ClosedLotNet,
                        After = change.PositionAfter, Before = change.PositionAfter - (row.Action == "BUY" ? change.Quantity : -change.Quantity),
                        State = change.Status, AppliedTerm = FeeTerm.At(def.Policy.FeeTerms, instrument, change.AtUtc) };
                    output.Add(change.Price is { } price ? BarExecution.WithCosts(part, instrument,
                        part.AppliedTerm?.Fees ?? def.Policy.Costs, price, change.Cost) : part);
                    details++;
                }
                else if (change.Kind == "order" && !change.StateIsSubmission() && change.AtUtc >= submit.AtUtc &&
                    change.Status is not ("ai_waiting" or "ai_wait_expired"))
                {
                    if (change.Status == "portfolio_reduced" && change.AtUtc == submit.AtUtc) continue;
                    remaining = change.Status == "portfolio_reduced" ? Math.Max(0, remaining - change.Quantity) : 0;
                    output.Add(row with { State = change.Status, Remaining = remaining, Cancelled = change.Quantity });
                    details++;
                }
            }
            if (details == 0) output.Add(row);
        }
    }
}

internal static class ExecutionAuditExtensions
{
    internal static bool StateIsSubmission(this OperationAudit audit) =>
        audit.Kind == "order" && audit.Status is "queued" or "ai_preapproved" or "ai_delayed";
}

public sealed class ExecutionLedgerArchive
{
    private readonly ResearchStore _store;
    internal ExecutionLedgerArchive(ResearchStore store) => _store = store;
    internal void Save(ExecutionReport report) => _store.SaveExecutionReport(report);
    internal ExecutionChoice[] Choices() => _store.ExecutionChoices();
    internal ExecutionReport[] Load(ExecutionChoice choice) => _store.ExecutionReports(choice);
    internal DepthSession[] DepthSessions(StrategyInstrument instrument) => _store.DepthSessions(instrument);
    internal FeeTerm[] Terms(StrategyInstrument? instrument = null) => _store.FeeTerms(instrument);
    internal void SaveTerm(FeeTerm term) => _store.SaveFeeTerm(term);
    internal void RemoveTerm(FeeTerm term) => _store.RemoveFeeTerm(term);
}
