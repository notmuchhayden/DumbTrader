using System.Text.Json;
using DumbTrader.Models;
using DumbTrader.Services;

internal static class MarketResearchWatchChecks
{
    private static readonly SupervisorInstrument First = Contract("TESTZ26", "2026-12"), Next = Contract("TESTH27", "2027-03");
    private static SupervisorInstrument Contract(string symbol, string month) => new("OFuture/CME/" + symbol + "@" + month, "OFuture", symbol, "동일 상품", "CME", month)
    {
        MasterTick = 1,
        TickValue = 5,
        Margin = 200,
        Currency = "USD",
        BaseProductCode = "TEST"
    };
    internal static object Response(string input)
    {
        using var doc = JsonDocument.Parse(input.Split('\n').Last(l => l.StartsWith('{')));
        var root = doc.RootElement;
        var tool = root.GetProperty("toolResults");
        bool review = root.GetProperty("reviewContext").ValueKind == JsonValueKind.String;
        bool basic = input.Contains("지금 finish만 반환");
        if (review || basic)
            return new
            {
                Action = "finish",
                Selections = new[]
                {
                    new SupervisorSelection(review ? Next.Id : First.Id, "watch", null, review ? "조건 재조사 완료" : "기본 관망", [])
                }
            };
        if (tool.GetArrayLength() == 0)
            return new
            {
                Action = "find_instruments",
                Query = "TEST",
                Category = "CME"
            };
        if (tool.GetArrayLength() == 1)
        {
            if (!tool[0].GetProperty("rows").EnumerateArray().Any(r => r.GetProperty("id").GetString() == Next.Id))
                throw new InvalidOperationException("마스터 차근월물 탐색 실패");
            return new
            {
                Action = "compare_instruments",
                Ids = new[]
                {
                    First.Id,
                    Next.Id
                },
                Category = "5",
                Query = "스프레드와 완성봉 거래량"
            };
        }

        var result = tool[1].GetProperty("comparison");
        if (!result.GetProperty("comparableBooks").GetBoolean() || result.GetProperty("commonBarClosedAt").ValueKind != JsonValueKind.String || result.GetProperty("rows")[1].GetProperty("spreadTicks").GetDecimal() != 4)
            throw new InvalidOperationException("계약 비교 자료 불일치");
        return new
        {
            Action = "finish",
            Selections = new[]
            {
                new SupervisorSelection(First.Id, "watch", null, "비교 계약 대기", []),
                new SupervisorSelection(Next.Id, "watch", null, "스프레드 축소 대기", ["market/research/1/" + Next.Id])
                {
                    Recheck = new(1, 2, null, 15)
                }
            }
        };
    }

    internal static async Task RunAsync(XingQueryExecutor executor, FixtureFactory fac, FixtureClock clock, StrategyCandidateRepository repo, SupervisorStore store, SupervisorCatalog catalog, ISupervisorNews news, CancellationToken token)
    {
        await using (var db = fac.CreateDbContext())
        {
            foreach (var item in new[]
            {
                First,
                Next
            }

            )
            {
                var local = TimeZoneInfo.ConvertTime(clock.Now.AddMinutes(-5), SupervisorResearchData.Zone(item)!);
                db.OFutureMinuteBars.Add(new() { Symbol = item.Symbol, IntervalMinutes = 5, TradeDate = local.ToString("yyyyMMdd"), TradeTime = local.ToString("HHmmss"), Open = 99, High = 102, Low = 98, Close = 100, Volume = item == First ? 100 : 30, ReceivedAtUtc = clock.Now.UtcDateTime });
            }

            await db.SaveChangesAsync(token);
        }

        using var feed = new MarketFeedCoordinator(clock: clock);
        var broker = new Broker(executor.SessionEpoch!.Value, clock);
        foreach (var item in new[]
        {
            First,
            Next
        }

        )
            feed.SeedQuote(await broker.ReadQuoteAsync(item, 5, token), 5);
        var planner = new CodexSupervisorAnalyst(new(repo), repo, new(new(executor, clock),null), catalog, news, clock, store, data: new(fac), feed: feed);
        await using var sup = new MarketSupervisor(broker, planner, store, catalog, clock, new LoggingService(), feedCoordinator: feed);
        sup.Configure([broker.Account], false);
        sup.Start();
        async Task Wait(Func<bool> predicate)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(25));
            while (!predicate())
                await Task.Delay(100, deadline.Token);
        }

        await Wait(() => store.Plans(broker.Account.Key).Any(p => p.Selection.Recheck is not null));
        var original = store.Plans(broker.Account.Key);
        var other = original.Single(p => p.Selection.InstrumentId == First.Id);
        var previous = original.Single(p => p.Selection.InstrumentId == Next.Id);
        feed.ObserveTrade("OFuture", Next.Symbol, 100, 4, clock.Now);
        clock.Now = clock.Now.AddMinutes(1);
        feed.SeedQuote(new(Next, clock.Now, 100, 1, "USD", 0, 0, []) { BestBid = 100, BestAsk = 101, BookObservedAt = clock.Now }, 1);
        feed.ObserveTrade("OFuture", Next.Symbol, 100, 3, clock.Now);
        feed.ObserveTrade("OFuture", Next.Symbol, 100, 2, clock.Now);
        await Wait(() => store.Plans(broker.Account.Key).Any(p => p.Selection.Reason == "조건 재조사 완료"));
        sup.StopAnalysis();
        var next = store.Plans(broker.Account.Key).Single(p => p.Selection.InstrumentId == Next.Id);
        if (store.SaveReviewedPlan(next, previous, clock.Now, "늦은 중복") || broker.Orders != 0 || store.Plans(broker.Account.Key).Single(p => p.Selection.InstrumentId == First.Id).IssuedAt != other.IssuedAt || store.ResearchStatus(broker.Account.Key, clock.Now).Count(s => s.Contains("조건 재조사 완료")) != 1)
            throw new InvalidOperationException("재확인 범위·중복·실주문 차단 실패");
        Console.WriteLine("Calendar spread: discovered second contract, compared same-time volume and quotes, rechecked one contract, zero orders.");
    }

    private sealed class Broker(long epoch, FixtureClock clock) : ISupervisorBroker
    {
        internal readonly SupervisorAccount Account = new("fixture", "모의", "OFuture")
        {
            Key = "calendar"
        };
        public long? Epoch => epoch;

        internal int Orders;
        public Task<SupervisorAccount[]> ListAccountsAsync(CancellationToken t) => Task.FromResult<SupervisorAccount[]>([Account]);
        public Task<SupervisorAccountState> ReadAccountAsync(SupervisorAccount a, CancellationToken t) => Task.FromResult(new SupervisorAccountState(a, epoch, clock.Now, new Dictionary<string, SupervisorPosition>(), []));
        public Task<SupervisorUniverse> ReadUniverseAsync(IReadOnlySet<string> markets, CancellationToken t) => Task.FromResult(new SupervisorUniverse(new Dictionary<string, SupervisorInstrument> { { First.Id, First }, { Next.Id, Next } }, [new(First, 100, 1, 100)], "calendar-spread-fixture") { ScannedAt = clock.Now });
        public Task<SupervisorQuote> ReadQuoteAsync(SupervisorInstrument i, int interval, CancellationToken t) => Task.FromResult(new SupervisorQuote(i, clock.Now, 100, 1, "USD", 0, 0, []) { BestBid = 100, BestAsk = i == Next ? 104 : 101, BookObservedAt = clock.Now });
        public Task<SupervisorDispatch> SubmitAsync(SupervisorAccountState a, SupervisorQuote q, SupervisorScriptOrder o, Func<bool> f, CancellationToken t)
        {
            Interlocked.Increment(ref Orders);
            throw new InvalidOperationException("모의 분석 중 주문");
        }
    }
}
