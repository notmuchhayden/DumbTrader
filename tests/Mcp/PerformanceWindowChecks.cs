using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DumbTrader;
using DumbTrader.Charts;
using DumbTrader.Mcp;
using DumbTrader.Models;
using DumbTrader.Services;
using DumbTrader.ViewModels;
using DumbTrader.Views;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

internal static class PerformanceWindowChecks
{
    internal static async Task RenderAsync(string output)
    {
        Directory.CreateDirectory(output);
        var folder = Directory.CreateTempSubdirectory("DumbTrader.Navigation.UI.").FullName;
        var path = Path.Combine(folder, "research.db");
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var store = new ResearchStore(path);
                Seed(store);
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                app.Resources.MergedDictionaries.Add(new ResourceDictionary
                {
                    Source = new Uri("/DumbTrader;component/Views/MainTheme.xaml", UriKind.Relative)
                });
                var preferencePath = path + ".appearance";
                var theme = new ApplicationTheme(app, preferencePath);
                theme.Load();
                using var provider = CreateProvider(store, path, theme);
                // Exercise the normal parameterless panel constructors without starting broker or scheduler services.
                var setting = typeof(DumbTrader.App).GetProperty(nameof(DumbTrader.App.ServiceProvider))!;
                setting.SetValue(null, provider);
                var dispatcher = Dispatcher.CurrentDispatcher;
                dispatcher.InvokeAsync(async () =>
                {
                    try
                    {
                        await Capture(output);
                        await VerifyMainNavigation(provider, output, preferencePath);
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
            Directory.Delete(folder, recursive: true);
        }
    }

    private static ServiceProvider CreateProvider(ResearchStore store, string temporaryPath, ApplicationTheme theme)
    {
        var clock = TimeProvider.System;
        var state = new MarketReadState(clock);
        var options = new ResearchOptionsStore(temporaryPath + ".options");
        var memory = new DailyResearchMemory(store, temporaryPath + ".memory");
        var log = new LoggingService();
        var candidates = new StrategyCandidateRepository(temporaryPath + ".strategies");
        var lab = new StrategyLabService(store, options, candidates, null!, null!, null!, null!, null!, clock,
            temporaryPath + ".drafts");
        var review = new LiveOrderReviewService(store, clock);
        var demo = new XingReviewSession(null!, state);
        var grants = new ClientGrants(temporaryPath + ".clients");
        var snapshots = new ReadSnapshots(clock);

        // Start no background workers and leave the disconnected brokers without COM services.
        return new ServiceCollection().AddSingleton(store).AddSingleton(clock).AddSingleton(state).AddSingleton(theme)
            .AddSingleton(options).AddSingleton(memory).AddSingleton(log).AddSingleton(candidates).AddSingleton(lab)
            .AddSingleton(new ResearchRuntime(options, store, memory, null!, null!, null!, state, null!, lab, log, clock))
            .AddSingleton(new StrategyOperationRuntime(store, null!, null!, state, null!, null!, null!, clock, log, null!))
            .AddSingleton(new StrategyOperationsService(store, lab, clock)).AddSingleton(new ExecutionLedgerArchive(store))
            .AddSingleton(review).AddSingleton(new LiveOrderPlanner(store, lab, null!, null!, candidates, options, review, clock))
            .AddSingleton(new XingStockReviewBroker(demo, state, null!, null!, null!, null!, null!, clock))
            .AddSingleton(new XingFutureReviewBroker(demo, null!, null!, null!, state, null!, clock))
            .AddSingleton(grants).AddSingleton(snapshots).AddSingleton(new MarketPipeBridge(grants, null!, log))
            .AddSingleton(new SnapshotAnalysisService(snapshots, null!, candidates, clock))
            .AddDbContext<DumbTraderDbContext>(builder => builder.UseSqlite($"Data Source={temporaryPath}.market"))
            .BuildServiceProvider();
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
                var view = ((DockPanel)window.Content).Children.OfType<PerformanceView>().Single();
                var nav = (RadioButton)view.FindName($"Nav{i}");
                nav.IsChecked = true;
                var panel = (UserControl)((ContentControl)view.FindName("Pane")).Content;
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
                var file = Path.Combine(output, $"{i + 1:00}-{names[i]}.png");
                SavePreview(window, file);
                Console.WriteLine($"Rendered {panel.GetType().Name}: {results.Items.Count} rows; {file}");
            }
        }
        finally { window.Close(); }
    }

    private static async Task VerifyMainNavigation(IServiceProvider services, string output, string preferencePath)
    {
        var window = new MainWindow
        {
            Left = -30000, Top = -30000, ShowActivated = false, ShowInTaskbar = false, Width = 1500, Height = 900,
            WindowStartupLocation = WindowStartupLocation.Manual
        };
        var workspace = (MainView)window.FindName("Workspace");
        var sidebar = (SidebarView)window.FindName("Sidebar");
        var navigation = (ListBox)sidebar.FindName("Navigation");
        var host = (ContentControl)workspace.FindName("PageHost");
        var model = new MainViewModel(services, 8);
        window.DataContext = model;
        window.Show();
        try
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            // AvalonDock may own an overlay window before any sidebar item is selected.
            var initialWindows = Application.Current.Windows.Cast<Window>().ToHashSet();
            await VerifyDockLayout(window, workspace);
            async Task<T> Select<T>(string label) where T : UserControl
            {
                navigation.SelectedItem = label;
                window.UpdateLayout();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var openedWindows = Application.Current.Windows.Cast<Window>().Where(w => !initialWindows.Contains(w)).ToArray();
                if (navigation.SelectedItem is not string selected || selected != label || host.Content is not T page ||
                    !page.IsLoaded || page.ActualWidth <= 0 || Window.GetWindow(page) != window || openedWindows.Length != 0)
                    throw new InvalidOperationException($"{label} did not open in the main page host. " +
                        $"Selection={navigation.SelectedItem}, model index={model.SidebarViewModel.SelectedIndex}, items={navigation.Items.Count}, " +
                        $"sidebar context={sidebar.DataContext?.GetType().Name}, main context={workspace.DataContext?.GetType().Name}, " +
                        $"host content={host.Content?.GetType().Name}, loaded={(host.Content as FrameworkElement)?.IsLoaded}, " +
                        $"width={(host.Content as FrameworkElement)?.ActualWidth}, new windows={string.Join(", ", openedWindows.Select(w => w.Title))}.");
                return page;
            }

            var research = await Select<ResearchView>("AI 운용");
            var monitor = (TextBox)research.FindName("MonitorText");
            var wait = System.Diagnostics.Stopwatch.StartNew();
            while (!monitor.Text.Contains("연결 대기") && wait.Elapsed < TimeSpan.FromSeconds(6)) await Task.Delay(25);
            if (!monitor.Text.Contains("연결 대기")) throw new InvalidOperationException("Docked research monitor did not load.");
            SavePreview(window, Path.Combine(output, "05-사이드바-AI운용.png"));
            await VerifyAnalysisRetry(research, services);
            var password = (PasswordBox)research.FindName("ReviewPassword");
            password.Password = "temporary-test-value";

            var performance = await Select<PerformanceView>("성과 검증");
            if (password.Password.Length != 0 || research.IsLoaded)
                throw new InvalidOperationException("Leaving research did not unload it and clear its temporary password.");
            var filter = (RadioButton)performance.FindName("Nav2");
            filter.IsChecked = true;
            var filterPanel = (PerformanceFilterPanel)((ContentControl)performance.FindName("Pane")).Content;
            var plot = (Canvas)filterPanel.FindName("Plot");
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (plot.ActualHeight < 40)
                throw new InvalidOperationException("The main window did not provide enough room for the filter chart.");
            SavePreview(window, Path.Combine(output, "06-사이드바-성과검증.png"));

            if (ReferenceEquals(research, await Select<ResearchView>("AI 운용")))
                throw new InvalidOperationException("Reopening research reused the ended review session.");
            window.Width = window.MinWidth;
            window.Height = window.MinHeight;
            if (!ReferenceEquals(performance, await Select<PerformanceView>("성과 검증")) || filter.IsChecked != true)
                throw new InvalidOperationException("The performance tab selection was lost during sidebar navigation.");
            var scroll = (ScrollViewer)performance.FindName("PageScroll");
            if (plot.ActualHeight < 40)
                throw new InvalidOperationException($"The smaller main window did not preserve the chart. " +
                    $"Chart={plot.ActualHeight:G}, viewport={scroll.ViewportHeight:G}, extent={scroll.ExtentHeight:G}.");
            scroll.ScrollToBottom();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var results = (DataGrid)filterPanel.FindName("Metrics");
            var tableBottom = results.TranslatePoint(new Point(0, results.ActualHeight), scroll).Y;
            if (tableBottom > scroll.ActualHeight)
                throw new InvalidOperationException("The results table could not be reached by scrolling the embedded page.");
            window.Width = 1500;
            window.Height = 900;
            scroll.ScrollToTop();
            await VerifyThemeSwitch(window, performance, output, preferencePath);
            Console.WriteLine("Main sidebar navigation, central page hosting, research exit and performance tab retention passed.");
        }
        finally { window.Close(); }
    }

    private static async Task VerifyAnalysisRetry(ResearchView research, IServiceProvider services)
    {
        var store = services.GetRequiredService<ResearchStore>();
        services.GetRequiredService<ResearchOptionsStore>().Save(new(Analyze: true));
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        var input = new ResearchAnalysisInput([new("Stock/KOSPI/005930", "", "1d", "stale", null, null, null, null, null, null)],
            [], null, null, 1);
        var job = store.Enqueue(new("ui/briefing/retry", "briefing", "관심 목록", now, now.AddMinutes(2), ResearchJson.Write(input),
            Priority: 100), now)!;
        var lease = store.LeaseNext(now, TimeSpan.FromMinutes(1), DailyResearchMemory.Start(DailyResearchMemory.KoreaDay(now)), 12)!;
        if (lease.Job.Id != job.Id || !store.StartAttempt(lease, now, "fixture", null, "fixture", "fixture"))
            throw new InvalidOperationException("The failed briefing fixture could not be created.");
        store.Fail(lease, now, now, false, "시세 자료가 준비되지 않았습니다.");

        var tabs = (TabControl)research.FindName("Sections");
        tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(item => Equals(item.Header, "작업과 판단"));
        var section = (Grid)((TabItem)tabs.SelectedItem).Content;
        var refresh = section.Children.OfType<WrapPanel>().Single().Children.OfType<Button>()
            .Single(button => Equals(button.Content, "새로 고침"));
        var details = (TextBox)research.FindName("DecisionText");
        var retry = (Button)research.FindName("RetryAnalysisButton");
        var wait = System.Diagnostics.Stopwatch.StartNew();
        while (!retry.IsEnabled && wait.Elapsed < TimeSpan.FromSeconds(6))
        {
            refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Task.Delay(50);
        }
        while (!details.Text.Contains("시세 자료가 준비되지 않았습니다.", StringComparison.Ordinal) &&
            wait.Elapsed < TimeSpan.FromSeconds(6)) await Task.Delay(25);
        if (!retry.IsEnabled || !details.Text.Contains("시세 자료 준비 0개 · Codex 호출 1회", StringComparison.Ordinal) ||
            !details.Text.Contains("시세 자료가 준비되지 않았습니다.", StringComparison.Ordinal))
            throw new InvalidOperationException("The failed analysis did not show progress, the reason and a retry action.");
        retry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        wait.Restart();
        while (store.FindJob(job.Id)?.State != "queued" && wait.Elapsed < TimeSpan.FromSeconds(6)) await Task.Delay(25);
        if (store.FindJob(job.Id)?.State != "queued")
            throw new InvalidOperationException("The analysis retry action did not requeue the failed job.");
        Console.WriteLine("Analysis progress, failed validation reason and retry button passed.");
    }

    private static async Task VerifyThemeSwitch(MainWindow window, PerformanceView performance,
        string output, string preferencePath)
    {
        var menu = (MenuItem)window.FindName("ViewMenu");
        var themeMenu = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "테마"));
        var light = (MenuItem)themeMenu.Items[0];
        var dark = (MenuItem)themeMenu.Items[1];
        var currentPanel = ((ContentControl)performance.FindName("Pane")).Content;
        var dashboard = new StockDashboardView { DataContext = new DashboardChartFixture() };
        var chart = (StockChart)dashboard.FindName("DashboardChart");
        var chartWindow = new Window
        {
            Content = dashboard, Width = 1150, Height = 760, Top = -30000, Left = -30000,
            ShowInTaskbar = false, ShowActivated = false
        };
        chartWindow.Show();
        try
        {
            chartWindow.UpdateLayout();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            await VerifyTwoThemes();
        }
        finally { chartWindow.Close(); }

        async Task VerifyTwoThemes()
        {
            var theme = App.ServiceProvider!.GetRequiredService<ApplicationTheme>();
            var darkBackground = ((SolidColorBrush)window.Background).Color;
            var darkChartSurface = DashboardChartSurface(chart);
            if (theme.Current != Appearance.Dark || !dark.IsChecked || !chart.IsDarkTheme || darkBackground.R > 60 ||
                !chart.ShowIndicators || chart.HeaderButtonStyle is null || (chart.Data?.Bars.Count ?? 0) == 0 ||
                darkChartSurface.A != 255 || darkChartSurface.R > 60)
                throw new InvalidOperationException("The stock dashboard chart lost its dark styling, data or daily indicators.");
            SavePreview(window, Path.Combine(output, "07-다크.png"));
            SavePreview(chartWindow, Path.Combine(output, "09-주식모니터-다크.png"));

            light.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            chartWindow.UpdateLayout();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
            var lightBackground = ((SolidColorBrush)window.Background).Color;
            var lightChartSurface = DashboardChartSurface(chart);
            if (theme.Current != Appearance.Light || !light.IsChecked || dark.IsChecked || chart.IsDarkTheme ||
                lightBackground.R < 190 || ((SolidColorBrush)performance.Background).Color != lightBackground ||
                lightChartSurface.A != 255 || lightChartSurface.R < 190 ||
                !ReferenceEquals(currentPanel, ((ContentControl)performance.FindName("Pane")).Content))
                throw new InvalidOperationException($"Live theme update failed: selection {theme.Current}, chart dark={chart.IsDarkTheme}, " +
                    $"shell {lightBackground}, chart surface {lightChartSurface}, performance {performance.Background}, " +
                    $"panel retained={ReferenceEquals(currentPanel, ((ContentControl)performance.FindName("Pane")).Content)}.");
            SavePreview(window, Path.Combine(output, "08-라이트.png"));
            SavePreview(chartWindow, Path.Combine(output, "10-주식모니터-라이트.png"));
            if (File.ReadAllText(preferencePath) != nameof(Appearance.Light))
                throw new InvalidOperationException("Light appearance was not saved for the next startup.");
            await VerifyOrdinaryViews(output, Appearance.Light);
            var lightPanels = Path.Combine(output, "Light", "Performance");
            Directory.CreateDirectory(lightPanels);
            await Capture(lightPanels);

            dark.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (theme.Current != Appearance.Dark || !dark.IsChecked || light.IsChecked || !chart.IsDarkTheme ||
                ((SolidColorBrush)window.Background).Color != darkBackground)
                throw new InvalidOperationException("Switching back to Dark did not restore the application theme.");
            await VerifyOrdinaryViews(output, Appearance.Dark);
            File.WriteAllText(preferencePath, nameof(Appearance.Light));
            theme.Load();
            if (theme.Current != Appearance.Light || chart.IsDarkTheme)
                throw new InvalidOperationException("The saved Light theme did not load again.");
            theme.Select(Appearance.Dark);
            Console.WriteLine("Light/Dark selection and live update of the docked views and populated stock dashboard chart passed.");
        }
    }

    private static Color DashboardChartSurface(StockChart chart)
    {
        var bitmap = new RenderTargetBitmap(4, 4, 96, 96, PixelFormats.Pbgra32);
        var surface = new DrawingVisual();
        using (var drawing = surface.RenderOpen())
            drawing.DrawRectangle(new VisualBrush(chart) { Stretch = Stretch.Fill }, null, new Rect(chart.RenderSize));
        bitmap.Render(surface);
        var pixel = new byte[4];
        bitmap.CopyPixels(new Int32Rect(2, 2, 1, 1), pixel, 4, 0);
        return Color.FromArgb(pixel[3], pixel[2], pixel[1], pixel[0]);
    }

    private sealed class DashboardChartFixture
    {
        public string[] ChartPeriods { get; } = ["일봉"];
        public string ChartPeriod { get; set; } = "일봉";
        public ChartData DisplayChart { get; } = new(new("005930", "삼성전자 · 예시", "국내주식", "일봉", "KRW"),
            Enumerable.Range(0, 76).Select(i =>
            {
                var open = 72_000 + 34 * i + 520 * Math.Sin(i / 5.0);
                var close = open + 320 * Math.Sin(i / 1.7);
                return new ChartBar(BarKey.Daily(new DateOnly(2026, 8, 3).AddDays(i)), open,
                    Math.Max(open, close) + 160, Math.Min(open, close) - 170, close, 20_000 + i * 40);
            }));
    }

    private static async Task VerifyOrdinaryViews(string output, Appearance mode)
    {
        var services = App.ServiceProvider!;
        var prefix = mode == Appearance.Dark ? "Dark" : "Light";
        var folder = Path.Combine(output, prefix);
        Directory.CreateDirectory(folder);
        var testHost = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
        var sampleWindow = new Window
        {
            Width = 1150, Height = 760, Content = testHost, Left = -30000, Top = -30000,
            ShowInTaskbar = false, ShowActivated = false
        };
        sampleWindow.SetResourceReference(Window.BackgroundProperty, "Brush.Background");
        sampleWindow.SetResourceReference(Window.ForegroundProperty, "Brush.TextPrimary");
        sampleWindow.Show();
        try
        {
            foreach (var page in new UserControl[]
            {
                new AccountView(), new StockDashboardView(), new StockWatchlistView(), new StockDetailView(),
                new OFutureDashboardView(), new OFutureWatchlistView(), new OFutureDetailView(),
                new SummaryView { DataContext = new SummaryFixture() }, new LogView(), new StrategyEvolutionView()
            })
            {
                testHost.Content = page;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                sampleWindow.UpdateLayout();
                if (!page.IsLoaded || page.ActualWidth <= 0)
                    throw new InvalidOperationException($"{page.GetType().Name} could not render in {mode}.");
                SavePreview(sampleWindow, Path.Combine(folder, page.GetType().Name + ".png"));
            }
        }
        finally { sampleWindow.Close(); }

        var store = services.GetRequiredService<ResearchStore>();
        foreach (var owned in new Window[]
        {
            new LoginView(), new SettingsWindow(), new AboutWindow(), new SplashView(),
            new FilterRegistrationWindow(store, services), new ExecutionFeeWindow(new ExecutionLedgerArchive(store), null),
            new EvolutionReplayWindow(services.GetRequiredService<StrategyCandidateRepository>(), new("TEST", "KRW", 1, 1, 1, "Stock"))
        })
        {
            owned.Left = owned.Top = -30000;
            owned.WindowStartupLocation = WindowStartupLocation.Manual;
            owned.ShowActivated = owned.ShowInTaskbar = false;
            owned.Show();
            try
            {
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                if (!owned.IsLoaded || owned.ActualWidth <= 0)
                    throw new InvalidOperationException($"{owned.GetType().Name} could not render in {mode}.");
                SavePreview(owned, Path.Combine(folder, owned.GetType().Name + ".png"));
            }
            finally { owned.Close(); }
        }
    }

    private static async Task VerifyDockLayout(MainWindow window, MainView workspace)
    {
        var summary = (SummaryView)window.FindName("AccountSummary");
        var summaryMenu = (MenuItem)window.FindName("SummaryMenuItem");
        var log = (LogView)window.FindName("ActivityLog");
        var logMenu = (MenuItem)window.FindName("LogMenuItem");
        var stock = (Border)summary.FindName("StockSummaryCard");
        var future = (Border)summary.FindName("FutureSummaryCard");
        summary.DataContext = new SummaryFixture();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

        bool SummaryOnRight() => summary.IsVisible && summary.TranslatePoint(new Point(), workspace).X >= workspace.ActualWidth - 1;
        if (!SummaryOnRight() || future.TranslatePoint(new Point(), stock).Y < stock.ActualHeight)
            throw new InvalidOperationException("Account summary did not show the stock and futures cards vertically on the right.");
        if (window.FindName("LogToggleButton") is not null)
            throw new InvalidOperationException("The bottom activity log button is still present.");
        if (log.IsVisible || logMenu.IsChecked)
            throw new InvalidOperationException("Activity log was expanded at startup.");

        var fullHeight = workspace.ActualHeight;
        logMenu.IsChecked = true;
        logMenu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        window.UpdateLayout();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        if (!log.IsVisible || !logMenu.IsChecked || workspace.ActualHeight >= fullHeight ||
            log.TranslatePoint(new Point(), workspace).Y < workspace.ActualHeight - 1)
            throw new InvalidOperationException("The View menu did not expand the log below the central page.");

        logMenu.IsChecked = false;
        logMenu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        window.UpdateLayout();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        if (log.IsVisible || logMenu.IsChecked || Math.Abs(workspace.ActualHeight - fullHeight) > 1)
            throw new InvalidOperationException("Closing the log did not return its height to the central page.");

        foreach (var visible in new[] { false, true })
        {
            summaryMenu.IsChecked = visible;
            summaryMenu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            window.UpdateLayout();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (summary.IsVisible != visible || visible && !SummaryOnRight())
                throw new InvalidOperationException("The account summary did not reopen on the right.");
        }
        Console.WriteLine("Right summary, stacked account cards, collapsed log, and split-pane restoration passed.");
    }

    private sealed class SummaryFixture
    {
        public string AccountNumber => "모의 계좌";
        public long Dps => 12_500_000;
        public long BalanceValue => 17_280_000;
        public decimal PnlRat => 3.72m;
        public long InvstOrgAmt => 4_600_000;
        public long InvstPlAmt => 180_000;
        public string StockBalanceStatus => "";
        public string StockReturnText => "기간 수익률 3.72% · 투자손익 180,000원";
        public string FutureStatus => "";
        public SummaryFutureFixture[] FutureRows { get; } = [new()];
        public SummaryFutureFixture? SelectedFutureBalance { get; set; }

        public SummaryFixture() => SelectedFutureBalance = FutureRows[0];
    }

    private sealed class SummaryFutureFixture
    {
        public string CurrencyCode => "USD";
        public string Deposit => "8,650.50";
        public string EvaluationAsset => "8,810.50";
        public string EvaluationPnl => "+160.00";
        public string LiquidationPnl => "+50.00";
        public string OrderableAmount => "6,000.00";
    }

    private static void SavePreview(Window window, string file)
    {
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
        using var stream = File.Create(file);
        encoder.Save(stream);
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
