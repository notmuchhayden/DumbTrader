using System.Text.Json;
using DumbTrader.Services;

internal static class MonitoringValidationChecks
{
    internal static void Run()
    {
        static void Check(bool ok, string message)
        {
            if (!ok) throw new InvalidOperationException("모니터링 검증 · " + message);
        }

        var stock = new SupervisorInstrument("Stock/KOSPI/000001", "Stock", "000001", "표본", "KOSPI", null);
        var future = new SupervisorInstrument("OFuture/CME/NQH7", "OFuture", "NQH7", "표본", "CME", "2027-03")
        {
            MasterTick = .25m
        };
        var start = DateTimeOffset.Parse("2026-11-02T00:00:00Z");
        var history = new List<MonitoringDecision>();
        var frames = new Dictionary<string, string>();

        void Save(SupervisorInstrument item, DateTimeOffset cutoff, MonitoringSnapshot? tape, string action = "watch")
        {
            var id = history.Count.ToString();
            history.Add(new(id, id, "account", "계좌", item, cutoff.AddMinutes(-1), cutoff,
                cutoff.AddSeconds(1), cutoff.AddMinutes(3), action, null, "", "보유 없음", "", null, "", []));
            if (tape != null) frames[id] = JsonSerializer.Serialize(new MonitoringFrame(1, tape, null));
        }

        static MonitoringSnapshot Session(DateTimeOffset day, int count)
        {
            var candles = Enumerable.Range(0, count).Select(i =>
            {
                var at = day.AddMinutes(i).AddSeconds(58);
                return new MonitoringCandle(at, at.AddSeconds(1), 100+i, 100+i, 100+i, 100+i, 20, 100,
                    i * 2, 30, true);
            }).ToArray();
            return new() { StartedUtc = day, OpenedUtc = day, ClosedUtc = day.AddMinutes(count), Candles = candles };
        }

        MonitoringValidationReport[] Evaluate() => MonitoringValidation.Evaluate(
            history.AsEnumerable().Reverse(), id => frames.GetValueOrDefault(id));

        for (int i = 0; i < 16; i++)
        {
            var day = start.AddDays(i);
            if (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) continue;
            var snapshot = Session(day, 40);
            Save(stock, day.AddMinutes(40), snapshot);
            Save(stock, day.AddMinutes(41), snapshot);
        }
        Save(stock, start.AddMinutes(5).AddSeconds(30), null, "buy");
        Save(stock, start.AddMinutes(5).AddSeconds(30), null, "hold");
        Save(stock, start.AddMinutes(5).AddSeconds(30), null, "watch");
        Save(stock, start.AddMinutes(5).AddSeconds(30), null, "sell");
        var reports = Evaluate();
        var now = start.AddMinutes(40);
        var local = new MonitoringFrame(1, Session(start, 40) with { Status = "실시간" }, null);
        var shifted = local with { Tape = local.Tape with { Candles = local.Tape.Candles[..^1] } };
        Check(DumbTrader.ViewModels.AiMonitoringViewModel.AlignedReturns(local, local, now).Contains("동일 5분") &&
            !DumbTrader.ViewModels.AiMonitoringViewModel.AlignedReturns(local, shifted, now).Contains("동일 5분"),
            "두 시장의 동시 구간만 비교");
        var five = reports.Single(r => r.Minutes == 5);
        Check(five is { Days: 12, Samples: 408, AiEntries: 1, AiCorrect: 1, WithBook: 0 },
            "계좌 중복 시세 제거·관망 및 보유 제외·발표 후 진입 평가");
        Check(reports.Single(r => r.Minutes == 30).Samples == 108, "정규장 연속 30분");
        Check(five.Holdout.Count == 102 && five.Forward.Count == 102 && !five.ReplayPassed &&
            !five.Summary.Contains("확률"), "훈련·보정·보류·후속 재생 분리 및 개선 없는 예측 비공개");

        history.Clear();
        frames.Clear();
        var nearMidnight = DateTimeOffset.Parse("2026-11-20T14:57:00Z");
        var contract = Session(nearMidnight, 10);
        var books = new[]
        {
            new MonitoringDepth(nearMidnight.AddSeconds(119), nearMidnight.AddSeconds(119), [99], [100], [10], [20], -33, 1),
            new MonitoringDepth(null, nearMidnight.AddSeconds(178), [99], [100], [10], [20], -33, 1)
        };
        Save(future, nearMidnight.AddMinutes(10), contract with { Books = books });
        var far = future with { Id = "OFuture/CME/NQM7", ContractMonth = "2027-06", Symbol = "NQM7" };
        Save(far, nearMidnight.AddMinutes(10), contract with { ClosedUtc = null });
        var futures = Evaluate();
        Check(futures.Single(r => r.Minutes == 5 && r.InstrumentId == future.Id) is
            { Samples: 4, Unit: "틱", WithBook: 1 }, "한국 자정 통과 및 시각 미확인 호가 제외");
        Check(futures.Where(r => r.InstrumentId == far.Id).All(r => r.Samples == 0), "세션 미확인 월물 격리");

        history.Clear();
        frames.Clear();
        var snapshotWithGap = contract with { Candles = contract.Candles.Where((_, i) => i != 4).ToArray() };
        Save(future, nearMidnight.AddMinutes(10), snapshotWithGap);
        Save(future, nearMidnight.AddMinutes(8), contract); // Later observations in a malformed early frame.
        Check(Evaluate().All(r => r.Samples == 0), "발표 후 수신·누락 구간 차단");
        history.Clear();
        frames.Clear();
        Save(future, nearMidnight.AddMinutes(10), contract with { ClosedUtc = nearMidnight.AddMinutes(6) });
        Check(Evaluate().All(r => r.Samples == 0), "세션 경계 횡단 제외");
    }
}
