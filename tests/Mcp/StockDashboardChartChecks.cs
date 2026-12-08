using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using DumbTrader.Charts;
using DumbTrader.Core;
using DumbTrader.Models;
using DumbTrader.Services;
using DumbTrader.ViewModels;
using DumbTrader.Views;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

internal static class StockDashboardChartChecks
{
    public static async Task RunAsync(string path)
    {
        VerifyTraceProjection();
        await VerifyStockScriptsAsync();
        var connection = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly };
        await using var db = new DumbTraderDbContext(new DbContextOptionsBuilder<DumbTraderDbContext>()
            .UseSqlite(connection.ToString()).Options);
        // Project the columns used by the legacy chart so older cache schemas can be checked too.
        var symbol = await db.StockChartDatas.GroupBy(row => row.shcode).OrderByDescending(group => group.Count())
            .Select(group => group.Key).FirstAsync();
        var rows = await db.StockChartDatas.AsNoTracking().Where(row => row.shcode == symbol)
            .OrderBy(row => row.date).Select(row => new StockChartData
            {
                date = row.date, open = row.open, high = row.high, low = row.low, close = row.close, jdiff_vol = row.jdiff_vol
            }).ToArrayAsync();
        var last = rows.Last();
        var timestamp = DateTime.ParseExact(last.date, "yyyyMMdd", CultureInfo.InvariantCulture).AddHours(9);
        var events = new[]
        {
            new OFutureChartEvent(Guid.NewGuid(), timestamp, last.high + 100, 2, "BUY",
                OFutureChartEventKind.Signal, symbol, "검증 전략", "저장봉 검증"),
            new OFutureChartEvent(Guid.NewGuid(), timestamp.AddDays(1), last.close, 2, "BUY",
                OFutureChartEventKind.Entry, symbol, "검증 전략", "저장봉 검증") { ProjectionTimestamp = timestamp },
            new OFutureChartEvent(Guid.NewGuid(), timestamp, last.low, 2, "SELL",
                OFutureChartEventKind.Exit, symbol, "검증 전략", "저장봉 검증")
        };
        var data = StockChartDataAdapter.Create(new(symbol, "검증 종목", "KRX", "일봉", "원"),
            rows, events, [new("전략 기준가", last.close)]);
        var oldBars = rows.Select(row => (Row: row, Date: DateTime.TryParseExact(row.date,
            "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? (DateTime?)date : null))
            .Where(item => item.Date.HasValue).ToArray();
        Check(oldBars.Length > 1 && data.Bars.Count == oldBars.Length, "Same number of valid stored candles.");
        for (var i = 0; i < oldBars.Length; i++)
        {
            var (row, day) = oldBars[i];
            var bar = data.Bars[i];
            Check(bar.Key.StartTime == day && bar.Open == row.open && bar.High == row.high &&
                bar.Low == row.low && bar.Close == row.close && bar.Volume == row.jdiff_vol,
                $"Same time, OHLC and volume for candle {i}.");
        }
        Check(data.Markers.Count == events.Length && data.Markers.All(marker => marker.Key == data.Bars[^1].Key) &&
            data.Markers.Any(marker => marker.Kind == ChartMarkerKind.BuySignal && marker.Price == events[0].Price) &&
            data.Markers.Any(marker => marker.Kind == ChartMarkerKind.Entry && marker.Price == events[1].Price) &&
            data.Markers.Any(marker => marker.Kind == ChartMarkerKind.Exit && marker.Price == events[2].Price) &&
            data.PriceGuides.Single().Price == last.close, "Signal, fill, projection timestamp and existing strategy price.");
        var periods = new Dictionary<string, ChartData> { ["일봉"] = data };
        foreach (var period in new[] { "1분봉", "주봉", "월봉" })
        {
            var start = StockChartDataAdapter.BucketStart(timestamp, period);
            var format = period == "1분봉" ? "yyyyMMddHHmm" : "yyyyMMdd";
            var row = new StockChartData { date = start.ToString(format, CultureInfo.InvariantCulture),
                open = last.open, high = last.high, low = last.low, close = last.close, jdiff_vol = last.jdiff_vol };
            var snapshot = StockChartDataAdapter.Create(
                StockChartDataAdapter.Instrument(symbol, "검증 종목", "1", period), [row], events);
            Check(snapshot.Bars.Single().Key.StartTime == start &&
                snapshot.Markers.Count == 3 && snapshot.Markers.All(marker => marker.Key == snapshot.Bars[0].Key),
                $"{period} candle and event buckets match.");
            periods.Add(period, snapshot);
        }

        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                new DumbTrader.App().InitializeComponent();
                var model = new ScreenData(periods);
                var view = CreateView(model);
                AssertDashboard(view, data, indicators: true);
                foreach (var period in periods.Keys.Where(period => period != "일봉"))
                {
                    model.ChartPeriod = period;
                    view.UpdateLayout();
                    AssertDashboard(view, periods[period], indicators: false);
                }
                var reopened = CreateView(model);
                AssertDashboard(reopened, model.DisplayChart, indicators: false);
                model.ChartPeriod = "일봉";
                reopened.UpdateLayout();
                AssertDashboard(reopened, data, indicators: true);
                var detailModel = new { model.DisplayChart, SimulationViewModel = new { SimulationChart = periods["주봉"] } };
                var detail = new StockDetailView { DataContext = detailModel };
                var stockTabs = (TabControl)detail.FindName("HistoryTabs");
                stockTabs.SelectedIndex = 0;
                ArrangeView(detail);
                AssertBinding(detail, "HistoryChart", data);
                stockTabs.SelectedIndex = 1;
                detail.UpdateLayout();
                AssertBinding(detail, "SimulationChart", detailModel.SimulationViewModel.SimulationChart);

                var futures = new
                {
                    DailyChart = data, TenMinuteChart = periods["주봉"], OneMinuteChart = periods["1분봉"],
                    DisplayChart = data
                };
                var futuresDashboard = new OFutureDashboardView { DataContext = futures };
                ArrangeView(futuresDashboard);
                AssertBinding(futuresDashboard, "DailyChart", futures.DailyChart);
                AssertBinding(futuresDashboard, "TenMinuteChart", futures.TenMinuteChart);
                AssertBinding(futuresDashboard, "OneMinuteChart", futures.OneMinuteChart);
                var futuresDetail = new OFutureDetailView { DataContext = futures };
                var tabs = (TabControl)futuresDetail.FindName("DetailTabs");
                tabs.SelectedIndex = 0;
                ArrangeView(futuresDetail);
                AssertBinding(futuresDetail, "HistoryChart", futures.DisplayChart);
                Check(tabs.Items.OfType<TabItem>().Select(tab => tab.Header).SequenceEqual(
                    new[] { "과거 데이터", "시뮬레이션 차트", "거래별 원장", "AI 판단" }), "Futures detail history, simulation, ledger, and AI tabs.");
                Check(stockTabs.Items.OfType<TabItem>().Last().Content is SupervisorStatusPanel &&
                    tabs.Items.OfType<TabItem>().Last().Content is SupervisorStatusPanel, "Both detail views use the new AI status panel.");
                completed.SetResult();
            }
            catch (Exception error) { completed.SetException(error); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await completed.Task;
        Console.WriteLine($"PASS: {data.Bars.Count} stored candles, marker and guide mapping, x86 period switching and all chart bindings.");
    }

    private static async Task VerifyStockScriptsAsync()
    {
        var scripts = new RoslynScriptRunner();
        var globals = new StrategyGlobals
        {
            Stock = new() { shcode = "TEST" }, RealData = new() { price = 100, chetime = "20261127" },
            IsSimulation = true, Context = new()
        };
        globals.Context["ClosePrices"] = new Queue<long>(Enumerable.Repeat(100L, 20));
        globals.Context["Main02ClosePrices"] = Enumerable.Repeat(100L, 20).ToList();
        globals.Context["Main03DailyBars"] = Enumerable.Range(0, 200).Select(_ =>
            new StockChartData { open = 100, high = 100, low = 100, close = 100 }).ToList();
        foreach (var name in new[] { "main01.cs", "main02.cs", "main03.cs" })
        {
            var file = Path.Combine(AppContext.BaseDirectory, "strategy", "stock", name);
            var result = await scripts.RunScriptFromFileAsync(file, globals) as ScriptResult;
            Check(result is { Success: true, Message: "HOLD" } && result.Traces.Any(point =>
                point.Kind == StrategyTraceKind.Line && point.Value == 100), $"{name} emits its own evaluated moving average on HOLD.");
        }

        var contract = new OFutureContract
        {
            Symbol = "TESTF", Name = "Test Future", TickSize = 0.25, TickValue = 5, OpeningMargin = 1000, CurrencyCode = "USD"
        };
        foreach (var name in new[] { "main01.cs", "main02.cs", "main03.cs" })
        {
            var file = Path.Combine(AppContext.BaseDirectory, "strategy", "ofuture", name);
            var ctx = new Dictionary<string, object>();
            ScriptResult? last = null;
            for (var i = 0; i < 60; i++)
            {
                var dt = new DateTime(2026, 11, 1, 9, 0, 0).AddMinutes(i * 10);
                var price = 100.0 + Math.Sin(i * 0.2) * 2.0;
                var fGlobals = new OFutureStrategyGlobals
                {
                    Contract = contract,
                    RealData = new()
                    {
                        Symbol = contract.Symbol,
                        OverseasDate = dt.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
                        KoreaDate = dt.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
                        TradeTime = dt.ToString("HHmmss", CultureInfo.InvariantCulture),
                        KoreaTradeTime = dt.ToString("HHmmss", CultureInfo.InvariantCulture),
                        Open = price - 0.25, High = price + 0.5, Low = price - 0.5, Price = price,
                        TradeQuantity = 100, TotalQuantity = 100 * (i + 1)
                    },
                    IsSimulation = true,
                    SeedMoney = 50_000,
                    SimulationDate = dt.Date,
                    CompletedBarIntervalMinutes = 10,
                    PositionSide = "FLAT",
                    PositionQuantity = 0,
                    Context = ctx
                };
                last = await scripts.RunScriptFromFileAsync(file, fGlobals) as ScriptResult;
                Check(last is { Success: true } && last.Message is "BUY" or "SELL" or "HOLD",
                    $"ofuture/{name} returned valid ScriptResult on bar {i}.");
            }
            Check(last is { Traces.Count: > 0, FuturePriceLevels: not null },
                $"ofuture/{name} emits chart traces and price levels after warmup.");
        }
    }

    private static void VerifyTraceProjection()
    {
        var date = new DateTime(2026, 11, 27, 9, 0, 0);
        var history = new StrategyTraceHistory();
        void Emit(int second, StrategyTraceKind kind, double? value, string series = "기준")
            => history.Add(new("A", "돌파", date.AddSeconds(second), [new(series, kind, value)]));
        Emit(1, StrategyTraceKind.Step, 100);
        Emit(12, StrategyTraceKind.Condition, 101);
        Emit(45, StrategyTraceKind.Condition, 103);
        Emit(50, StrategyTraceKind.Step, 102);
        Emit(30, StrategyTraceKind.Step, 999);
        Emit(50, StrategyTraceKind.Band, 1, "허용");
        Emit(62, StrategyTraceKind.Step, null);
        history.Add(new("B", "돌파", date, [new("기준", StrategyTraceKind.Step, 500)]));
        history.Add(new("A", "일봉 전략", date.Date,
            [new("고가", StrategyTraceKind.Line, 109)]) { IntervalMinutes = 0 });
        var input = history.ForSymbol("A").ToArray();
        var rows = new[] { new StockChartData { date = "202611270900" }, new StockChartData { date = "202611270901" } };
        var minute = StockChartDataAdapter.Create(StockChartDataAdapter.Instrument("A", "시험", "1", "1분봉"),
            rows, traces: input);
        Check(minute.Traces.Count(p => p.Kind == ChartTraceKind.Condition) == 2
            && minute.Traces.Any(p => p.Kind == ChartTraceKind.Condition && p.Value == 101 && p.Detail!.Contains("09:00:12")),
            "Multiple condition occurrences survive later evaluations in one candle.");
        Check(minute.Traces.Single(p => p.Kind == ChartTraceKind.Step && p.Key.StartTime == date).Value == 102
            && minute.Traces.Single(p => p.Key.StartTime == date.AddMinutes(1)).Value == null,
            "Latest evaluation wins independent of arrival order and explicit gaps survive.");
        Check(minute.Traces.Any(p => p.Kind == ChartTraceKind.Band && p.Value == 1)
            && minute.Traces.All(p => p.Strategy == "돌파"), "Band and fine-grained display do not project a completed daily bar backwards.");
        var daily = StockChartDataAdapter.Create(StockChartDataAdapter.Instrument("A", "시험", "1", "일봉"),
            [new StockChartData { date = "20261127" }], traces: input);
        Check(daily.Traces.Any(p => p.Strategy == "일봉 전략" && p.Value == 109)
            && daily.Traces.Count(p => p.Kind == ChartTraceKind.Condition) == 2
            && daily.Traces.Single(p => p.Kind == ChartTraceKind.Step).Value == null,
            "Daily projection keeps all discrete events, trading-day alignment and the most recent sampled state.");
        history.Clear();
        Check(!history.ForSymbol("A").Any(), "Session change removes the previous session's trace data.");
    }

    private static StockDashboardView CreateView(ScreenData model)
    {
        var view = new StockDashboardView { DataContext = model };
        ArrangeView(view);
        return view;
    }

    private static void ArrangeView(FrameworkElement view)
    {
        view.Measure(new Size(1200, 710));
        view.Arrange(new Rect(0, 0, 1200, 710));
        view.UpdateLayout();
    }

    private static void AssertDashboard(StockDashboardView view, ChartData data, bool indicators)
    {
        AssertBinding(view, "DashboardChart", data);
        Check(((StockChart)view.FindName("DashboardChart")).ShowIndicators == indicators, data.Instrument.Period);
    }

    private static void AssertBinding(FrameworkElement view, string name, ChartData data) =>
        Check(view.FindName(name) is StockChart chart && ReferenceEquals(chart.Data, data),
            $"{view.GetType().Name}.{name} binds the chart snapshot.");

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException(label);
    }

    private sealed class ScreenData(IReadOnlyDictionary<string, ChartData> periods) : ViewModelBase
    {
        private string _chartPeriod = "일봉";
        public string ChartPeriod
        {
            get => _chartPeriod;
            set
            {
                if (SetProperty(ref _chartPeriod, value)) OnPropertyChanged(nameof(DisplayChart));
            }
        }
        public IReadOnlyList<string> ChartPeriods { get; } = ["1분봉", "일봉", "주봉", "월봉"];
        public ChartData DisplayChart => periods[ChartPeriod];
    }
}
