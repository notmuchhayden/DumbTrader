using System.Windows.Input;
using DumbTrader.Charts;
using DumbTrader.Core;
using DumbTrader.Models;
using DumbTrader.Services;

namespace DumbTrader.ViewModels
{
    public sealed class StockSimulationViewModel : ViewModelBase
    {
        private readonly SimulationService _simulationService;
        private readonly LoggingService _loggingService;

        private StrategyStockInfo? _selectedWatchlist;
        private CancellationTokenSource? _run;
        private ExecutionReport? _report;
        public ExecutionReport? Report { get => _report; private set => SetProperty(ref _report, value); }
        private ChartData? _simulationChart;
        public ChartData? SimulationChart
        {
            get => _simulationChart;
            private set => SetProperty(ref _simulationChart, value);
        }

        private int _simulationSeedMoney;
        public int SimulationSeedMoney
        {
            get => _simulationSeedMoney;
            set
            {
                if (SetProperty(ref _simulationSeedMoney, value))
                    ResetSimulationResult();
            }
        }

        private DateTime _simulationStartDate;
        public DateTime SimulationStartDate
        {
            get => _simulationStartDate;
            set { if (SetProperty(ref _simulationStartDate, value)) ResetSimulationResult(); }
        }

        private long _simInitialCapital;
        public long SimInitialCapital
        {
            get => _simInitialCapital;
            set => SetProperty(ref _simInitialCapital, value);
        }

        private string _simStockName = string.Empty;
        public string SimStockName
        {
            get => _simStockName;
            set => SetProperty(ref _simStockName, value);
        }

        private double _simFinalCapital;
        public double SimFinalCapital
        {
            get => _simFinalCapital;
            set => SetProperty(ref _simFinalCapital, value);
        }

        private double _simTotalProfit;
        public double SimTotalProfit
        {
            get => _simTotalProfit;
            set => SetProperty(ref _simTotalProfit, value);
        }

        private double _simProfitRate;
        public double SimProfitRate
        {
            get => _simProfitRate;
            set => SetProperty(ref _simProfitRate, value);
        }

        private double _simWinRate;
        public double SimWinRate
        {
            get => _simWinRate;
            set => SetProperty(ref _simWinRate, value);
        }

        private int _simTotalTrades;
        public int SimTotalTrades
        {
            get => _simTotalTrades;
            set => SetProperty(ref _simTotalTrades, value);
        }

        private int _simBuyCount;
        public int SimBuyCount
        {
            get => _simBuyCount;
            set => SetProperty(ref _simBuyCount, value);
        }

        private int _simSellCount;
        public int SimSellCount
        {
            get => _simSellCount;
            set => SetProperty(ref _simSellCount, value);
        }

        private bool _simHasOpenPosition;
        public bool SimHasOpenPosition
        {
            get => _simHasOpenPosition;
            set
            {
                if (SetProperty(ref _simHasOpenPosition, value))
                {
                    OnPropertyChanged(nameof(SimOpenPositionStatus));
                }
            }
        }

        public string SimOpenPositionStatus => SimHasOpenPosition ? "보유 중" : "없음";

        public ICommand StartSimulationCommand { get; }
        public ICommand ResetSimulationCommand { get; }

        public StockSimulationViewModel(SimulationService simulationService, LoggingService loggingService)
        {
            _simulationService = simulationService;
            _loggingService = loggingService;

            SimulationSeedMoney = 50000000;
            SimulationStartDate = new DateTime(2010, 1, 1);
            ResetSimulationResult();

            StartSimulationCommand = new AsyncRelayCommand(ExecuteStartSimulationAsync);
            ResetSimulationCommand = new RelayCommand(ExecuteResetSimulation);
        }

        public void SetSelectedWatchlist(StrategyStockInfo? watchlist)
        {
            _selectedWatchlist = watchlist;
            ResetSimulationResult();
        }

        private async Task ExecuteStartSimulationAsync(object? parameter)
        {
            if (_selectedWatchlist is not { } selected)
                return;

            ResetSimulationResult();
            using var run = new CancellationTokenSource();
            _run = run;
            try
            {
                SimStockName = selected.Stock.hname;

                var result = await _simulationService.RunAsync(selected, SimulationSeedMoney, SimulationStartDate, run.Token);
                if (result == null || run.IsCancellationRequested)
                    return;

                ApplyResult(result);
                Report = result.Ledger;
                SimulationChart = StockChartDataAdapter.Create(StockChartDataAdapter.Instrument(
                    result.StockCode, result.StockName, selected.Stock.gubun, "일봉"),
                    result.ChartBars, result.ChartEvents, traces: result.ChartTraces);
            }
            catch (OperationCanceledException) when (run.IsCancellationRequested) { }
            catch (Exception ex)
            {
                _loggingService.Log($"시뮬레이션 실행 중 오류 발생: {ex.Message}");
            }
            finally
            {
                if (ReferenceEquals(_run, run)) _run = null;
            }
        }

        private void ApplyResult(SimulationRunResult result)
        {
            SimStockName = result.StockName;
            SimInitialCapital = result.InitialCapital;
            SimFinalCapital = result.FinalCapital;
            SimTotalProfit = result.TotalProfit;
            SimProfitRate = result.ProfitRate;
            SimWinRate = result.WinRate;
            SimBuyCount = result.BuyCount;
            SimSellCount = result.SellCount;
            SimTotalTrades = result.TotalTrades;
            SimHasOpenPosition = result.HasOpenPosition;
        }

        private void ExecuteResetSimulation(object? parameter)
        {
            ResetSimulationResult();
        }

        internal void ResetSimulationResult()
        {
            _run?.Cancel();
            SimulationChart = null;
            Report = null;
            SimStockName = string.Empty;
            SimInitialCapital = SimulationSeedMoney;
            SimFinalCapital = SimulationSeedMoney;
            SimTotalProfit = 0;
            SimProfitRate = 0;
            SimWinRate = 0;
            SimBuyCount = 0;
            SimSellCount = 0;
            SimTotalTrades = 0;
            SimHasOpenPosition = false;
        }
    }
}
