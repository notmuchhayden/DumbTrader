using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using System.Windows.Threading;
using DumbTrader.Charts;
using DumbTrader.Core;
using DumbTrader.Models;
using DumbTrader.Services;
using Microsoft.Extensions.DependencyInjection;
using System.IO;

namespace DumbTrader.ViewModels
{
    public enum ChartQueryPeriod
    {
        OneDay,
        AWeek,
        AMonth,
        ThreeMonths,
        SixMonths,
        AYear,
        ThreeYears,
        FiveYears,
        All
    }


    public class StockDetailViewModel : ViewModelBase
    {
        // 서버, DB 에 접근하는 서비스들
        private readonly StockDataService _stockDataService;
        // 전략 서비스
        private readonly StrategyService _strategyService;
        private readonly LoggingService _loggingService;
        private readonly DumbTraderDbContext _dbContext;
        private readonly StockSimulationViewModel _simulationViewModel;
        private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;

        // 관심 종목 리스트 바인딩
        public ObservableCollection<StrategyStockInfo> Watchlist { get; }

        // 현재 선택된 관심종목 바인딩
        private StrategyStockInfo? _selectedWatchlist;
        public StrategyStockInfo? SelectedWatchlist
        {
            get => _selectedWatchlist;
            set
            {
                if (SetProperty(ref _selectedWatchlist, value))
                {
                    // 선택이 되면 해당 종목의 차트 데이터를 조회하여 그래프 갱신
                    if (value != null)
                    {
                        QueryChartData(ChartQueryPeriod.AYear);
                    }
                    else
                    {
                        ChartData = new ObservableCollection<StockChartData>();
                    }

                    // 전략 파일 선택도 갱신 (파일명만 보여주고, 실제 경로는 StrategyStockInfo.Strategy에 저장)
                    SelectedMainStrategyFile = GetSelectedStrategyOrEmpty(value?.Strategy?.MainStrategyPath, _mainStrategyFiles);
                    SelectedBuyStrategyFile = GetSelectedStrategyOrEmpty(value?.Strategy?.BuyStrategyPath, _buyStrategyFiles);
                    SelectedSellStrategyFile = GetSelectedStrategyOrEmpty(value?.Strategy?.SellStrategyPath, _sellStrategyFiles);
                    _simulationViewModel.SetSelectedWatchlist(value);
                }
            }
        }

        // 차트 데이터 바인딩. ChartData 는 대량으로 변경될 수 있으므로 SetProperty 사용
        private ObservableCollection<StockChartData> _chartData = new ObservableCollection<StockChartData>();
        public ObservableCollection<StockChartData> ChartData
        {
            get => _chartData;
            set
            {
                if (SetProperty(ref _chartData, value))
                {
                    UpdateChart();
                }
            }
        }

        // 주전략 파일 경로
        private ObservableCollection<string> _mainStrategyFiles = new ObservableCollection<string>();
        public ObservableCollection<string> MainStrategyFiles
        {
            get => _mainStrategyFiles;
        }

        // 선택된 주전략 파일 (바인딩)
        private string? _selectedMainStrategyFile;
        public string? SelectedMainStrategyFile
        {
            get => _selectedMainStrategyFile;
            set
            {
                if (SetProperty(ref _selectedMainStrategyFile, value))
                {
                    if (SelectedWatchlist?.Strategy != null)
                    {
                        SelectedWatchlist.Strategy.MainStrategyPath = value ?? string.Empty;
                        _simulationViewModel.ResetSimulationResult();
                        _strategyService.SaveConfig();
                    }
                }
            }
        }

        // 매수 전략 파일 경로
        private ObservableCollection<string> _buyStrategyFiles = new ObservableCollection<string>();
        public ObservableCollection<string> BuyStrategyFiles
        {
            get => _buyStrategyFiles;
        }

        // 선택된 매수 전략 파일 (바인딩)
        private string? _selectedBuyStrategyFile;
        public string? SelectedBuyStrategyFile
        {
            get => _selectedBuyStrategyFile;
            set
            {
                if (SetProperty(ref _selectedBuyStrategyFile, value))
                {
                    if (SelectedWatchlist?.Strategy != null)
                    {
                        SelectedWatchlist.Strategy.BuyStrategyPath = value ?? string.Empty;
                        _simulationViewModel.ResetSimulationResult();
                        _strategyService.SaveConfig();
                    }
                }
            }
        }

        // 매도 전략 파일 경로
        private ObservableCollection<string> _sellStrategyFiles = new ObservableCollection<string>();
        public ObservableCollection<string> SellStrategyFiles
        {
            get => _sellStrategyFiles;
        }

        // 선택된 매도 전략 파일 (바인딩)
        private string? _selectedSellStrategyFile;
        public string? SelectedSellStrategyFile
        {
            get => _selectedSellStrategyFile;
            set
            {
                if (SetProperty(ref _selectedSellStrategyFile, value))
                {
                    if (SelectedWatchlist?.Strategy != null)
                    {
                        SelectedWatchlist.Strategy.SellStrategyPath = value ?? string.Empty;
                        _simulationViewModel.ResetSimulationResult();
                        _strategyService.SaveConfig();
                    }
                }
            }
        }

        // 시뮬레이션 자본금 바인딩
        public StockSimulationViewModel SimulationViewModel => _simulationViewModel;
        public int SimulationSeedMoney
        {
            get => _simulationViewModel.SimulationSeedMoney;
            set => _simulationViewModel.SimulationSeedMoney = value;
        }

        public DateTime SimulationStartDate
        {
            get => _simulationViewModel.SimulationStartDate;
            set => _simulationViewModel.SimulationStartDate = value;
        }

        public long SimInitialCapital
        {
            get => _simulationViewModel.SimInitialCapital;
            set => _simulationViewModel.SimInitialCapital = value;
        }

        public string SimStockName
        {
            get => _simulationViewModel.SimStockName;
            set => _simulationViewModel.SimStockName = value;
        }

        public double SimFinalCapital
        {
            get => _simulationViewModel.SimFinalCapital;
            set => _simulationViewModel.SimFinalCapital = value;
        }

        public double SimTotalProfit
        {
            get => _simulationViewModel.SimTotalProfit;
            set => _simulationViewModel.SimTotalProfit = value;
        }

        public double SimProfitRate
        {
            get => _simulationViewModel.SimProfitRate;
            set => _simulationViewModel.SimProfitRate = value;
        }

        public double SimWinRate
        {
            get => _simulationViewModel.SimWinRate;
            set => _simulationViewModel.SimWinRate = value;
        }

        public int SimTotalTrades
        {
            get => _simulationViewModel.SimTotalTrades;
            set => _simulationViewModel.SimTotalTrades = value;
        }

        public int SimBuyCount
        {
            get => _simulationViewModel.SimBuyCount;
            set => _simulationViewModel.SimBuyCount = value;
        }

        public int SimSellCount
        {
            get => _simulationViewModel.SimSellCount;
            set => _simulationViewModel.SimSellCount = value;
        }

        public bool SimHasOpenPosition
        {
            get => _simulationViewModel.SimHasOpenPosition;
            set => _simulationViewModel.SimHasOpenPosition = value;
        }

        public string SimOpenPositionStatus => _simulationViewModel.SimOpenPositionStatus;

        // QueryChartDataCommand
        public ICommand QueryChartDataCommand { get; }
        public ICommand StartSimulationCommand => _simulationViewModel.StartSimulationCommand;
        public ICommand ResetSimulationCommand => _simulationViewModel.ResetSimulationCommand;

        private ChartData? _displayChart;
        public ChartData? DisplayChart
        {
            get => _displayChart;
            private set => SetProperty(ref _displayChart, value);
        }

        // 생성자
        public StockDetailViewModel(StockDataService stockDataService,
                                    StrategyService strategyService,
                                    LoggingService loggingService,
                                    DumbTraderDbContext dbContext)
        {
            // 서비스 주입
            _stockDataService = stockDataService;
            _strategyService = strategyService;
            _loggingService = loggingService; // keep consistent name used elsewhere
            _dbContext = dbContext;
            _simulationViewModel = new StockSimulationViewModel(
                App.ServiceProvider!.GetRequiredService<SimulationService>(),
                _loggingService);
            _simulationViewModel.PropertyChanged += (_, e) => OnPropertyChanged(e.PropertyName);

            // 주식 차트 데이터 업데이트 이벤트 구독
            _stockDataService.StockChartDataInfoUpdated += OnStockChartDataInfoUpdated;

            // ViewModel 이 생성될 때 관심 종목 불러오기 (서비스 컬렉션 인스턴스를 그대로 사용)
            Watchlist = _strategyService.StrategyStocks;

            // 전략 스크립트 파일 목록 읽기
            ReadStrategyFiles();

            // 차트 데이터 조회
            QueryChartDataCommand = new RelayCommand(ExecuteQueryChartData);
        }

        private void ExecuteQueryChartData(object? parameter)
        {
            if (SelectedWatchlist != null)
            {
                DateTime sdate;
                DateTime edate = DateTime.Today;

                // DB에서 해당 종목의 최신 데이터 조회
                var latestData = _dbContext.StockChartDatas
                    .Where(x => x.shcode == SelectedWatchlist.Stock.shcode)
                    .OrderByDescending(x => x.date)
                    .FirstOrDefault();

                if (latestData != null && DateTime.TryParseExact(latestData.date, "yyyyMMdd", CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var lastDate))
                {
                    sdate = lastDate;
                }
                else
                {
                    // 과거 데이터가 없으면 8년 전부터 검색
                    sdate = edate.AddYears(-8);
                }

                // 이미 최신 데이터까지 모두 있다면 굳이 요청하지 않도록 처리할 수도 있지만,
                // 업데이트를 위해 당일이나 그 이후인 경우만 생략 혹은 그대로 진행. 
                // 여기서는 sdate가 edate보다 작을 때만 요청하거나 그대로 요청하도록 유지.
                if (sdate.Date < edate.Date)
                {
                    _stockDataService.RequestStockChartData(
                        SelectedWatchlist.Stock.shcode,
                        sdate,
                        edate
                    );
                }
            }
        }

        private void OnStockChartDataInfoUpdated(object? sender, StockChartDataInfo e)
        {
            if (!_dispatcher.CheckAccess())
            {
                _ = _dispatcher.InvokeAsync(() => OnStockChartDataInfoUpdated(sender, e));
                return;
            }
            if (!string.Equals(SelectedWatchlist?.Stock.shcode, e.shcode, StringComparison.OrdinalIgnoreCase)) return;
            _loggingService.Log($"차트 데이터 업데이트: 종목코드={e.shcode}, 날짜={e.cts_date}, 종가={e.diclose}");
            QueryChartData(ChartQueryPeriod.AYear);
        }
        private void QueryChartData(ChartQueryPeriod period)
        {
            if (SelectedWatchlist == null)
            {
                ChartData = new ObservableCollection<StockChartData>();
                return;
            }

            DateTime endDate = DateTime.Today;
            DateTime startDate = endDate;
            switch (period)
            {
                case ChartQueryPeriod.OneDay:
                    startDate = endDate.AddDays(-1);
                    break;
                case ChartQueryPeriod.AWeek:
                    startDate = endDate.AddDays(-7);
                    break;
                case ChartQueryPeriod.AMonth:
                    startDate = endDate.AddMonths(-1);
                    break;
                case ChartQueryPeriod.ThreeMonths:
                    startDate = endDate.AddMonths(-3);
                    break;
                case ChartQueryPeriod.SixMonths:
                    startDate = endDate.AddMonths(-6);
                    break;
                case ChartQueryPeriod.AYear:
                    startDate = endDate.AddYears(-1);
                    break;
                case ChartQueryPeriod.ThreeYears:
                    startDate = endDate.AddYears(-3);
                    break;
                case ChartQueryPeriod.FiveYears:
                    startDate = endDate.AddYears(-5);
                    break;
                case ChartQueryPeriod.All:
                    startDate = DateTime.MinValue;
                    break;
            }

            // StockChartData.date는 string이므로, 날짜 비교를 위해 yyyyMMdd로 변환
            string startDateStr = startDate.ToString("yyyyMMdd");
            string endDateStr = endDate.ToString("yyyyMMdd");

            var data = _dbContext.StockChartDatas
                .Where(x => x.shcode == SelectedWatchlist.Stock.shcode && string.Compare(x.date, startDateStr) >= 0 && string.Compare(x.date, endDateStr) <= 0)
                .OrderByDescending(x => x.date)
                .ToList();

            ChartData = new ObservableCollection<StockChartData>(data);
        }

        private void UpdateChart()
        {
            var stock = SelectedWatchlist?.Stock;
            DisplayChart = stock is null ? null : StockChartDataAdapter.Create(
                StockChartDataAdapter.Instrument(stock.shcode, stock.hname, stock.gubun, "일봉"), ChartData);
        }

        private static string GetSelectedStrategyOrEmpty(string? strategyPath, ObservableCollection<string> availableFiles)
        {
            if (string.IsNullOrWhiteSpace(strategyPath))
            {
                return string.Empty;
            }

            var fileName = Path.GetFileName(strategyPath);
            if (string.IsNullOrWhiteSpace(fileName))
            {
                return string.Empty;
            }

            return availableFiles.Contains(fileName) ? fileName : string.Empty;
        }

        private void ReadStrategyFiles()
        {
            _mainStrategyFiles.Clear();
            _buyStrategyFiles.Clear();
            _sellStrategyFiles.Clear();

            // 첫번재 아이템은 선택안함으로 추가
            _mainStrategyFiles.Add(string.Empty);
            _buyStrategyFiles.Add(string.Empty);
            _sellStrategyFiles.Add(string.Empty);

            var baseDir = AppDomain.CurrentDomain.BaseDirectory ?? Environment.CurrentDirectory;
            var strategyRoot = Path.Combine(baseDir, "strategy");

            LoadStrategyFiles(Path.Combine(strategyRoot, "main"), _mainStrategyFiles, baseDir);
            if (SupervisorCatalog.TryLoadDefault() is { } catalog)
            {
                foreach (var sup in catalog.Strategies.Values
                    .Where(s => s.Markets.Contains("Stock", StringComparer.Ordinal))
                    .OrderBy(s => s.Id, StringComparer.OrdinalIgnoreCase))
                {
                    var simName = SupervisorCatalog.SimulationFileName(sup);
                    if (!_mainStrategyFiles.Contains(simName))
                        _mainStrategyFiles.Add(simName);
                }
            }
            LoadStrategyFiles(Path.Combine(strategyRoot, "buy"), _buyStrategyFiles, baseDir);
            LoadStrategyFiles(Path.Combine(strategyRoot, "sell"), _sellStrategyFiles, baseDir);
        }

        private static void LoadStrategyFiles(string folderPath, ObservableCollection<string> target, string baseDir)
        {
            if (!Directory.Exists(folderPath))
            {
                return;
            }

            var files = Directory.GetFiles(folderPath, "*.cs", SearchOption.TopDirectoryOnly)
                .OrderBy(Path.GetFileName);

            foreach (var file in files)
            {
                var fileName = Path.GetFileName(file);
                if (!string.IsNullOrWhiteSpace(fileName))
                {
                    target.Add(fileName);
                }
            }
        }
    }
}
