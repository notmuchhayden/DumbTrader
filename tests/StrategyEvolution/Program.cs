using System.Globalization;
using System.IO;
using System.Text.Json;
using DumbTrader.Charts;
using DumbTrader.Models;
using DumbTrader.Services;
using DumbTrader.ViewModels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Data.Sqlite;

try
{
    await RunTestProgramAsync(args);
    return Environment.ExitCode;
}
catch (Exception exception)
{
    Console.Error.WriteLine(exception);
    return 1;
}

static async Task RunTestProgramAsync(string[] args)
{
    if (args.FirstOrDefault() == "exec")
    {
        Console.InputEncoding = System.Text.Encoding.UTF8;
        var mode = args[Array.IndexOf(args, "--model") + 1];
        var output = args[Array.IndexOf(args, "--output-last-message") + 1];
        var prompt = await Console.In.ReadToEndAsync();
        if (mode == "timeout")
        {
            using var writer = File.Open(output, FileMode.Create, FileAccess.Write, FileShare.None);
            await Task.Delay(TimeSpan.FromSeconds(30));
            return;
        }
        if (mode == "auth")
        {
            Console.Error.WriteLine("401 auth rejected");
            Environment.ExitCode = 1;
            return;
        }
        var payload = mode == "invalid" ? "{" : JsonSerializer.Serialize(new GeneratedStrategy("1", "fixture CLI"));
        File.WriteAllText(output, payload);
        return;
    }

    var root = Directory.CreateTempSubdirectory("dumbtrader-evolution-").FullName;
    var originalDirectory = Directory.GetCurrentDirectory();
    var replayDatabase = args.Length is 2 or 3 && args[0] == "--replay-futures-db" ? Path.GetFullPath(args[1]) : null;
    try
    {
        Directory.SetCurrentDirectory(root);
        if (args is ["--codex-only"])
        {
            await VerifyCodexAsync(new StrategyCandidateRepository(root));
            Console.WriteLine("Codex CLI and response file sharing checks passed.");
        }
        else if (args is ["--chart-only"])
        {
            VerifyChartEventHistory();
            VerifyChartRefreshPolicy();
            await VerifyStockChartReplayAsync(root);
            VerifyStockPaper(root);
            await VerifyTickFuturesAsync(root);
            await VerifyFutureChartReplayAsync();
            await VerifyDailyBarConfirmationAsync();
            await VerifyOneMinuteChartReplayAsync();
            Console.WriteLine("Stock and futures chart replay and WPF rendering passed.");
        }
        else if (args is ["--theme-only"])
        {
            VerifyWorkspaceTheme(root);
            Console.WriteLine("Workspace theme rendering passed.");
        }
        else if (replayDatabase is null)
        {
            await RunAsync(root);
            VerifyWorkspaceTheme(root);
            Console.WriteLine("Strategy evolution checks passed.");
        }
        else await VerifyStoredFutureChartsAsync(replayDatabase, args.Length == 3 ? args[2] : null);
    }
    finally
    {
        Directory.SetCurrentDirectory(originalDirectory);
        SqliteConnection.ClearAllPools();
        Directory.Delete(root, recursive: true);
    }
}

static void VerifyWorkspaceTheme(string root)
{
    Exception? error = null;
    var thread = new Thread(() =>
    {
        try
        {
            var app = new DumbTrader.App();
            app.InitializeComponent();
            new ApplicationTheme(app, Path.Combine(root, "workspace-appearance")).Load();
            var detail = new DumbTrader.Views.OFutureDetailView();
            var detailTabs = (System.Windows.Controls.TabControl)detail.FindName("DetailTabs");
            var tabs = detailTabs.Items.Cast<System.Windows.Controls.TabItem>().ToArray();
            Check(tabs.Select(tab => tab.Header).SequenceEqual(new[] { "과거 데이터", "시뮬레이션 차트", "거래별 원장", "설정" }) &&
                detail.FindName("MainStrategySelector") is System.Windows.Controls.ComboBox &&
                detail.FindName("HistoryChart") is DumbTrader.Charts.StockChart &&
                detail.FindName("SimulationChart") is DumbTrader.Charts.StockChart &&
                tabs[2].Content is DumbTrader.Views.PerformanceLedgerPanel { CurrentRunOnly: true } &&
                tabs[3].Content is DumbTrader.Views.ManualRiskPanel { Market: "OFuture" },
                "futures detail shows script selector, replay chart, current ledger and risk settings");
            detail.DataContext = new FutureDetailThemeSample();
            detail.FontFamily = (System.Windows.Media.FontFamily)app.FindResource("AppFont");
            var details = (System.Windows.Controls.WrapPanel)detail.FindName("DetailSettings");
            var groups = details.Children.OfType<System.Windows.Controls.GroupBox>().ToArray();
            ArrangeDetail(detail, 1328);
            Check(groups.Length == 4 && groups.All(group => group.TranslatePoint(default, details).Y == 0) && details.ActualHeight <= 180,
                $"futures detail uses one compact header row at desktop width ({details.ActualHeight} px)");
            var selectorsAligned = detail.FindName("MainStrategySelector") is System.Windows.FrameworkElement;
            Check(selectorsAligned && !Descendants(groups[0]).OfType<System.Windows.Controls.TextBox>().Any(),
                "strategy selections align and the contract uses read-only text rows");
            SaveDetailPreview(details, ".futures.png");
            ArrangeDetail(detail, 860);
            Check(groups[^1].TranslatePoint(default, details).Y > groups[0].TranslatePoint(default, details).Y &&
                groups.All(group => group.TranslatePoint(default, details).X + group.ActualWidth <= details.ActualWidth + 1),
                "the futures header groups wrap without horizontal clipping at narrow widths");

            var stockDetail = new DumbTrader.Views.StockDetailView
            {
                DataContext = new StockDetailThemeSample(),
                FontFamily = detail.FontFamily
            };
            var stockSettings = (System.Windows.Controls.WrapPanel)stockDetail.FindName("DetailSettings");
            var stockGroups = stockSettings.Children.OfType<System.Windows.Controls.GroupBox>().ToArray();
            var stockStrategy = (System.Windows.Controls.GroupBox)stockDetail.FindName("StrategySettings");
            ArrangeDetail(stockDetail, 1040);
            Check(stockGroups.Length == 4 && stockGroups.All(group => group.TranslatePoint(default, stockSettings).Y == 0) && stockSettings.ActualHeight <= 150,
                $"stock detail uses one compact header row at desktop width ({stockSettings.ActualHeight} px)");
            var stockSelectors = Descendants(stockStrategy).OfType<System.Windows.Controls.ComboBox>().ToArray();
            Check(stockSelectors.Length == 1 &&
                !Descendants(stockStrategy).OfType<System.Windows.Controls.Button>().Any() &&
                !Descendants(stockGroups[0]).OfType<System.Windows.Controls.TextBox>().Any(),
                "the three stock strategy selectors align beside the read-only stock information");
            SaveDetailPreview(stockSettings, ".stocks.png");
            ArrangeDetail(stockDetail, 860);
            Check(stockGroups[^1].TranslatePoint(default, stockSettings).Y > stockGroups[0].TranslatePoint(default, stockSettings).Y &&
                stockGroups.All(group => group.TranslatePoint(default, stockSettings).X + group.ActualWidth <= stockSettings.ActualWidth + 1),
                "the stock header groups wrap without horizontal clipping at narrow widths");

            static void SaveDetailPreview(System.Windows.Controls.WrapPanel panel, string extension)
            {
                if (Environment.GetEnvironmentVariable("DUMBTRADER_THEME_PREVIEW") is not { } preview) return;
                var header = new System.Windows.Media.Imaging.RenderTargetBitmap((int)panel.ActualWidth,
                    (int)panel.ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                header.Render(panel);
                var previewEncoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                previewEncoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(header));
                using var previewStream = File.Create(Path.ChangeExtension(preview, extension));
                previewEncoder.Save(previewStream);
            }

            static void ArrangeDetail(System.Windows.FrameworkElement view, double width)
            {
                view.Measure(new System.Windows.Size(width, 650));
                view.Arrange(new System.Windows.Rect(0, 0, width, 650));
                view.UpdateLayout();
            }

            var sidebar = new DumbTrader.Views.SidebarView
            {
                DataContext = new DumbTrader.ViewModels.SidebarViewModel { SelectedIndex = 1 },
                Width = 180
            };
            var summary = new DumbTrader.Views.SummaryView();
            var cards = (System.Windows.Controls.ItemsControl)summary.FindName("AccountCards");
            summary.DataContext = new SummaryThemeSample([]);
            Check(!cards.HasItems, "summary shows no account cards before the list arrives");
            var accounts = new SummaryThemeRow[]
            {
                new("국내주식 계좌", "종합매매", "0001", [new("KRW", [new("예수금", "12,345")])]),
                new("국내선물 계좌", "선물옵션", "0002", [new("KRW", [new("증거금", "9,876")])]),
                new("해외선물 계좌", "해외선물", "0003", [new("USD", [new("예수금", "12.34")]), new("HKD", [new("예수금", "56.78")])]),
                new("기타 계좌", "기타", "0004", [])
            };
            summary.DataContext = new SummaryThemeSample(accounts);
            const double summaryWidth = 250;
            const double workspaceHeight = 700;
            summary.Measure(new System.Windows.Size(summaryWidth, workspaceHeight));
            summary.Arrange(new System.Windows.Rect(0, 0, summaryWidth, workspaceHeight));
            summary.UpdateLayout();
            var accountCards = Enumerable.Range(0, accounts.Length)
                .Select(index => cards.ItemContainerGenerator.ContainerFromIndex(index) as System.Windows.FrameworkElement).ToArray();
            Check(cards.Items.Count == accounts.Length && accountCards.All(card => card is { ActualHeight: > 0 }) &&
                accountCards[1]!.TranslatePoint(new System.Windows.Point(), accountCards[0]!).Y >= accountCards[0]!.ActualHeight,
                "all session accounts appear in individual stacked cards");
            var rendered = Descendants(summary).ToArray();
            Check(!rendered.OfType<System.Windows.Controls.PasswordBox>().Any() &&
                rendered.OfType<System.Windows.Controls.TextBlock>().Where(block => block.Text is "USD" or "HKD").Count() == 2,
                "account cards show every returned currency without password controls");

            static IEnumerable<System.Windows.DependencyObject> Descendants(System.Windows.DependencyObject root)
            {
                for (var index = 0; index < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); index++)
                {
                    var child = System.Windows.Media.VisualTreeHelper.GetChild(root, index);
                    yield return child;
                    foreach (var descendant in Descendants(child)) yield return descendant;
                }
            }

            var dashboard = new DumbTrader.Views.StockDashboardView
            {
                DataContext = new WorkspaceThemeSample()
            };
            var main = new System.Windows.Controls.DockPanel();
            summary.Width = summaryWidth;
            System.Windows.Controls.DockPanel.SetDock(summary, System.Windows.Controls.Dock.Right);
            main.Children.Add(summary);
            main.Children.Add(dashboard);
            var layout = new System.Windows.Controls.DockPanel
            {
                Background = (System.Windows.Media.Brush)app.FindResource("Brush.Background")
            };
            System.Windows.Controls.DockPanel.SetDock(sidebar, System.Windows.Controls.Dock.Left);
            layout.Children.Add(sidebar);
            layout.Children.Add(main);
            var size = new System.Windows.Size(1200, workspaceHeight);
            layout.Measure(size);
            layout.Arrange(new System.Windows.Rect(size));
            layout.UpdateLayout();
            var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(1200, 700, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            bitmap.Render(layout);
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
            var path = Environment.GetEnvironmentVariable("DUMBTRADER_THEME_PREVIEW") ?? Path.Combine(root, "workspace-theme.png");
            using var stream = File.Create(path);
            encoder.Save(stream);
            Check(stream.Length > 0, "the shared theme renders the workspace without a broker connection");
        }
        catch (Exception ex) { error = ex; }
    });
    thread.SetApartmentState(ApartmentState.STA);
    thread.Start();
    thread.Join();
    if (error is not null) throw new InvalidOperationException("Workspace theme rendering failed.", error);
}

static async Task VerifyStoredFutureChartsAsync(string path, string? symbol)
{
    var factory = new ReadOnlyReplayDbFactory(path);
    var service = new OFutureStrategyService(factory, new LoggingService());
    var simulator = new OFutureSimulationService(factory, service);
    var start = new DateTime(2000, 1, 1);
    await using var db = factory.CreateDbContext();
    var contracts = await db.OFutureContracts.AsNoTracking().Where(contract => symbol == null || contract.Symbol == symbol)
        .OrderBy(contract => contract.Symbol).ToListAsync();
    var tested = 0;
    foreach (var contract in contracts)
    {
        var interval = contract.Symbol == "HBIX26" ? 10 : 0;
        var script = $"{(interval == 0 ? "daily" : "minute10")}_{contract.Symbol}.cs";
        if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "strategy", "ofuture", script))) continue;
        var assignment = new OFutureStrategyAssignment { Contract = contract, MainStrategyPath = script };
        var result = await simulator.RunAsync(assignment, 1_000_000, start, interval, 1);
        var bars = result.ChartBars.ToDictionary(bar => bar.Timestamp);
        Check(result.ChartBars.Count == result.BarsProcessed, $"{contract.Symbol}: snapshot covers every processed bar");
        var signals = result.ChartEvents.Where(e => e.Kind == OFutureChartEventKind.Signal).ToDictionary(e => e.Id);
        var fills = result.ChartEvents.Where(e => e.Kind != OFutureChartEventKind.Signal).ToArray();
        Check(signals.Values.All(signal => bars[signal.Timestamp].Close == signal.Price), $"{contract.Symbol}: signal uses decision-bar close");
        var nextBars = result.ChartBars.Zip(result.ChartBars.Skip(1))
            .ToDictionary(pair => pair.First.Timestamp, pair => pair.Second);
        Check(fills.All(fill => fill.SignalId is { } id && signals.TryGetValue(id, out var signal)
                && nextBars.TryGetValue(signal.Timestamp, out var next) && next.Timestamp == fill.Timestamp && next.Open == fill.Price),
            $"{contract.Symbol}: fill uses the next candle's open");
        Check(fills.Count(e => e.Kind == OFutureChartEventKind.Entry) == result.EntryCount
            && fills.Count(e => e.Kind == OFutureChartEventKind.Exit) == result.ExitCount,
            $"{contract.Symbol}: fill markers match ledger totals");
        Console.WriteLine($"{contract.Symbol} | period={interval} | candles={bars.Count} | signals={signals.Count} | fills={fills.Length}");
        tested++;
    }
    Check(tested > 0, "at least one stored futures contract was replayed");
    Console.WriteLine($"Stored futures replay checks passed ({tested} contracts).");
}

static async Task RunAsync(string root)
{
    await VerifyFuturePreviewAsync(root);
    await VerifyStockStrategyQueueAsync();
    VerifyOpeningRangeStrategy();
    await VerifyStockOrderLedgerAsync();
    VerifyChartRefreshPolicy();
    VerifyStockSummaryResponse();
    VerifyMinuteChartRange();
    await VerifyStockMinuteRetentionAsync();
    VerifyChartEventHistory();
    await VerifyStockChartReplayAsync(root);
    VerifyStockPaper(root);
    await VerifyTickFuturesAsync(root);
    await VerifyFutureChartReplayAsync();
    await VerifyDailyBarConfirmationAsync();
    await VerifyOneMinuteChartReplayAsync();
    VerifyStockStrategyContextIsolation(root);
    var compiler = new StrategyCompiler();
    var input = new double[14];
    input[3] = 50;
    var signal = compiler.Compile("(Close > 42 ? (1 / 2) * 2 : 0, State + 1)")(input);
    Check(signal is { Action: StrategyAction.Buy, QuantityHint: 1, StrategyState: 1 }, "restricted signal contract");
    foreach (var code in new[] { """System.IO.File.ReadAllText("x")""", "1; return 2", "Close + true",
        "Close > 3", "#if true\n1\n#endif", "1e999", "new System.Random().Next()" })
        Throws<InvalidOperationException>(() => compiler.Compile(code), code);
    Throws<InvalidOperationException>(() => compiler.Compile("1 / 0")(input), "nonfinite runtime result");
    Throws<InvalidOperationException>(() => compiler.Compile("1.5")(input), "fractional quantity");

    var repository = new StrategyCandidateRepository(Path.Combine(root, "versions"));
    var options = new StrategyEvolutionOptions
    {
        Costs = new(Commission: 1, SlippageTicks: 1),
        MinPaperHours = 1, MinPaperTrades = 2, MinTradesPerWindow = 2,
        MaxQuoteAgeSeconds = 60, CliPath = Path.Combine(root, "missing.exe")
    };
    repository.SaveOptions(options);
    var factory = new TestDbFactory();
    var instrument = new StrategyInstrument("FIXTURE", "USD", 1, 1, 100);
    var start = new DateTime(2024, 1, 1, 9, 0, 0);
    await using (var db = factory.CreateDbContext())
    {
        db.EnsureCreatedAndExtended();
        for (var i = 0; i <= 300; i++)
        {
            var time = start.AddMinutes(i);
            var price = i % 2 == 0 ? 100 : 120;
            db.OFutureMinuteBars.Add(new OFutureMinuteBar
            {
                Symbol = instrument.Symbol, IntervalMinutes = 1,
                TradeDate = time.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
                TradeTime = time.ToString("HHmmss", CultureInfo.InvariantCulture),
                Open = price, High = price, Low = price, Close = price, Volume = 1
            });
            if (i < 180)
                db.StockChartDatas.Add(new StockChartData
                {
                    shcode = "123456", date = start.AddDays(i).ToString("yyyyMMdd", CultureInfo.InvariantCulture),
                    open = price, high = price, low = price, close = price, jdiff_vol = 1
                });
        }
        await db.SaveChangesAsync();
    }
    var store = new OFutureChartStoreService(factory);
    var latestMinute = await store.ReadLatestMinuteBarAsync(instrument.Symbol);
    Check(latestMinute?.TradeTime == "140000", "chart cache reads newest saved minute");
    var cached = new OFutureMinuteBar
    {
        Symbol = "CACHE", IntervalMinutes = 1, TradeDate = "20241117", TradeTime = "095900",
        Open = 100, High = 100, Low = 100, Close = 100, Volume = 1, ReceivedAtUtc = DateTime.UtcNow
    };
    await store.UpsertMinuteBarsAsync([cached]);
    cached.Close = cached.High = 102;
    cached.Volume = 3;
    cached.ReceivedAtUtc = cached.ReceivedAtUtc.AddSeconds(1);
    await store.UpsertMinuteBarsAsync([cached]);
    var cacheDay = new DateTime(2024, 11, 17);
    await store.RebuildTenMinuteBarsAsync(cached.Symbol, cacheDay, cacheDay);
    Check((await store.ReadMinuteBarsAsync(cached.Symbol, 1, cacheDay, cacheDay)).Single().Close == 102
        && (await store.ReadMinuteBarsAsync(cached.Symbol, 10, cacheDay, cacheDay)).Single() is
            { Close: 102, TradeTime: "095000", Volume: 3 }, "incremental minute upsert and local ten-minute rebuild");
    var snapshots = new MarketSnapshotBuilder(factory);
    var evaluation = new StrategyEvaluationService();
    var generator = new FixtureGenerator();
    using var coordinator = new StrategyEvolutionCoordinator(repository, snapshots, generator, compiler, evaluation);
    var candidate = (await coordinator.RunAsync(instrument, 1, start))!;
    Check(candidate.Status == CandidateStatus.Evaluated, candidate.FailureReason ?? "accepted candidate");
    var snapshot = repository.ReadSnapshot(candidate.Id);
    Check(snapshot.Bars.Length == 300 && snapshot.Bars[^1].Time == start.AddMinutes(299), "snapshot excludes latest bucket");
    var validationStart = snapshot.Bars[StrategyEvaluationService.TrainingEnd(snapshot.Bars.Length)].Time;
    Check(!generator.Prompt!.Contains(validationStart.ToString("s"), StringComparison.Ordinal), "holdout absent from prompt");
    Check(snapshot.Bars.Length > 150 && candidate.Evaluation!.Windows.Count == 4, "four chronological windows");
    var replayWindows = repository.ReadEvaluationReplay(candidate.Id);
    Check(replayWindows.Count == candidate.Evaluation!.Windows.Count &&
        replayWindows.Sum(w => w.Points.Count) == snapshot.Bars.Length, "each evaluated canonical candidate bar is retained once");
    foreach (var window in candidate.Evaluation.Windows)
    {
        var replay = replayWindows.Single(w => w.Name == window.Name);
        var chart = EvolutionChartDataAdapter.Create(candidate, snapshot, window, replay);
        Check(chart.Bars.Count == window.Bars && chart.Bars[0].Key.StartTime == window.From
            && chart.Bars[^1].Key.StartTime == window.Through && chart.Traces.Count == window.Bars * 2,
            "a selected window displays only eligible snapshot bars with observed averages");
        var barByKey = chart.Bars.ToDictionary(bar => bar.Key);
        Check(chart.Markers.Count(m => m.Kind == ChartMarkerKind.Entry) == window.Candidate.Entries
            && chart.Markers.Count(m => m.Kind == ChartMarkerKind.Exit) == window.Candidate.Trades
            && chart.Markers.All(m => m.Price == (m.Kind is ChartMarkerKind.Entry or ChartMarkerKind.Exit
                ? barByKey[m.Key].Open : barByKey[m.Key].Close) && m.Strategy == candidate.Id.ToString()),
            "window fill markers match its actual ledger, decision markers use the decision close");
    }
    Check(repository.ReadEvaluationReplay(Guid.NewGuid()).Count == 0, "candidates without old chart artifacts remain readable");
    var expected = evaluation.Evaluate(snapshot, compiler.Compile(repository.ReadCode(candidate)),
        compiler.Compile(snapshot.ChampionCode), CancellationToken.None);
    Check(JsonSerializer.Serialize(expected) == JsonSerializer.Serialize(candidate.Evaluation), "deterministic replay");
    Check(expected.Windows.All(window => window.Candidate.NetProfit < window.Candidate.GrossProfit
        && window.DoubleCostProfit <= window.Candidate.NetProfit), "commission and slippage applied");
    var duplicate = (await coordinator.RunAsync(instrument, 1, start))!;
    Check(duplicate.Status == CandidateStatus.Rejected && duplicate.Evaluation!.Windows.Count == 3, "fresh holdout required");
    generator.Code = "Close && Volume";
    var invalid = (await coordinator.RunAsync(instrument, 1, start))!;
    Check(invalid.Status == CandidateStatus.Rejected && invalid.FailureReason!.Contains("CS0019"), "compiler diagnostics recorded");
    generator.Code = "Close > 110 ? 1 : -1";

    var stock = MarketSnapshotBuilder.Stock(new StockInfo { shcode = "123456", gubun = "2" });
    var stockResult = (await coordinator.RunAsync(stock, 0, start))!;
    Check(stockResult.Evaluation?.Windows[0].Candidate.TotalCosts > 0, "stock fees and taxes");
    var stockNonRecommended = (await coordinator.RunAsync(stock, 0, start))!;
    Check(stockNonRecommended.Status == CandidateStatus.Rejected && stockNonRecommended.CanStartPaper(),
        "previously rejected stock evaluation remains selectable for paper");
    var missing = (await coordinator.RunAsync(instrument with { Symbol = "MISSING" }, 1, start))!;
    Check(missing.Status == CandidateStatus.Rejected && missing.FailureReason!.Contains("현재 0개"),
        "empty data cannot generate a futures preview");
    await VerifyCodexAsync(repository);

    generator.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
    using (var token = new CancellationTokenSource())
    {
        var pending = coordinator.RunAsync(instrument, 1, start, cancellationToken: token.Token);
        await generator.Hold.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await ThrowsAsync<InvalidOperationException>(() => coordinator.RunAsync(instrument, 1, start), "duplicate runs");
        token.Cancel();
        Check((await pending)!.Status == CandidateStatus.Rejected, "cancelled generation");
    }
    generator.Hold = null;

    var clock = new TestClock(new DateTimeOffset(2025, 4, 10, 9, 0, 0, TimeSpan.Zero));
    using (var paper = new PaperTradingService(repository, compiler, new RiskGate(), clock))
    {
        Throws<InvalidOperationException>(() => paper.Start(invalid.Id), "compile failure cannot enter paper trading");
        Throws<InvalidOperationException>(() => paper.Start(duplicate.Id), "futures evaluation gate");
        paper.Start(stockNonRecommended.Id);
        Check(repository.Get(stockNonRecommended.Id) is { Status: CandidateStatus.Paper, FailureReason: not null },
            "paper start preserves the stock evaluation failure");
        Check(repository.Active(stock.Market, stock.Symbol) is null, "paper start does not switch the active stock version");
        Throws<InvalidOperationException>(() => paper.Approve(stockNonRecommended.Id), "stock paper approval still needs samples");
        paper.Stop(stock.Market, stock.Symbol);
        paper.Start(stockNonRecommended.Id);
        paper.Stop(stock.Market, stock.Symbol);
        coordinator.Reject(stockNonRecommended.Id);
        Throws<InvalidOperationException>(() => paper.Start(stockNonRecommended.Id), "manually rejected stock cannot restart paper");

        var activatedMarkers = new List<OFutureChartEvent>();
        var activeTraces = new List<StrategyTraceFrame>();
        paper.ActiveSignal += (_, decision) =>
        {
            if (decision.ChartTrace is { } trace) activeTraces.Add(trace);
        };
        paper.ActiveFutureChartEvent += (_, marker) => activatedMarkers.Add(marker);
        paper.Start(candidate.Id);
        Throws<InvalidOperationException>(() => paper.Approve(candidate.Id), "insufficient paper sample");
        Throws<InvalidOperationException>(() => paper.Activate(candidate.Id, false), "activation requires approval");
        using (var competing = new PaperTradingService(repository, compiler, new RiskGate(), clock))
            Throws<InvalidOperationException>(() => competing.Start(candidate.Id), "exclusive paper session");
        for (var i = 0; i <= 64; i++)
        {
            Feed(paper, clock, instrument.Symbol, i % 2 == 0 ? 100 : 120);
            var report = paper.Current(instrument.Market, instrument.Symbol);
            if (i >= 60 && report?.Candidate is { HasPosition: false, Trades: >= 2 }) break;
        }
        var paperResult = paper.Current(instrument.Market, instrument.Symbol);
        Check(paperResult?.Candidate.NetProfit > 0,
            $"next-bucket paper fills (report: {paperResult}, stop: {repository.Get(candidate.Id)?.Paper?.StopReason})");
        await VerifyPaperReportFileSharingAsync(repository, paperResult!);
        Check(activatedMarkers.Count == 0, "candidate-only paper sessions do not emit active chart markers");
        Check(activeTraces.Count == 0, "candidate-only sessions do not publish active strategy traces");
        clock.Now = clock.Now.AddSeconds(-30);
        paper.Approve(candidate.Id);
        Check(paper.Activate(candidate.Id, false)?.Status == CandidateStatus.Active, "explicit signal activation");
        clock.Now = clock.Now.AddSeconds(30);
        Feed(paper, clock, instrument.Symbol, 100);
        Feed(paper, clock, instrument.Symbol, 120);
        Feed(paper, clock, instrument.Symbol, 100);
        Check(activatedMarkers.Count == 2 && activatedMarkers[0].Kind == OFutureChartEventKind.Signal
            && activatedMarkers[1].Kind == OFutureChartEventKind.Entry
            && activatedMarkers[1].SignalId == activatedMarkers[0].Id
            && activatedMarkers[0].Timestamp < activatedMarkers[1].Timestamp
            && activatedMarkers.All(marker => marker.Source == "페이퍼" && marker.Strategy == candidate.Id.ToString()),
            "active candidate publishes one decision and its confirmed paper position change");
        Check(activeTraces.Count == 1 && activeTraces[0].Strategy == candidate.Id.ToString()
            && activeTraces[0].Timestamp == activatedMarkers[0].Timestamp
            && activeTraces[0].IntervalMinutes == activatedMarkers[0].IntervalMinutes
            && activeTraces[0].Values.Count == 2 && activeTraces[0].Values.All(v => v.Value > 0),
            "active evaluation publishes its actual fast and slow inputs on the decision bar");
        Throws<InvalidOperationException>(() => paper.Activate(candidate.Id, true), "open virtual position blocks switching");
    }

    var reopened = new StrategyCandidateRepository(repository.Root);
    Check(reopened.Active(instrument.Market, instrument.Symbol)?.Id == candidate.Id, "active pointer persisted");
    using (var recovered = new PaperTradingService(reopened, compiler, new RiskGate(), clock))
    {
        Throws<InvalidOperationException>(() => recovered.Activate(candidate.Id, true), "open position restored after restart");
        var now = clock.GetUtcNow().UtcDateTime;
        recovered.OnTrade(instrument.Market, instrument.Symbol, now, now.AddMinutes(-5), 110, 1);
        Check(reopened.Active(instrument.Market, instrument.Symbol) is null
            && reopened.Get(candidate.Id).Status == CandidateStatus.RolledBack, "stale quote automatically rolls back");
    }

    File.AppendAllText(repository.CodePath(candidate), " + 1");
    Throws<InvalidOperationException>(() => repository.ReadCode(candidate), "code checksum");
    var risk = new RiskGate();
    Check(risk.CheckQuote(options with { KillSwitch = true }, clock.GetUtcNow().UtcDateTime, clock.GetUtcNow().UtcDateTime, 100) is not null,
        "kill switch");
    Check(risk.CheckLimits(instrument, options, 2, 0, 0) is not null
        && risk.CheckLimits(instrument, options, 1, -options.DailyLossLimit, 0) is not null, "position and loss limits");
    var sessionOptions = options with { FuturesSessionHoursKorea = new(new(9, 0), new(17, 0)) };
    var regular = new DateTime(2025, 4, 10, 3, 0, 0, DateTimeKind.Utc);
    Check(risk.FeedTimedOut(instrument, sessionOptions, regular, regular.AddMinutes(-2))
        && !risk.FeedTimedOut(instrument, sessionOptions, regular.AddHours(7), regular), "session-aware feed timeout");
}

static async Task VerifyCodexAsync(StrategyCandidateRepository repository)
{
    var cli = new CodexStrategyGenerator(repository);
    var jobs = Path.Combine(repository.Root, "jobs");
    string Response(Guid id) => Path.Combine(jobs, id.ToString("N"), "response.json");
    var options = new StrategyEvolutionOptions
    {
        CliPath = Path.Combine(AppContext.BaseDirectory, "StrategyEvolution.Tests.exe"),
        WorkRoot = jobs, Model = "ok", TimeoutSeconds = 10
    };
    await ThrowsAsync<System.ComponentModel.Win32Exception>(() => cli.GenerateAsync(Guid.NewGuid(), "test",
        options with { CliPath = Path.Combine(repository.Root, "missing.exe") }, CancellationToken.None), "missing CLI");
    var cliId = Guid.NewGuid();
    var result = await cli.GenerateAsync(cliId, "test", options, CancellationToken.None);
    Check(result.Code == "1" && repository.ReadArtifact(cliId, "codex-run.json").Contains("ExitCode"), "CLI contract and log");
    Check(!File.Exists(Response(cliId)), "successful CLI response is removed");
    var lockedPath = Response(cliId);
    await File.WriteAllTextAsync(lockedPath, "test");
    Task<string> retry;
    using (File.Open(lockedPath, FileMode.Open, FileAccess.Write, FileShare.None))
    {
        using var stopRead = new CancellationTokenSource();
        var cancelledRead = CodexStrategyGenerator.ReadResponseAsync(lockedPath, 4, stopRead.Token);
        stopRead.Cancel();
        await ThrowsAsync<OperationCanceledException>(() => cancelledRead, "cancel a locked response read");
        retry = CodexStrategyGenerator.ReadResponseAsync(lockedPath, 4, CancellationToken.None);
        Check(!retry.IsCompleted, "reading waits for the file lock");
    }
    Check(await retry == "test", "temporary sharing violation is retried");
    await ThrowsAsync<InvalidOperationException>(() => CodexStrategyGenerator.ReadResponseAsync(lockedPath, 3,
        CancellationToken.None), "response size limit still applies");
    await ThrowsAsync<InvalidOperationException>(() => cli.GenerateAsync(Guid.NewGuid(), "test",
        options with { Model = "invalid" }, CancellationToken.None), "CLI invalid output");
    await ThrowsAsync<InvalidOperationException>(() => cli.GenerateAsync(Guid.NewGuid(), "test",
        options with { Model = "auth" }, CancellationToken.None), "CLI authentication failure");

    var timeoutId = Guid.NewGuid();
    await ThrowsAsync<TimeoutException>(() => cli.GenerateAsync(timeoutId, "test",
        options with { Model = "timeout", TimeoutSeconds = 2 }, CancellationToken.None), "CLI deadline");
    Check(!File.Exists(Response(timeoutId)), "timeout releases and removes the open response");
    using var cancel = new CancellationTokenSource();
    var cancelId = Guid.NewGuid();
    var pending = cli.GenerateAsync(cancelId, "test", options with { Model = "timeout" }, cancel.Token);
    while (!pending.IsCompleted && !File.Exists(Response(cancelId))) await Task.Delay(10);
    cancel.Cancel();
    await ThrowsAsync<OperationCanceledException>(() => pending, "CLI cancelled while writing");
    Check(!File.Exists(Response(cancelId)), "cancellation releases and removes the open response");

    foreach (var model in new[] { "ok", "invalid" })
    {
        var id = Guid.NewGuid();
        FileStream? reader = null;
        try
        {
            // Hold the file across cleanup, permitting reads but denying deletion.
            var response = await cli.ExecuteAsync<GeneratedStrategy>(id, "test", options with { Model = model },
                null, "{}", 65536, _ => true, CancellationToken.None,
                responseObserved: _ => reader = File.Open(Response(id), FileMode.Open, FileAccess.Read, FileShare.Read));
            Check(model == "ok" && response.Code == "1", "locked response preserves the CLI result");
        }
        catch (InvalidOperationException ex) when (model == "invalid" && ex.Message.Contains("JSON")) { }
        finally { reader?.Dispose(); }
        Check(reader != null, "response was locked before cleanup");
        using var log = JsonDocument.Parse(repository.ReadArtifact(id, "codex-run.json"));
        Check(log.RootElement.GetProperty("ResponseCleanupError").ValueKind == JsonValueKind.Number &&
            log.RootElement.GetProperty("Outcome").GetString() == (model == "ok" ? "성공" : "잘못된 JSON 응답"),
            "the cleanup error is recorded separately from the original outcome");
    }
}

static async Task VerifyFuturePreviewAsync(string root)
{
    var factory = new TestDbFactory();
    await using (var db = factory.CreateDbContext())
    {
        db.EnsureCreatedAndExtended();
        db.OFutureDailyBars.Add(new OFutureDailyBar
        {
            Symbol = "PREVIEW", TradeDate = "20260105", SourceTrCode = "o3108", QueryType = "0",
            Open = 100, High = 103, Low = 99, Close = 102, Volume = 10
        });
        await db.SaveChangesAsync();
    }
    var futureCodeDirectory = Path.Combine(root, "strategy", "ofuture");
    var repository = new StrategyCandidateRepository(Path.Combine(root, "preview-versions"), futureCodeDirectory);
    var compiler = new StrategyCompiler();
    var snapshots = new MarketSnapshotBuilder(factory);
    using var coordinator = new StrategyEvolutionCoordinator(repository, snapshots,
        new FixtureGenerator { Code = "1" }, compiler, new StrategyEvaluationService());
    var instrument = MarketSnapshotBuilder.Instrument(new OFutureContract
    {
        Symbol = "PREVIEW", Name = "미니/원유", CurrencyCode = "USD", TickSize = 1, TickValue = 1, OpeningMargin = 100
    });
    var candidate = await coordinator.RunAsync(instrument, 0, new DateTime(2026, 1, 1));
    Check(candidate is { Status: CandidateStatus.Preview, Evaluation: null }
        && repository.ReadSnapshot(candidate.Id).Bars.Length == 1,
        "one completed futures candle generates a preview without evaluation");
    var timestamp = candidate!.CreatedAtUtc.ToLocalTime().ToString("yyyyMMdd_HHmmss_fffffff", CultureInfo.InvariantCulture);
    var codePath = Path.Combine(futureCodeDirectory, $"미니_원유_{timestamp}.cs");
    Check(repository.CodePath(candidate) == codePath && File.ReadAllText(codePath) == "1"
        && new StrategyCandidateRepository(repository.Root, futureCodeDirectory).ReadCode(repository.Get(candidate.Id)) == "1",
        "futures candidate code uses the contract name and stored creation time and is readable after reopening");
    File.AppendAllText(codePath, " + 1");
    Throws<InvalidOperationException>(() => repository.ReadCode(candidate), "relocated code is checked for changes");
    File.WriteAllText(codePath, "1");
    var previousCandidate = candidate with { CodeFileName = null };
    var previousPath = Path.Combine(futureCodeDirectory, $"candidate-{candidate.Id:N}.cs");
    File.Move(codePath, previousPath);
    Check(repository.ReadCode(previousCandidate) == "1", "GUID-named futures candidate files are still readable");
    File.Move(previousPath, Path.Combine(repository.DirectoryFor(candidate.Id), "candidate.cs"));
    Check(repository.ReadCode(previousCandidate) == "1", "futures candidate code in the previous location is still readable");
    using var paper = new PaperTradingService(repository, compiler, new RiskGate());
    Throws<InvalidOperationException>(() => paper.Start(candidate!.Id), "preview cannot enter paper trading");
    Throws<InvalidOperationException>(() => paper.Activate(candidate!.Id, false), "preview cannot activate");
}

static async Task VerifyStockStrategyQueueAsync()
{
    var work = new StockStrategyWorkQueue(_ => { });
    var order = new List<int>();
    using var release = new ManualResetEventSlim();
    var first = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
    var anotherSymbol = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var last = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    // The real caller is the UI thread. A pool thread could be reused after the test awaits,
    // even when the work was correctly queued.
    var caller = new Thread(() =>
    {
        try
        {
            work.Enqueue("005930", () =>
            {
                first.SetResult(Environment.CurrentManagedThreadId);
                if (release.Wait(TimeSpan.FromSeconds(10))) order.Add(1);
            });
            work.Enqueue("005930", () => order.Add(2));
            work.Enqueue("005930", () => { order.Add(3); last.SetResult(); });
            work.Enqueue("000660", () => anotherSymbol.SetResult());
        }
        catch (Exception ex) { first.TrySetException(ex); }
    }) { IsBackground = true };
    caller.Start();
    try
    {
        Check(await first.Task.WaitAsync(TimeSpan.FromSeconds(10)) != caller.ManagedThreadId,
            "strategy evaluation is dispatched to a worker");
        await anotherSymbol.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Check(!last.Task.IsCompleted, "one symbol cannot overtake its own blocked work");
    }
    finally { release.Set(); }
    await last.Task.WaitAsync(TimeSpan.FromSeconds(10));
    Check(order.SequenceEqual(new[] { 1, 2, 3 }), "strategy ticks retain order within each symbol");
}

static void VerifyStockStrategyContextIsolation(string root)
{
    var script = Path.Combine(root, "context-fixture.cs");
    File.WriteAllText(script, """
        var count = Context.TryGetValue("count", out var previous) ? (int)previous + 1 : 1;
        Context["count"] = count;
        return new ScriptResult(true, "HOLD", count);
        """);
    var log = new LoggingService();
    var strategy = new StrategyService(new TestDbFactory(), log, null!);
    var assignment = new StrategyStockInfo
    {
        Stock = new StockInfo { shcode = "CTXFIX" },
        Strategy = new StrategyInfo { MainStrategyPath = script }
    };
    strategy.StrategyStocks.Add(assignment);
    var quote = new RealS3_K3_Data { shcode = assignment.Stock.shcode, price = 100 };
    var first = new Dictionary<string, object>();
    var second = new Dictionary<string, object>();
    Check(strategy.RunWithResult(quote, false, 0).MainResult?.Count == 1,
        $"live script state begins independently ({string.Join(" / ", log.Logs)})");
    Check(strategy.RunSimulationStep(assignment, quote, 1000, first).MainResult?.Count == 1
        && strategy.RunSimulationStep(assignment, quote, 1000, second).MainResult?.Count == 1,
        "parallel simulation runs do not inherit each other's script context");
    Check(strategy.RunSimulationStep(assignment, quote, 1000, first).MainResult?.Count == 2
        && strategy.RunWithResult(quote, false, 0).MainResult?.Count == 2,
        "live and simulation retain only their respective histories");
}

static void VerifyOpeningRangeStrategy()
{
    var open = new DateTime(2026, 11, 18, 9, 0, 0);
    foreach (var settings in new[] { (5, .001, .012, .024, .014), (10, .002, .017, .034, .019) })
    {
        var (minutes, buffer, stop, target, trail) = settings;
        var state = new Dictionary<string, object>();
        ScriptResult Tick(int offset, long price, long high = 200_000) =>
            StockOpeningRangeStrategy.EvaluateTick(state, open.AddMinutes(offset), price, high, minutes, buffer, stop, target, trail);
        Check(Tick(minutes - 1, 198_000).Message == "HOLD", "opening range does not enter before its lock");
        var waiting = Tick(minutes, 200_000, 201_000);
        Check(waiting.Message == "HOLD" && waiting.StockPriceLevels.Single().Price > 200_000,
            "the signal displays the locked opening-range breakout");
        var entry = Tick(minutes + 1, 201_000);
        Check(entry.Message == "BUY" && entry.Traces.Single(v => v.Kind == StrategyTraceKind.Condition).Value == 201_000
            && waiting.Traces.Single(v => v.Kind == StrategyTraceKind.Condition).Value == null
            && waiting.Traces.Single(v => v.Kind == StrategyTraceKind.Step).Value == waiting.StockPriceLevels.Single().Price
            && waiting.Traces.Single(v => v.Kind == StrategyTraceKind.Band).Value == 1,
            "The breakout marker appears only at the observed crossing and the HOLD level matches the live decision.");
        state["HasPosition"] = true;
        var holding = Tick(minutes + 2, 206_000);
        Check(holding.Traces.Single(v => v.Series == "추적 손절가").Value == holding.StockPriceLevels.First().Price
            && holding.Traces.Single(v => v.Kind == StrategyTraceKind.Band).Value == 0,
            "The in-position stop and entry-permission shading use the very same evaluation.");
        Check(holding.Message == (minutes == 5 ? "SELL" : "HOLD"),
            "the two symbols use different take-profit thresholds");
        Check(Tick(minutes + 3, 196_000).Message == "SELL", "decline below the risk threshold exits");
        Check(Tick(375, 202_000).Message == "SELL", "the end of the holding window exits");
    }
}

static async Task VerifyStockOrderLedgerAsync()
{
    var factory = new TestDbFactory();
    await using (var db = factory.CreateDbContext()) db.EnsureCreatedAndExtended();
    var ledger = new StockLiveOrderLedger(factory);
    var order = new StockLiveOrder
    {
        IntentId = Guid.NewGuid(), Account = "12345678901", TradeDate = "20261118",
        Symbol = "005930", Strategy = "test", Side = "BUY", Quantity = 5, LimitPrice = 100
    };
    Check(await ledger.ReserveAsync(order), "live intent is durably reserved before transmission");
    Check(!await ledger.ReserveAsync(order), "a duplicate live intent cannot be reserved");
    var fill = new StockBrokerOrderEvent(order.Account, order.TradeDate, "SC1", 10, 0, 100, 2, 99);
    await ledger.RecordBrokerEventAsync(fill);
    await ledger.RecordBrokerEventAsync(fill);
    await ledger.ConfirmSubmissionAsync(order.IntentId, 10);
    await ledger.RecordBrokerEventAsync(fill with { Code = "SC0", ExecutionNumber = 0 });
    await using (var db = factory.CreateDbContext())
    {
        var partial = await db.StockLiveOrders.SingleAsync(row => row.IntentId == order.IntentId);
        Check(partial.State == StockLiveOrderState.PartiallyFilled && partial.FilledQuantity == 2 && partial.AverageFillPrice == 99,
            "an early duplicated fill is reconciled once and a late acknowledgement does not regress status");
    }
    await ledger.RecordBrokerEventAsync(fill with { Code = "SC3", OrderNumber = 11, OriginalOrderNumber = 10, Quantity = 3 });
    await using (var db = factory.CreateDbContext())
    {
        var cancelled = await db.StockLiveOrders.SingleAsync(row => row.IntentId == order.IntentId);
        Check(cancelled.State == StockLiveOrderState.Cancelled && cancelled.FilledQuantity == 2 && cancelled.CancelledQuantity == 3,
            "cancelling the remaining quantity preserves confirmed fills");
    }
    var uncertain = new StockLiveOrder { IntentId = Guid.NewGuid(), Account = order.Account,
        TradeDate = order.TradeDate, Symbol = order.Symbol, Side = "BUY", Quantity = 1, LimitPrice = 100 };
    Check(await ledger.ReserveAsync(uncertain), "a terminal order permits a new intent");
    await ledger.ConfirmSubmissionAsync(uncertain.IntentId, null);
    var afterRestart = new StockLiveOrderLedger(factory);
    Check(!await afterRestart.ReserveAsync(new StockLiveOrder { IntentId = Guid.NewGuid(), Account = order.Account,
        TradeDate = order.TradeDate, Symbol = order.Symbol }), "ambiguous submission blocks replacement after restart");
}

static async Task VerifyStockMinuteRetentionAsync()
{
    var factory = new TestDbFactory();
    await using var db = factory.CreateDbContext();
    db.EnsureCreatedAndExtended();
    var store = new StockMinuteBarStore(factory);
    var date = new DateTime(2026, 11, 18);
    var live = new StockMinuteBar("005930", "20261118", "0900", 100, 104, 100, 103, 10, false);
    var server = live with { Open = 99, Low = 99, Close = 102, Volume = 12, IsServer = true };
    var retained = live with { TradeDate = "20261112" };
    await store.SaveAsync([live, retained, live with { TradeDate = "20261111" }], date.AddDays(-1), false);
    await store.SaveAsync([server], date, true);
    await store.SaveAsync([live with { Close = 104 }], date, false);
    var rows = await store.ReadAsync(live.Symbol, date);
    Check(rows.SequenceEqual(new[] { retained, server }), "stock minute correction wins over later live updates and retains seven calendar dates");
    Check(await db.StockMinuteBars.CountAsync() == 2, "expired stock minute data is physically deleted");
}

static void VerifyChartEventHistory()
{
    var night = new DateTime(2026, 11, 17, 23, 59, 59);
    var midnight = night.AddSeconds(1);
    Check(ChartEventAdapter.BucketStart(night, 10) == night.Date.AddHours(23).AddMinutes(50)
        && ChartEventAdapter.BucketStart(midnight, 10) == midnight
        && ChartEventAdapter.BucketStart(night, 1) == night.AddSeconds(-59),
        "marker mapping keeps exchange dates and minute buckets across midnight");
    var history = new OFutureChartEventHistory();
    var time = new DateTime(2026, 11, 17, 13, 0, 0, DateTimeKind.Utc);
    history.StartSession(time);
    var replay = Enumerable.Range(0, 4000).Select(index =>
        new OFutureChartEvent(Guid.NewGuid(), time, 100, 1, "BUY", OFutureChartEventKind.Signal,
            index % 2 == 0 ? "HBIX26" : "CUSZ26", "fixture", "실시간")).ToArray();
    foreach (var item in replay)
    {
        Check(history.Add(item, time), "distinct ticks in one second remain distinct");
        Check(!history.Add(item, time), "duplicate chart delivery is ignored");
    }
    Check(history.ForSymbol("hbix26").SequenceEqual(replay.Skip(2000).Where(e => e.Symbol == "HBIX26")),
        "chart history is bounded and restores only the selected contract in order");
    history.StartSession(time.AddSeconds(1));
    Check(!history.ForSymbol("HBIX26").Any() && !history.Add(replay[^2], time),
        "late chart deliveries cannot repopulate a new receiving session");
}

static void VerifyStockPaper(string root)
{
    var store = new ManualRiskStore(Path.Combine(root, "stock-paper.json"));
    var policy = new ManualRiskPolicy { StockPaperCapital = 100_000 };
    store.Save(policy);
    var service = new StrategyService(new TestDbFactory(), new LoggingService(), null!) { RiskStore = store };
    var script = Path.Combine(root, "paper.cs");
    File.WriteAllText(script, """
        if (IsSimulation || SeedMoney <= 0 || Context["AvailableCapital"] is not double capital ||
            Context["PositionQuantity"] is not long qty || (bool)Context["HasPosition"] != (qty > 0))
            throw new InvalidOperationException("Missing paper account");
        return new ScriptResult(true, "BUY", 99999) {
            Traces = new[] { new StrategyTraceValue("capital", StrategyTraceKind.Line, capital),
                new StrategyTraceValue("held", StrategyTraceKind.Line, qty) }
        };
        """);
    var item = new StrategyStockInfo { Stock = new() { shcode = "PAPER" }, Strategy = new() { MainStrategyPath = script } };
    var start = new DateTime(2026, 12, 17, 9, 0, 0);
    (StrategyExecutionResult Result, IReadOnlyList<OFutureChartEvent> Events) Tick(int sec, long price, long volume, long generation = 0)
    {
        var t = start.AddSeconds(sec);
        return service.RunPaperStep(item, new RealS3_K3_Data { shcode = "PAPER", price = price, chetime = t.ToString("HHmmss"),
            cvolume = 1, volume = volume }, t, generation);
    }
    var signal = Tick(0, 100, 1);
    Check(signal.Events is [{ Kind: OFutureChartEventKind.Signal, Quantity: 49 }], "stock paper caps requested shares with fees");
    Check(Tick(0, 100, 1).Events.Count == 0, "duplicate cannot fill");
    var entry = Tick(1, 200, 2);
    Check(entry.Events is [{ Kind: OFutureChartEventKind.Entry, Quantity: 24, Price: 200 }] &&
        entry.Events[0].SignalId == signal.Events[0].Id && entry.Result.MainResult!.Traces[1].Value == 24,
        "gap recheck, filled position reaches script, no averaging");
    store = new ManualRiskStore(Path.Combine(root, "stock-paper.json"));
    service = new StrategyService(new TestDbFactory(), new LoggingService(), null!) { RiskStore = store };
    var open = store.Journal.Accounts().Single();
    Check(open.Snapshot?.Ledger is { Position: 24, Entry: 200 } &&
        store.Journal.Recent(open.Key).Select(e => e.Id).SequenceEqual(new[] { signal.Events[0].Id, entry.Events[0].Id }),
        "stock state and original marker IDs survive a new process");
    Check(Tick(1, 200, 2).Events.Count == 0, "replayed stock fill tick ignored");
    store.Save(policy with { StockPaperCapital = 50000 });
    var stop = Tick(2, 196, 3);
    Check(stop.Events is [{ Action: "SELL", Quantity: 24 }] && stop.Result.MainResult!.Traces[0].Value == 49995.2,
        "stock paper stop overrides BUY and preserves fees after capital change");
    var exit = Tick(3, 195, 4);
    Check(exit.Events is [{ Kind: OFutureChartEventKind.Exit, Quantity: 24, PositionAfter: 0 }]
        && exit.Events[0].SignalId == stop.Events[0].Id && Tick(59, 100, 5).Events.Count == 0,
        "stock paper full exit and no reentry in the same minute");
    Check(Tick(60, 100, 6).Events is [{ Action: "BUY", Quantity: 24 }], "new minute, reduced capital");
    Check(Tick(61, 100, 7, 1).Events is [{ Kind: OFutureChartEventKind.Signal }], "no stale fill after restart");
    var closed = store.Journal.Accounts().Single();
    Check(closed.Snapshot?.Ledger is { Position: 0, Trades: 1, Realized: < -120 } &&
        store.Journal.History(closed.Key, 50).Length == 6, "realized loss and fees persisted");
    try { store.Journal.Reset(open); throw new Exception("stale reset accepted"); }
    catch (InvalidOperationException) { }
    var other = store.Journal.Open(MarketSnapshotBuilder.Stock(item.Stock), "other.cs");
    store.Journal.Reset(closed);
    Check(store.Journal.Accounts().Single().Key == other.Key && store.Journal.Recent(closed.Key).Length == 0,
        "reset deletes only one ledger and its events");
    try { store.Journal.Commit(closed, closed.Snapshot!, entry.Events); throw new Exception("stale write accepted"); }
    catch (InvalidOperationException) { }
    var fresh = Tick(62, 100, 8, 1);
    Check(fresh.Events is [{ Kind: OFutureChartEventKind.Signal }] && fresh.Result.MainResult!.Traces[0].Value == 50000,
        "reset drops pending stock entry and realized P&L but retains settings");
}

static async Task VerifyStockChartReplayAsync(string root)
{
    const string symbol = "CHARTSTK";
    var factory = new TestDbFactory();
    var firstDay = new DateTime(2026, 11, 16);
    await using (var db = factory.CreateDbContext())
    {
        db.EnsureCreatedAndExtended();
        for (var i = 0; i < 5; i++)
        {
            var close = 100 + i * 10;
            db.StockChartDatas.Add(new StockChartData { shcode = symbol,
                date = firstDay.AddDays(i).ToString("yyyyMMdd", CultureInfo.InvariantCulture),
                open = close - 2, high = close + 3, low = close - 3, close = close, jdiff_vol = 20 });
        }
        await db.SaveChangesAsync();
    }
    var main = Path.Combine(root, "stock-chart-main.cs");
    var order = Path.Combine(root, "stock-chart-order.cs");
    File.WriteAllText(main, """
        var action = RealData.price switch { 120 => "HOLD", 130 => "SELL", _ => "BUY" };
        return new ScriptResult(true, action, 1) {
            Traces = new[] { new StrategyTraceValue("기준선", StrategyTraceKind.Line, RealData.open) }
        };
        """);
    File.WriteAllText(order, """
        return new ScriptResult(RealData.price != 140, "보조", 1) {
            Traces = new[] { new StrategyTraceValue("확인", StrategyTraceKind.Condition, RealData.price) }
        };
        """);
    var assignment = new StrategyStockInfo { Stock = new StockInfo { shcode = symbol },
        Strategy = new StrategyInfo { MainStrategyPath = main } };
    var log = new LoggingService();
    var result = await new SimulationService(factory, new StrategyService(factory, log, null!), log)
        .RunAsync(assignment, 10000, firstDay) ?? throw new Exception("Missing stock simulation snapshot.");
    Check(result.ChartBars.Count == 5 && result.ChartTraces.Count(f => f.Strategy == main) == 5 &&
        result.ChartTraces.All(f => f.IntervalMinutes == 0),
        "Stock daily replay records successful stages on HOLD and signal bars.");
    var signals = result.ChartEvents.Where(e => e.Kind == OFutureChartEventKind.Signal).ToDictionary(e => e.Id);
    var fills = result.ChartEvents.Where(e => e.Kind != OFutureChartEventKind.Signal).ToArray();
    Check(signals.Count == 2 && signals.Values.All(e => e.Quantity == 1) &&
        fills is [{ Kind: OFutureChartEventKind.Entry, Price: 108, Quantity: 1 },
                  { Kind: OFutureChartEventKind.Exit, Price: 138, Quantity: 1 }] &&
        fills.All(e => e.SignalId.HasValue && signals[e.SignalId.Value].Timestamp < e.Timestamp) &&
        result is { BuyCount: 1, SellCount: 1, HasOpenPosition: false } && Math.Abs(result.FinalCapital - 10029.34) < 1e-8,
        "Requested size, next-open fills and both sides' costs match the stock simulation ledger.");

    var sizedMain = Path.Combine(root, "stock-sized-main.cs");
    File.WriteAllText(sizedMain, """
        var hasPos = Context.TryGetValue("HasPosition", out var hp) && hp is bool b && b;
        var cap = Context.TryGetValue("AvailableCapital", out var c) && c is double d ? d : (double)SeedMoney;
        var posQty = Context.TryGetValue("PositionQuantity", out var q) && q is long l ? l : 0L;
        if (!hasPos && RealData.price == 100)
            return new ScriptResult(true, "BUY", (int)Math.Floor(cap * 0.5 / RealData.price));
        if (hasPos && RealData.price == 130)
            return new ScriptResult(true, "SELL", (int)posQty);
        return new ScriptResult(true, "HOLD", 0);
        """);
    var sizedAssignment = new StrategyStockInfo { Stock = new StockInfo { shcode = symbol },
        Strategy = new StrategyInfo { MainStrategyPath = sizedMain } };
    var sizedResult = await new SimulationService(factory, new StrategyService(factory, log, null!), log)
        .RunAsync(sizedAssignment, 12000, firstDay) ?? throw new Exception("Missing sized stock simulation snapshot.");
    var sizedFills = sizedResult.ChartEvents.Where(e => e.Kind != OFutureChartEventKind.Signal).ToArray();
    Check(sizedFills is [{ Kind: OFutureChartEventKind.Entry, Price: 108, Quantity: 5 },
                         { Kind: OFutureChartEventKind.Exit, Price: 138, Quantity: 5 }],
        "Stock simulation clamps the 50% script request to the 5% allocation at the next open.");
}

static async Task VerifyTickFuturesAsync(string root)
{
    var factory = new TestDbFactory();
    var store = new ManualRiskStore(Path.Combine(root, "ovc.json"));
    store.Save(new ManualRiskPolicy(Contracts: 3, PaperCapital: 100000));
    var start = new DateTime(2026, 12, 17, 10, 0, 0);
    var assignment = new OFutureStrategyAssignment
    {
        Contract = new() { Symbol = "OVCTEST", TickSize = 1, TickValue = 10, OpeningMargin = 1000, CurrencyCode = "USD" },
        MainStrategyPath = "main01.cs"
    };
    await using (var db = factory.CreateDbContext())
    {
        db.EnsureCreatedAndExtended();
        for (int i = 1; i <= 30; i++)
            db.OFutureDailyBars.Add(new() { Symbol = assignment.Contract.Symbol, SourceTrCode = "o3108", QueryType = "0",
                TradeDate = start.AddDays(-i).ToString("yyyyMMdd"), Open = 100, High = 101, Low = 99, Close = 100, Volume = 100 });
        await db.SaveChangesAsync();
    }
    var service = new OFutureStrategyService(factory, new LoggingService()) { RiskStore = store };
    Task<StrategyExecutionResult?> Tick(int second, double price) => service.RunTickPaperAsync(assignment, new()
    {
        Symbol = assignment.Contract.Symbol, OverseasDate = start.ToString("yyyyMMdd"),
        TradeTime = start.AddSeconds(second).ToString("HHmmss"), Price = price, Open = 100,
        TradeQuantity = 1, TotalQuantity = 1000 + second, ReceivedAtUtc = DateTime.UtcNow
    });
    Check((await Tick(0, 105))?.MainResult is { Message: "BUY", Count: 3 }, "ordinary OVC sample configured entry");
    Check(await Tick(0, 105) == null, "duplicate OVC tick cannot fill");
    await Tick(1, 106);
    var book = store.Journal.Accounts().Single();
    Check(book.Snapshot?.Ledger is { Position: 3, Entry: 106 }, "OVC next-tick paper fill");
    store.Save(new ManualRiskPolicy(Contracts: 1, PaperCapital: 1000));
    service = new OFutureStrategyService(factory, new LoggingService()) { RiskStore = store };
    Check((await Tick(2, 90))?.MainResult is { Message: "SELL", Count: 3 }, "restored OVC full exit");
    await Tick(3, 89);
    Check(store.Journal.Accounts().Single().Snapshot?.Ledger is { Position: 0, Trades: 1, Realized: -582 }
        && store.Journal.History(book.Key, 10).Length == 4, "OVC realized P&L, fees and markers");
    store.Journal.Reset(store.Journal.Accounts().Single());
    Check((await Tick(4, 95))?.Action == "HOLD", "insufficient OVC margin");
    store.Save(new ManualRiskPolicy(Contracts: 2));
    Check((await Tick(5, 95))?.MainResult is { Message: "SELL", Count: 2 }, "OVC short sizing after reset");
    await Tick(6, 94);
    Check(store.Journal.Accounts().Single().Snapshot?.Ledger.Position == -2, "OVC short fill");
}

static async Task VerifyFutureChartReplayAsync()
{
    var factory = new TestDbFactory();
    var symbol = "HBIX26";
    var assignment = new OFutureStrategyAssignment
    {
        Contract = new OFutureContract
        {
            Symbol = symbol, Name = "Replay fixture", TickSize = 1, TickValue = 10,
            OpeningMargin = 100, CurrencyCode = "HKD"
        },
        MainStrategyPath = "minute10_HBIX26.cs"
    };
    var store = new ManualRiskStore(Path.Combine(Directory.GetCurrentDirectory(), "paper-risk.json"));
    var services = new OFutureStrategyService(factory, new LoggingService()) { RiskStore = store };
    var policy = new ManualRiskPolicy(Contracts: 5, PaperCapital: 70_000);
    store.Save(policy);
    var start = new DateTime(2026, 11, 17, 10, 0, 0);
    await using (var db = factory.CreateDbContext())
    {
        db.EnsureCreatedAndExtended();
        for (var i = -24; i <= 3; i++)
        {
            var timestamp = start.AddMinutes(i * 10);
            var price = i switch { 1 => 110, 2 => 90, 3 => 90, _ => 100 };
            db.OFutureMinuteBars.Add(new OFutureMinuteBar
            {
                Symbol = symbol, IntervalMinutes = 10,
                TradeDate = timestamp.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
                TradeTime = timestamp.ToString("HHmmss", CultureInfo.InvariantCulture),
                Open = price, High = price, Low = price, Close = price, Volume = 1
            });
        }
        await db.SaveChangesAsync();
    }

    OFutureRealData Quote(int minute, double price)
    {
        var timestamp = start.AddMinutes(minute);
        return new OFutureRealData
        {
            Symbol = symbol, OverseasDate = timestamp.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
            TradeTime = timestamp.ToString("HHmmss", CultureInfo.InvariantCulture),
            Price = price, TradeQuantity = 1, ReceivedAtUtc = DateTime.UtcNow
        };
    }

    var live = new OFutureCompletedBarStrategy(services, assignment, 10);
    Check((await live.EvaluateAsync(Quote(0, 100), default)).Count == 0, "no markers during bar warmup");
    Check(live.PriceGuide is { Position: 0, Levels: { LongEntry: 100, ShortEntry: 100 } },
        "warm history exposes entry levels without emitting a trade signal");
    Check((await live.EvaluateAsync(Quote(10, 110), default)).Count == 0, "first partial bucket is skipped");
    var traces = new List<StrategyTraceFrame>();
    var buy = await live.EvaluateAsync(Quote(20, 90), default, traces);
    // 175 risk budget / (3 ticks * 10 + 24 round-trip costs) = 3 contracts.
    Check(live.PriceGuide is { Position: 3, Levels.ExitBoundary: 100 },
        "paper sizing uses configured capital, risk, fees and the next bar's exit boundary");
    Check((await live.EvaluateAsync(Quote(20, 90), default, traces)).Count == 0, "repeated bucket emits no duplicate markers");
    store = new ManualRiskStore(Path.Combine(Directory.GetCurrentDirectory(), "paper-risk.json"));
    services = new OFutureStrategyService(factory, new LoggingService()) { RiskStore = store };
    live = new OFutureCompletedBarStrategy(services, assignment, 10);
    Check((await live.EvaluateAsync(Quote(0, 100), default)).Count == 0 &&
        (await live.EvaluateAsync(Quote(20, 90), default)).Count == 0 &&
        live.PriceGuide?.Position == 3, "futures restart restores position and skips previous signals");
    store.Save(policy with { PaperCapital = 1000, Contracts = 1 });
    var sell = await live.EvaluateAsync(Quote(30, 90), default, traces);
    Check(sell.Count == 2 && sell[1].Quantity == 3 && sell[1].PositionAfter == 0,
        "reducing paper capital and contract cap must not truncate an existing exit");
    store.Save(policy);
    var paper = buy.Concat(sell).ToArray();
    var simulation = await new OFutureSimulationService(factory, services).RunAsync(assignment, policy.PaperCapital, start.Date, 10, policy.Contracts);
    Check(traces.Count == 2 && traces[0].Timestamp == start.AddMinutes(10)
        && traces[0].Values.Any(v => v.Series == "상단 돌파선(20)" && v.Value == 100)
        && traces[0].Values.Any(v => v.Kind == StrategyTraceKind.Condition && v.Value == 110)
        && traces.All(trace => trace.Strategy == assignment.MainStrategyPath && trace.IntervalMinutes == 10
            && simulation.ChartTraces.Single(v => v.Timestamp == trace.Timestamp).Values.SequenceEqual(trace.Values)),
        "live and simulated traces use the same decision-time thresholds before the window advances");
    Check(simulation.ChartTraces.Any(t => simulation.ChartEvents.All(e => e.Timestamp != t.Timestamp)
        && t.Values.Any(v => v.Kind == StrategyTraceKind.Step)),
        "HOLD bars retain their thresholds without trade markers");
    Check(paper.Length == 4 && simulation.ChartEvents.Count == 4, "signal and actual position change markers in both paths");
    Check(paper.Select(e => (e.Timestamp, e.Price, e.Kind, e.Action, e.Quantity))
        .SequenceEqual(simulation.ChartEvents.Select(e => (e.Timestamp, e.Price, e.Kind, e.Action, e.Quantity))),
        "shared completed-bar script and signal/fill coordinates");
    Check(paper[1].SignalId == paper[0].Id && paper[3].SignalId == paper[2].Id
        && paper[1].Kind == OFutureChartEventKind.Entry && paper[3].Kind == OFutureChartEventKind.Exit,
        "paper fill markers link to the originating signal");
    Check(simulation.EntryCount == 1 && simulation.ExitCount == 1, "simulation marker counts match ledger");
    var book = store.Journal.Accounts().Single();
    Check(book.Snapshot?.Ledger is { Position: 0, Trades: 1, Realized: -72 } &&
        store.Journal.Recent(book.Key).Select(e => e.Id).SequenceEqual(paper.Select(e => e.Id)),
        "futures restart preserves both sides of fees and complete fill history");
    store.Journal.Reset(book);
    Check(!live.Matches(assignment) && store.Journal.History(book.Key, 10).Length == 0,
        "reset invalidates the running futures evaluator and removes stored events");
    VerifyRenderedChartMarkers(simulation);

    var simulator = new OFutureSimulationService(factory, services);
    try
    {
        await simulator.RunAsync(assignment, 100_000, start.Date, 0, 1);
        throw new InvalidOperationException("a 10-minute strategy must reject daily replay");
    }
    catch (InvalidOperationException ex) when (ex.Message.Contains("10분봉으로 선택하세요")) { }
    var mismatched = new OFutureStrategyAssignment { Contract = assignment.Contract, MainStrategyPath = "daily_LHCX26.cs" };
    Check(OFutureStrategyService.GetStrategyContractMismatch(mismatched)?.Contains("LHCX26 전용") == true,
        "a contract mismatch names the intended symbol");
    await ThrowsAsync<InvalidOperationException>(
        () => simulator.RunAsync(mismatched, 100_000, start.Date, 10, 1),
        "a futures strategy from another contract is rejected before replaying");
    var insufficientMargin = await simulator.RunAsync(assignment, 50, start.Date, 10, 1);
    Check(insufficientMargin.EntryCount == 0 && insufficientMargin.ChartEvents.Count == 0,
        "insufficient margin blocks the entry signal before scheduling a fill");

    await using (var db = factory.CreateDbContext())
    {
        db.OFutureMinuteBars.Add(new OFutureMinuteBar
        {
            Symbol = symbol, IntervalMinutes = 10, TradeDate = "20261117", TradeTime = "104000",
            Open = 130, High = 130, Low = 130, Close = 130, Volume = 1
        });
        await db.SaveChangesAsync();
    }
    var finalSignal = await simulator.RunAsync(assignment, 100_000, start.Date, 10, 1);
    Check(finalSignal.EntryCount == 1 && finalSignal.ExitCount == 1 && finalSignal.ChartEvents.Count == 5
        && finalSignal.ChartEvents[^1] is { Kind: OFutureChartEventKind.Signal, Detail: "미체결 · 다음 봉 없음" },
        "the final bar retains its unfilled signal without a phantom entry");
}

static async Task VerifyDailyBarConfirmationAsync()
{
    var factory = new TestDbFactory();
    var service = new OFutureStrategyService(factory, new LoggingService())
        { RiskStore = new ManualRiskStore(Path.GetFullPath("daily-paper.json")) };
    var assignment = new OFutureStrategyAssignment
    {
        Contract = new OFutureContract { Symbol = "CUSZ26", CurrencyCode = "USD", TickSize = 1, TickValue = 10, OpeningMargin = 100 },
        MainStrategyPath = "daily_CUSZ26.cs"
    };
    var date = new DateTime(2026, 11, 17);
    var clock = new TestClock(new DateTimeOffset(date, TimeSpan.Zero));
    OFutureRealData Quote(DateTime tradeDate) => new()
    {
        Symbol = assignment.Contract.Symbol, OverseasDate = tradeDate.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
        TradeTime = "000001", Price = 110, TradeQuantity = 1, ReceivedAtUtc = clock.Now.UtcDateTime
    };

    await using var db = factory.CreateDbContext();
    for (var i = -20; i <= 1; i++)
    {
        var price = i >= 0 ? 110 : 100;
        db.OFutureDailyBars.Add(new OFutureDailyBar
        {
            Symbol = assignment.Contract.Symbol, TradeDate = date.AddDays(i).ToString("yyyyMMdd", CultureInfo.InvariantCulture),
            SourceTrCode = "o3108", QueryType = "0", Open = price, High = price, Low = price, Close = price,
            Volume = 1, ReceivedAtUtc = clock.Now.UtcDateTime
        });
    }
    await db.SaveChangesAsync();
    var evaluator = new OFutureCompletedBarStrategy(service, assignment, 0, clock);
    Check((await evaluator.EvaluateAsync(Quote(date), default)).Count == 0, "daily bar stays open on its trading date");
    clock.Now = clock.Now.AddDays(1);
    Check((await evaluator.EvaluateAsync(Quote(date.AddDays(1)), default)).Count == 0,
        "rollover alone does not confirm a stored provisional daily bar");
    clock.Now = clock.Now.AddSeconds(16);
    var row = await db.OFutureDailyBars.SingleAsync(bar => bar.Symbol == assignment.Contract.Symbol && bar.TradeDate == "20261117");
    row.ReceivedAtUtc = clock.Now.UtcDateTime;
    await db.SaveChangesAsync();
    var events = await evaluator.EvaluateAsync(Quote(date.AddDays(1)), default);
    Check(events.Count == 2 && events[0].Timestamp == date && events[1].Timestamp.Date == date.AddDays(1),
        "confirmed prior-day signal and next-session paper fill have separate timestamps");
    clock.Now = clock.Now.AddSeconds(16);
    Check((await evaluator.EvaluateAsync(Quote(date.AddDays(1)), default)).Count == 0,
        "refetched confirmed daily bars cannot trigger again");
    var simulation = await new OFutureSimulationService(factory, service).RunAsync(assignment, 100_000, date, 0, 1);
    Check(simulation.HasOpenPosition && simulation.EntryCount == 1 && simulation.ExitCount == 0
        && simulation.ChartEvents.Count == 2, "an open position at simulation end has no exit marker");
    Check(simulation.ChartEvents.Select(e => (e.Timestamp.Date, e.Action, e.Kind, e.Price))
        .SequenceEqual(events.Select(e => (e.Timestamp.Date, e.Action, e.Kind, e.Price))),
        "daily paper and simulated signals and fills agree for the same bar and quote prices");
}

static async Task VerifyOneMinuteChartReplayAsync()
{
    var factory = new TestDbFactory();
    var contract = new OFutureContract { Symbol = "MINUTE-FIXTURE", CurrencyCode = "USD", TickSize = 1, TickValue = 10, OpeningMargin = 100 };
    var assignment = new OFutureStrategyAssignment { Contract = contract, MainStrategyPath = "main01.cs" };
    var start = new DateTime(2026, 11, 17, 23, 40, 0);
    await using var db = factory.CreateDbContext();
    for (var i = 0; i <= 22; i++)
    {
        var timestamp = start.AddMinutes(i);
        var price = i == 20 ? 120 : i > 20 ? 50 : 100;
        db.OFutureMinuteBars.Add(new OFutureMinuteBar
        {
            Symbol = contract.Symbol, IntervalMinutes = 1,
            TradeDate = timestamp.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
            TradeTime = timestamp.ToString("HHmmss", CultureInfo.InvariantCulture),
            Open = price, High = price, Low = price, Close = price, Volume = 1
        });
    }
    await db.SaveChangesAsync();
    var service = new OFutureStrategyService(factory, new LoggingService());
    var result = await new OFutureSimulationService(factory, service).RunAsync(assignment, 100_000, start.Date.AddDays(1), 1, 1);
    var events = result.ChartEvents;
    Check(result.ChartBars.Count == 3 && result.EntryCount == 1 && result.ExitCount == 1 && events.Count == 4,
        "one-minute replay warms up overnight without displaying pre-start candles or markers");
    Check(events.Select(e => e.Timestamp).SequenceEqual(new[] { 20, 21, 21, 22 }.Select(i => start.AddMinutes(i)))
        && events.Select(e => e.Kind).SequenceEqual(new[] { OFutureChartEventKind.Signal, OFutureChartEventKind.Entry,
            OFutureChartEventKind.Signal, OFutureChartEventKind.Exit }),
        "one-minute signals and fills land on the decision and execution candles across midnight");
}

static void VerifyRenderedChartMarkers(OFutureSimulationRunResult result)
{
    Exception? failure = null;
    var thread = new Thread(() =>
    {
        try
        {
            var source = result.ChartEvents.ToArray();
            var first = result.ChartBars.Single(bar => bar.Timestamp == source[0].Timestamp);
            var contract = new OFutureContract { Symbol = result.Symbol, Name = result.ContractName,
                TickSize = 0.25, CurrencyCode = result.CurrencyCode };
            var outside = source[0] with { Price = first.High + 10 };
            var sameLocation = source[1] with { Timestamp = first.Timestamp, Price = outside.Price };
            var snapshot = OFutureChartDataAdapter.Simulation(contract, result with
            {
                ChartBars = [first],
                ChartEvents = source.Skip(1).Concat([outside, sameLocation]).ToArray(),
                PriceGuide = new(new OFuturePriceLevels(108, 94, 101), 0)
            });
            Check(snapshot.Bars[0].Volume == first.Volume && snapshot.Instrument.PriceDecimals == 2,
                "chart retains simulation volume and contract precision");
            Check(snapshot.Markers.Count == 2 && snapshot.Markers.All(marker => marker.Key == snapshot.Bars[0].Key),
                "co-located signal and fill share the correct bar and other events are excluded");
            Check(snapshot.PriceGuides.Select(guide => guide.Label).SequenceEqual(new[] { "Long entry >= 108", "Short entry <= 94" }),
                "entry guide legend retains both strategy levels");
            var control = new StockChart { Data = snapshot, ShowIndicators = false, Compact = true, InitialVisibleBars = 500 };
            Arrange(220, 130);
            Check(control.Surface.VisibleMarkerCount == 1,
                "an out-of-range marker extends the price scale, and co-located events share one group");
            Capture(220, 130);

            var bars = Enumerable.Range(0, 500).Select(i =>
                new OFutureChartBar(first.Timestamp.AddMinutes(i), 100, 106, 99, 102, 1)).ToArray();
            var burst = bars.SelectMany(bar => Enumerable.Range(0, 4).Select(i =>
                source[i] with { Id = Guid.NewGuid(), Timestamp = bar.Timestamp, Price = 100 + i })).ToArray();
            control.Compact = false;
            control.Data = OFutureChartDataAdapter.Simulation(contract, result with
                { IntervalMinutes = 1, PeriodName = "1분봉", ChartBars = bars, ChartEvents = burst });
            Arrange(640, 360);
            Check(control.Surface.VisibleMarkerCount == 2000,
                "the dashboard's marker history renders every distinct coordinate in the full range");
            control.Surface.ZoomAt(0.5, 0.2);
            foreach (var left in new[] { 0, 125, 400 })
            {
                control.Surface.PanTo(left);
                control.Surface.RenderFrame();
                Check(control.Surface.VisibleMarkerCount == 400, "panning clips marker groups to the visible candles");
                Capture(640, 360);
            }

            void Arrange(int width, int height)
            {
                control.Measure(new System.Windows.Size(width, height));
                control.Arrange(new System.Windows.Rect(0, 0, width, height));
                control.UpdateLayout();
                control.Surface.RenderFrame();
            }

            void Capture(int width, int height)
            {
                var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(width, height, 96, 96,
                    System.Windows.Media.PixelFormats.Pbgra32);
                bitmap.Render(control);
                var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
                using var image = File.Create(Path.Combine(Directory.GetCurrentDirectory(), "chart-markers.png"));
                encoder.Save(image);
                Check(image.Length > 1000, "WPF renders the candle and marker chart");
            }
        }
        catch (Exception ex) { failure = ex; }
    });
    thread.SetApartmentState(ApartmentState.STA);
    thread.Start();
    thread.Join();
    if (failure is not null) throw new InvalidOperationException("Chart marker rendering failed.", failure);
}

static void VerifyChartRefreshPolicy()
{
    var today = new DateTime(2026, 11, 18);
    var oldest = today.AddYears(-1);
    var now = new DateTime(2026, 11, 18, 1, 0, 0, DateTimeKind.Utc);
    Check(OFutureChartCachePolicy.DailyRequestStart(today, oldest, today) is null, "latest daily cache skips TR");
    Check(OFutureChartCachePolicy.DailyRequestStart(today.AddDays(-1), oldest, today) == today.AddDays(-1),
        "daily TR starts at the last cached bar");
    Check(OFutureChartCachePolicy.DailyRequestStart(null, oldest, today) == oldest, "empty daily cache loads the requested range");
    Check(OFutureChartCachePolicy.DailyRequestStart(today.AddDays(2), oldest, today.AddDays(4)) is null,
        "Friday daily cache skips TR on Sunday");

    var latest = new OFutureMinuteBar { TradeDate = "20261117", TradeTime = "195400", ReceivedAtUtc = now.AddMinutes(-3) };
    var trade = new OFutureRealData { OverseasDate = "20261117", TradeTime = "195500", ReceivedAtUtc = now };
    Check(OFutureChartCachePolicy.MinuteRequest(null, null, now, oldest) == (oldest, 2000), "first minute load also accepts prior dates");
    Check(OFutureChartCachePolicy.MinuteRequest(latest, trade, now, oldest) is null, "fresh exchange minute skips TR");
    trade.TradeTime = "195900";
    Check(OFutureChartCachePolicy.MinuteRequest(latest, trade, now, oldest) == (today.AddDays(-1).AddHours(19).AddMinutes(54), 50),
        "short gap requests a small page from the cached minute");
    trade.OverseasDate = "20261118";
    trade.TradeTime = "030000";
    Check(OFutureChartCachePolicy.MinuteRequest(latest, trade, now, oldest)?.Count == 2000, "cross-session gap requests a larger page");
    Check(OFutureChartCachePolicy.MinuteRequest(latest, null, now, oldest) is null, "recent cache stays usable without a live quote");
    Check(OFutureChartCachePolicy.MinuteRequest(latest, null, now.AddHours(1), oldest)?.Count == 2000, "older cache refreshes once without a live quote");
}

static void VerifyStockSummaryResponse()
{
    var fields = new Dictionary<string, string>
    {
        ["Dps"] = "1,230,000",
        ["BalEvalAmt"] = "200000",
        ["PnlRat"] = "-1.25",
        ["InvstPlAmt"] = "0"
    };
    var summary = AccountService.ReadStockSummary(name => fields.GetValueOrDefault(name, ""));
    Check(summary == new StockAccountSummary(1230000, 200000, -1.25m, null, 0),
        "stock summary reads available fields independently and distinguishes zero from missing values");
    Check(AccountService.ReadStockSummary(_ => "") is null, "empty balance response cannot replace the summary");
}

static void VerifyMinuteChartRange()
{
    static OFutureMinuteChartData Bar(string date, int interval) => new()
    {
        Date = date, Time = "142000", IntervalMinutes = interval,
        Open = 100, High = 103, Low = 98, Close = 101, Volume = 5
    };

    var today = new DateTime(2026, 11, 19);
    OFutureMinuteChartData[] oneMinute = [Bar("20261117", 1), Bar("20261118", 1)];
    OFutureMinuteChartData[] tenMinute = [Bar("20261118", 10)];
    var latest = OFutureDashboardViewModel.LatestMinuteTradeDate(oneMinute, tenMinute);
    Check(latest == "20261118", "latest trade date can precede the local calendar date");
    Check(OFutureDashboardViewModel.GetMinuteBarsForPlot(oneMinute, "Latest", latest, today).Single().Date == latest
        && OFutureDashboardViewModel.GetMinuteBarsForPlot(tenMinute, "Latest", latest, today).Single().Date == latest,
        "both charts keep the latest cached exchange day past midnight");
    Check(OFutureDashboardViewModel.GetMinuteBarsForPlot(oneMinute, "Week", null, today).Length == 2,
        "weekly range still includes both cached dates");

    tenMinute = [.. tenMinute, Bar("20261119", 10)];
    latest = OFutureDashboardViewModel.LatestMinuteTradeDate(oneMinute, tenMinute);
    Check(latest == "20261119" && OFutureDashboardViewModel.GetMinuteBarsForPlot(oneMinute, "Latest", latest, today).Length == 0
        && OFutureDashboardViewModel.GetMinuteBarsForPlot(tenMinute, "Latest", latest, today).Single().Date == latest,
        "a new exchange date becomes the shared range for both plots");
    Check(OFutureDashboardViewModel.LatestMinuteTradeDate([], []) is null, "no saved minutes means no trade date");
}

static async Task VerifyPaperReportFileSharingAsync(StrategyCandidateRepository repository, StrategyPaperReport template)
{
    var id = Guid.NewGuid();
    var session = Guid.NewGuid();
    var time = template.LastQuoteUtc;
    var report = template with { SessionId = session, Samples = 1 };
    var sample = new StrategyPaperSample(time, new(time, 100, 100, 100, 100, 1), null, null,
        0, 0, 100, 0, 0, 0, null, report);
    var reportName = $"paper-{session:N}-latest.json";
    var journalPath = Path.Combine(repository.DirectoryFor(id), $"paper-{session:N}.jsonl");
    Directory.CreateDirectory(repository.DirectoryFor(id));
    repository.RecordPaperSample(id, session, sample);

    Task update;
    using (var reader = File.Open(Path.Combine(repository.DirectoryFor(id), reportName), FileMode.Open,
               FileAccess.Read, FileShare.Read))
    {
        var appended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        update = Task.Run(() =>
        {
            appended.SetResult();
            repository.RecordPaperSample(id, session, sample with { Report = report with { Samples = 2 } });
        });
        await appended.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(60);
        Check(!update.IsCompleted, "paper report waits for a transient Windows sharing conflict");
    }
    await update;
    var latest = JsonSerializer.Deserialize<StrategyPaperReport>(repository.ReadArtifact(id, reportName));
    Check(latest?.Samples == 2 && File.ReadLines(journalPath).Count() == 2,
        "paper report replacement succeeds without replaying the journal append");
}

static void Feed(PaperTradingService paper, TestClock clock, string symbol, double price)
{
    var now = clock.GetUtcNow().UtcDateTime;
    paper.OnTrade("OFuture", symbol, now, now, price, 1);
    clock.Now = clock.Now.AddMinutes(1);
}

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static void Throws<T>(Action action, string message) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new InvalidOperationException(message);
}

static async Task ThrowsAsync<T>(Func<Task> action, string message) where T : Exception
{
    try { await action(); }
    catch (T) { return; }
    throw new InvalidOperationException(message);
}

sealed class TestDbFactory : IDbContextFactory<DumbTraderDbContext>
{
    public DumbTraderDbContext CreateDbContext() => new();
}

sealed record SummaryThemeSample(IReadOnlyList<SummaryThemeRow> Rows)
{
    public string Status => "";
}

sealed class FutureDetailThemeSample
{
    public OFutureContract SelectedOFutureContract { get; set; } = new()
    {
        Symbol = "LHCX26", Name = "Steel Hot Rolled Coil", BaseProductName = "Steel Hot Rolled Coil",
        ExchangeName = "런던금속거래소", CurrencyCode = "USD", MaturityYear = "2026", MaturityMonth = "Z", TickSize = 0.5
    };
    public OFutureContract[] OFutureWatchlist => [SelectedOFutureContract];
    public FutureStrategyThemeSample StrategyViewModel { get; } = new();
}

sealed class FutureStrategyThemeSample
{
    public string[] MainStrategyFiles { get; } = ["main01.cs"];
    public string SelectedMainStrategyFile { get; set; } = "main01.cs";
    public string StrategyStatus => "전략 준비됨: main01.cs · OVC 신호 대기 · 주문 미전송";
    public double SimulationSeedMoney { get; set; } = 10_000;
    public DateTime SimulationStartDate { get; set; } = new(2025, 12, 5);
    public int MaxContracts { get; set; } = 1;
    public OFutureStrategyViewModel.SimulationPeriod[] SimulationPeriods { get; } = [new("일봉", 0)];
    public OFutureStrategyViewModel.SimulationPeriod SelectedPeriod { get; set; } = new("일봉", 0);
    public string SimulationStatus => "완료 · 일봉 231개";
    public object Result => new { ContractName = "Steel Hot Rolled Coil", CurrencyCode = "USD", InitialCapital = 10000m,
        FinalCapital = 10345m, TotalProfit = 345m, ProfitRate = .0345m, WinRate = .6m, BuyFillCount = 6,
        SellFillCount = 4, PositionSide = "LONG", PositionQuantity = 1, CompletedTrades = 8 };
}

sealed class StockDetailThemeSample
{
    public StrategyStockInfo SelectedWatchlist { get; set; } = new()
    {
        Stock = new StockInfo { hname = "삼성전자", shcode = "005930", expcode = "KR7005930003", etfgubun = "0", gubun = "1" }
    };
    public StrategyStockInfo[] Watchlist => [SelectedWatchlist];
    public string[] MainStrategyFiles { get; } = ["main01.cs"];
    public string SelectedMainStrategyFile { get; set; } = "main01.cs";
    public int SimulationSeedMoney => 50_000_000;
    public DateTime SimulationStartDate { get; set; } = new(2010, 1, 1);
    public string SimStockName => SelectedWatchlist.Stock.hname;
    public long SimInitialCapital => SimulationSeedMoney;
    public double SimFinalCapital => 53_450_000;
    public double SimTotalProfit => 3_450_000;
    public double SimProfitRate => 0.069;
    public double SimWinRate => 0.6;
    public int SimBuyCount => 8;
    public int SimSellCount => 7;
    public int SimTotalTrades => 7;
    public string SimOpenPositionStatus => "보유 중";
}
sealed record SummaryThemeRow(string Title, string Type, string Number, IReadOnlyList<AccountBalanceSection> Sections)
{
    public AccountInfo Account { get; } = new() { AccountNumber = Number, AccountDetailName = Type };
    public bool IsStock => Type == "종합매매";
    public string Status => Sections.Count == 0 ? "이 계좌 유형의 잔고 조회 항목이 없습니다." : "";
}

sealed class WorkspaceThemeSample
{
    public string[] ChartPeriods { get; } = ["1분봉", "일봉", "주봉", "월봉"];
    public string ChartPeriod { get; set; } = "일봉";
    public string StrategySignalText => "전략 신호 대기";
    public DumbTrader.ViewModels.StockCardViewModel? SelectedStockCard { get; set; }
    public DumbTrader.ViewModels.StockCardViewModel[] StockCards { get; } =
    [
        new() { hname = "삼성전자", shcode = "005930" },
        new() { hname = "SK하이닉스", shcode = "000660" }
    ];
}

sealed class ReadOnlyReplayDbFactory(string path) : IDbContextFactory<DumbTraderDbContext>
{
    public DumbTraderDbContext CreateDbContext() => new ReplayDbContext(path);

    private sealed class ReplayDbContext(string path) : DumbTraderDbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseSqlite(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly }.ToString());
    }
}

sealed class TestClock(DateTimeOffset start) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = start;
    public override DateTimeOffset GetUtcNow() => Now;
}

sealed class FixtureGenerator : ICodexStrategyGenerator
{
    public string? Prompt { get; private set; }
    public TaskCompletionSource? Hold { get; set; }
    public string Code { get; set; } = "Close > 110 ? 1 : -1";

    public async Task<GeneratedStrategy> GenerateAsync(Guid id, string prompt, StrategyEvolutionOptions options, CancellationToken token)
    {
        Prompt = prompt;
        if (Hold is { } signal)
        {
            signal.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }
        return new(Code, "fixture alternating prices");
    }
}
