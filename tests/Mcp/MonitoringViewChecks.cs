using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DumbTrader.Services;
using DumbTrader.ViewModels;
using DumbTrader.Views;
using Microsoft.Extensions.DependencyInjection;

internal static class MonitoringViewChecks
{
    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException("Monitoring UI: " + message);
    }

    internal static Task RunAsync(string folder)
    {
        var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { Run(folder); result.SetResult(); }
            catch (Exception error) { result.SetException(error); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return result.Task;
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 10, 1, 15, 8, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FutureList
    {
        public System.Collections.ObjectModel.ObservableCollection<OFutureCardViewModel> OFutureCards { get; } = [];
        public OFutureCardViewModel? SelectedOFutureCard { get; set; }
    }

    private static void Run(string folder)
    {
        // Load just the UI resources. Pumping the dispatcher must never start brokerage services.
        var app = new Application
        {
            Resources = new ResourceDictionary { Source = new Uri("/DumbTrader;component/Views/MainTheme.xaml", UriKind.Relative) }
        };
        var theme = new ApplicationTheme(app, Path.Combine(folder, "theme"));
        theme.Select(Appearance.Light);
        Render(new StockWatchlistView(), "stock-watchlist");
        Render(new OFutureWatchlistView(), "future-watchlist");
        foreach (var detail in new UserControl[] { new StockDetailView(), new OFutureDetailView() })
        {
            var tabs = LogicalTreeHelper.GetChildren(detail).OfType<DependencyObject>()
                .SelectMany(Descendants).OfType<TabItem>().ToArray();
            Require(tabs.All(t => !Equals(t.Header, "AI 판단")), "manual tabs");
            var panel = (ManualRiskPanel)tabs.Single(t => Equals(t.Header, "설정")).Content;
            Require(panel.Market == (detail is StockDetailView ? "Stock" : "OFuture"), "manual market");
            panel.Store = new ManualRiskStore(Path.Combine(folder, panel.Market + ".json"));
            var instrument = new DumbTrader.Models.StrategyInstrument("TEST", "KRW", 1, 1, 100, panel.Market);
            var account = panel.Store.Journal.Open(instrument, "test.cs");
            var ledger = new StrategyLedger(instrument, new(), 10000, 5);
            ledger.Fill(new(DumbTrader.Models.StrategyAction.Buy, 3, "", 0), 100);
            var at = new DateTime(2026, 12, 17, 10, 0, 0);
            panel.Store.Journal.Commit(account, new(ledger.Save(), at, 0, null),
                [new(Guid.NewGuid(), at, 100, 3, "BUY", DumbTrader.Models.OFutureChartEventKind.Entry, "TEST", "test.cs", "페이퍼")]);
            panel.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            Require(panel.History.Items.Count == 1 && panel.ResetBook.IsEnabled && panel.Balance.Text.Contains("매수 3"),
                "paper ledger loads history, position and scoped reset");
            Require(panel.Contracts.Visibility == (detail is StockDetailView ? Visibility.Collapsed : Visibility.Visible),
                "contract settings");
            Require(panel.Capital.Visibility == Visibility.Visible && panel.Capital.Text.Length > 0,
                "paper capital setting is populated for both markets");
        }
        static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
        {
            yield return parent;
            foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
                foreach (var element in Descendants(child)) yield return element;
        }
        VerifyAccountPasswords(folder);
        VerifyStockSubscriptions(folder);
        var futureList = new FutureList();
        var saved = new OFutureCardViewModel(new() { Symbol = "TESTZ26", Name = "저장 계약" });
        var temp = new OFutureCardViewModel(new() { Symbol = "TESTH27", Name = "차근월" }) { IsTemporary = true };
        futureList.OFutureCards.Add(saved);
        futureList.OFutureCards.Add(temp);
        var dashboard = new OFutureDashboardView { DataContext = futureList };
        var contracts = (DataGrid)dashboard.FindName("DashboardContracts");
        Render(dashboard, "");
        contracts.SelectedIndex = 1;
        dashboard.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
        Require(contracts.Items.Count == 2 && futureList.SelectedOFutureCard == temp &&
            temp.ListName == "[AI 임시] 차근월" && saved.ListName == "저장 계약", $"AI future is selectable beside saved contracts ({contracts.Items.Count}, {futureList.SelectedOFutureCard?.Symbol}, {temp.ListName})");
        Require(dashboard.AutoRollButton.IsChecked == false, "future rolling defaults to off");
        dashboard.AutoRollButton.IsChecked = true;
        dashboard.AutoRoll.Advance();
        Require(futureList.SelectedOFutureCard == saved, "future rolling wraps to first contract");
        dashboard.AutoRollButton.IsChecked = false;
        Require(futureList.SelectedOFutureCard == temp, "future rolling restores manual selection");
        dashboard.AutoRollButton.IsChecked = true;
        dashboard.AutoRoll.Advance();
        contracts.SelectedIndex = 1;
        Require(dashboard.AutoRollButton.IsChecked == false && futureList.SelectedOFutureCard == temp,
            "manual contract selection stops rolling");
        futureList.OFutureCards.Remove(temp);
        Require(contracts.Items.Count == 1 && contracts.Items[0] == saved, "AI future removed independently");
        var clock = new Clock();
        var store = new SupervisorStore(Path.Combine(folder, "monitoring-view.db"));
        var catalog = new SupervisorCatalog(Path.Combine(AppContext.BaseDirectory, "strategy", "supervisor"));
        var logs = new SupervisorReasoningLogBuffer(Path.Combine(folder, "reasoning"));
        var repository = new StrategyCandidateRepository(folder);
        repository.CodexUsage.Record(clock.Now, Guid.NewGuid(), "fixture", 1250, new(14520, 450, 10890, 14520, 20, 1));
        using var supervisor = new MarketSupervisor(ScalpingChecks.MonitoringBroker(catalog), null!, store, catalog, clock, new LoggingService(), reasoningLogs: logs);
        using var provider = new ServiceCollection().AddSingleton(supervisor).AddSingleton(store).AddSingleton(repository)
            .AddSingleton<TimeProvider>(clock).AddSingleton<MonitoringTape>().AddSingleton<MonitoringData>()
            .AddSingleton<XingTrQuerySchedulerService>().AddSingleton<AiMonitoringViewModel>().BuildServiceProvider();
        var main = new MainViewModel(provider, 8);
        var view = (AiMonitoringView)main.CurrentView!;
        var model = (AiMonitoringViewModel)view.DataContext;
        var nav = main.SidebarViewModel;
        Require(nav.NavigationItems[7] == "AI 운용" && nav.NavigationItems[8] == "AI 운용 모니터링", "sibling navigation");
        model.ActivateAsync().GetAwaiter().GetResult();
        Require(model.IsOverview && model.Stock.Summary == "아직 발표된 판단 없음", "direct empty state");
        Render(view, "empty");
        Require(view.CacheHitRate.Text.Contains($"{75d:F1}%") && model.Today.Tokens.Input == 14520,
            "monitoring displays weighted cache hit rate and input tokens");
        Require(!model.AutoRoll && view.AutoRollButton.IsChecked == false, "manual overview by default");
        view.AutoRollButton.SetCurrentValue(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, true);
        Require(model.AutoRoll && model.OverviewStock == model.Stock && model.OverviewFuture == model.Future &&
            model.OverviewHeading.Contains("후보 대기"), "empty candidates leave the manual cards alone");
        model.AutoRoll = false;
        Require(view.MarketTab.IsSelected && view.MonitoringTabs.Items.Cast<TabItem>().Select(t => t.Header?.ToString())
            .SequenceEqual(["시장별 판단", "운용 현황", "거래 모니터링", "시장 조사", "모의 비교", "AI 추론 로그", "전략 카탈로그"]),
            "monitoring owns the operational results and analysis tabs");
        view.StatusTab.IsSelected = true;
        Render(view, "status");
        Require(view.PipelineSummaryText.Text.Contains("AI 선정") && view.Status.Text == supervisor.Message &&
            ((DockPanel)view.StatusTab.Content).Children.OfType<SupervisorStatusPanel>().Single().AllInstruments,
            "pipeline, supervisor messages and all instruments");
        view.ScalpTab.IsSelected = true;
        Render(view, "scalp");
        Require(view.ScalpStrategy.Items.Count == 4 && view.ScalpMarket.Items.Count == 3 &&
            !string.IsNullOrWhiteSpace(view.ScalpSummary.Text), "scalp filters and empty state");
        view.ResearchTab.IsSelected = true;
        Require(view.ResearchResult.Text.Contains("조사 결과 대기"), "research loads on selection");
        view.ShadowTab.IsSelected = true;
        Require(view.ShadowResult.Text.Contains("서버 봉 대조"), "shadow comparison loads on selection");
        view.CatalogTab.IsSelected = true;
        Render(view, "catalog");
        Require(view.CatalogGrid.Items.Count > 0 && view.CatalogGrid.SelectedIndex == 0 &&
            view.CatalogEntryRuleText.Text == model.Strategies[0].EntryRule, "read-only strategy details");
        view.MarketTab.IsSelected = true;
        var cutoff = clock.Now.AddSeconds(-8);
        var stock = new SupervisorInstrument("Stock/KOSPI/123456", "Stock", "123456", "가상전자", "KOSPI", null);
        var future = new SupervisorInstrument("OFuture/CME/TESTH27@2027-03", "OFuture", "TESTH27", "모의 선물", "CME", "2027-03")
            { Currency = "USD", MasterTick = 1, TickValue = 2, BaseProductCode = "TEST" };
        MonitoringDecision Publish(SupervisorInstrument item, string account, string direction)
        {
            var candles = Enumerable.Range(0, 32).Select(i =>
            {
                var at = cutoff.AddMinutes(i - 31);
                var price = 20000 + i + (i % 5 - 2) * 3;
                return new MonitoringCandle(at, at, price - 3, price + 5, price - 4, price, 80 + i % 4 * 25,
                    19998 + i/2, 160 - i*13, (i % 4 - 2) * 12, true);
            }).ToArray();
            var book = new MonitoringDepth(cutoff, cutoff, [20020,20019,20018,20017,20016],
                [20021,20022,20023,20024,20025], [100,60,30,30,20], [120,100,80,40,20], -20, 1);
            var tape = new MonitoringSnapshot { Candles = candles, Books = [book], Status = "실시간", Session = "수집 시작 이후" };
            var frame = new MonitoringFrame(1, tape, new(item.Id, 1) { ReceivedAtUtc = cutoff, MarketSummary = "시장 자료", Status = "조회값" });
            var evidence = new MonitoringEvidence("tr/1", "최근 분봉 가격", item.Id, "인용", "", "A", "price",
                cutoff, cutoff.AddMinutes(-5), cutoff, []);
            var d = new MonitoringDecision(Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), account, "계좌 " + account,
                item, cutoff.AddSeconds(-2), cutoff, default, cutoff.AddMinutes(30), direction, null,
                "가격과 체결 흐름이 달라 다음 봉을 확인합니다.", "보유 없음", "", new(5, 1, 50000, 10), "VWAP 하향 이탈", [evidence]);
            supervisor.Monitoring.Publish(item.Market, [new(d, SupervisorStore.CompressMonitoringSnapshot(JsonSerializer.Serialize(frame)))]);
            return supervisor.Monitoring.Latest(item.Market)!;
        }
        Publish(stock, "AAA", "watch");
        var pinned = Publish(future, "AAA", "watch");
        clock.Now = clock.Now.AddSeconds(4);
        Publish(future, "BBB", "short");
        model.Refresh();
        Require(model.Notice.Length == 0 && model.Stock.Direction == "관망" && model.Future.Direction == "숏 진입 검토" &&
            model.Events.Length == 3, "independent publication");
        Require(model.Events.Any(e => e.Target.Contains("가상전자(123456)")) &&
            model.DisplayStocks(stock.Id + " · 재분석") == "가상전자(123456) · 재분석" &&
            model.DisplayStocks("Stock/KOSDAQ/0091L0") == "Stock/KOSDAQ/0091L0", "stock names and unknown ID fallback");
        Require(model.Future.PriceTitle == "판단 자료 가격", "saved price distinguished from a live price");
        Require(model.Stock.Plot is { Price.Length: 32, Frame.Tape.Candles.Length: 0, Notice: "발표 당시 시세" },
            "published candles visible before the first tick and separate from the live tape");
        var tape = provider.GetRequiredService<MonitoringTape>();
        var start = clock.Now;
        for (var i = 0; i <= 6; i++)
        {
            clock.Now = start.AddMinutes(i);
            tape.StockTrade(null, new()
            {
                shcode = stock.Symbol, chetime = $"10{15 + i:00}12", price = 70000 + i * 10,
                volume = 110 + 10 * i, msvolume = 60 + 7 * i, mdvolume = 50 + 3 * i, cvolume = 10, exchname = "KRX"
            });
            tape.FutureTrade(null, new()
            {
                Symbol = future.Symbol, Price = 20000 + i, TradeQuantity = 10, TotalQuantity = 100 + i * 10,
                BuyTradeQuantity = 50 + i * 2, SellTradeQuantity = 50 + i * 8,
                OverseasDate = "20261209", TradeTime = $"19{15 + i:00}12",
                KoreaDate = "20261210", KoreaTradeTime = $"10{15 + i:00}12"
            });
        }
        tape.SetSession(future, start.AddHours(-1), start.AddHours(4));
        model.Refresh();
        Require(model.Future.PriceTitle == "최근 체결" && model.Future.Plot?.Pins.Length == 1 &&
            model.Stock.Plot?.Pins.Length == 1 && model.Future.After.Contains("발표 이후"), "quotes alone create no pins");
        var snapshot = MonitoringData.Replay(pinned, supervisor.Monitoring.Snapshot(pinned.DecisionId));
        var delayed = snapshot with { Research = snapshot.Research! with { Index = [new(cutoff, 1, clock.Now)] } };
        Require(MonitoringData.Replay(pinned, JsonSerializer.Serialize(delayed)).Research == null,
            "nested late receipt excluded");
        Render(view, "overview");
        model.Show("OFuture");
        model.Future.Interval = "5분";
        model.Future.Lower = "가격대별 거래량";
        Require(model.Future.Accounts.Length == 2 && model.Future.Decision!.AccountKey == "BBB", "per-account selectors");
        model.Freeze(pinned);
        var replay = model.Detail!;
        replay.Highlight(replay.Evidence[0]);
        Render(view, "replay");
        Require(replay.Decision!.AccountKey == "AAA" && replay.Direction == "관망" && replay.Plot!.Pins.Length == 1 &&
            replay.Plot.Price.Length == 32 && replay.Focus?.Focused == true && replay.Plot.Frame.Tape.Book!.ImbalancePercent == -20,
            "as-of replay and evidence");
        Require(view.Chart.ActualHeight >= 150 && ReferenceEquals(view.Chart.Plot, replay.Plot), "chart visible at reduced workspace size");
        foreach (var name in replay.LowerOptions) { replay.Lower = name; Render(view, ""); }
        var sessionId = Guid.Parse(pinned.AnalysisSessionId);
        logs.BeginSession(new(sessionId, "OFuture", "계좌 AAA", null, null, cutoff, null, "진행 중", 2, [], [], null));
        logs.AppendStep(sessionId, new(1, cutoff, "시세 조회", "가격 확인", "해외선물 분석 상세", 70));
        logs.BeginSession(new(Guid.NewGuid(), "Stock", "계좌 BBB", null, null, clock.Now, null, "진행 중", 1, [], [], null));
        view.ReasoningLogTab.IsSelected = true;
        view.ReasoningMarketFilter.SelectedIndex = 1;
        Require(view.ReasoningSessionGrid.Items.Count == 1, "stock session filter");
        view.MarketTab.IsSelected = true;
        view.OpenLogButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Render(view, "reasoning");
        Require(main.CurrentView == view && view.ReasoningLogTab.IsSelected && view.ReasoningAutoSelectCheck.IsChecked == false &&
            view.ReasoningSessionGrid.SelectedIndex == 1 && view.ReasoningStepsGrid.Items.Count == 1 &&
            view.ReasoningDetailText.Text == "해외선물 분석 상세", "open the pinned session in place despite previous stock filter");
        view.ShowReasoningLog(Guid.NewGuid().ToString("N"));
        Require(view.ReasoningSessionGrid.SelectedItem == null && view.ReasoningWarningsText.Text.Contains("해당 발표") &&
            view.ReasoningDetailText.Text == "", "a missing reasoning log must not reference another decision");
        view.ReasoningAutoSelectCheck.IsChecked = true;
        Require(view.ReasoningSessionGrid.SelectedIndex == 0, "return to latest reasoning session");
        view.MarketTab.IsSelected = true;
        Render(view, "");
        Require(model.IsReplay && model.Detail == replay && ReferenceEquals(view.Chart.Plot, replay.Plot),
            "switching monitoring tabs preserves the announcement");
        model.ReturnLive.Execute(null);
        Require(!model.IsReplay && model.Detail == model.Future && model.Detail.Interval == "5분" &&
            model.Detail.Lower == "가격대별 거래량" && model.Detail.Decision!.AccountKey == "BBB", "live preferences");
        theme.Select(Appearance.Dark);
        model.Freeze(model.Stock.Decision!);
        // Detached off-screen visuals do not receive Window theme invalidations.
        Render(new AiMonitoringView { DataContext = model }, "stock");
        model.Show("Stock");
        ChartHistory(model.Stock, new AiMonitoringView { DataContext = model }, snapshot.Tape.Book!,
            supervisor.Monitoring, provider.GetRequiredService<MonitoringData>());
        var otherStock = stock with { Id = "Stock/KOSPI/654321", Symbol = "654321", Name = "가상금융" };
        var otherFuture = future with { Id = "OFuture/CME/TESTM27@2027-06", Symbol = "TESTM27", ContractMonth = "2027-06" };
        Publish(otherStock, "AAA", "watch");
        Publish(otherFuture, "BBB", "watch");
        model.Show(null);
        model.Stock.Selected = model.Stock.Instruments.Single(i => i.Instrument.Id == stock.Id);
        model.Future.Selected = model.Future.Instruments.Single(i => i.Instrument.Id == future.Id);
        model.Future.Account = model.Future.Accounts.Single(a => a.Key == "AAA");
        model.Future.Interval = "1분";
        model.AutoRoll = true;
        Require(model.OverviewStock.Item == stock && model.OverviewFuture.Item == future, "start on selected candidates");
        clock.Now = clock.Now.AddSeconds(5);
        model.Refresh();
        Require(model.OverviewStock.Item == otherStock && model.OverviewFuture.Item == otherFuture,
            "unexpired announcements before the first scan, deduplicated by instrument");
        model.AutoRoll = false;
        void Scan(params SupervisorInstrument[] items)
        {
            var scan = new SupervisorUniverse(items.DistinctBy(i => i.Id).ToDictionary(i => i.Id),
                items.Select(i => new SupervisorCandidate(i, 789, null, null)).ToArray(), "fixture") { ScannedAt = clock.Now };
            typeof(MarketSupervisor).GetField("_universe", System.Reflection.BindingFlags.NonPublic |
                System.Reflection.BindingFlags.Instance)!.SetValue(supervisor, scan);
            model.Refresh();
        }
        var extra = stock with { Id = "Stock/KOSPI/123123", Symbol = "123123", Name = "가상통신" };
        Scan(stock, stock, otherStock, extra, future, otherFuture);
        view.AutoRollButton.SetCurrentValue(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, true);
        void Advance(int milliseconds)
        {
            clock.Now = clock.Now.AddMilliseconds(milliseconds);
            model.Refresh();
        }
        Advance(4999);
        Require(model.OverviewStock.Item == stock && model.OverviewFuture.Item == future, "hold the full five seconds");
        Advance(1);
        Render(new AiMonitoringView { DataContext = model }, "rolling");
        Require(model.OverviewStock.Item == otherStock && model.OverviewFuture.Item == otherFuture &&
            model.OverviewStock.Plot?.Price.Length == 32 && model.OverviewFuture.Plot?.Price.Length == 32 &&
            view.StockCard.Content == model.OverviewStock && view.FutureCard.Content == model.OverviewFuture &&
            model.OverviewHeading.Contains("2/3") && model.OverviewHeading.Contains("2/2"),
            "both overview cards, charts and counters follow the scan");
        tape.StockTrade(null, new()
        {
            shcode = otherStock.Symbol, chetime = "102122", price = 20042,
            volume = 110, msvolume = 60, mdvolume = 50, cvolume = 10, exchname = "KRX"
        });
        model.Refresh();
        Require(model.OverviewStock.PriceTitle == "최근 체결" &&
            model.OverviewStock.Plot is { Price.Length: 32, Notice: "발표 당시 시세", Frame.Tape.Latest.Close: 20042 },
            "a single live candle updates the quote without displacing preview history");
        Advance(5000);
        Require(model.OverviewStock.Item == extra && model.OverviewStock.PriceTitle == "스캔 가격" &&
            model.OverviewFuture.Item == future && model.OverviewFuture.Account?.Key == "AAA" &&
            tape.Read(otherStock).Status == "미구독", "independent wrap, preserve account and release previous preview");
        Advance(5000);
        Require(model.OverviewStock.Item == stock && model.OverviewFuture.Item == otherFuture, "stock wrap");
        Scan(otherStock, otherFuture);
        Advance(5000);
        Require(model.OverviewStock.Item == otherStock && model.OverviewFuture.Item == otherFuture, "single replacement per market");
        Scan(otherStock, stock);
        Require(model.OverviewFuture == model.Future, "an empty market keeps its manual selection");
        view.StatusTab.IsSelected = true;
        Advance(10000);
        Require(model.OverviewStock == model.Stock && tape.Read(otherStock).Status == "미구독", "pause on non-market tabs");
        view.MarketTab.IsSelected = true;
        Advance(5000);
        Require(model.OverviewStock.Item == otherStock, "resume on overview");
        model.AutoRoll = false;
        Require(model.OverviewStock == model.Stock && model.Stock.Item == stock && model.Stock.Main == "시장 지수" &&
            model.OverviewFuture == model.Future && model.Future.Item == future && model.Future.Account?.Key == "AAA" &&
            view.AutoRollButton.IsChecked == false, "turning off restores manual boards and settings");
        Scan(stock, otherStock, future, otherFuture);
        model.AutoRoll = true;
        Advance(5000);
        Advance(1500);
        model.Navigate.Execute(model.OverviewStock);
        var rollingView = new AiMonitoringView { DataContext = model };
        Render(rollingView, "rolling-stock");
        Require(model.Detail == model.OverviewStock && model.Detail.Item == otherStock &&
            model.Detail.Main == model.Stock.Main && model.Detail.RollPosition == "2/2" &&
            rollingView.AutoRollButton is { Visibility: Visibility.Visible, IsChecked: true } &&
            rollingView.RollingTarget.Text.Contains(otherStock.Symbol) && rollingView.Chart.Plot == model.Detail.Plot &&
            tape.Read(otherFuture).Status == "미구독", "open visible stock with its chart and release hidden future");
        model.Detail!.Main = "가격 · VWAP";
        model.Detail.Interval = "5분";
        Advance(3499);
        Require(model.Detail.Item == otherStock, "opening detail preserves the overview timer");
        Advance(1);
        Require(model.Detail.Item == stock && model.Detail.Interval == "5분" && model.Detail.Main == "가격 · VWAP" &&
            model.Stock.Interval == "1분" && model.Stock.Main == "시장 지수", "rolling stock panel preferences are independent");
        model.Navigate.Execute("OFuture");
        Require(model.Detail == model.OverviewFuture && model.Detail.Item == future && model.Detail.Account?.Key == "AAA",
            "top-level futures navigation keeps rotation enabled");
        Advance(5000);
        Render(rollingView, "rolling-future");
        Require(model.Detail!.Item == otherFuture && model.Detail.Account?.Key == "BBB" &&
            rollingView.RollingTarget.Text.Contains(otherFuture.Symbol) && rollingView.Chart.Plot == model.Detail.Plot &&
            model.Detail.Plot?.Price.Length == 32 && tape.Read(otherStock).Status == "미구독",
            "futures contract, account, chart and subscription advance together");
        model.Detail.Aux = "월물 간 가격차";
        Require(model.Detail.Peer == future, "rolling comparison follows the displayed month");
        Advance(5000);
        Require(model.Detail.Item == future && model.Detail.Peer == otherFuture, "comparison rolls to another contract");
        model.Freeze(pinned);
        Advance(10000);
        Render(rollingView, "");
        Require(model.IsReplay && model.Detail?.Decision == pinned && model.AutoRoll &&
            rollingView.AutoRollButton.Visibility == Visibility.Collapsed && tape.Read(otherFuture).Status == "미구독",
            "replay remains fixed with rotation suspended");
        model.ReturnLive.Execute(null);
        Advance(5000);
        Require(model.Detail == model.OverviewFuture && model.Detail.Item == otherFuture, "return to rolling live futures");
        rollingView.AutoRollButton.SetCurrentValue(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, false);
        Advance(5000);
        Require(!model.AutoRoll && model.Detail == model.Future && model.Detail.Item == future &&
            model.Detail.Account?.Key == "AAA" && model.Detail.Aux == "5단 잔량", "manual futures restored in place");
        model.Show("Stock");
        rollingView.AutoRollButton.SetCurrentValue(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, true);
        Advance(5000);
        Require(model.Detail?.Item == otherStock && model.Detail.IsPreview, "enable from stock detail");
        Scan(future);
        Require(model.Detail == model.Stock && model.Header.Contains("후보 대기"), "empty stock falls back to manual detail");
        Scan(otherStock, stock, future);
        Advance(5000);
        Advance(5000);
        Render(rollingView, "");
        Require(model.Detail!.Item == otherStock && rollingView.PinTarget.Command != null, "recover when stock candidates return");
        rollingView.PinTarget.Command!.Execute(null);
        Advance(5000);
        Require(!model.AutoRoll && model.Detail == model.Stock && model.Stock.Item == otherStock &&
            model.Future.Item == future, "pinning selects only the displayed market and stops rotation");
        model.Show(null);
        model.Deactivate();
        Require(tape.Read(stock).Status == "미구독" && tape.Read(future).Status == "미구독" &&
            tape.Read(otherStock).Status == "미구독", "monitor subscriptions released");
        model.ActivateAsync().GetAwaiter().GetResult();
        model.Deactivate();
        Require(tape.Read(stock).Status == "미구독" && tape.Read(future).Status == "미구독", "repeated subscribe/unsubscribe");
        model.AutoRoll = true;
        store.SaveCodexSettings(SupervisorCodexSettings.FromInput("test-model", null));
        nav.SelectedIndex = 7;
        var operation = (MarketSupervisorView)main.CurrentView!;
        Render(operation, "settings");
        Require(operation.StockHorizon.SelectedValue as string == "Auto" &&
            operation.FutureHorizon.SelectedValue as string == "Auto", "legacy horizon defaults");
        foreach (var style in SupervisorCodexSettings.Styles)
        foreach (var horizon in SupervisorCodexSettings.Horizons.Keys)
        {
            operation.StockStyle.SelectedItem = operation.FutureStyle.SelectedItem = style;
            operation.StockHorizon.SelectedValue = operation.FutureHorizon.SelectedValue = horizon;
            Require((string)operation.StockStyle.SelectedItem == style && (string)operation.FutureStyle.SelectedItem == style &&
                (string)operation.StockHorizon.SelectedValue == horizon && (string)operation.FutureHorizon.SelectedValue == horizon,
                "investment period and trading style independent");
        }
        Require(operation.FindName("StockPassword") == null && operation.FindName("FuturePassword") == null,
            "account passwords are managed outside AI settings");
        Require(operation.StockAccount != null && operation.FutureAccount != null && operation.CodexModel.Text == "test-model" &&
            operation.MaxConcurrentInput.Text.Length > 0 && operation.Analysis.Content?.ToString() == "▶ AI 분석 시작" &&
            operation.Auto.IsEnabled && operation.Auto.Content?.ToString() == "AI 자동매매 시작",
            "accounts, model, risk settings and operating controls");
        Require(new[] { "PipelineSummaryText", "Status", "ResearchResult", "ShadowResult", "ReasoningLogTab", "CatalogGrid" }
            .All(name => operation.FindName(name) == null), "operation settings exclude monitoring outputs");
        nav.SelectedIndex = 8;
        Render((AiMonitoringView)main.CurrentView!, "");
        Require(((AiMonitoringView)main.CurrentView!).AutoRollButton.IsChecked == true, "AI rolling survives navigation");
        Require(main.CurrentView is AiMonitoringView && !supervisor.Automatic && !supervisor.AnalysisEnabled,
            "read-only navigation");
        VerifyScalpTab((AiMonitoringView)main.CurrentView!,supervisor,store,clock.Now);
        VerifyMarketSelection(operation, supervisor, store, provider);
        Console.WriteLine("Monitoring: WPF navigation, automatic rotation, manual restore, two themes, replay and live return passed.");
    }

    private static void VerifyMarketSelection(MarketSupervisorView view, MarketSupervisor supervisor,
        SupervisorStore store, IServiceProvider provider)
    {
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Click(view.ReloadAccounts);
        Require(view.StockAccount.SelectedIndex==0 && view.FutureAccount.SelectedIndex==0,
            "explicit market opt-outs restored on refresh");
        view.StockAccount.SelectedIndex = 1;
        var reopened = new MarketSupervisorView(provider);
        Click(reopened.ReloadAccounts);
        Require(reopened.StockAccount.SelectedIndex==1 && reopened.FutureAccount.SelectedIndex==0 &&
            !supervisor.AnalysisEnabled, "stock only restored without starting AI");
        reopened.FutureAccount.SelectedIndex = 1;
        supervisor.Configure(supervisor.Accounts, true);
        reopened.StockAccount.SelectedIndex = 0;
        Require(supervisor.Accounts.Length==2, "edits do not silently switch active accounts");
        Click(reopened.ApplyAccounts);
        Require(supervisor.Automatic && supervisor.Accounts.Single().Market=="OFuture" &&
            reopened.MarketStatus.Text.Contains("국내주식 AI 꺼짐"), "disable stock and keep futures active");
        Click(reopened.ReloadAccounts);
        Require(reopened.StockAccount.SelectedIndex==0 && reopened.FutureAccount.SelectedIndex==1,
            "account refresh preserves disabled stock market");
        reopened.FutureAccount.SelectedIndex = 0;
        Click(reopened.ApplyAccounts);
        Require(!supervisor.AnalysisEnabled && !supervisor.Automatic && supervisor.Accounts.Length==0 &&
            store.LoadSelectedAccounts() is { Length:2 } choices && choices.All(a=>a.AccountNumber==""),
            "turn off both markets and persist empty selections");
    }

    private static void VerifyScalpTab(AiMonitoringView view, MarketSupervisor supervisor, SupervisorStore store, DateTimeOffset now)
    {
        var account = new SupervisorAccount("0000","fixture","Stock") { Key = "monitor-fixture" };
        var signal = new ScalpSignal("entry",account.Key,"Stock","Stock/KOSPI/123456","가상전자(123456)",
            RealtimeStrategies.Id,now,1,1020,1019,1020,"KRW",1,1,"접수");
        store.SaveSignalCheck(new(Guid.NewGuid(),1,now,now,now,"접수"),signal);
        var order = store.ReserveSignal(new(account.Key,signal.Instrument,0,now,
            new(DumbTrader.Models.SupervisorOrderSide.Buy,3,1020),"423","accepted")
            { SignalId=signal.Id, ScalpTradeId=signal.Id, Opening=true })!;
        Require(store.ApplyNotice(order,new("Stock","0000","123456","20261210","SC1","423","","7",3,1020,"2",false,now)),
            "fixture stock fill");
        var exit = new SupervisorSubmission(account.Key,signal.Instrument,order.Bar+1,now.AddSeconds(45),
            new(DumbTrader.Models.SupervisorOrderSide.Sell,3,1017){Tag="hard-stop-loss"},"424","accepted")
            { ScalpTradeId=signal.Id };
        Require(store.Reserve(exit) && store.ApplyNotice(exit,new("Stock","0000","123456","20261210","SC1",
            "424","","8",3,1017,"1",false,exit.At)), "fixture scalp exit");
        store.SaveSignalCheck(new(Guid.NewGuid(),2,null,null,now,"신호 만료"),signal with
            { Id="expired", At=now.AddSeconds(5), Strategy=RealtimeStrategies.PullbackId, Outcome="신호 만료" });
        store.SaveSignalCheck(new(Guid.NewGuid(),3,null,null,now,"신호 만료"),signal with
            { Id="yesterday", At=MarketTime.KoreaStart(MarketTime.KoreaDay(now)).AddSeconds(-1), Outcome="신호 만료" });
        supervisor.Configure([account],false,false);
        var context = SynchronizationContext.Current;
        try
        {
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
            view.ScalpTab.IsSelected = true;
            for (var i=0; i<100 && view.ScalpGrid.Items.Count<2; i++)
            {
                Thread.Sleep(10);
                view.Dispatcher.Invoke(()=>{}, System.Windows.Threading.DispatcherPriority.ContextIdle);
            }
            Render(view,"scalp-signals");
            Require(view.ScalpGrid.Items.Count==2 && view.ScalpDetails.Text.Contains("신호 만료") &&
                view.ScalpSummary.Text.Contains("신호 만료 1건") && view.ScalpCapacity.Text.Contains("최근 10분 TR 0회") &&
                view.ScalpCapacity.Text.Contains("전체 잔여 200회"), "display order and expiry");
            Require(view.TradeClock.Text.Contains($"{TimeZoneInfo.ConvertTime(now,MarketTime.Seoul):yyyy-MM-dd HH:mm:ss} KST"),
                "current KST separate from event times");
            view.TradeDate.SelectedIndex=1;
            Require(view.ScalpGrid.Items.Count==3, "previous day in recent history");
            view.TradeDate.SelectedIndex=0;
            Require(view.ScalpGrid.Items.Count==2, "today excludes 23:59:59 KST yesterday");
            view.ScalpStrategy.SelectedIndex=1;
            Render(view,"scalp-fill");
            Require(view.ScalpGrid.Items.Count==1 && view.ScalpDetails.Text.Contains("체결 #7") &&
                view.ScalpDetails.Text.Contains("손절가 도달") && view.ScalpProfit.Text.Contains("-9 KRW") &&
                !view.ScalpDetails.Text.Contains(account.Key), "strategy filter, exit reason, realized amount and fill detail");
            view.ScalpStrategy.SelectedIndex=0;
            view.ScalpResult.SelectedIndex=6;
            Require(view.ScalpGrid.Items.Count==0, "expiry is not an unsent order");
            view.ScalpResult.SelectedIndex=4;
            Require(view.ScalpGrid.Items.Count==1 && view.ScalpDetails.Text.Contains("신호 만료"), "expiry only");
            view.ScalpMarket.SelectedIndex=2;
            Require(view.ScalpGrid.Items.Count==0, "market filter");
            view.ScalpMarket.SelectedIndex=0;
            supervisor.Configure([],false,false);
            view.MarketTab.IsSelected=true;
            view.ScalpTab.IsSelected=true;
            Require(view.ScalpGrid.Items.Count==0 && string.IsNullOrEmpty(view.ScalpDetails.Text), "clear previous account");
        }
        finally { SynchronizationContext.SetSynchronizationContext(context); }
    }

    private static void ChartHistory(MonitoringMarket stock, AiMonitoringView view, MonitoringDepth book,
        MonitoringDecisionJournal journal, MonitoringData dataSource)
    {
        stock.Main = "시장 지수";
        stock.Lower = "순체결 비율";
        stock.Aux = "프로그램";
        var friday = new DateTimeOffset(2026, 12, 11, 6, 30, 0, TimeSpan.Zero);
        var saturday = friday.AddDays(1).AddHours(-3);
        var pin = stock.Decision! with { PublishedAtUtc = saturday };
        var times = Enumerable.Range(0, 32).Select(i => friday.AddMinutes(i - 31)).ToArray();
        var data = new MonitoringResearchSnapshot(pin.InstrumentId, 1)
        {
            ReceivedAtUtc = friday,
            Index = times.Select((at, i) => new MonitoringPoint(at, 1000 + i % 8 + i, friday)).ToArray(),
            TradeFlow = times.Select((at, i) => new MonitoringPoint(at, (i % 7 - 3) * 8, friday)).ToArray(),
            Program = times.Select((at, i) => new MonitoringPoint(at, i % 3 * 3 - i, friday)).ToArray(),
            Bars = times.Select((at, i) => new MonitoringBar(at, 100, 140, 90, 100 + i, 10 + i)).ToArray(),
            Sources = [new("t8412", pin.InstrumentId, "ok", friday, false)]
        };
        var update = new MonitoringResearchSnapshot(pin.InstrumentId, 1)
            { Status = "보충 조회 한도 도달", ReceivedAtUtc = friday.AddMinutes(5) };
        var kept = MonitoringData.PreserveSeries(update, data);
        Require(kept.Status.Contains("이전 조회") && kept.Sources.Single().ReceivedAtUtc == friday &&
            MonitoringData.PreserveSeries(update with { IntervalMinutes = 5 }, data).Index.Length == 0 &&
            MonitoringData.PreserveSeries(update with { ReceivedAtUtc = saturday }, data).Bars.Length == 0,
            "partial refresh retains original timestamps and respects interval and day boundaries");
        var frame = new MonitoringFrame(1, new() { Books = [book with { ReceivedAtUtc = saturday }] }, kept);
        var chart = MonitoringPlot.Create(stock, frame, [pin], null);
        Require(chart.End < saturday && chart.Panels.All(s => s.Points.Length == 32 &&
            s.Points.All(p => p.At >= chart.Start && p.At <= chart.End)) &&
            chart.Panels[1].Name == "순체결 비율 · 조회" && chart.Price[^1].Received == friday,
            "weekend announcement and book do not push Friday data off the chart");
        Render(view, "");
        view.Chart.Plot = chart;
        Render(view, "weekend");
        var daily = new StoredChart(1440, data.Bars.Select((b, i) => b with
            { AtUtc = friday.AddDays(i - 31), Close = 100 + i + i % 3 * 3 }).ToArray());
        var empty = new MonitoringFrame(1, new(), update);
        var quote = new MonitoringObservation("", "t1463", "", "price", "원", 100, null, saturday);
        var single = pin with { DecisionId = Guid.NewGuid().ToString("N"),
            Evidence = [pin.Evidence[0] with { Observations = [quote] }] };
        var target = new MonitoringMarket("Stock", journal, dataSource, () => { });
        target.Load([single], []);
        target.Main = stock.Main;
        var saved = MonitoringPlot.Create(target, empty, [single], null, daily);
        Require(saved is { UsesStored: true, DisplayMinutes: 1440 } && saved.Notice.Contains("저장 일봉") &&
            saved.Panels.Select(s => s.Name).SequenceEqual(["가격 · VWAP", "거래량", "전봉 대비 등락률"]) &&
            saved.Panels.All(s => s.FallbackFor != null && s.Points.Length >= 31) &&
            saved.Panels[1].Points[0].Value == 10 && saved.Panels[2].Points[0].Value == 4 &&
            saved.Frame == empty && saved.Price[0].Received == null &&
            !MonitoringPlot.Create(stock, frame, [pin], null, daily).UsesStored,
            "explicit daily fallback only while intraday history is unavailable");
        var replay = new MonitoringMarket("Stock", journal, dataSource, () => { });
        replay.Freeze(single, empty, target);
        Require(MonitoringPlot.Create(replay, empty, [single], null, daily) is
            { UsesStored: false, Price: [{ Value: 100, Candle: null }] }, "no local bars mixed into as-of replay");
        view.Chart.Plot = saved;
        Render(view, "stored");
        target.Main="시장 지수";
        target.Lower="업종 대비 강도";
        target.Aux="외국인";
        MarketPoint[] Samples(string source,decimal offset) => Enumerable.Range(0,90)
            .Select(i=>new MarketPoint(friday.AddMinutes(i-89),offset+i%6+i/3,friday,source,"fixture")).ToArray();
        var history=new StoredChart(1,[],new Dictionary<string,MarketPoint[]>
        {
            [target.Main]=Samples("t8409",2500),
            [target.Lower]=Samples("t1516",-5),
            [target.Aux]=Samples("t1664",-15)
        });
        var restored=MonitoringPlot.Create(target,empty,[],null,history);
        Require(restored.Panels.All(p=>p.Historical && p.Points.Length==90 && p.FallbackFor==null) &&
            restored.Frame.Research==update && restored.End<saturday, "three independent archived panels on a weekend");
        stock.Main=target.Main;
        stock.Lower=target.Lower;
        stock.Aux=target.Aux;
        view.Chart.Plot=restored;
        Render(view,"market-data");
        var separated = MonitoringPlot.Create(target,empty,[],null,history with
        {
            Series=new Dictionary<string,MarketPoint[]> {
                [target.Main]=Samples("t8409",2500),
                [target.Lower]=[new(friday.AddDays(-3),1,friday,"t1516","%p")],
                [target.Aux]=Samples("t1664",-15)
            }
        });
        var older=separated.AxisFor(separated.Panels[1]);
        Require(older.End<separated.Start && older.Pins.Length==0 && older.Evidence.Length==0 &&
            ReferenceEquals(separated.AxisFor(separated.Panels[0]),separated),"isolated single point on earlier session");
        view.Chart.Plot=separated;
        Render(view,"market-data-separate");
        var partial = MonitoringPlot.Create(target,empty,[],null,history with
            { Series=new Dictionary<string,MarketPoint[]> { [target.Main]=Samples("t8409",2500) } });
        Require(partial.Panels[0].Points.Length==90 && partial.Panels[1].Points.Length==0 &&
            partial.Panels[2].Points.Length==0,"no invented relative strength or investor data");
    }

    public class StockFeedProxy : System.Reflection.DispatchProxy
    {
        internal string Code = "";
        internal List<string> Starts = [], Stops = [];
        internal string? Fail;
        internal Dictionary<string,string> Values = new();
        internal Delegate? Tick;
        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args)
        {
            switch (method!.Name)
            {
                case "LoadFromResFile": return true;
                case "AddReceiveRealDataEventHandler": Tick = (Delegate)args![0]!; break;
                case "SetFieldData": Code = (string)args![2]!; break;
                case "AdviseRealData":
                    if (Fail == Code) throw new InvalidOperationException("fixture");
                    Starts.Add(Code);
                    break;
                case "UnadviseRealDataWithKey": Stops.Add((string)args![0]!); break;
                case "GetFieldData" when Values.TryGetValue((string)args![1]!,out var stored): return stored;
                case "GetFieldData": return args![1] switch
                {
                    "shcode" => Code, "price" => "123", "chetime" => "090101", _ => ""
                };
            }
            return null;
        }
    }

    private static void VerifyStockSubscriptions(string folder)
    {
        var feeds = new List<StockFeedProxy>();
        var real = new StockRealDataService(() =>
        {
            var feed = System.Reflection.DispatchProxy.Create<IXARealService, StockFeedProxy>();
            feeds.Add((StockFeedProxy)feed);
            return feed;
        });
        var dispatcher = Application.Current.Dispatcher;
        void Drain() => dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
        var session = System.Reflection.DispatchProxy.Create<IXASessionService, XingQueryChecks.SessionProxy>();
        var proxy = (XingQueryChecks.SessionProxy)session;
        var log = new LoggingService();
        using var queries = new XingQueryExecutor(new XingTrQuerySchedulerService(), session, log,
            dispatcher, new XingQueryChecks.FakeBroker().CreateQuery);
        var factory = new FixtureFactory(Path.Combine(folder, "stock-feed.db"));
        using (var db = factory.CreateDbContext()) db.Database.EnsureCreated();
        var data = new StockDataService(factory, queries);
        var strategies = new StrategyService(factory, log, data);
        var list = strategies.StrategyStocks;
        list.Clear();
        list.Add(new() { Stock = new() { shcode = "005930", gubun = "1", hname = "삼성전자" } });
        var vm = new StockDashboardViewModel(strategies, factory, real, log, data, new StockMinuteBarStore(factory));
        try
        {
            var first = vm.SelectedStockCard;
            Require(vm.IsReceivingRealData && first?.shcode == "005930" &&
                feeds[0].Starts.SequenceEqual(["005930"]) && feeds[2].Starts.Count == 1, "auto receive at startup");
            feeds[3].Fail = "0091L0";
            list.Add(new() { Stock = new() { shcode = "0091L0", gubun = "2" } });
            list.Add(new() { Stock = new() { shcode = "041910", gubun = "2" } });
            Drain();
            feeds[0].Tick!.DynamicInvoke("S3_");
            Require(first == vm.SelectedStockCard && first!.price == 123 && feeds[0].Starts.Count == 1 &&
                feeds[1].Stops.SequenceEqual(["0091L0"]) && real.Subscriptions.ContainsKey("041910") &&
                !real.Subscriptions.ContainsKey("0091L0"), "live additions retain selection, rollback and isolate failed feed");
            feeds[3].Fail = null;
            real.SubscribeStockRealData("005930", MarketType.KOSPI, "ai");
            list.RemoveAt(0);
            Drain();
            Require(real.Subscriptions.Count == 3 && feeds[0].Stops.Count == 0 &&
                vm.SelectedStockCard?.shcode == "0091L0", "AI owner preserved and failed symbol recovered");
            proxy.Disconnect();
            vm.MaintainSubscriptions();
            Require(real.Subscriptions.Count == 1, "disconnect releases only dashboard");
            proxy.Login();
            vm.MaintainSubscriptions();
            Require(real.Subscriptions.Count == 3, "login restores dashboard");
            vm.StopReceivingCommand.Execute(null);
            list.Add(new() { Stock = new() { shcode = "000660", gubun = "1" } });
            Drain();
            Require(!vm.IsReceivingRealData && real.Subscriptions.Count == 1 && vm.StockCards.Count == 3,
                "manual stop remains effective while adding a stock");
            vm.StartReceivingCommand.Execute(null);
            Require(real.Subscriptions.Count == 4, "restart reconciles the updated list");
            using var pages = new ServiceCollection().AddSingleton(vm)
                .AddSingleton(new StockWatchlistViewModel(data, strategies)).BuildServiceProvider();
            var main = new MainViewModel(pages, 1);
            var host = new MainView { DataContext = main };
            var dashboard = (StockDashboardView)main.CurrentView!;
            Render(host, "");
            var original = vm.SelectedStockCard;
            dashboard.AutoRollButton.IsChecked = true;
            dashboard.AutoRoll.Advance();
            Require(vm.SelectedStockCard == vm.StockCards[1] && vm.SelectedStockCard != original,
                "stock rolling updates the chart selection");
            main.SidebarViewModel.SelectedIndex = 2;
            Render(host, "");
            main.SidebarViewModel.SelectedIndex = 1;
            Render(host, "");
            dashboard = (StockDashboardView)main.CurrentView!;
            Require(dashboard.AutoRollButton.IsChecked == true && vm.SelectedStockCard == vm.StockCards[1],
                "stock rolling survives navigation at the current preview");
            dashboard.AutoRoll.Advance();
            Require(vm.SelectedStockCard == vm.StockCards[2], "rolling continues at the next item");
            dashboard.AutoRollButton.IsChecked = false;
            Require(vm.SelectedStockCard == original, "stock rolling restores manual selection after navigation");
            main.SidebarViewModel.SelectedIndex = 2;
            Render(host, "");
            main.SidebarViewModel.SelectedIndex = 1;
            Render(host, "");
            Require(((StockDashboardView)main.CurrentView!).AutoRollButton.IsChecked == false,
                "manual off remains off after navigation");
        }
        finally { vm.StopBackgroundStrategyWork(); }
        Console.WriteLine("Stock dashboard startup, burst changes, partial failure, shared feeds and reconnect passed.");
    }

    private static void VerifyAccountPasswords(string folder)
    {
        var session = System.Reflection.DispatchProxy.Create<IXASessionService, XingQueryChecks.SessionProxy>();
        var proxy = (XingQueryChecks.SessionProxy)session;
        proxy.Accounts = ["1111111111", "2222222222"];
        using var login = new AccountQuerySession(session, Path.Combine(folder, "credentials"));
        login.Login("demo", "fixture", "login-password");
        proxy.Login();
        var log = new LoggingService();
        using var queries = new XingQueryExecutor(new XingTrQuerySchedulerService(), session, log,
            Application.Current.Dispatcher, new XingQueryChecks.FakeBroker().CreateQuery);
        // Suppress live COM subscriptions while constructing the account list.
        proxy.Connected = false;
        var accounts = new AccountService(log, queries, session, new StockLiveOrderLedger(null!));
        proxy.Connected = true;
        var model = new AccountViewModel(accounts, null, login: login);
        var view = new AccountView { DataContext = model };
        view.AccountGrid.SelectedIndex = 0;
        Render(view, "account");
        Require(view.AccountPassword.IsEnabled && model.PasswordStatus.Contains("미등록"), "account registration available");
        view.AccountPassword.Password = "1111";
        view.AccountGrid.SelectedIndex = 1;
        Require(view.AccountPassword.Password.Length == 0, "selection clears unsaved password");
        view.AccountPassword.Password = "0234";
        view.SaveAccountPassword.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Require(view.AccountPassword.Password.Length == 0 && model.PasswordStatus.Contains("저장됨") &&
            login.RequirePassword(proxy.Accounts[1]) == "0234", "password saved only for the selected account");
        view.AccountGrid.SelectedIndex = 0;
        Require(model.PasswordStatus.Contains("미등록"), "first account still needs registration");
        view.AccountGrid.SelectedIndex = 1;
        Require(view.AccountPassword.Password.Length == 0 && model.PasswordStatus.Contains("저장됨"),
            "returning to the saved account shows only registration status");
        model.Detach();
    }

    private static void Render(UserControl view, string name)
    {
        var size = new Size(885, 494);
        view.Measure(size);
        view.Arrange(new Rect(size));
        // Let WPF finish deferred DataGrid column sizing before capturing the detached visual.
        view.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
        view.Measure(size);
        view.Arrange(new Rect(size));
        view.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(view);
        if (name.Length == 0 || Environment.GetEnvironmentVariable("DUMBTRADER_RENDER_MONITORING") != "1") return;
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(AppContext.BaseDirectory, "monitoring-" + name + ".png"));
        png.Save(stream);
    }
}
