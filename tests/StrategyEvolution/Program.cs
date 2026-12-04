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
        if (mode == "authoring-fixture")
        {
            Check(args.Contains("model_reasoning_effort=\"high\""), "CLI receives the chosen reasoning level");
            Check(prompt.Contains("시가보다 높으면 매수"), "CLI receives the original Korean request");
            var stock = prompt.Contains("stock simulator");
            object reply;
            if (prompt.Contains("Numbered source:"))
            {
                Check(prompt.Contains("1: return UnknownValue;") && prompt.Contains("CS0103"),
                    "evaluation gets the latest on-disk code with line numbers and compiler diagnostics");
                reply = new StrategyCodeFindings([new("high", 1, "정의되지 않은 값", "ScriptResult를 반환하세요.")]);
            }
            else
            {
                var code = stock ? """
                    if (IsSimulation && RealData.price > RealData.open) return new ScriptResult(true, "BUY", 1);
                    return new ScriptResult(true, "HOLD", 0);
                    """ : """
                    if (PositionSide == "FLAT" && RealData.Price > RealData.Open) return new ScriptResult(true, "BUY", 1);
                    return new ScriptResult(true, "HOLD", 0);
                    """;
                reply = prompt.Contains("보완 요청") ? new AuthoredScript("", "청산 조건을 입력하세요.", -1)
                    : prompt.Contains("형식 오류 요청") ? new AuthoredScript("return 1;", "잘못된 형식", 10)
                    : new AuthoredScript(code, "종가가 시가보다 높으면 매수", stock ? 0 : 10);
            }
            File.WriteAllText(output, JsonSerializer.Serialize(reply));
            return;
        }
        if (mode == "timeout") await Task.Delay(TimeSpan.FromSeconds(30));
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
        if (args is ["--authoring-only"])
        {
            await VerifyStrategyAuthoringAsync(root);
            VerifyWorkspaceTheme(root);
            Console.WriteLine("Strategy authoring checks passed.");
        }
        else if (args is ["--chart-only"])
        {
            VerifyChartEventHistory();
            VerifyChartRefreshPolicy();
            await VerifyStockChartReplayAsync(root);
            await VerifyFutureChartReplayAsync();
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
            app.Resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary
            {
                Source = new Uri("/DumbTrader;component/Views/Themes/Dark.xaml", UriKind.Relative)
            });
            var detail = new DumbTrader.Views.OFutureDetailView();
            var detailTabs = (System.Windows.Controls.TabControl)detail.FindName("DetailTabs");
            var tabs = detailTabs.Items.Cast<System.Windows.Controls.TabItem>().ToArray();
            Check(tabs.Select(tab => tab.Header).SequenceEqual(new[] { "과거 데이터", "전략 / 시뮬레이션", "전략 후보 관리", "AI 판단" }),
                "futures candidate management and AI decisions follow strategy and simulation in the detail tabs");
            var candidateView = (DumbTrader.Views.StrategyEvolutionView)tabs[2].Content;
            var researchView = (DumbTrader.Views.InstrumentResearchPanel)tabs[3].Content;
            Check(candidateView.FindName("Description") is System.Windows.Controls.TextBox { AcceptsReturn: true }
                && candidateView.FindName("Model") is System.Windows.Controls.ComboBox
                && candidateView.FindName("Effort") is System.Windows.Controls.ComboBox
                && candidateView.FindName("Generate") is System.Windows.Controls.Button { IsEnabled: false }
                && candidateView.FindName("Review") is System.Windows.Controls.Button { IsEnabled: false }
                && candidateView.FindName("OpenSource") is System.Windows.Controls.Button { IsEnabled: false }
                && candidateView.FindName("CandidateTabs") is null,
                "the shared form replaces the old management tabs and gates actions without a strategy");
            var cattle = new OFutureContract { Symbol = "LHCX26", ExchangeCode = "CME", MaturityYear = "2026", MaturityMonth = "11" };
            detail.DataContext = new FutureDetailThemeSample(new("LHCX26", "USD", 1, 1, 100), cattle);
            Check(candidateView.Instrument?.Symbol == "LHCX26" && ReferenceEquals(researchView.Instrument, cattle),
                "the candidate and AI tabs follow the selected contract");
            detailTabs.SelectedIndex = 2;
            detailTabs.SelectedIndex = 0;
            var hongKong = new OFutureContract { Symbol = "HBIX26", ExchangeCode = "HKEX", MaturityYear = "2026", MaturityMonth = "11" };
            detail.DataContext = new FutureDetailThemeSample(new("HBIX26", "HKD", 1, 1, 100), hongKong);
            Check(candidateView.Instrument?.Symbol == "HBIX26" && ReferenceEquals(researchView.Instrument, hongKong),
                "the hidden candidate and AI tabs follow contract changes");

            var sidebar = new DumbTrader.Views.SidebarView
            {
                DataContext = new DumbTrader.ViewModels.SidebarViewModel { SelectedIndex = 1 },
                Width = 180
            };
            var summary = new DumbTrader.Views.SummaryView();
            summary.DataContext = new SummaryThemeSample([]);
            var currency = (System.Windows.Controls.ComboBox)summary.FindName("FutureCurrency");
            Check(!currency.HasItems && currency.Visibility == System.Windows.Visibility.Collapsed,
                "summary hides the currency picker before balances arrive");
            var usd = new OFutureBalanceRow("", "", "USD", "12,345.67", "", "25", "", "", "13,245.12",
                "", "", "", "12,000.00", "30", "", "", "");
            var hkd = usd with { CurrencyCode = "HKD", Deposit = "22,500.00" };
            var summaryData = new SummaryThemeSample([usd, hkd]);
            summary.DataContext = summaryData;
            const double summaryWidth = 250;
            const double workspaceHeight = 700;
            summary.Measure(new System.Windows.Size(summaryWidth, double.PositiveInfinity));
            summary.Arrange(new System.Windows.Rect(0, 0, summaryWidth, workspaceHeight));
            summary.UpdateLayout();
            Check(Equals(currency.SelectedItem, usd),
                $"summary displays the first returned balance (items {currency.Items.Count}, index {currency.SelectedIndex}, binding {currency.GetBindingExpression(System.Windows.Controls.ItemsControl.ItemsSourceProperty)?.Status})");
            var stockCard = (System.Windows.Controls.Border)summary.FindName("StockSummaryCard");
            var futureCard = (System.Windows.Controls.Border)summary.FindName("FutureSummaryCard");
            Check(summary.DesiredSize.Height <= workspaceHeight && stockCard.ActualHeight > 0 && futureCard.ActualHeight > 0 &&
                futureCard.TranslatePoint(new System.Windows.Point(), stockCard).Y >= stockCard.ActualHeight,
                $"populated account cards fit vertically in the right dock (height {summary.DesiredSize.Height})");
            currency.SelectedIndex = 1;
            Check(Equals(summaryData.SelectedFutureBalance, hkd), "summary can switch to another returned balance");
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
        if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "strategy", "ofuture", "main", script))) continue;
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

static async Task VerifyStrategyAuthoringAsync(string root)
{
    const string description = "10분봉 종가가 시가보다 높으면 매수";
    var repository = new StrategyCandidateRepository(Path.Combine(root, "authoring-records"));
    repository.SaveOptions(new()
    {
        CliPath = Path.Combine(AppContext.BaseDirectory, "StrategyEvolution.Tests.exe"),
        TimeoutSeconds = 20
    });
    var cli = new CodexStrategyGenerator(repository);
    var authoring = new StrategyAuthoringService(cli, repository);
    var factory = new TestDbFactory();
    var contract = new OFutureContract
    {
        Symbol = "AUTHORTEST", Name = "한글 전략 검증", CurrencyCode = "USD", TickSize = 1, TickValue = 1, OpeningMargin = 100
    };
    var instrument = MarketSnapshotBuilder.Instrument(contract);
    var file = await authoring.GenerateAsync(instrument, description, "authoring-fixture", "high", default);
    try
    {
        var fileName = Path.GetFileName(file.Path);
        Check(fileName.StartsWith("한글 전략 검증_") && file.Details.Description == description
            && StrategySourceFiles.Installed.FutureMainNames().Contains(fileName)
            && authoring.FindLatest(instrument)?.Path == file.Path
            && authoring.FindLatest(instrument with { Symbol = "OTHER" }) is null,
            "saved named futures source is visible to the main strategy list and restored for its own contract");
        var strategy = new OFutureStrategyService(factory, new LoggingService());
        var assignment = new OFutureStrategyAssignment { Contract = contract, MainStrategyPath = fileName };
        Check(OFutureStrategyService.CompletedBarInterval(assignment) == 10, "generated metadata drives the normal bar period");
        Check(OFutureStrategyService.GetStrategyContractMismatch(new()
        {
            Contract = new() { Symbol = "OTHER" }, MainStrategyPath = fileName
        }) is not null, "the generated strategy cannot silently run for a different contract");
        var start = new DateTime(2026, 11, 17);
        await using (var db = factory.CreateDbContext())
        {
            db.EnsureCreatedAndExtended();
            db.OFutureMinuteBars.AddRange(
                new OFutureMinuteBar { Symbol = contract.Symbol, IntervalMinutes = 10, TradeDate = "20261117",
                    TradeTime = "090000", Open = 100, High = 101, Low = 100, Close = 101, Volume = 10 },
                new OFutureMinuteBar { Symbol = contract.Symbol, IntervalMinutes = 10, TradeDate = "20261117",
                    TradeTime = "091000", Open = 102, High = 102, Low = 101, Close = 101, Volume = 10 });
            await db.SaveChangesAsync();
        }
        var result = await new OFutureSimulationService(factory, strategy).RunAsync(assignment, 10000, start, 10, 3);
        Check(result.ChartEvents is [{ Action: "BUY", Kind: OFutureChartEventKind.Signal },
            { Kind: OFutureChartEventKind.Entry, Quantity: 1 }],
            "the normal simulator loads the generated script and fills its requested quantity");

        await ThrowsAsync<InvalidOperationException>(() => authoring.GenerateAsync(instrument, description + " 보완 요청",
            "authoring-fixture", "high", default), "a clarification does not replace the successful file");
        await ThrowsAsync<InvalidOperationException>(() => authoring.GenerateAsync(instrument, description + " 형식 오류 요청",
            "authoring-fixture", "high", default), "numeric candidate code fails the ScriptResult compile check");
        Check(authoring.FindLatest(instrument)?.Path == file.Path, "failed generation keeps the last usable source");
        var editor = StrategySourceEditor.CreateStartInfo("fixture-editor.exe", file.Path);
        Check(editor.ArgumentList.SequenceEqual([file.Path]) && !editor.UseShellExecute, "editor gets one absolute Unicode path argument");

        File.WriteAllText(file.Path, "return UnknownValue;");
        var review = await authoring.ReviewAsync(file, "authoring-fixture", "high", default);
        Check(review.ReviewError is null && review.Diagnostics.Any(item => item.Contains("CS0103"))
            && review.Findings is [{ Severity: "high", Line: 1 }] && StrategyAuthoringService.MatchesReview(file, review),
            "review displays compiler diagnostics and structured AI findings for the modified file");
        var aiFailure = await authoring.ReviewAsync(file, "auth", "high", default);
        Check(aiFailure.ReviewError?.Contains("인증") == true && aiFailure.Diagnostics.Count > 0,
            "an authentication failure preserves available local compiler diagnostics");
        File.WriteAllText(file.Path, "return new ScriptResult(true, \"HOLD\", 0);");
        Check(!StrategyAuthoringService.MatchesReview(file, review), "saving new source invalidates the previous review");
    }
    finally
    {
        File.Delete(file.Path);
        File.Delete(file.Path + ".strategy.json");
    }
    await ThrowsAsync<FileNotFoundException>(() => authoring.ReviewAsync(file, "authoring-fixture", "high", default),
        "evaluation identifies a missing strategy file");

    var stockFiles = new StrategySourceFiles(Path.Combine(root, "strategy"));
    var stockAuthoring = new StrategyAuthoringService(cli, repository, stockFiles);
    var stockInfo = new StockInfo { shcode = "005930", hname = "국내주식 검증" };
    var stock = MarketSnapshotBuilder.Stock(stockInfo);
    var stockFile = await stockAuthoring.GenerateAsync(stock, "일봉 종가가 시가보다 높으면 매수", "authoring-fixture", "high", default);
    Check(Path.GetDirectoryName(stockFile.Path) == Path.Combine(root, "strategy", "main")
        && stockFile.Details is { Market: "Stock", IntervalMinutes: 0 }, "stock generation uses the stock loader path and daily contract");
    await using (var db = factory.CreateDbContext())
    {
        db.StockChartDatas.Add(new StockChartData
        {
            shcode = stock.Symbol, date = "20261117", open = 1000, high = 1001, low = 1000, close = 1001, jdiff_vol = 10
        });
        db.StockChartDatas.Add(new StockChartData
        {
            shcode = stock.Symbol, date = "20261118", open = 1003, high = 1003, low = 1002, close = 1002, jdiff_vol = 10
        });
        await db.SaveChangesAsync();
    }
    var logging = new LoggingService();
    var stockSimulation = new SimulationService(factory, new StrategyService(factory, logging, null!), logging);
    var stockResult = await stockSimulation.RunAsync(new()
    {
        Stock = stockInfo, Strategy = new() { MainStrategyPath = stockFile.Path }
    }, 10000, new DateTime(2026, 11, 17));
    Check(stockResult is { BuyCount: 1, HasOpenPosition: true },
        "a generated stock main strategy can produce a simulated trade by itself");
    var models = CodexStrategyModel.Load();
    Check(models.Count > 1 && models.All(model => model.Efforts.Contains(model.DefaultEffort)), "model picker offers valid per-model defaults");
}

static async Task RunAsync(string root)
{
    await VerifyStrategyAuthoringAsync(root);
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
    var missingCli = new CodexStrategyGenerator(repository);
    await ThrowsAsync<System.ComponentModel.Win32Exception>(() =>
        missingCli.GenerateAsync(Guid.NewGuid(), "test", options, CancellationToken.None), "missing CLI");
    var cliOptions = options with { CliPath = Path.Combine(AppContext.BaseDirectory, "StrategyEvolution.Tests.exe"),
        Model = "ok", TimeoutSeconds = 10 };
    var cliId = Guid.NewGuid();
    var result = await missingCli.GenerateAsync(cliId, "test", cliOptions, CancellationToken.None);
    Check(result.Code == "1" && repository.ReadArtifact(cliId, "codex-run.json").Contains("ExitCode"), "CLI contract and log");
    await ThrowsAsync<InvalidOperationException>(() => missingCli.GenerateAsync(Guid.NewGuid(), "test",
        cliOptions with { Model = "invalid" }, CancellationToken.None), "CLI invalid output");
    await ThrowsAsync<InvalidOperationException>(() => missingCli.GenerateAsync(Guid.NewGuid(), "test",
        cliOptions with { Model = "auth" }, CancellationToken.None), "CLI authentication failure");
    await ThrowsAsync<TimeoutException>(() => missingCli.GenerateAsync(Guid.NewGuid(), "test",
        cliOptions with { Model = "timeout", TimeoutSeconds = 2 }, CancellationToken.None), "CLI deadline");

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
        Strategy = new StrategyInfo { MainStrategyPath = main, BuyStrategyPath = order, SellStrategyPath = order } };
    var log = new LoggingService();
    var result = await new SimulationService(factory, new StrategyService(factory, log, null!), log)
        .RunAsync(assignment, 1000, firstDay) ?? throw new Exception("Missing stock simulation snapshot.");
    Check(result.ChartBars.Count == 5 && result.ChartTraces.Count(f => f.Strategy == main) == 5 &&
        result.ChartTraces.Count(f => f.Strategy == order) == 3 && result.ChartTraces.All(f => f.IntervalMinutes == 0),
        "Stock daily replay records successful stages on HOLD and rejected follow-up orders.");
    var signals = result.ChartEvents.Where(e => e.Kind == OFutureChartEventKind.Signal).ToDictionary(e => e.Id);
    var fills = result.ChartEvents.Where(e => e.Kind != OFutureChartEventKind.Signal).ToArray();
    Check(signals.Count == 4 && signals.Values.All(e => e.Quantity == 1) &&
        fills is [{ Kind: OFutureChartEventKind.Entry, Price: 108, Quantity: 1 },
                  { Kind: OFutureChartEventKind.Exit, Price: 138, Quantity: 1 }] &&
        fills.All(e => e.SignalId.HasValue && signals[e.SignalId.Value].Timestamp < e.Timestamp) &&
        result is { BuyCount: 1, SellCount: 1, HasOpenPosition: false } && Math.Abs(result.FinalCapital - 1029.34) < 1e-8,
        "Requested size, next-open fills and both sides' costs match the stock simulation ledger.");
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
    var services = new OFutureStrategyService(factory, new LoggingService());
    var start = new DateTime(2026, 11, 17, 10, 0, 0);
    await using (var db = factory.CreateDbContext())
    {
        db.EnsureCreatedAndExtended();
        for (var i = -20; i <= 3; i++)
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
    Check(live.PriceGuide is { Position: 0, Levels: { LongEntry: 101, ShortEntry: 99 } },
        "warm history exposes entry levels without emitting a trade signal");
    Check((await live.EvaluateAsync(Quote(10, 110), default)).Count == 0, "first partial bucket is skipped");
    var traces = new List<StrategyTraceFrame>();
    var buy = await live.EvaluateAsync(Quote(20, 90), default, traces);
    Check(live.PriceGuide is { Position: 1, Levels.ExitBoundary: 105 },
        "paper entry moves the guide to the next bar's exit boundary");
    Check((await live.EvaluateAsync(Quote(20, 90), default, traces)).Count == 0, "repeated bucket emits no duplicate markers");
    var sell = await live.EvaluateAsync(Quote(30, 90), default, traces);
    var paper = buy.Concat(sell).ToArray();
    var simulation = await new OFutureSimulationService(factory, services).RunAsync(assignment, 100_000, start.Date, 10, 1);
    Check(traces.Count == 2 && traces[0].Timestamp == start.AddMinutes(10)
        && traces[0].Values.Any(v => v.Series == "상단 돌파 기준" && v.Value == 101)
        && traces[0].Values.Any(v => v.Kind == StrategyTraceKind.Condition && v.Value == 110)
        && traces.All(trace => trace.Strategy == assignment.MainStrategyPath && trace.IntervalMinutes == 10
            && simulation.ChartTraces.Single(v => v.Timestamp == trace.Timestamp).Values.SequenceEqual(trace.Values)),
        "live and simulated traces use the same decision-time thresholds before the window advances");
    Check(simulation.ChartTraces.Any(t => simulation.ChartEvents.All(e => e.Timestamp != t.Timestamp)
        && t.Values.Any(v => v.Kind == StrategyTraceKind.Step)),
        "HOLD bars retain their thresholds without trade markers");
    Check(paper.Length == 4 && simulation.ChartEvents.Count == 4, "signal and actual position change markers in both paths");
    Check(paper.Select(e => (e.Timestamp, e.Price, e.Kind, e.Action))
        .SequenceEqual(simulation.ChartEvents.Select(e => (e.Timestamp, e.Price, e.Kind, e.Action))),
        "shared completed-bar script and signal/fill coordinates");
    Check(paper[1].SignalId == paper[0].Id && paper[3].SignalId == paper[2].Id
        && paper[1].Kind == OFutureChartEventKind.Entry && paper[3].Kind == OFutureChartEventKind.Exit,
        "paper fill markers link to the originating signal");
    Check(simulation.EntryCount == 1 && simulation.ExitCount == 1, "simulation marker counts match ledger");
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
    Check(insufficientMargin.EntryCount == 0 && insufficientMargin.ChartEvents.Count == 2
        && insufficientMargin.ChartEvents.All(e => e.Kind == OFutureChartEventKind.Signal
            && e.Detail?.Contains("증거금") == true),
        "insufficient margin keeps signal markers without creating simulated fills");

    await using (var db = factory.CreateDbContext())
    {
        var finalBar = await db.OFutureMinuteBars.SingleAsync(bar => bar.Symbol == symbol && bar.TradeTime == "103000");
        finalBar.Open = finalBar.High = finalBar.Low = finalBar.Close = 130;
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
    var service = new OFutureStrategyService(factory, new LoggingService());
    var assignment = new OFutureStrategyAssignment
    {
        Contract = new OFutureContract { Symbol = "CUSZ26", TickSize = 1, TickValue = 10, OpeningMargin = 100 },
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
    var contract = new OFutureContract { Symbol = "MINUTE-FIXTURE", TickSize = 1, TickValue = 10, OpeningMargin = 100 };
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

sealed class FutureDetailThemeSample(StrategyInstrument instrument, OFutureContract contract)
{
    public StrategyInstrument CandidateInstrument { get; } = instrument;
    public OFutureContract[] OFutureWatchlist { get; } = [contract];
    public OFutureContract? SelectedOFutureContract { get; set; } = contract;
}

sealed class SummaryThemeSample(IReadOnlyList<OFutureBalanceRow> rows)
{
    public string AccountNumber => "모의 계좌";
    public string AccountName => "";
    public string AccountDetailName => "";
    public int Dps => 12345000;
    public double PnlRat => 1.87;
    public int InvstOrgAmt => 4390000;
    public int InvstPlAmt => 82100;
    public long BalanceValue => 4278000;
    public string StockBalanceStatus => "잔고 갱신 10:35:00";
    public string StockReturnText => "기간 수익률 1.87%";
    public string FutureStatus => FutureRows.Count == 0 ? "해외선물 계좌를 조회하세요." : "";
    public IReadOnlyList<OFutureBalanceRow> FutureRows { get; } = rows;
    public OFutureBalanceRow? SelectedFutureBalance { get; set; } = rows.FirstOrDefault();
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
