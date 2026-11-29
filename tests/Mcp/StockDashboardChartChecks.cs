using System.Globalization;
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
using ScottPlot.WPF;

internal static class StockDashboardChartChecks
{
    public static async Task RunAsync(string path)
    {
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
        var data = StockDashboardChartData.Create(new(symbol, "검증 종목", "KRX", "일봉", "원"),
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

        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                new DumbTrader.App().InitializeComponent();
                var model = new ScreenData(data);
                var view = CreateView(model);
                AssertDaily(view, data);
                foreach (var period in new[] { "1분봉", "주봉", "월봉" })
                {
                    model.ChartPeriod = period;
                    view.UpdateLayout();
                    var legacy = (ContentControl)view.FindName("LegacyChart");
                    Check(legacy.Visibility == Visibility.Visible && ReferenceEquals(legacy.Content, model.PlotControl) &&
                        ((StockChart)view.FindName("DailyChart")).Visibility == Visibility.Collapsed, period);
                }
                // A new view on the same model follows the most recent period and can return to the daily chart.
                var reopened = CreateView(model);
                Check(ReferenceEquals(((ContentControl)reopened.FindName("LegacyChart")).Content, model.PlotControl), "Reopen legacy view.");
                model.ChartPeriod = "일봉";
                reopened.UpdateLayout();
                AssertDaily(reopened, data);
                completed.SetResult();
            }
            catch (Exception error) { completed.SetException(error); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await completed.Task;
        Console.WriteLine($"PASS: {data.Bars.Count} stored daily candles, marker and guide mapping, period switching and x86 dashboard reentry.");
    }

    private static StockDashboardView CreateView(ScreenData model)
    {
        var view = new StockDashboardView { DataContext = model };
        view.Measure(new Size(1200, 710));
        view.Arrange(new Rect(0, 0, 1200, 710));
        view.UpdateLayout();
        return view;
    }

    private static void AssertDaily(StockDashboardView view, ChartData data)
    {
        var daily = (StockChart)view.FindName("DailyChart");
        var legacy = (ContentControl)view.FindName("LegacyChart");
        Check(daily.Visibility == Visibility.Visible && ReferenceEquals(daily.Data, data)
            && legacy.Visibility == Visibility.Collapsed && legacy.Content is null, "Daily chart and its binding.");
    }

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException(label);
    }

    private sealed class ScreenData(ChartData data) : ViewModelBase
    {
        private string _chartPeriod = "일봉";
        public string ChartPeriod { get => _chartPeriod; set => SetProperty(ref _chartPeriod, value); }
        public IReadOnlyList<string> ChartPeriods { get; } = ["1분봉", "일봉", "주봉", "월봉"];
        public WpfPlot PlotControl { get; } = new();
        public ChartData DailyChartData { get; } = data;
    }
}
