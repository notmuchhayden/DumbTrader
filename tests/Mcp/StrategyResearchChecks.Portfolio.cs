using System.IO;
using DumbTrader.Models;
using DumbTrader.Services;
using Microsoft.Data.Sqlite;

internal static partial class StrategyResearchChecks
{
    private static async Task VerifyPortfolioRiskAsync(string folder, StrategyRunDefinition source)
    {
        var path = Path.Combine(folder, "portfolio.db");
        using (var sourceDb = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(folder, "research.db") }.ToString()))
        using (var testDb = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString()))
        {
            sourceDb.Open();
            testDb.Open();
            sourceDb.BackupDatabase(testDb);
        }
        var store = new ResearchStore(path);
        var at = new DateTimeOffset(2027, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var stock = Create("STOCK", new("101001", "KRW", 1, 1, 0, "Stock"), 1_000_000);
        var future = Create("FUTURE", new("FU", "USD", .5, 5, 20), 10_000);
        var a = Account(stock);
        var b = Account(future);
        var policy = new PortfolioPolicy("mixed", "KRW", new(2_000_000, 2_000_000, 500_000), 2, 10, 30);
        store.SavePortfolioPolicy(a, policy);
        store.SavePortfolioPolicy(b, policy);
        store.SaveRiskFx(new("USD", "KRW", 1_300, at));
        store.SaveRiskFx(new("USD", "KRW", 5_000, at.AddHours(2)));
        Queue(stock, 100, 2);
        Check(store.Run(stock.Definition.Id)!.Checkpoint.Order is null && Latest(a).Reason.Contains("손절"),
            "new entries fail closed when stop distance is absent");
        store.SaveRiskInstrument(a, new(stock.Definition.Target.InstrumentId, "지수", "INDEX", 5));
        store.SaveRiskInstrument(b, new(future.Definition.Target.InstrumentId, "지수", "INDEX", 1));
        Queue(Load(stock), 100, 4);
        Fill(stock, 100, 2);
        Queue(Load(future), 10, 2, "SELL");
        Fill(future, 10, 1);
        Mark(stock, 103);
        Mark(future, 9);
        var snapshot = store.Portfolio(a, at);
        var all = snapshot.Exposures.Single(e => e.Dimension == "전체");
        // Stock 2 held + 2 reserved, future 1 short + 1 reserved. Stock reservations use the higher mark.
        Check(snapshot.Equity == 14_013_006 && snapshot.Profit == 13_006 &&
            all.Gross == 247_412 && all.Net == -246_588 && all.Margin == 52_000 &&
            all.StopLoss == 26_020 && all.Stress == 52_040 && all.Pending == 130_206,
            $"KRW/USD valuation, long/short futures, marks, reserve, stops and gap math: {snapshot.Equity}/{all}");
        Check(snapshot.Exposures.Single(e => e.Dimension == "기초자산").Gross == all.Gross &&
            snapshot.Exposures.Single(e => e.Dimension == "통화" && e.Name == "USD").Net == -247_000,
            "currency and underlying buckets retain signed risk");
        Cancel(stock);
        Cancel(future);
        store = new ResearchStore(path);
        Check(store.Portfolio(b, at).Exposures.Single(e => e.Dimension == "전체") is { Gross: 117206, Pending: 0 },
            "partial fills survive restart and cancelled remainders release risk");

        var concurrent1 = Create("ONE", new("101002", "KRW", 1, 1, 0, "Stock"), 50_000);
        var concurrent2 = Create("TWO", new("101003", "KRW", 1, 1, 0, "Stock"), 50_000);
        foreach (var run in new[] { concurrent1, concurrent2 })
        {
            store.SavePortfolioPolicy(Account(run), policy with { Group = "shared" });
            store.SaveRiskInstrument(Account(run), new(run.Definition.Target.InstrumentId, "반도체", "CHIP", 2));
        }
        store.SaveRiskCap(Account(concurrent1), new("기초자산", "CHIP", new(300, 400, 500)));
        await Task.WhenAll(Task.Run(() => Queue(concurrent1, 100, 2)), Task.Run(() => Queue(concurrent2, 100, 2)));
        var orders = new[] { Load(concurrent1), Load(concurrent2) }.OrderByDescending(r => r.Checkpoint.Order?.Remaining).ToArray();
        Check(orders[0].Checkpoint.Order?.Remaining == 2 && orders[1].Checkpoint.Order?.Remaining == 1 &&
            Latest(Account(orders[1])) is { Status: "축소", Requested: 2, Allowed: 1, AppliedLimits.Length: 1 },
            "concurrent approvals reserve against the same underlying within the write transaction");
        Fill(orders[0], 150, 2);
        var reduced = Load(orders[0]);
        Check(reduced.Checkpoint.Order is null && reduced.Checkpoint.Position?.Quantity == 1 &&
            store.RunReport(reduced.Definition.Id)!.Events.Single(e => e.Kind == "fill").Quantity == 1,
            "gap on fill is resized against remaining group headroom before position and fill are committed");

        var prev = at;
        at = at.AddMinutes(45);
        Queue(Load(future), 9, 1, "SELL");
        Check(Latest(b).Allowed == 0 && Latest(b).Reason.Contains("환율") && Latest(b).Rates.Single().ObservedAtUtc == prev,
            "stale FX blocks entry and audit captures actual input, ignoring future rates");
        Queue(Load(concurrent1), 100, 1, quoteAt: prev);
        Check(Latest(Account(concurrent1)).Allowed == 0 && Latest(Account(concurrent1)).Reason.Contains("시세"),
            "stale quote blocks fresh risk");
        store.SavePortfolioPolicy(b, policy with { Cap = new(1, 1, 1) });
        Queue(Load(future), 9, 1, "BUY", exit: true);
        Fill(future, 9, 1);
        Check(Load(future).Checkpoint.Position is { Quantity: 0, RealizedNet: 10 },
            "risk-reducing exit fills despite stale FX and breached limits");

        var aliases = new[] { "PA-11111111111111111111", "PB-11111111111111111111" };
        foreach (var alias in aliases)
        {
            var pairRun = Create(alias, new("PAIR", "KRW", 1, 1, 0, "Stock"), 1_000);
            store.SavePortfolioPolicy(Account(pairRun), policy with { Group = "pair", Cap = new(100, 100, 100) });
            store.SaveRiskInstrument(Account(pairRun), new(pairRun.Definition.Target.InstrumentId, "pair", "PAIR", 2));
            Queue(pairRun, 100, 1);
            Check(Load(pairRun).Checkpoint.Order?.Remaining == 1 && store.Portfolio(Account(pairRun), at).Equity == 1_000,
                "A/B arms receive independent risk and capital budgets");
        }
        var gated = store.Runs().Single(r => r.Definition.Account == aliases[1]);
        Cancel(gated);
        store.SavePortfolioPolicy(Account(gated), policy with { Group = "pair", Cap = new(1, 1, 1) });
        CheckAiRejection(Load(gated), "portfolio_rejected");
        store.SavePortfolioPolicy(Account(gated), policy with { Group = "pair", Cap = new(220, 220, 100) });
        store.SaveMarketObservations([
            new("Stock", "PAIR", null, new("Stock", "PAIR", at, [109], [110], [5], [5])),
            new("Stock", "PAIR", null, new("Stock", "PAIR", at.AddMinutes(1), [199], [200], [5], [5]))]);
        Queue(Load(gated), 100, 3, quoteAt: at.AddMinutes(-45));
        var quoteDecision = Latest(Account(gated));
        Check(Load(gated).Checkpoint.Order is { Remaining: 2, ReferencePrice: 100, ReservationPrice: 110 } &&
            store.RunReport(gated.Definition.Id)!.Account!.Reserved == 220 && quoteDecision.BookAtUtc == at &&
            quoteDecision.Ask == 110 && quoteDecision.QuoteAtUtc == at,
            "causally observed inside quote replaces stale signal, persists reservation and excludes future snapshot");
        var unfunded = Create("NO-FUNDS", new("SMALL", "KRW", 1, 1, 0, "Stock"), 10);
        CheckAiRejection(unfunded, "account_limit");
        Console.WriteLine("Portfolio valuation, atomic reservations, partial fill, stale inputs, exit and A/B risk isolation passed.");

        StrategyRun Create(string alias, StrategyInstrument instrument, double capital) => store.CreateRun(source with
        {
            Id = Guid.NewGuid(), Account = alias, StartedAtUtc = at, Target = new($"{instrument.Market}/TEST/{instrument.Symbol}", instrument, "10m"),
            Policy = source.Policy with { Costs = new(), MaxQuantity = 10, Capital = capital }
        });
        RiskAccount Account(StrategyRun r) => new(r.Definition.Owner?.ToString("D") ?? "", r.Definition.Account);
        StrategyRun Load(StrategyRun r) => store.Run(r.Definition.Id)!;
        PortfolioDecision Latest(RiskAccount account) => store.Portfolio(account, at).Decisions.First();
        void Queue(StrategyRun r, double price, long quantity, string side = "BUY", bool exit = false, DateTimeOffset? quoteAt = null)
        {
            var o = new PaperOrder(Guid.NewGuid(), side, quantity, exit, at, quoteAt ?? at, at.AddDays(1), price);
            var queued = new OperationAudit(Guid.NewGuid(), $"submit/{o.Id:N}", "order", at, quoteAt ?? at, side, "queued",
                quantity, OrderId: o.Id, ObservedAtUtc: at);
            Check(store.CommitRun(r, r.Checkpoint with { Order = o, UpdatedAtUtc = at }, [queued]), "portfolio fixture submit commits");
        }
        void Fill(StrategyRun reference, double price, long size)
        {
            var r = Load(reference);
            var o = r.Checkpoint.Order!;
            var trade = new OperationTrade(r.Definition.Target.Instrument.Market, r.Definition.Target.Instrument.Symbol, at, at,
                price, size, Guid.NewGuid().ToString("N"));
            var fill = PaperExecution.Fill(r.Definition, r.Checkpoint.Position ?? new(), o, trade);
            var position = PaperExecution.Mark(r.Definition.Target.Instrument, r.Definition.Policy, fill.Position, price, at, at);
            var left = o.Remaining - fill.Quantity;
            var audit = new OperationAudit(Guid.NewGuid(), trade.EventKey, "fill", at, o.BarClosedAtUtc, o.Action, left == 0 ? "filled" : "partial",
                fill.Quantity, price, fill.Cost, fill.Realized, position.Quantity, o.Id, ObservedAtUtc: at);
            Check(store.CommitRun(r, r.Checkpoint with { Order = left == 0 ? null : o with { Remaining = left }, Position = position,
                LastTradeUtc = at, UpdatedAtUtc = at }, [audit]), "portfolio fixture fill commits");
        }
        void Mark(StrategyRun reference, double price)
        {
            var r = Load(reference);
            var p = PaperExecution.Mark(r.Definition.Target.Instrument, r.Definition.Policy, r.Checkpoint.Position!, price, at, at);
            Check(store.CommitRun(r, r.Checkpoint with { Position = p, LastTradeUtc = at }, []), "mark portfolio");
        }
        void Cancel(StrategyRun reference)
        {
            var r = Load(reference);
            Check(store.CommitRun(r, r.Checkpoint with { Order = null }, []), "portfolio cancellation commits");
        }
        void CheckAiRejection(StrategyRun r, string status)
        {
            var origin = Guid.NewGuid();
            var decision = new OperationAuthorization(Guid.NewGuid(), at.AddMinutes(20));
            var o = new PaperOrder(Guid.NewGuid(), "BUY", 1, false, at, at, at.AddDays(1), 100, decision) { OriginId = origin };
            var approved = new OperationAudit(Guid.NewGuid(), $"ai/{o.Id:N}", "order", at, at, "BUY", "ai_delayed",
                1, 100, OrderId: o.Id, DecisionId: decision.DecisionId) { OriginId = origin };
            Check(store.CommitRun(r, r.Checkpoint with { Order = o, UpdatedAtUtc = at }, [approved]), "submit AI-approved entry");
            var rows = store.RunReport(r.Definition.Id)!.Events.Where(e => e.OrderId == o.Id).ToArray();
            Check(Load(r).Checkpoint.Order is null && rows.Any(e => e.Status == "ai_delayed" && e.Quantity == 0) &&
                rows.Any(e => e.Status == status && e.Quantity == 1) && rows.All(e => e.OriginId == origin),
                "retain AI verdict, zero authorized units and the independent risk refusal");
        }
    }
}
