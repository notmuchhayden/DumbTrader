using DumbTrader.Views;
using DumbTrader.Mcp;
using DumbTrader.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DumbTrader
{
    public partial class App : Application
    {
        private XingBridge? _xing;
        private bool _restartForLogin;
        private ServiceProvider? _serviceProvider;
        private ViewModels.OFutureDashboardViewModel? _dashboardViewModel;
        private ViewModels.StockDashboardViewModel? _stockDashboardViewModel;
        private MarketPipeBridge? _marketBridge;
        private MarketFeedObserver? _marketFeed;
        public static IServiceProvider? ServiceProvider { get; private set; }
        private static readonly Lazy<ImageSource> s_appIcon = new(() =>
            BitmapFrame.Create(new Uri("pack://application:,,,/Assets/dumbtrader.ico", UriKind.Absolute)));
        internal static ImageSource AppIcon => s_appIcon.Value;

        protected override void OnStartup(StartupEventArgs e)
        {
            if (e.Args is ["--xing-worker"])
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                XingWorker.Start(Dispatcher);
                return;
            }
            base.OnStartup(e);
            DispatcherUnhandledException += (_, args) =>
            {
                // The bridge has already disabled all traffic and queued a recovery prompt.
                if (_xing?.Closed == true && (args.Exception is XingTransportException ||
                        args.Exception.GetBaseException() is XingTransportException))
                {
                    args.Handled = true;
                    return;
                }
                try
                {
                    (_serviceProvider?.GetService(typeof(LoggingService)) as LoggingService)?.Log($"처리되지 않은 UI 예외: {args.Exception}");
                }
                catch { }
                MessageBox.Show($"실행 중 오류가 발생했습니다:\n{args.Exception.Message}", "DumbTrader 오류", MessageBoxButton.OK, MessageBoxImage.Error);
                args.Handled = true;
                Shutdown();
            };
            var theme = new ApplicationTheme(this, Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DumbTrader", "ui-theme"));
            theme.Load();

            // Ensure strategy folders exist: strategy/stock, strategy/ofuture, strategy/supervisor
            try
            {
                var baseDir = AppDomain.CurrentDomain.BaseDirectory ?? Environment.CurrentDirectory;
                var strategyRoot = Path.Combine(baseDir, "strategy");
                Directory.CreateDirectory(Path.Combine(strategyRoot, "stock"));
                Directory.CreateDirectory(Path.Combine(strategyRoot, "ofuture"));
                Directory.CreateDirectory(Path.Combine(strategyRoot, "supervisor"));
            }
            catch (Exception ex)
            {
                // Fail-safe: if we cannot prepare required folders, stop the application
                MessageBox.Show($"초기화 중 오류가 발생했습니다: {ex.Message}", "초기화 오류", MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown();
                return;
            }

            // Build DI container
            var services = new ServiceCollection();
            services.AddSingleton(theme);
            

            var databasePath = Path.GetFullPath("dumbtrader.db");
            var database = new SqliteConnectionStringBuilder { DataSource = databasePath };
            services.AddDbContextFactory<Services.DumbTraderDbContext>(options => options.UseSqlite(database.ToString()));
            services.AddSingleton(TimeProvider.System);
            services.AddSingleton<MarketDataStore>();
            services.AddSingleton<BackfillCoordinator>();
            services.AddSingleton<LocalMarketReader>();
            services.AddSingleton<MarketDataService>();
            services.AddSingleton<MarketResearchTools>();
            services.AddSingleton<IMarketDataService>(sp => sp.GetRequiredService<MarketDataService>());
            services.AddSingleton(_ => new ClientGrants());
            services.AddSingleton<MarketReadState>();
            services.AddSingleton<ReadSnapshots>();
            services.AddSingleton(sp => new MarketReadService(new MarketReadContextFactory(databasePath),
                sp.GetRequiredService<MarketReadState>(), sp.GetRequiredService<ReadSnapshots>(),
                sp.GetRequiredService<TimeProvider>()));
            services.AddSingleton<MarketPipeBridge>();
            services.AddSingleton<MarketFeedObserver>();
            services.AddMarketResearch();
            var supervisorRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DumbTrader", "supervisor");
            services.AddSingleton(_ => new SupervisorStore(Path.Combine(supervisorRoot, "supervisor.db")));
            services.AddSingleton(_ => new SupervisorCatalog(Path.Combine(AppContext.BaseDirectory, "strategy", "supervisor")));
            services.AddSingleton<MarketRegimeAnalyzer>();
            services.AddSingleton<MarketFeedCoordinator>();
            services.AddSingleton<SupervisorOrderManager>();
            services.AddSingleton(_ => new SupervisorReasoningLogBuffer());
            services.AddSingleton<ISupervisorReasoningSink>(sp => sp.GetRequiredService<SupervisorReasoningLogBuffer>());
            services.AddSingleton<ISupervisorNews, SupervisorNews>();
            services.AddSingleton<ISupervisorBroker, XingSupervisorBroker>();
            services.AddSingleton<SupervisorResearchData>();
            services.AddSingleton<SupervisorLab>();
            services.AddSingleton<ISupervisorAnalyst, CodexSupervisorAnalyst>();
            services.AddSingleton<SupervisorEntryLog>();
            services.AddSingleton<MarketSupervisor>();
            services.AddSingleton<MonitoringTape>();
            services.AddSingleton<MonitoringData>();
            services.AddSingleton<ViewModels.AiMonitoringViewModel>();

            // 서비스 생성 ========================================
            // NOTE : 서비스는 생성 순서의 의존성이 있으므로, 아래 순서를 변경할 때는 의존성 관계를 반드시 확인해야 합니다.
            // DB 생성
            services.AddSingleton<Services.DumbTraderDbContext>();
            // 로그 서비스 생성
            services.AddSingleton<Services.LoggingService>();
            services.AddSingleton<Services.StockLiveOrderLedger>();
            // 계정 서비스 생성
            services.AddSingleton<Services.AccountService>();
            services.AddSingleton<AccountQuerySession>();
            services.AddSingleton<AccountBalanceService>();
            // 로그인 서비스 생성
            services.AddSingleton<Services.LoginService>();
            // Xing 접속 세션 서비스 생성
            try
            {
                _xing = XingBridge.Start(Dispatcher, OnXingLost);
            }
            catch (Exception)
            {
                MessageBox.Show("Xing 통신 프로세스를 시작할 수 없습니다. 설치 상태를 확인하세요.", "DumbTrader");
                Shutdown();
                return;
            }
            services.AddSingleton<IXASessionService>(_ => _xing.Create<IXASessionService>("session"));
            // 주식 데이터 조회 서비스 생성
            services.AddSingleton<Services.XingQueryExecutor>();
            services.AddSingleton(sp=>new Services.StockDataService(
                sp.GetRequiredService<Microsoft.EntityFrameworkCore.IDbContextFactory<Services.DumbTraderDbContext>>(),
                sp.GetRequiredService<Services.XingQueryExecutor>()) { MarketData=sp.GetRequiredService<MarketDataService>() });
            services.AddSingleton<Services.StockOrderService>();
            services.AddSingleton<Services.IStockOrderService>(sp => sp.GetRequiredService<Services.StockOrderService>());
            

            // 주식 실시간 데이터 서비스 생성
            services.AddSingleton<Services.StockRealDataService>();
            // 해외선물 조회/실시간/주문 서비스 생성
            services.AddSingleton(sp => new Services.XingTrafficLog(display: sp.GetRequiredService<Services.LoggingService>()));
            services.AddSingleton<Services.XingTrQuerySchedulerService>(sp =>
            {
                var scheduler = new Services.XingTrQuerySchedulerService { Guard = new(TimeProvider.System), TrafficLog = sp.GetRequiredService<Services.XingTrafficLog>() };
                scheduler.RequestRejected += (_, message) =>
                    sp.GetRequiredService<Services.LoggingService>().Log($"공통 TR 스케줄러 요청 실패: {message}");
                scheduler.ServerRateCountersRead += (_, counters) =>
                    sp.GetRequiredService<Services.LoggingService>().Log(
                        $"Xing TR 서버 카운터 {counters.TrCode}: GetTRCountPerSec={counters.PerSec}, " +
                        $"GetTRCountBaseSec={counters.BaseSec}, GetTRCountRequest={counters.Requests}, " +
                        $"GetTRCountLimit={counters.Limit}");
                return scheduler;
            });
            services.AddSingleton<Services.OFutureChartStoreService>();
            services.AddSingleton(sp => new Services.OFutureDataService(
                sp.GetRequiredService<Services.DumbTraderDbContext>(),
                sp.GetRequiredService<Services.XingQueryExecutor>(),
                sp.GetRequiredService<Microsoft.EntityFrameworkCore.IDbContextFactory<Services.DumbTraderDbContext>>())
                { MarketData=sp.GetRequiredService<MarketDataService>() });
            services.AddSingleton<Services.OFutureStrategyService>();
            services.AddSingleton(sp=>new Services.OFutureSimulationService(
                sp.GetRequiredService<Microsoft.EntityFrameworkCore.IDbContextFactory<Services.DumbTraderDbContext>>(),
                sp.GetRequiredService<Services.OFutureStrategyService>(),
                sp.GetService<Services.ExecutionLedgerArchive>(),sp.GetService<Services.StrategyCandidateRepository>())
                { MarketData=sp.GetRequiredService<MarketDataService>() });
            services.AddSingleton(_ => new Services.StrategyCandidateRepository());
            services.AddSingleton<Services.StrategyCompiler>();
            services.AddSingleton<Services.StrategyEvaluationService>();
            services.AddSingleton<Services.MarketSnapshotBuilder>();
            services.AddSingleton<Services.CodexStrategyGenerator>();
            services.AddSingleton<Services.OFutureRealDataService>();
            services.AddSingleton(sp => new Services.OFutureOrderService(
                sp.GetRequiredService<Services.IXASessionService>(),
                sp.GetRequiredService<Services.LoggingService>(),
                sp.GetRequiredService<Services.XingTrQuerySchedulerService>()));
            services.AddSingleton<Services.OFutureBalanceService>();
            // 전략 서비스 생성
            services.AddSingleton(sp => new Services.StrategyService(
                sp.GetRequiredService<Microsoft.EntityFrameworkCore.IDbContextFactory<Services.DumbTraderDbContext>>(),
                sp.GetRequiredService<Services.LoggingService>(),
                sp.GetRequiredService<Services.StockDataService>(),
                sp.GetRequiredService<MarketReadState>(),
                sp.GetService<Services.StrategyCandidateRepository>(),
                sp.GetService<Services.ExecutionLedgerArchive>()));
            

            // ViewModel 생성 ========================================
            // 로그인 ViewModel 등록
            services.AddTransient(sp => new ViewModels.LoginViewModel(
                sp.GetRequiredService<Services.IXASessionService>(),
                sp.GetRequiredService<Services.LoginService>(), sp.GetRequiredService<AccountQuerySession>()));

            // 메인 ViewModel 등록
            services.AddSingleton<ViewModels.MainViewModel>();
            // 사이드바 ViewModel 등록
            services.AddTransient<ViewModels.SidebarViewModel>();
            // 요약 ViewModel 등록
            services.AddSingleton(sp => new ViewModels.SummaryViewModel(
                sp.GetRequiredService<Services.AccountService>(),
                sp.GetRequiredService<AccountBalanceService>(), sp.GetRequiredService<AccountQuerySession>()));
            // 로그 ViewModel 등록
            services.AddSingleton(sp => new ViewModels.LogViewModel(
                sp.GetRequiredService<Services.LoggingService>()
            ));
            // 대시보드 ViewModel 등록
            services.AddSingleton<Services.StockMinuteBarStore>();
            services.AddSingleton(sp => _stockDashboardViewModel = new ViewModels.StockDashboardViewModel(
                sp.GetRequiredService<Services.StrategyService>(),
                sp.GetRequiredService<Microsoft.EntityFrameworkCore.IDbContextFactory<Services.DumbTraderDbContext>>(),
                sp.GetRequiredService<Services.StockRealDataService>(),
                sp.GetRequiredService<Services.LoggingService>(),
                sp.GetRequiredService<Services.StockDataService>(),
                sp.GetRequiredService<Services.StockMinuteBarStore>(),
                sp.GetRequiredService<MarketSupervisor>()
            ) { MarketData = sp.GetRequiredService<MarketDataService>() });
            // 해외선물 대시보드 ViewModel 등록
            services.AddSingleton<ViewModels.OFutureDashboardViewModel>(sp => _dashboardViewModel = new ViewModels.OFutureDashboardViewModel(
                sp.GetRequiredService<Services.OFutureDataService>(),
                sp.GetRequiredService<Services.OFutureRealDataService>(),
                sp.GetRequiredService<Services.LoggingService>(),
                sp.GetRequiredService<Services.OFutureChartStoreService>(),
                sp.GetRequiredService<Services.IXASessionService>(),
                sp.GetRequiredService<Services.OFutureStrategyService>(),
                sp.GetRequiredService<OFutureLiveBarStore>(),
                sp.GetRequiredService<MarketSupervisor>()
            ) { MarketData = sp.GetRequiredService<MarketDataService>() });
            // 계정관리 ViewModel 등록
            services.AddTransient(sp => new ViewModels.AccountViewModel(
                sp.GetRequiredService<Services.AccountService>(),
                sp.GetRequiredService<AccountBalanceService>(),
                sp.GetRequiredService<Services.StockRealDataService>(),
                sp.GetRequiredService<Services.OFutureRealDataService>(),
                sp.GetRequiredService<Services.OFutureDataService>(),
                sp.GetRequiredService<AccountQuerySession>()));
            // 관심종목관리 ViewModel 등록
            services.AddTransient(sp => new ViewModels.StockWatchlistViewModel(
                sp.GetRequiredService<Services.StockDataService>(),
                sp.GetRequiredService<Services.StrategyService>()));
            // 해외선물 관심종목 ViewModel 등록
            services.AddTransient(sp => new ViewModels.OFutureWatchlistViewModel(
                sp.GetRequiredService<Services.OFutureDataService>()));
            // 개별종목관리 ViewModel 등록
            services.AddTransient(sp => new ViewModels.StockDetailViewModel(
                sp.GetRequiredService<Services.StockDataService>(),
                sp.GetRequiredService<Services.StrategyService>(),
                sp.GetRequiredService<Services.LoggingService>(),
                sp.GetRequiredService<Services.DumbTraderDbContext>()
            ) { MarketData = sp.GetRequiredService<MarketDataService>() });
            // 해외선물 개별 계약 ViewModel 등록
            services.AddTransient(sp => new ViewModels.OFutureDetailViewModel(
                sp.GetRequiredService<Services.OFutureDataService>(),
                sp.GetRequiredService<Services.LoggingService>(),
                sp.GetRequiredService<ViewModels.OFutureStrategyViewModel>()
            ));
            services.AddTransient<ViewModels.OFutureStrategyViewModel>();
            // Splash ViewModel 등록
            services.AddTransient(sp => new ViewModels.SplashViewModel(
                sp.GetRequiredService<Services.IXASessionService>(),
                sp.GetRequiredService<Services.StockDataService>(),
                sp.GetRequiredService<Services.OFutureDataService>(),
                sp.GetRequiredService<Services.AccountService>(),
                sp.GetRequiredService<Services.LoggingService>()));

            // View 등록 ========================================
            // SummaryView 등록
            services.AddTransient<Views.SummaryView>();

            _serviceProvider = services.BuildServiceProvider();
            ServiceProvider = _serviceProvider;

            // 데이터베이스와 테이블 자동 생성
            _serviceProvider.GetRequiredService<Services.DumbTraderDbContext>().EnsureCreatedAndExtended();
            if (Environment.GetEnvironmentVariable("DUMBTRADER_MARKET_CALENDAR") is { Length:>0 } calendar)
            {
                var market = _serviceProvider.GetRequiredService<MarketDataService>();
                _ = Task.Run(() => market.ImportCalendarAsync(calendar,CancellationToken.None));
            }
            if (Environment.GetEnvironmentVariable("DUMBTRADER_IMPORT_HISTORY") == "1")
                _serviceProvider.GetRequiredService<MarketDataService>().StartImport();
            _marketBridge = _serviceProvider.GetRequiredService<MarketPipeBridge>();
            try
            {
                if (_serviceProvider.GetRequiredService<ClientGrants>().Current.Enabled) _marketBridge.Start();
            }
            catch (Exception ex)
            {
                _serviceProvider.GetRequiredService<LoggingService>().Log($"로컬 MCP 설정 로드 실패 ({ex.GetType().Name})");
            }

            // Prevent app from shutting down when the login dialog closes
            ShutdownMode = ShutdownMode.OnExplicitShutdown;

            // Resolve and show login
            var loginView = new LoginView();

            var result = loginView.ShowDialog();
            if (result == true)
            {
                // 로그인 성공 시 스플래시 화면을 먼저 띄움
                var splashView = new SplashView();
                splashView.DataContext = _serviceProvider.GetRequiredService<ViewModels.SplashViewModel>();

                // 스플래시 화면이 끝날 때까지 대기
                var splashResult = splashView.ShowDialog();

                if (splashResult == true)
                {
                    _marketFeed = _serviceProvider.GetRequiredService<MarketFeedObserver>();
                    _serviceProvider.GetRequiredService<OFutureLiveBarStore>();
                    var supervisor = _serviceProvider.GetRequiredService<MarketSupervisor>();
                    supervisor.Monitoring.Capture = _serviceProvider.GetRequiredService<MonitoringData>().Capture;
                    supervisor.Start();
                    // Ensure we don't create a second MainWindow if one already exists
                    var existing = Current?.Windows.OfType<MainWindow>().FirstOrDefault();
                    if (existing != null)
                    {
                        existing.Activate();
                        existing.Focus();
                        MainWindow = existing;
                        ShutdownMode = ShutdownMode.OnMainWindowClose;
                    }
                    else
                    {
                        var mainWindow = new MainWindow();
                        mainWindow.DataContext = _serviceProvider.GetRequiredService<ViewModels.MainViewModel>();
                        // Designate as main window and resume normal shutdown behavior
                        MainWindow = mainWindow;
                        ShutdownMode = ShutdownMode.OnMainWindowClose;
                        mainWindow.Show();
                    }
                }
                else
                {
                    Shutdown();
                }
            }
            else
            {
                // Login cancelled/failed -> exit
                Shutdown();
            }
        }

        private void OnXingLost()
        {
            if (_xing == null || Dispatcher.HasShutdownStarted) return;
            const string message = "Xing 통신이 중단되어 주문을 차단했습니다. 전송 중이던 주문은 증권사에서 체결 여부를 확인하세요.\n로그인 화면으로 다시 시작하시겠습니까?";
            if (MessageBox.Show(message, "DumbTrader", MessageBoxButton.YesNo, MessageBoxImage.Warning,
                    MessageBoxResult.No) != MessageBoxResult.Yes) return;
            _restartForLogin = true;
            Shutdown();
        }

        protected override void OnExit(ExitEventArgs e)
        {
            _marketBridge?.Dispose();
            _marketFeed?.Dispose();
            _stockDashboardViewModel?.StopBackgroundStrategyWork();
            try
            {
                _dashboardViewModel?.ShutdownAsync().GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                try { (_serviceProvider?.GetService(typeof(Services.LoggingService)) as Services.LoggingService)?.Log($"종료 시 해외선물 스냅샷 저장 실패: {ex.Message}"); }
                catch { }
            }
            finally
            {
                _serviceProvider?.Dispose();
                ServiceProvider = null;
                _xing?.Dispose();
            }
            base.OnExit(e);
            if (_restartForLogin) System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                Environment.ProcessPath!) { UseShellExecute = false });
        }
    }
}
