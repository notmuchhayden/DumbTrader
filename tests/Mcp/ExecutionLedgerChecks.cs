using System.IO;
using DumbTrader.Models;
using DumbTrader.Services;
using DumbTrader.StrategyWorker;
using DumbTrader.Views;

internal static partial class StrategyResearchChecks
{
    internal static async Task VerifyExecutionLedgerAsync(string folder, CancellationToken token)
    {
        var path = Path.Combine(folder, "execution-ledger");
        Directory.CreateDirectory(path);
        var factory = new FixtureFactory(Path.Combine(path, "market.db"));
        var store = new ResearchStore(Path.Combine(path, "results.db"));
        var archive = new ExecutionLedgerArchive(store);
        var repo = new StrategyCandidateRepository(Path.Combine(path, "settings"));
        var stock = new StockInfo { shcode = "PARITY", hname = "검증" };
        var day = new DateTime(2026, 11, 16);
        var snapshots = new[] { (99,100,400), (100,100,0), (105,115,200), (125,100,100) };
        var bars = new List<WorkerBar>();
        await using (var db = factory.CreateDbContext())
        {
            db.EnsureCreatedAndExtended();
            for (var i = 0; i < snapshots.Length; i++)
            {
                var (open,close,volume) = snapshots[i];
                var local = day.AddDays(i);
                var stamp = new DateTimeOffset(local.AddHours(9), TimeSpan.FromHours(9)).ToUniversalTime();
                bars.Add(new(stamp, stamp.AddHours(6.5), open, Math.Max(open,close), Math.Min(open,close), close, volume));
                db.StockChartDatas.Add(new StockChartData { shcode = stock.shcode, date = MarketTime.DateKey(local),
                    open = open, close = close, high = Math.Max(open,close), low = Math.Min(open,close), jdiff_vol = volume });
            }
            await db.SaveChangesAsync(token);
        }
        const string rule = """
            if (position == 0 && close == 100) return new ScriptResult(true, "BUY", 3);
            if (position > 0 && close >= 115) return new ScriptResult(true, "SELL", 1);
            return new ScriptResult(true, "HOLD", 0);
            """;
        var main = Path.Combine(path, "main.cs");
        var confirm = Path.Combine(path, "confirm.cs");
        File.WriteAllText(main, "var close = RealData.price; var position = (long)Context[\"PositionQuantity\"];\n" + rule);
        File.WriteAllText(confirm, """return new ScriptResult(true, "OK", 1);""");
        var assignment = new StrategyStockInfo { Stock = stock, Strategy = new() {
            MainStrategyPath = main, BuyStrategyPath = confirm, SellStrategyPath = confirm } };
        var log = new LoggingService();
        var sim = new SimulationService(factory, new StrategyService(factory, log, null!), log, archive, repo);
        var source = "var close = Bar.Close; var position = Position;\n" + rule;
        using var worker = await new IsolatedStrategyWorkerFactory().OpenAsync(token);
        var compile = await worker.CompileAsync(source, token);
        Check(compile.Ok, string.Join(" ",compile.Diagnostics));
        var draft = new ResearchStrategyDraft(Guid.NewGuid(), null, null, "Stock/KOSPI/PARITY",
            MarketSnapshotBuilder.Stock(stock), "1d", bars[0].OpensAtUtc, bars[0].OpensAtUtc,
            new("진입","청산",0,"3주",""), "fixture", RoslynScriptRunner.ComputeHash(source), "fixture.cs", null, null);
        foreach (var (capital, multiplier) in new[] { (1000,1), (1000,2), (50,1) })
        {
            var cost = new StrategyCosts(.25*multiplier, .5*multiplier, .001*multiplier, .002*multiplier);
            repo.SaveOptions(new() { MaxQuantity = 2, StockCosts = cost });
            var detailed = (await sim.RunAsync(assignment, capital, day, token))!.Ledger!;
            var dataset = new ResearchDataset(Guid.NewGuid(), "", draft.Id, bars[^1].ClosesAtUtc, bars.ToArray(),
                new(capital,cost,2,1,.1), null, null);
            var result = await ResearchReplay.RunAsync(draft, dataset, new("parity",0,bars.Count,false),
                cost, worker.StepAsync, token);
            Check(detailed.Orders.SequenceEqual(result.Events.Select(e => e.Order!)) &&
                Math.Abs(detailed.Final - capital - result.Metrics.NetProfit) < 1e-8,
                $"domestic/worker parity (capital={capital}, multiplier={multiplier}) failed. " +
                $"detail={ResearchJson.Write(detailed.Orders)}; research={ResearchJson.Write(result.Events.Select(e => e.Order))}; " +
                $"capital={detailed.Final:R}/{capital + result.Metrics.NetProfit:R}; logs={string.Join(" | ", log.Logs.TakeLast(12))}");
            Check(detailed.Orders[^1].State == "no_next_bar", "last signal cannot fill at its close");
            if (capital == 50)
                Check(detailed.Orders[0] is { Filled: 0, State: "insufficient_funds" }, "cash shortage records an unfilled order");
            else
            {
                Check(detailed.Orders[0] is { Reference: 100, Expected: 105, Requested: 3, Approved: 2, Filled: 2 }
                    && detailed.Orders[0].FillAt == bars[2].OpensAtUtc &&
                    detailed.Orders[1] is { Expected: 125, Filled: 2 } && result.Metrics.Trades == 1,
                    "both paths skip a trading halt and apply the quantity cap at the next open");
                var expectedCosts = multiplier * (2*(.25+.5+.105) + 2*(.25+.5+.125+.25));
                Check(Math.Abs(result.Metrics.TotalCosts - expectedCosts) < 1e-8 &&
                    Math.Abs(detailed.Final - (capital + 40 - expectedCosts)) < 1e-8, "cost stress is deducted exactly once");
                Check(PerformanceLedgerPanel.DetailChart(detailed,detailed.Orders[0])?.Markers.Count == 2,
                    "one order drill-down includes its actual signal and fill anchors");
            }
            var persisted = new ExecutionLedgerArchive(new ResearchStore(Path.Combine(path,"results.db")));
            Check(persisted.Load(persisted.Choices().Single(c => c.Id == detailed.Id)).Single().Orders
                .SequenceEqual(detailed.Orders), "snapshots reopen after process restart");
        }
        var marketTerm = new FeeTerm("Stock", "", new DateOnly(2026,11,16), new(Commission: 1));
        var symbolTerm = new FeeTerm("Stock", stock.shcode, new DateOnly(2026,11,19), new(Commission: 2));
        archive.SaveTerm(marketTerm);
        archive.SaveTerm(marketTerm with { Effective = symbolTerm.Effective, Fees = new(Commission: 9) });
        archive.SaveTerm(symbolTerm);
        var frozen = archive.Terms(draft.Instrument);
        var basis = new ResearchReplayPolicy(1000,new(),2,1,.1) { FeeTerms = frozen };
        var captured = new ResearchDataset(Guid.NewGuid(), "", draft.Id, bars[^1].ClosesAtUtc,bars.ToArray(),basis,null,null);
        var detail = (await sim.RunAsync(assignment,1000,day,token))!.Ledger!;
        archive.SaveTerm(symbolTerm with { Fees = new(Commission: 25) });
        var dated = await ResearchReplay.RunAsync(draft,captured,new("기간",0,bars.Count,false),basis.Costs,worker.StepAsync,token);
        var stress = await ResearchReplay.RunAsync(draft,captured,new("기간",0,bars.Count,false),basis.Costs,worker.StepAsync,token,
            datedCostMultiplier: 2);
        Check(detail.Orders[0].AppliedTerm == marketTerm && detail.Orders[1].AppliedTerm == symbolTerm &&
            detail.Orders[0].Costs == 2 && detail.Orders[1].Costs == 4 && detail.Final == 1034 &&
            dated.Metrics.NetProfit == 34 && stress.Metrics.NetProfit == 28 &&
            detail.Orders.SequenceEqual(dated.Events.Select(e => e.Order!)) &&
            archive.Load(archive.Choices().Single(x => x.Id == detail.Id)).Single().FeeTerms.SequenceEqual(frozen),
            "market / exact-symbol fees switch at KST date boundary, stress scales them, and old snapshots survive edits");
        var changed = (await sim.RunAsync(assignment,1000,day,token))!.Ledger!;
        Check(changed.Final == 988, "a new run uses the edited fee schedule");
        Console.WriteLine("Execution ledger verified across domestic replay, isolated research worker, effective-dated fees and persisted snapshots.");
    }
}
