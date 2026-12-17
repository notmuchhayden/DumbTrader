using System.IO;
using DumbTrader.Models;
using DumbTrader.Services;

internal static class ManualRiskChecks
{
    internal static void Run(string folder)
    {
        static void Check(bool ok, string name)
        {
            if (!ok) throw new InvalidOperationException(name);
        }

        var path = Path.Combine(folder, "manual.json");
        var store = new ManualRiskStore(path);
        var policy = store.Current;
        Check(policy == new ManualRiskPolicy(5, .25, 2, 1), "defaults");
        File.WriteAllText(path, """{"Allocation":4,"Risk":0.25,"Stop":2,"Contracts":2}""");
        Check(new ManualRiskStore(path).Current is { PaperCapital: 100000, StockPaperCapital: 50_000_000, Contracts: 2, Allocation: 4 }, "legacy defaults");
        Check(!(policy with { StockPaperCapital = 0 }).Valid, "stock paper capital must be positive");
        Check(!(policy with { PaperCapital = double.NaN }).Valid && !(policy with { PaperCapital = 0 }).Valid, "invalid capital");
        store.Save(policy with { Allocation = 3, PaperCapital = 25000, StockPaperCapital = 1_000_000, Contracts = 4 });
        Check(new ManualRiskStore(path).Current is { Allocation: 3, PaperCapital: 25000, StockPaperCapital: 1_000_000, Contracts: 4 }
            && policy.Allocation == 5, "persist and snapshot");
        File.WriteAllText(path, "{");
        Check(!new ManualRiskStore(path).Current.Valid, "corrupt settings");
        var stock = new StrategyInstrument("S", "KRW", 1, 1, 1, "Stock");
        var future = new StrategyInstrument("F", "USD", .25, 10, 4000);
        var fees = new StrategyCosts();
        var configured = policy with { Allocation = 3, Risk = .5, Stop = 4, Contracts = 3,
            StockPaperCapital = 100_000, PaperCapital = 1_000_000 };
        var shares = new ScriptRiskSettings(configured, stock, fees, configured.StockPaperCapital);
        Check(shares is { AllocationPercent: 3, RiskPercent: .5, StopPercent: 4, PaperCapital: 100_000 }
            && shares.EntryQuantity(100) == 30 && shares.EntryQuantity(100, "SELL") == 0, "script stock allocation");
        var contracts = new ScriptRiskSettings(configured, future, fees, configured.PaperCapital);
        Check(contracts is { MaxContracts: 3, PaperCapital: 1_000_000 }
            && contracts.EntryQuantity(100) == 3 && contracts.EntryQuantity(100, "SELL") == 3,
            "script futures cap");
        Check(new ScriptRiskSettings(configured with { Risk = .02 }, future, fees, configured.PaperCapital)
            .EntryQuantity(100) == 1 && ScriptRiskSettings.Unavailable.EntryQuantity(100) == 0, "script loss budget");
        var ledger = new StrategyLedger(stock, fees, 100000, int.MaxValue);
        var buy = new ScriptResult(true, "BUY", 99999);
        var sell = new ScriptResult(true, "SELL", 1);
        var hold = new ScriptResult(true, "HOLD", 0);
        ScriptResult Decide(ScriptResult raw, double price, bool exited = false) =>
            policy.Decide(raw, ledger, stock, fees, 100000, price, exited);
        Check(ManualRiskPolicy.ObserveOnly(buy) == hold, "unverified tick");
        Check(Decide(buy, 100).Count == 50 && Decide(buy with { Count = 2 }, 100).Count == 2, "cap");
        Check(Decide(sell, 100) == hold && Decide(buy, 5001) == hold, "no short or minimum override");
        Check(policy.Limit(stock, new(1), 100000, 100, 1, 999) == 49, "fees");
        Check((policy with { Stop = 10 }).Limit(stock, fees, 100000, 100, 1, 999) == 25, "loss budget");
        Check(policy.Limit(stock, fees, double.NaN, 100, 1, 1) == 0, "missing capital");
        var time = DateTimeOffset.UtcNow;
        var bar = new ExecutionBar(time, time.AddDays(1), 100, 100, 100, 100, 1);
        var order = BarExecution.Signal(bar, stock, "BUY", 50);
        var fill = BarExecution.Fill(ledger, stock, fees, order, bar with { Open = 200 }, manual: policy, capital: 100000);
        Check(fill.Filled == 25, "gap");
        Check(Decide(buy, 199) == hold && Decide(sell, 199).Count == 25, "no averaging and full exit");
        Check(Decide(hold, 196) == sell with { Count = 25 }, "long stop");
        ledger.Fill(new(StrategyAction.Sell, 25, "", 0), 196);
        Check(Decide(buy, 196, true) == hold, "same bar");
        Check(policy.Limit(future, fees, 100000, 100, -1, 99) == 1, "contract cap");
        Check(policy.Limit(future, fees, 100000, 400, 1, 1) == 0, "tick risk");
        Check(policy.Limit(future with { Margin = 6000 }, fees, 100000, 100, 1, 1) == 0, "margin cap");
        Check(policy.Limit(future with { Currency = "" }, fees, 100000, 100, 1, 1) == 0, "currency");
        var paper = new StrategyLedger(future, fees, 100000, 1);
        paper.Fill(new(StrategyAction.Sell, 1, "", 0), 100);
        Check(policy.Decide(hold, paper, future, fees, 0, 102, false) == buy with { Count = 1 }, "short stop");
    }
}
