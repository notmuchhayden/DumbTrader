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

    private static void Run(string folder)
    {
        var app = new DumbTrader.App();
        app.InitializeComponent();
        var theme = new ApplicationTheme(app, Path.Combine(folder, "theme"));
        theme.Select(Appearance.Light);
        var clock = new Clock();
        var store = new SupervisorStore(Path.Combine(folder, "monitoring-view.db"));
        var catalog = new SupervisorCatalog(Path.Combine(AppContext.BaseDirectory, "strategy", "supervisor"));
        using var supervisor = new MarketSupervisor(null!, null!, store, catalog, clock, new LoggingService());
        using var provider = new ServiceCollection().AddSingleton(supervisor).AddSingleton(store)
            .AddSingleton<TimeProvider>(clock).AddSingleton<MonitoringTape>().AddSingleton<MonitoringData>()
            .AddSingleton<AiMonitoringViewModel>().BuildServiceProvider();
        var main = new MainViewModel(provider, 8);
        var view = (AiMonitoringView)main.CurrentView!;
        var model = (AiMonitoringViewModel)view.DataContext;
        var nav = main.SidebarViewModel;
        Require(nav.NavigationItems[7] == "AI 운용" && nav.NavigationItems[8] == "AI 운용 모니터링", "sibling navigation");
        model.ActivateAsync().GetAwaiter().GetResult();
        Require(model.IsOverview && model.Stock.Summary == "아직 발표된 판단 없음", "direct empty state");
        Render(view, "empty");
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
        Require(model.Future.PriceTitle == "판단 자료 가격", "saved price distinguished from a live price");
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
        model.ReturnLive.Execute(null);
        Require(!model.IsReplay && model.Detail == model.Future && model.Detail.Interval == "5분" &&
            model.Detail.Lower == "가격대별 거래량" && model.Detail.Decision!.AccountKey == "BBB", "live preferences");
        theme.Select(Appearance.Dark);
        model.Freeze(model.Stock.Decision!);
        // Detached off-screen visuals do not receive Window theme invalidations.
        Render(new AiMonitoringView { DataContext = model }, "stock");
        model.Deactivate();
        Require(tape.Read(stock).Status == "미구독" && tape.Read(future).Status == "미구독", "monitor subscriptions released");
        model.ActivateAsync().GetAwaiter().GetResult();
        model.Deactivate();
        Require(tape.Read(stock).Status == "미구독" && tape.Read(future).Status == "미구독", "repeated subscribe/unsubscribe");
        nav.SelectedIndex = 7;
        var operation = (MarketSupervisorView)main.CurrentView!;
        operation.ShowReasoningLog(pinned.AnalysisSessionId);
        Require(operation.ReasoningSessionGrid.SelectedItem == null && operation.ReasoningWarningsText.Text.Contains("해당 발표"),
            "a missing reasoning log must not reference another decision");
        Require(((TabControl)operation.ReasoningLogTab.Parent).Items.Cast<TabItem>().Select(t => t.Header?.ToString())
            .SequenceEqual(["운용 현황", "시장 조사", "모의 비교", "전략 카탈로그", "설정", "AI 추론 로그"]), "unchanged operation tabs");
        nav.SelectedIndex = 8;
        Require(main.CurrentView is AiMonitoringView && !supervisor.Automatic && !supervisor.AnalysisEnabled,
            "read-only navigation");
        Console.WriteLine("Monitoring: independent WPF navigation, two themes, replay and live return passed.");
    }

    private static void Render(UserControl view, string name)
    {
        var size = new Size(885, 494);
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
