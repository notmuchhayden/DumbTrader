using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DumbTrader.Models;
using DumbTrader.Services;
using DumbTrader.Views;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

internal static class PerformanceWindowChecks
{
    internal static async Task RenderAsync(string output)
    {
        Directory.CreateDirectory(output);
        var path = Path.Combine(Path.GetTempPath(), $"DumbTrader.Performance.UI.{Guid.NewGuid():N}.db");
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var store = new ResearchStore(path);
                Seed(store);
                using var provider = new ServiceCollection().AddSingleton(store).AddSingleton(TimeProvider.System)
                    .AddSingleton(new StrategyOperationsService(store, null!, TimeProvider.System))
                    .AddSingleton(new ExecutionLedgerArchive(store)).BuildServiceProvider();
                // Exercise the normal parameterless panel constructors without starting broker or scheduler services.
                var setting = typeof(DumbTrader.App).GetProperty(nameof(DumbTrader.App.ServiceProvider))!;
                setting.SetValue(null, provider);
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                var dispatcher = Dispatcher.CurrentDispatcher;
                dispatcher.InvokeAsync(async () =>
                {
                    try
                    {
                        await Capture(output);
                        completed.TrySetResult();
                    }
                    catch (Exception ex) { completed.TrySetException(ex); }
                    finally { setting.SetValue(null, null); app.Shutdown(); }
                });
                Dispatcher.Run();
            }
            catch (Exception e) { completed.TrySetException(e); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        try { await completed.Task.WaitAsync(TimeSpan.FromSeconds(60)); }
        finally
        {
            thread.Join(TimeSpan.FromSeconds(2));
            SqliteConnection.ClearAllPools();
            foreach (var file in new[] { path, path + "-wal", path + "-shm" }) File.Delete(file);
        }
    }

    private static async Task Capture(string output)
    {
        var window = new PerformanceWindow
        {
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -30000, Top = -30000, ShowActivated = false,
            ShowInTaskbar = false, SizeToContent = SizeToContent.Manual, Width = 1280, Height = 870
        };
        window.Show();
        try
        {
            string[] names = ["체결원장", "AI비교", "진입필터", "계좌위험"];
            string[] grids = ["Orders", "DayGrid", "Metrics", "Exposures"];
            for (var i = 0; i < names.Length; i++)
            {
                var nav = (RadioButton)window.FindName($"Nav{i}");
                nav.IsChecked = true;
                var panel = (UserControl)((ContentControl)window.FindName("Pane")).Content;
                var results = (DataGrid)panel.FindName(grids[i]);
                var wait = System.Diagnostics.Stopwatch.StartNew();
                while (results.Items.Count == 0 && wait.Elapsed < TimeSpan.FromSeconds(6)) await Task.Delay(25);
                if (results.Items.Count == 0) throw new InvalidOperationException($"{names[i]} did not load fixture rows.");
                window.UpdateLayout();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                if (!nav.IsChecked.GetValueOrDefault() || results.ActualWidth <= 0)
                    throw new InvalidOperationException($"{names[i]} failed to render.");
                if (i == 2)
                {
                    var plot = (Canvas)panel.FindName("Plot");
                    var signal = plot.Children.OfType<System.Windows.Shapes.Ellipse>()
                        .First(p => p.ToolTip is string label && (label.Contains("제외") || label.Contains("미선정")));
                    signal.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice,
                        0, System.Windows.Input.MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonUpEvent });
                    var detail = ((TextBlock)panel.FindName("Evidence")).Text;
                    if (!detail.Contains("관측") || !detail.Contains("기준") ||
                        ((DataGrid)panel.FindName("Signals")).SelectedItem is not FilterTrace { Allowed: false })
                        throw new InvalidOperationException("Excluded signal did not reveal its point-in-time feature and threshold.");
                    var provider = DumbTrader.App.ServiceProvider!;
                    var registration = new FilterRegistrationWindow(provider.GetRequiredService<ResearchStore>(), provider);
                    registration.Close();
                }
                if (i == 3)
                {
                    var tabs = Ancestor<TabControl>(results)!;
                    tabs.SelectedIndex = 1;
                    window.UpdateLayout();
                    var editable = (ComboBox)panel.FindName("Bucket");
                    if (editable.Template.FindName("PART_EditableTextBox", editable) is not TextBox { Visibility: Visibility.Visible })
                        throw new InvalidOperationException("Editable risk group control lost its input template.");
                    tabs.SelectedIndex = 0;
                    window.UpdateLayout();
                }
                var root = (FrameworkElement)window.Content;
                var rect = root.RenderSize;
                var bitmap = new RenderTargetBitmap((int)Math.Ceiling(rect.Width), (int)Math.Ceiling(rect.Height), 96, 96, PixelFormats.Pbgra32);
                var surface = new DrawingVisual();
                using (var drawing = surface.RenderOpen())
                {
                    drawing.DrawRectangle(window.Background, null, new Rect(rect));
                    drawing.DrawRectangle(new VisualBrush(root) { Stretch = Stretch.Fill }, null, new Rect(rect));
                }
                bitmap.Render(surface);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                var file = Path.Combine(output, $"{i + 1:00}-{names[i]}.png");
                using var stream = File.Create(file);
                encoder.Save(stream);
                Console.WriteLine($"Rendered {panel.GetType().Name}: {results.Items.Count} rows; {file}");
            }
        }
        finally { window.Close(); }
    }

    private static T? Ancestor<T>(DependencyObject current) where T : DependencyObject
    {
        for (var node = current; node is not null; node = VisualTreeHelper.GetParent(node))
            if (node is T element) return element;
        return null;
    }

    private static void Seed(ResearchStore store)
    {
        var now = DateTimeOffset.UtcNow;
        var past = now.AddDays(-6);
        var instrument = new StrategyInstrument("005930", "KRW", 100, 100, 0, "Stock");
        var draft = new ResearchStrategyDraft(Guid.NewGuid(), null, null, "Stock/KOSPI/005930", instrument,
            "1d", past, past, new("돌파", "기간 청산", 1, "매수", "5틱 거리"), "UI 검증용 합성 자료", new string('a', 64), "fixture.cs", null, null);
        store.AddDraft(draft, "fixture");
        var policy = new ResearchReplayPolicy(10_000_000, new(Commission: 100), 100, 2, .1);
        var dataset = store.SaveDataset(new(Guid.NewGuid(), new string('b', 64), draft.Id, past, [], policy, null, null));
        var validation = new ResearchValidation(Guid.NewGuid(), draft.Id, dataset.Id, dataset.Hash, draft.SourceHash, past, "fixture", [], []);
        store.SaveValidation(validation);
        var def = new StrategyRunDefinition(Guid.NewGuid(), draft.Id, validation.Id, "01-통합모의", "paper", new(draft.InstrumentId, instrument, "1d"),
            draft.SourceHash, 1, policy, past, null, null);
        var paper = store.CreateRun(def);
        var account = new RiskAccount("", def.Account);
        store.SavePortfolioPolicy(account, new("국내 주식", "KRW", new(8_000_000, 5_000_000, 400_000), 2, 15, 1440));
        store.SaveRiskInstrument(account, new(draft.InstrumentId, "반도체", "삼성전자", 500));
        var order = new PaperOrder(Guid.NewGuid(), "BUY", 25, false, now, now, now.AddDays(1), 70500);
        store.CommitRun(paper, paper.Checkpoint with { Order = order, UpdatedAtUtc = now }, []);
        var pairId = Guid.NewGuid();
        var idA = Guid.NewGuid();
        var a = def with { Account = "PA-" + pairId.ToString("N")[..20], Id = idA,
            Pair = new(pairId, "A", idA, now.AddDays(2), null) };
        var b = a with { Account = "PB-" + pairId.ToString("N")[..20], Id = Guid.NewGuid(), Pair = a.Pair! with { Arm = "B" } };
        store.CreatePair(new(pairId, a, b, dataset.Hash, past, "waiting"));
        var markAt = past.AddDays(1);
        foreach (var arm in new[] { a, b })
        {
            var current = store.Run(arm.Id)!;
            for (var offset = 0; offset < 5; offset++)
            {
                var date = markAt.AddDays(offset);
                var price = 69500 + offset * 250;
                var qty = arm.Id == a.Id ? 30 : 15;
                var p = new PaperPosition(qty, 69_500, RealizedNet: -100, MarkPrice: price) { MarkAtUtc = date };
                var audit = new OperationAudit(Guid.NewGuid(), $"signal/{offset}", "signal", date, date, "HOLD", "agreed");
                store.CommitRun(current, current.Checkpoint with { UpdatedAtUtc = date, Position = p }, [audit]);
                current = store.Run(arm.Id)!;
            }
        }

        var bars = Enumerable.Range(0, 15).Select(i =>
        {
            var time = past.AddHours(i);
            var open = 69_500 + i * 140 + (i % 4 - 2) * 200;
            return new ExecutionBar(time, time.AddHours(1), open, open + 550, open - 375, open + (i % 3 - 1) * 100, 18500 + i * 116);
        }).ToArray();
        var orders = new[] { 4, 8, 10 }.Select(i =>
        {
            var bar = bars[i];
            var next = bars[i+1];
            return new ExecutionOrder(Guid.NewGuid(), bar.OpenAt, bar.CloseAt, bar.CloseAt, i == 8 ? "SELL" : "BUY", bar.Close, 10)
            {
                Eligible = next.OpenAt, FillAt = next.OpenAt, Approved = 10, Filled = 10, Volume = next.Volume, Before = i == 8 ? 10 : 0,
                After = i == 8 ? 0 : 10, Expected = next.Open, Observed = next.Open, State = "filled", Costs = 100
            };
        }).ToArray();
        store.SaveExecutionReport(new(Guid.NewGuid(), now, "합성 시세 검증", "시초 범위 돌파", draft.SourceHash, dataset.Hash, "다음 봉 시가",
            instrument, policy.Costs, 100, policy.Capital, 10_006_500, "UTC", bars, orders));
        var start = DateOnly.FromDateTime(now.AddDays(-40).Date);
        var study = new FilterStudy(Guid.NewGuid(), instrument, "Korea Standard Time", "상대 거래량이 높은 시초 돌파의 순손익 비교",
            start, start.AddDays(8), start.AddDays(16), start.AddDays(24), start.AddDays(32), [.8, 1.2], 2, 2, 2, .8, policy.Capital, new(), DailyResearchMemory.Start(start));
        store.RegisterFilter(study);
        var samples = new List<MarketSample>();
        for (var d = -2; d <= 32; d++)
        {
            var date = start.AddDays(d);
            if (date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) continue;
            var open = DailyResearchMemory.Start(date).AddHours(9);
            for (var m = 0; m < 12; m++)
            {
                var t = open.AddMinutes(m);
                var price = 70_000 + (m >= 5 ? 200 : 0) + (m > 6 ? (d % 4 - 1) * 100 : 0);
                var cumulative = (m + 1L) * (100 + ((d + 4) % 3) * 30);
                samples.Add(new("Stock", instrument.Symbol, new(t, t, price, cumulative, $"{d}/{m}"), null));
            }
        }
        store.SaveMarketObservations(samples);
        store.EvaluateFilter(study.Id, now);
    }
}
