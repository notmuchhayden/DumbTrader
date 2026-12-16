using System.IO;
using System.Text.Json;
using DumbTrader.Models;
using DumbTrader.Services;
using Microsoft.Data.Sqlite;

internal static class MonitoringDecisionChecks
{
    private static readonly DateTimeOffset Cutoff = new(2026, 12, 10, 1, 15, 0, TimeSpan.Zero);
    private static readonly SupervisorInstrument March = Contract("H", "03"), June = Contract("M", "06");
    private static SupervisorInstrument Contract(string code, string month) =>
        new($"OFuture/CME/TEST{code}27@2027-{month}", "OFuture", $"TEST{code}27", "모의 상품", "CME", $"2027-{month}")
        { MasterTick = 1, BaseProductCode = "TEST" };
    private static readonly SupervisorAccount First = new("1234567890", "민감한 별명", "OFuture")
        { Key = "test-A" };
    private static readonly SupervisorAccount Second = new("0987654321", "두 번째", "OFuture") { Key = "test-B" };

    internal static void Run()
    {
        var path = Path.Combine(Path.GetTempPath(), $"monitoring-{Guid.NewGuid():N}.db");
        try { Verify(path); }
        finally
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString());
            // A cancelled supervisor task may still be returning its SQLite handle.
            for (var attempt = 0; ; attempt++)
            {
                SqliteConnection.ClearPool(connection);
                try { File.Delete(path); break; }
                catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33 && attempt < 20)
                {
                    Thread.Sleep(50);
                }
            }
        }
        Console.WriteLine("Monitoring: analysis-only publication, as-of evidence, restart, contract/account isolation, expiry and redaction passed.");
    }

    private static void Verify(string path)
    {
        static void Check(bool ok, string label)
        {
            if (!ok) throw new InvalidOperationException("AI 모니터링 · " + label);
        }
        var clock = new FixtureClock(Cutoff);
        var store = new SupervisorStore(path);
        var source = new Fixture(clock);
        var catalog = new SupervisorCatalog(Path.Combine(AppContext.BaseDirectory, "strategy", "supervisor"));
        using var feed = new MarketFeedCoordinator(clock: clock);
        using var supervisor = new MarketSupervisor(source, source, store, catalog, clock, new LoggingService(),
            feedCoordinator: feed);
        var journal = supervisor.Monitoring;
        journal.Capture = (item, at) => $"{item.Id}/{at.UtcTicks}";
        Check(journal.Status(null, "Stock").Contains("아직 발표된 판단 없음"), "빈 화면");
        supervisor.Configure([First], false);
        supervisor.Start();
        Check(SpinWait.SpinUntil(() => journal.Version != 0, TimeSpan.FromSeconds(8)), "관망 발표");
        var current = journal.History("OFuture").Single();
        Check(current.StartedAtUtc == Cutoff && current.DataCutoffUtc == Cutoff &&
            current.PublishedAtUtc == Cutoff.AddSeconds(8), "자료·발표 시각");
        Check(current.DirectionLabel == "관망" && current.Evidence.Single().Hypothesis == "숏 가설" &&
            current.Evidence.Single().Observations.Single().Value == 100m, "관망과 숏 분리, 지연 자료 배제");
        Check(!supervisor.Automatic && journal.Status(current, "OFuture").Contains("판단 유효"), "분석 전용 유효 상태");
        var text = JsonSerializer.Serialize(current);
        Check(!text.Contains(First.Number) && !current.Summary.Contains("9876") && !text.Contains(First.Key) &&
            !text.Contains("secret-prompt"), "개인정보 및 도구 원문 차단");
        feed.ObserveTrade("OFuture", March.Symbol, 100, 10, Cutoff);
        clock.Now = Cutoff.AddMinutes(1);
        var quote = new SupervisorQuote(March, clock.Now, 100, 1, "USD", 0, 0, [])
            { BestBid = 100, BestAsk = 101, BookObservedAt = clock.Now.AddSeconds(-6) };
        feed.SeedQuote(quote, 1);
        feed.ObserveTrade("OFuture", March.Symbol, 100, 10, clock.Now);
        Check(journal.RecheckStatus(current).Contains("호가 지연"), "6초 전 호가 재확인 금지");
        clock.Now = Cutoff.AddMinutes(2);
        feed.SeedQuote(quote with { BookObservedAt = clock.Now.AddSeconds(-5) }, 1);
        feed.ObserveTrade("OFuture", March.Symbol, 100, 1, clock.Now);
        feed.ObserveTrade("OFuture", March.Symbol, 100, 1, clock.Now);
        Check(journal.Events("OFuture").Count(e => e.Text.Contains("재분석 요청")) == 1,
            "5초 경계 호가와 동일 봉 중복 방지");
        supervisor.StopAnalysis();
        Check(journal.Status(current, "OFuture").Contains("분석 중지") && source.Submissions == 0, "중지 및 실주문 차단");
        Check(journal.Events("OFuture").Any(e => e.InstrumentId == March.Id && e.Kind == "분석 중지"), "분석 중지 이력");
        Check(new SupervisorStore(path).ReadMonitoringSnapshot(current.DecisionId) == $"{March.Id}/{Cutoff.UtcTicks}",
            "재시작 시 기준 자료 복원");

        var plan = Fixture.Make(First, March);
        Check(!CodexSupervisorAnalyst.ValidRationale(plan.Selection,
            new("short", ["tr/1"], ["tr/1"], null), "OFuture"), "모순 근거 거부");
        Check(!CodexSupervisorAnalyst.ValidRationale(plan.Selection,
            new("short", ["tr/1"], [], "cvd_up"), "Stock"), "주식 숏 조건 거부");
        var result = new BrokerQueryResult("ok", "future.order_book", "o3106", March.Id, "fixture",
            null, Cutoff, [new() { ["bestBid"] = 100m, ["rawInput"] = 1234m }], false);
        Check(MonitoringDecisionObservations.Query(result, March, null) is [{ Field: "bestBid", Value: 100m }] &&
            MonitoringDecisionObservations.Query(result, June, null).Length == 0, "허용 필드와 월물 식별");
        var tape = new MonitoringSnapshot
        {
            Status = "실시간", StartedUtc = Cutoff.AddMinutes(-1),
            OpenedUtc = Cutoff.AddHours(-1), ClosedUtc = Cutoff.AddHours(1),
            Candles = [new(Cutoff, Cutoff, 101, 103, 100, 102, 30, 101m, -20, null, false)],
            Books = [new(Cutoff, Cutoff, [101, 100, 99, 98, 97], [102, 103, 104, 105, 106],
                [48, 48, 48, 48, 48], [72, 72, 72, 72, 72], -20, 1)]
        };
        var context = MonitoringDecisionObservations.Context(March, new(1, tape, null), Cutoff);
        Check(context.Length == 3 && context.All(e => !e.SupportsEntry) &&
            context.SelectMany(e => e.Observations).Any(o => o.Field == "imbalancePercent" && o.Value == -20m),
            "실시간 A·B·C 참고 자료는 진입 근거로 사용 불가");
        Check(MonitoringDecisionObservations.Context(March, new(1, tape, null), Cutoff.AddSeconds(6)).Length == 0 &&
            MonitoringDecisionObservations.Context(March, new(1, tape, null), Cutoff.AddSeconds(-1)).Length == 0,
            "지연·미수신 체결의 보조 근거 제외");
        void Publish(SupervisorAccount account, SupervisorPlan item)
        {
            var state = source.ReadAccountAsync(account, default).Result;
            var universe = source.ReadUniverseAsync(new HashSet<string> { account.Market },default).Result;
            journal.Publish(account.Market, journal.Prepare(state, universe, [item]));
        }
        Publish(First, plan with { ExpiresAt = clock.Now });
        Publish(First, plan with { IssuedAt = Cutoff.AddMinutes(-1), DataCutoffUtc = Cutoff.AddMinutes(-1) });
        Check(journal.History("OFuture").Length == 1, "만료 및 늦은 응답 제외");
        Publish(First, Fixture.Make(First, June));
        Publish(Second, Fixture.Make(Second, March));
        var history = new SupervisorStore(path).ReadMonitoringHistory("OFuture", 20);
        Check(history.Length == 3 && history.Select(x => x.AccountKey).Distinct().Count() == 2 &&
            history.Select(x => x.ContractMonth).Distinct().Count() == 2, "계좌와 월물 분리");
        Check(history.Select(x => x.Evidence.Single().Observations.Single().ObservationId).Distinct().Count() == 3,
            "반복 근거 ID 분리");
        clock.Now = Cutoff.AddHours(1);
        Check(journal.Status(current, "OFuture").Contains("판단 만료"), "만료 표시");
    }

    private sealed class Fixture(FixtureClock clock) : ISupervisorBroker, ISupervisorAnalyst
    {
        public long? Epoch => 1;
        public Func<string, string> PasswordRedactor(SupervisorAccount account) =>
            text => text.Replace("9876", "••••", StringComparison.Ordinal);
        public int Submissions;
        public Task<SupervisorAccount[]> ListAccountsAsync(CancellationToken token) => Task.FromResult<SupervisorAccount[]>([First]);
        public Task<SupervisorAccountState> ReadAccountAsync(SupervisorAccount account, CancellationToken token) =>
            Task.FromResult(new SupervisorAccountState(account, 1, clock.Now, new Dictionary<string, SupervisorPosition>(), []));
        public Task<SupervisorUniverse> ReadUniverseAsync(IReadOnlySet<string> markets, CancellationToken token) =>
            Task.FromResult(new SupervisorUniverse(new[] { March, June }.ToDictionary(x => x.Id), [], "모의"));
        public Task<SupervisorQuote> ReadQuoteAsync(SupervisorInstrument instrument, int interval, CancellationToken token) =>
            throw new InvalidOperationException("관망 시세 요청");
        public Task<SupervisorDispatch> SubmitAsync(SupervisorAccountState account, SupervisorQuote quote,
            SupervisorScriptOrder order, Func<bool> stillCurrent, CancellationToken token)
        {
            Interlocked.Increment(ref Submissions);
            throw new InvalidOperationException("실주문 차단");
        }
        public Task<SupervisorPlan[]> PlanAsync(SupervisorAccountState state, SupervisorUniverse universe, CancellationToken token)
        {
            clock.Now = Cutoff.AddSeconds(8);
            return Task.FromResult<SupervisorPlan[]>([Make(First, March), Make(First, June) with { Omitted = true }]);
        }
        internal static SupervisorPlan Make(SupervisorAccount account, SupervisorInstrument item)
        {
            var late = Cutoff.AddSeconds(12);
            var citation = new SupervisorEvidence("tr/1", "선물 호가", null, Cutoff, Cutoff, "secret-prompt")
            {
                InstrumentId = item.Id,
                Observations =
                [
                    new("", "o3106", "o3106OutBlock", "bestBid", "틱", 100, Cutoff, Cutoff),
                    new("", "o3106", "o3106OutBlock", "bestBid", "틱", 120, Cutoff, late)
                ]
            };
            return new(account.Key, new(item.Id, "watch", null, "숏 가설 확인 1234567890 9876", ["tr/1", "tr/2"])
            {
                Recheck = new(1, 2, 5, 10),
                Rationale = new("short", ["tr/1"], [], "cvd_up")
            }, Cutoff, Cutoff.AddMinutes(30), [citation, citation with { Id = "tr/2", ReceivedAt = late }])
            { DataCutoffUtc = Cutoff, AnalysisSessionId = Guid.NewGuid() };
        }
    }
}
