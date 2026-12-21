using DumbTrader.Services;

internal static class StockAnalysisChecks
{
    internal static void Run()
    {
        static void Check(bool ok, string message)
        {
            if (!ok) throw new InvalidOperationException("Stock analysis: " + message);
        }
        var open = new DateTimeOffset(2026,12,21,0,0,0,TimeSpan.Zero);
        var start = open.AddMinutes(-15);
        Check(StockAnalysisPolicy.PreOpen(start,[]) == open &&
            StockAnalysisPolicy.PreOpen(open,[]) == null &&
            StockAnalysisPolicy.PreOpen(start.AddDays(-1),[]) == null &&
            StockAnalysisPolicy.PreOpen(start,[new("KRX","20261221",open,open,"closed",start)]) == null,
            "warm-up window, weekend and confirmed holiday");
        Check(StockAnalysisPolicy.PreOpen(start.AddHours(1),
            [new("KRX","20261221",open.AddHours(1),open.AddHours(7),"special",start)]) == open.AddHours(1),
            "delayed session");
        var day = new TradingSession("calendar/KRX","20261221",open,open.AddMinutes(390),"calendar/open/fixture",start);
        Check(StockAnalysisPolicy.ScanAllowed(start,[day]) && !StockAnalysisPolicy.ScanAllowed(start,[day],false) &&
            StockAnalysisPolicy.ScanAllowed(open.AddMinutes(379),[day]) &&
            !StockAnalysisPolicy.ScanAllowed(open.AddMinutes(380),[day]) &&
            !StockAnalysisPolicy.ScanAllowed(open.AddHours(7),[day]) &&
            !StockAnalysisPolicy.ScanAllowed(open,[day with { EndUtc=open }]) &&
            !StockAnalysisPolicy.ScanAllowed(open.AddMinutes(171),[day with { EndUtc=open.AddHours(3) }]),
            "preparation, close, holiday and short session boundaries");
        var stock = new SupervisorInstrument("Stock/KOSPI/000001","Stock","000001","fixture","KOSPI",null);
        foreach (var minutes in new[] { 1,5,10 })
        {
            var cutoff = open.AddMinutes(380);
            var bars = Enumerable.Range(0,21).Select(i => {
                var end = cutoff.AddMinutes((i-20)*minutes);
                return new MarketBar(end.AddMinutes(-minutes),end,100,101,99,100,20,"fixture",day.EndUtc);
            }).ToArray();
            var context = new MarketReadContext(MarketUse.LocalOnly,day.EndUtc.AddHours(1));
            var query = new BarQuery(stock,minutes,21);
            var ok = CoveragePlanner.Assess(query,context,bars,[day],"test");
            Check(ok.Status==MarketStatus.Complete && ok.Items.Length==21 &&
                ok.LastEventUtc==cutoff && ok.MissingRanges?.Length==0,"no artificial auction bars");
            var missing = CoveragePlanner.Assess(query,context,bars.Where((_,i)=>i!=18).ToArray(),[day],"test");
            Check(missing.Status==MarketStatus.Partial && missing.MissingRanges?.Length==1,"real trading gap retained");
            var final = bars[^1] with { OpenUtc=day.EndUtc.AddMinutes(-minutes), ClosedUtc=day.EndUtc };
            Check(CoveragePlanner.Assess(query,context,[..bars[1..],final],[day],"test").LastEventUtc==day.EndUtc,
                "keep actual closing bar");
        }
        static SupervisorCandidate Candidate(int n, decimal change, decimal price, bool etf = false) =>
            new(new($"Stock/KOSPI/{n:D6}", "Stock", $"{n:D6}", "테스트", "KOSPI", null) { IsEtf = etf },
                price, change, 1000) { TradingValue = 10000 - n, DayHigh = 110, DayLow = 100, VolumeSurgePercent = n };
        var candidates = Enumerable.Range(1,50).Select(n => Candidate(n,25,109))
            .Concat(Enumerable.Range(51,40).Select(n => Candidate(n,2,108)))
            .Concat(Enumerable.Range(91,5).Select(n => Candidate(n,2,105)))
            .Concat(Enumerable.Range(96,4).Select(n => Candidate(n,0,103)))
            .Concat([Candidate(100,1,102,true), Candidate(101,1,102,true)]).ToArray();
        var picks = StockAnalysisPolicy.Diversify(candidates.Concat(candidates));
        Check(picks.Length == 30 && picks.Select(c=>c.Instrument.Id).Distinct().Count()==30 &&
            picks.Count(c=>c.ChangePercent>=15)==2 && picks.Count(c=>c.Instrument.IsEtf)==2 &&
            picks.Count(c=>c.LastPrice==105)==5 && picks.Count(c=>c.LastPrice==103)==4 &&
            picks.Count(c=>c.LastPrice==108)>=6, "diverse groups, unique slots and overheat cap");
        var state = new SupervisorAccountState(new("fixture","test","Stock") { Key="A" },1,start,
            new Dictionary<string,SupervisorPosition> { ["000030"]=new("000030",1,0,1,110) },[]);
        var profile = new TradingProfile("공격적","Day",Guid.NewGuid());
        var buy = new SupervisorSelection(candidates[20].Instrument.Id,"buy","opening-breakout","테스트",[]);
        var armed = new SupervisorPlan("A",buy,open,open.AddMinutes(30),[]) { Profile=profile };
        var watch = armed with { Selection = new(candidates[25].Instrument.Id,"watch",null,"자료 확인",[]),
            NeedsBarRefresh=true };
        var warm = StockAnalysisPolicy.WarmTargets(candidates.Select(c=>c.Instrument),state,[armed],picks);
        Check(warm[0].Symbol=="000030" && warm[1].Id==buy.InstrumentId &&
            warm.DistinctBy(i=>i.Id).Count()==warm.Length, "holdings and prior plans first");
        Check(armed.Armed && !watch.Armed &&
            StockAnalysisPolicy.Revisit([armed,watch],open.AddMinutes(5),candidates).Count==2 &&
            StockAnalysisPolicy.Revisit([armed],open.AddMinutes(36),candidates).Count==0 &&
            StockAnalysisPolicy.Revisit([armed],open.AddMinutes(5),picks).Count==0,
            "validated entry and incomplete watch are reevaluated only on current quotes");
        var late = open.AddMinutes(50);
        Check(StockAnalysisPolicy.Expiry("Stock",profile,buy,late,late.AddMinutes(30))==open.AddMinutes(65) &&
            StockAnalysisPolicy.Expiry("Stock",profile,buy,start,open.AddMinutes(15))<=start &&
            StockAnalysisPolicy.Expiry("OFuture",profile,buy,late,late.AddMinutes(30))==late.AddMinutes(30) &&
            StockAnalysisPolicy.Expiry("Stock",profile,buy with { Direction="hold" },late,late.AddMinutes(30))==late.AddMinutes(30),
            "opening expiry, no pre-open authority, foreign markets and holdings unchanged");
        Check(StockAnalysisPolicy.Expiry("Stock",profile,buy with { StrategyId="vwap-reclaim" },
            open.AddHours(6),open.AddHours(6.5))==open.AddMinutes(370) &&
            StockAnalysisPolicy.NextScan("Stock",open.AddMinutes(-2))==open &&
            StockAnalysisPolicy.NextScan("Stock",open.AddMinutes(62))==open.AddMinutes(65),
            "day cutoff and boundary reevaluation");
        Console.WriteLine("Stock pre-open, candidate mix, conditional assignment and expiry passed.");
    }
}
