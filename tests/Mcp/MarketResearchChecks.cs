using System.IO;
using System.Text.Json;
using DumbTrader.Models;
using DumbTrader.Services;
using Microsoft.Data.Sqlite;

internal static class MarketResearchChecks
{
    public static async Task ReplyAsync(string[] args, string input)
    {
        object reply;
        if (input.Contains("calendar-spread-fixture"))
            reply = MarketResearchWatchChecks.Response(input);
        else if (input.StartsWith("백테스트의", StringComparison.Ordinal))
        {
            var action = input.Contains("다음 상태 중 근거에 맞는 하나를 고른다: paper") ? "paper" : input.Contains("다음 상태 중 근거에 맞는 하나를 고른다: waiting") ? "waiting" : "rejected";
            reply = new
            {
                Decision = action,
                Reason = "fixture 거래별 비용 차감 손익과 구간별 표본 확인"
            };
        }
        else
        {
            using var json = JsonDocument.Parse(input.Split('\n').Last(line => line.StartsWith('{')));
            var root = json.RootElement;
            var candidate = root.GetProperty("candidates")[0];
            var id = candidate.GetProperty("id").GetString()!;
            var finish = root.GetProperty("toolResults").GetArrayLength() > 0 || input.Contains("지금 finish만 반환");
            string filter = id.Contains("000002") ? "spread" : "volume_surge";
            reply = new
            {
                Action = finish ? "finish" : "request_backtest",
                Query = "높은 거래량 조건이 동일 원신호의 손익을 개선하는가",
                InstrumentId = id,
                EvidenceId = "market/" + id,
                StartDate = "2026-11-16",
                EndDate = "2026-11-17",
                Experiment = new LabRequest("fixture", filter, 2, 1, 0.2m, null, null, 0),
                Selections = finish ? new[]
                {
                    new SupervisorSelection(id, "watch", null, "결과 대기", ["market/" + id])
                }

                : null
            };
        }

        await File.WriteAllTextAsync(args[Array.IndexOf(args, "--output-last-message") + 1], JsonSerializer.Serialize(reply));
    }

    private sealed class News : ISupervisorNews
    {
        public Task<SupervisorEvidence[]> SearchAsync(string q, CancellationToken token) => Task.FromResult<SupervisorEvidence[]>([]);
        public Task<SupervisorEvidence[]> DisclosuresAsync(CancellationToken token) => Task.FromResult<SupervisorEvidence[]>([]);
        public Task<SupervisorEvidence> OpenAsync(SupervisorEvidence item, CancellationToken token) => Task.FromResult(item);
    }

    private static void Require(bool ok, string message)
    {
        if (!ok)
            throw new InvalidOperationException(message);
    }

    internal static async Task RunAsync(XingQueryExecutor executor, CancellationToken token)
    {
        var dir = Directory.CreateTempSubdirectory("market-research-").FullName;
        try
        {
            var clock = new FixtureClock(DateTimeOffset.Parse("2026-11-20T02:00:00Z"));
            var fac = new FixtureFactory(Path.Combine(dir, "bars.db"));
            var storePath = Path.Combine(dir, "supervisor.db");
            var store = new SupervisorStore(storePath);
            await File.WriteAllTextAsync(Path.Combine(dir, "catalog.json"), JsonSerializer.Serialize(new[] { new SupervisorStrategy("fixture", "signal.cs", "신호", "Any", ["Stock", "OFuture"], 1, ["buy"], ["long"]) }), token);
            await File.WriteAllTextAsync(Path.Combine(dir, "signal.cs"), """
                if(LongQuantity>0) return ExitLong();
                if(CanEnterLong && Bars[^1].ClosedAt.UtcTicks / TimeSpan.TicksPerMinute % 4 == 0)
                    return EnterLong(stopLossPrice:40m);
                return null;
                """, token);
            var catalog = new SupervisorCatalog(dir);
            var repository = new StrategyCandidateRepository(dir);
            repository.SaveOptions(new() { Model = "market-research-fixture", Costs = new(), StockCosts = new(), WorkRoot = Path.Combine(dir, "jobs"), CliPath = Path.Combine(AppContext.BaseDirectory, "MarketRead.Tests.exe"), TimeoutSeconds = 20 });
            var news = new News();
            var instruments = new[]
            {
                new SupervisorInstrument("Stock/KOSPI/000001", "Stock", "000001", "양의 사례", "KOSPI", null)
                {
                    Currency = "KRW"
                },
                new SupervisorInstrument("OFuture/CME/TESTZ26@2026-12", "OFuture", "TESTZ26", "음의 사례", "CME", "2026-12")
                {
                    Currency = "USD",
                    Margin = 100,
                    MasterTick = 1,
                    TickValue = 1
                },
                new SupervisorInstrument("Stock/KOSPI/000002", "Stock", "000002", "과거 호가 누락", "KOSPI", null)
                {
                    Currency = "KRW"
                }
            };
            var research = new ResearchStore(Path.Combine(dir, "research.db"));
            var data = new SupervisorResearchData(fac);
            var lab = new SupervisorLab(store, data, research, catalog, repository, clock);
            await using (var db = fac.CreateDbContext())
            {
                db.EnsureCreatedAndExtended();
                foreach (var item in instruments)
                    for (int n = 0; n < 320; n++)
                    {
                        var utc = DateTimeOffset.Parse("2026-11-16T06:00:00Z").AddMinutes(n);
                        var local = TimeZoneInfo.ConvertTime(utc, SupervisorResearchData.Zone(item)!);
                        long phase = (utc.UtcTicks / TimeSpan.TicksPerMinute + 1) % 8;
                        long price = phase is 1 or 2 ? (item.Market == "Stock" ? 110 : 90) : phase is 5 or 6 ? 90 : 100;
                        long open = phase is 1 or 5 ? 100 : price;
                        long volume = phase == 0 ? 1000 : 100;
                        var date = local.ToString("yyyyMMdd");
                        var time = local.ToString("HHmmss");
                        if (item.Market == "Stock")
                            db.StockMinuteBars.Add(new(item.Symbol, date, time, open, 120, 80, price, volume, true));
                        else
                            db.OFutureMinuteBars.Add(new() { Symbol = item.Symbol, TradeDate = date, TradeTime = time, IntervalMinutes = 1, Open = open, High = 120, Low = 80, Close = price, Volume = volume, ReceivedAtUtc = utc.AddMinutes(1).UtcDateTime });
                    }

                await db.SaveChangesAsync(token);
            }

            foreach (var item in instruments)
            {
                var account = new SupervisorAccount("fixture", "분석 전용", item.Market)
                {
                    Key = item.Id
                };
                var snap = new SupervisorAccountState(account, executor.SessionEpoch!.Value, clock.Now, new Dictionary<string, SupervisorPosition>(), []);
                var universe = new SupervisorUniverse(new Dictionary<string, SupervisorInstrument> { { item.Id, item } }, [new(item, 100, 1, 1000)], "market event")
                {
                    ScannedAt = clock.Now,
                    CompareResearch = true
                };
                var planner = new CodexSupervisorAnalyst(new(repository), repository, new(new(executor, clock),null), catalog, news, clock, store, data: data, lab: lab);
                var plans = await planner.PlanAsync(snap, universe, token);
                Require(plans.Single().Selection.Direction == "watch", "AI should return a plan while the experiment is queued");
                await lab.RunOneAsync(account.Key, token);
                await lab.RunOneAsync(account.Key, token);
                var status = store.LabStatus(account.Key).Single();
                string expected = item.Symbol switch
                {
                    "000001" => "paper",
                    "000002" => "waiting",
                    _ => "rejected"
                };
                Require(status.Contains(" · " + expected + " · "), item.Id + " expected " + expected + ": " + status);
                await planner.PlanAsync(snap, universe, token);
                Require(new SupervisorStore(storePath).LabStatus(account.Key).Length == 1, "duplicate market event created a new experiment");
                Require(store.ForwardLabs(account.Key).Length == (expected == "paper" ? 1 : 0), "unexpected forward enrollment");
                if (expected != "waiting")
                {
                    using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = storePath }.ToString());
                    db.Open();
                    using var query = db.CreateCommand();
                    query.CommandText = "SELECT Spec,Frozen,Report FROM SupervisorLabs WHERE Account=$a";
                    query.Parameters.AddWithValue("$a", account.Key);
                    using var row = query.ExecuteReader();
                    Require(row.Read(), "missing frozen experiment");
                    var spec = JsonSerializer.Deserialize<LabSpec>(row.GetString(0))!;
                    var frozen = JsonSerializer.Deserialize<LabBar[]>(row.GetString(1))!;
                    var saved = JsonSerializer.Deserialize<LabReport>(row.GetString(2))!;
                    var replay = await SupervisorLabReplay.RunAsync(spec, frozen, catalog, token);
                    Require(replay.DataHash == saved.DataHash && replay.Trades.Length > 0 && replay.Trades.SequenceEqual(saved.Trades) && replay.Windows.SequenceEqual(saved.Windows), "frozen input did not reproduce original fills");
                }

                Console.WriteLine(item.Id + " -> " + expected);
            }

            var enrolled = store.ForwardLabs(instruments[0].Id).Single();
            var start = clock.Now;
            var arm = new ResearchArm("buy", "fixture", "테스트", [], start);
            PerformanceBook Book(DateTimeOffset at,double bid,double ask) =>
                new("Stock", instruments[0].Symbol, at, [bid], [ask], [], []);
            PerformanceBook[] tape = [Book(start,80,81),Book(start.AddSeconds(1),99,100),Book(start.AddSeconds(11),109,110),
                Book(start.AddMinutes(30).AddSeconds(2),120,121),Book(start.AddMinutes(30).AddSeconds(12),117,118)];
            var basic = ResearchOpportunity.Measure(arm,instruments[0],new(1),tape);
            var extra = ResearchOpportunity.Measure(arm with {Available=start.AddSeconds(10)},instruments[0],new(1),tape);
            Require(basic.Net==18 && extra.Net==5 && ResearchOpportunity.Measure(arm,instruments[0],new(),[]).Net is null,
                "each independent decision needs its own subsequent fill, exit, and costs");
            var measured = new ResearchOpportunity("one/a", "test", instruments[0], start, "정규장", null, null, 1, 0, 0,
                new(1), basic, extra) { TradingStyle = "균형형", BookQuality = "양방향" };
            var summary = SupervisorStore.SummarizeOpportunities([measured,
                measured with { Id = "two/b", BookQuality = "호가 없음", Research = arm }]);
            Require(summary.Length == 2 && summary[0].Contains((-13m).ToString("N2")) &&
                summary[1].Contains("비교 가능한 표본 없음"), "cost-adjusted comparison separates missing execution data");
            store.SaveSector(instruments[0].Id,"화학",start);
            store.SaveSector(instruments[2].Id,"화학",start.AddHours(1));
            Require(!store.SectorsAt(start).ContainsKey(instruments[2].Id) &&
                store.SectorsAt(start.AddHours(1))[instruments[2].Id].Sector=="화학","future peer classification leaked into earlier observation");
            await using (var db = fac.CreateDbContext())
            {
                for (int i = 0; i < 150; i++)
                {
                    var t = TimeZoneInfo.ConvertTime(start.AddMinutes(i), MarketTime.Seoul);
                    db.StockMinuteBars.Add(new(instruments[0].Symbol, t.ToString("yyyyMMdd"), t.ToString("HHmmss"), 100, 110, 90, 100, 100, true));
                }

                await db.SaveChangesAsync(token);
            }

            clock.Now = start.AddMinutes(150);
            await lab.RunOneAsync(enrolled.Account, token);
            Require(store.ForwardCursor(enrolled.Id) == clock.Now, "forward window must use observations since paper enrollment");
            clock.Now = start;
            await MarketResearchWatchChecks.RunAsync(executor, fac, clock, repository, store, catalog, news, token);
            Console.WriteLine("Autonomous experiments passed from market snapshot to persisted AI interpretation.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(dir, true);
        }
    }
}
