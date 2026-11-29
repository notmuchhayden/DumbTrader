using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Input;
using DumbTrader.Charts;
using DumbTrader.Core;
using DumbTrader.Models;
using DumbTrader.Services;

namespace DumbTrader.ViewModels
{
    public sealed class OFutureStrategyViewModel : ViewModelBase
    {
        private readonly OFutureStrategyService _strategyService;
        private readonly OFutureSimulationService _simulationService;
        private readonly LoggingService _loggingService;
        private OFutureStrategyAssignment? _selectedAssignment;
        private string? _selectedMainStrategyFile;
        private double _simulationSeedMoney = 10000;
        private DateTime _simulationStartDate = DateTime.Today.AddYears(-1);
        private int _maxContracts = 1;
        private OFutureSimulationPeriodOption? _selectedSimulationPeriod;
        private string _simulationStatus = "시뮬레이션 대기";
        private string _resultSummary = "—";
        private bool _isSimulationRunning;
        private long _resultVersion;
        private CancellationTokenSource? _simulationCancellation;
        private ChartData? _simulationChart;
        public ChartData? SimulationChart
        {
            get => _simulationChart;
            private set => SetProperty(ref _simulationChart, value);
        }

        public ObservableCollection<string> MainStrategyFiles { get; } = new();
        public ObservableCollection<OFutureSimulationPeriodOption> SimulationPeriods { get; } = new()
        {
            new("일봉", 0), new("1분봉", 1), new("10분봉", 10)
        };

        public string? SelectedMainStrategyFile
        {
            get => _selectedMainStrategyFile;
            set
            {
                if (!SetProperty(ref _selectedMainStrategyFile, value)) return;
                if (_selectedAssignment is null) return;
                _selectedAssignment.MainStrategyPath = value ?? string.Empty;
                SelectStrategyPeriod();
                ResetResults();
                _strategyService.SaveConfig();
                _strategyService.ResetLiveContext(_selectedAssignment.Contract.Symbol);
                ShowStrategyStatus("전략 설정 저장됨 · 실시간 신호 전용");
            }
        }

        public double SimulationSeedMoney
        {
            get => _simulationSeedMoney;
            set => SetProperty(ref _simulationSeedMoney, value);
        }

        public DateTime SimulationStartDate
        {
            get => _simulationStartDate;
            set => SetProperty(ref _simulationStartDate, value);
        }

        public int MaxContracts
        {
            get => _maxContracts;
            set => SetProperty(ref _maxContracts, value);
        }

        public OFutureSimulationPeriodOption? SelectedSimulationPeriod
        {
            get => _selectedSimulationPeriod;
            set
            {
                if (SetProperty(ref _selectedSimulationPeriod, value))
                    ResetResults();
            }
        }

        public string SimulationStatus
        {
            get => _simulationStatus;
            private set => SetProperty(ref _simulationStatus, value);
        }

        public string ResultSummary
        {
            get => _resultSummary;
            private set => SetProperty(ref _resultSummary, value);
        }

        public bool IsSimulationRunning
        {
            get => _isSimulationRunning;
            private set => SetProperty(ref _isSimulationRunning, value);
        }

        public ICommand StartSimulationCommand { get; }
        public ICommand ResetSimulationCommand { get; }
        public double CommissionPerSide { get; set; }
        public double SlippageTicksPerSide { get; set; }

        public OFutureStrategyViewModel(
            OFutureStrategyService strategyService,
            OFutureSimulationService simulationService,
            LoggingService loggingService)
        {
            _strategyService = strategyService;
            _simulationService = simulationService;
            _loggingService = loggingService;
            _selectedSimulationPeriod = SimulationPeriods[0];
            LoadMainStrategyFiles();
            StartSimulationCommand = new AsyncRelayCommand(ExecuteStartSimulationAsync);
            ResetSimulationCommand = new RelayCommand(_ => ResetResults());
        }

        public void SetSelectedContract(OFutureContract? contract)
        {
            _selectedAssignment = contract is null ? null : _strategyService.FindAssignment(contract.Symbol);
            var selectedFile = _selectedAssignment?.MainStrategyPath ?? string.Empty;
            if (SetProperty(ref _selectedMainStrategyFile, selectedFile, nameof(SelectedMainStrategyFile)))
                OnPropertyChanged(nameof(SelectedMainStrategyFile));
            SelectStrategyPeriod();
            SimulationStartDate = DateTime.Today.AddYears(-1);
            ResetResults();
            ShowStrategyStatus("전략 설정 준비됨 · 실제 주문은 전송하지 않음");
        }

        private void SelectStrategyPeriod()
        {
            if (_selectedAssignment is { } assignment && OFutureStrategyService.CompletedBarInterval(assignment) is { } interval)
                SetProperty(ref _selectedSimulationPeriod, SimulationPeriods.First(period => period.IntervalMinutes == interval),
                    nameof(SelectedSimulationPeriod));
        }

        private async Task ExecuteStartSimulationAsync(object? parameter)
        {
            if (_selectedAssignment is null)
            {
                SimulationStatus = "관심계약을 선택하세요";
                return;
            }
            if (SelectedSimulationPeriod is not { } period)
            {
                SimulationStatus = "시뮬레이션 주기를 선택하세요";
                return;
            }

            IsSimulationRunning = true;
            ResetResults();
            var version = _resultVersion;
            using var cancellation = new CancellationTokenSource();
            _simulationCancellation = cancellation;
            var costs = new StrategyCosts(CommissionPerSide, SlippageTicksPerSide);
            var assignment = new OFutureStrategyAssignment
            {
                Contract = _selectedAssignment.Contract,
                MainStrategyPath = _selectedAssignment.MainStrategyPath
            };
            var seedMoney = SimulationSeedMoney;
            var startDate = SimulationStartDate;
            var maxContracts = MaxContracts;
            SimulationStatus = $"{assignment.Contract.Symbol} · {period.Name} 시뮬레이션 실행 중";
            ResultSummary = "—";
            try
            {
                var result = await Task.Run(() => _simulationService.RunAsync(
                    assignment, seedMoney, startDate, period.IntervalMinutes, maxContracts,
                    cancellation.Token, costs), cancellation.Token);
                if (version != _resultVersion) return;
                SimulationChart = OFutureChartDataAdapter.Simulation(assignment.Contract, result);
                ResultSummary = $"{result.FinalCapital:N2} {result.CurrencyCode} · 손익 {result.TotalProfit:+#,##0.00;-#,##0.00;0.00} · 수익률 {result.ProfitRate:P2} · 승률 {result.WinRate:P1} · 거래 {result.CompletedTrades}회 · 진입 {result.EntryCount}회 / 청산 {result.ExitCount}회 · {result.BarsProcessed:N0}봉";
                var signals = result.ChartEvents.Count(item => item.Kind == OFutureChartEventKind.Signal);
                ResultSummary += $" · 매수·매도 신호 {signals:N0}건";
                if (result.HasOpenPosition)
                    ResultSummary += $" · 미청산 {result.PositionSide} {result.PositionQuantity}계약";
                if (result.Metrics is { } metrics)
                    ResultSummary += $" · 비용 전 {metrics.GrossProfit:N2} · 체결 비용 {metrics.TotalCosts:N2} · 최대 낙폭 {metrics.MaxDrawdown:P2} · 위험조정 {metrics.RiskAdjustedReturn:N3}";
                var outcome = signals == 0 ? "완료 · 매수·매도 신호 없음" : "완료";
                SimulationStatus = $"{outcome} · {result.FirstBarDate:g} ~ {result.LastBarDate:g} · 편도 수수료 {costs.Commission:N2} · 편도 슬리피지 {costs.SlippageTicks:N2}틱";
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (version == _resultVersion) SimulationStatus = $"시뮬레이션 실패: {ex.Message}";
                _loggingService.Log($"해외선물 시뮬레이션 실패: {ex.Message}");
            }
            finally
            {
                _simulationCancellation = null;
                IsSimulationRunning = false;
            }
        }

        private void LoadMainStrategyFiles()
        {
            MainStrategyFiles.Clear();
            MainStrategyFiles.Add(string.Empty);
            var directory = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "strategy", "ofuture", "main");
            var manual = Directory.Exists(directory) ? Directory.EnumerateFiles(directory, "*.cs").Select(Path.GetFileName) : [];
            foreach (var name in manual.Concat(StrategySourceFiles.Installed.FutureMainNames()).Order())
                if (name is not null) AddMainStrategyFile(name);
        }

        internal void AddMainStrategyFile(string name)
        {
            if (!MainStrategyFiles.Contains(name, StringComparer.OrdinalIgnoreCase)) MainStrategyFiles.Add(name);
        }

        private void ResetResults()
        {
            _resultVersion++;
            _simulationCancellation?.Cancel();
            SimulationChart = null;
            ResultSummary = "—";
            ShowStrategyStatus("시뮬레이션 대기");
        }

        private void ShowStrategyStatus(string readyStatus)
        {
            if (_selectedAssignment is not { } assignment) SimulationStatus = "관심계약을 선택하세요";
            else if (string.IsNullOrWhiteSpace(assignment.MainStrategyPath)) SimulationStatus = "해외선물 주전략을 선택하세요";
            else SimulationStatus = OFutureStrategyService.GetStrategyContractMismatch(assignment) ?? readyStatus;
        }
    }
}
