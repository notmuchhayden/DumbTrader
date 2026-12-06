using System.IO;
using System.Windows.Input;
using DumbTrader.Charts;
using DumbTrader.Core;
using DumbTrader.Models;
using DumbTrader.Services;

namespace DumbTrader.ViewModels;

public sealed class OFutureStrategyViewModel : ViewModelBase
{
    public sealed record SimulationPeriod(string Name, int IntervalMinutes);

    private readonly OFutureStrategyService _strategyService;
    private readonly OFutureSimulationService _simulationService;
    private readonly LoggingService _loggingService;
    private OFutureStrategyAssignment? _selectedAssignment;
    private string _selectedMainStrategyFile = string.Empty;
    private string _selectedSellStrategyFile = string.Empty;
    private string _selectedBuyStrategyFile = string.Empty;
    private string _strategyStatus = "관심계약을 선택하세요";
    private double _simulationSeedMoney = 10_000;
    private DateTime? _simulationStartDate = DateTime.Today.AddYears(-1);
    private int _maxContracts = 1;
    private SimulationPeriod? _selectedPeriod;
    private string _simulationStatus = "관심계약을 선택하세요";
    private OFutureSimulationRunResult? _result;
    private ChartData? _simulationChart;
    private CancellationTokenSource? _runningSimulation;

    public IReadOnlyList<string> MainStrategyFiles { get; }
    public IReadOnlyList<string> SellStrategyFiles { get; }
    public IReadOnlyList<string> BuyStrategyFiles { get; }
    public IReadOnlyList<SimulationPeriod> SimulationPeriods { get; } =
        [new("일봉", 0), new("1분봉", 1), new("5분봉", 5), new("10분봉", 10)];

    public string SelectedMainStrategyFile
    {
        get => _selectedMainStrategyFile;
        set
        {
            if (!SetProperty(ref _selectedMainStrategyFile, value ?? string.Empty) || _selectedAssignment is not { } assignment)
                return;
            assignment.MainStrategyPath = _selectedMainStrategyFile;
            SelectRequiredPeriod();
            ResetSimulation();
            _strategyService.SaveConfig();
            _strategyService.ResetLiveContext(assignment.Contract.Symbol);
            StrategyStatus = _strategyService.GetLiveStrategyStatus(assignment.Contract.Symbol);
        }
    }

    public string SelectedSellStrategyFile
    {
        get => _selectedSellStrategyFile;
        set
        {
            if (!SetProperty(ref _selectedSellStrategyFile, value ?? string.Empty) || _selectedAssignment is not { } assignment)
                return;
            assignment.SellStrategyPath = _selectedSellStrategyFile;
            ResetSimulation();
            _strategyService.SaveConfig();
        }
    }

    public string SelectedBuyStrategyFile
    {
        get => _selectedBuyStrategyFile;
        set
        {
            if (!SetProperty(ref _selectedBuyStrategyFile, value ?? string.Empty) || _selectedAssignment is not { } assignment)
                return;
            assignment.BuyStrategyPath = _selectedBuyStrategyFile;
            ResetSimulation();
            _strategyService.SaveConfig();
        }
    }

    public string StrategyStatus
    {
        get => _strategyStatus;
        private set => SetProperty(ref _strategyStatus, value);
    }

    public double SimulationSeedMoney
    {
        get => _simulationSeedMoney;
        set { if (SetProperty(ref _simulationSeedMoney, value)) ResetSimulation(); }
    }

    public DateTime? SimulationStartDate
    {
        get => _simulationStartDate;
        set { if (SetProperty(ref _simulationStartDate, value)) ResetSimulation(); }
    }

    public int MaxContracts
    {
        get => _maxContracts;
        set { if (SetProperty(ref _maxContracts, value)) ResetSimulation(); }
    }

    public SimulationPeriod? SelectedPeriod
    {
        get => _selectedPeriod;
        set { if (SetProperty(ref _selectedPeriod, value)) ResetSimulation(); }
    }

    public string SimulationStatus
    {
        get => _simulationStatus;
        private set => SetProperty(ref _simulationStatus, value);
    }

    public OFutureSimulationRunResult? Result
    {
        get => _result;
        private set => SetProperty(ref _result, value);
    }

    public ChartData? SimulationChart
    {
        get => _simulationChart;
        private set => SetProperty(ref _simulationChart, value);
    }

    public ICommand StartSimulationCommand { get; }
    public ICommand ResetSimulationCommand { get; }

    public OFutureStrategyViewModel(OFutureStrategyService strategyService, OFutureSimulationService simulationService,
        LoggingService loggingService)
    {
        _strategyService = strategyService;
        _simulationService = simulationService;
        _loggingService = loggingService;
        _selectedPeriod = SimulationPeriods[0];
        var catalogNames = SupervisorCatalog.TryLoadDefault()?.Strategies.Values
            .Where(s => s.Markets.Contains("OFuture", StringComparer.Ordinal))
            .Select(SupervisorCatalog.SimulationFileName) ?? [];
        MainStrategyFiles = LoadFiles("main", StrategySourceFiles.Installed.FutureMainNames().Concat(catalogNames));
        SellStrategyFiles = LoadFiles("sell");
        BuyStrategyFiles = LoadFiles("buy");
        StartSimulationCommand = new AsyncRelayCommand(RunSimulationAsync);
        ResetSimulationCommand = new RelayCommand(_ => ResetSimulation());
    }

    public void SetSelectedContract(OFutureContract? contract)
    {
        _selectedAssignment = contract is null ? null : _strategyService.FindAssignment(contract.Symbol);
        SetProperty(ref _selectedMainStrategyFile, _selectedAssignment?.MainStrategyPath ?? string.Empty, nameof(SelectedMainStrategyFile));
        SetProperty(ref _selectedSellStrategyFile, _selectedAssignment?.SellStrategyPath ?? string.Empty, nameof(SelectedSellStrategyFile));
        SetProperty(ref _selectedBuyStrategyFile, _selectedAssignment?.BuyStrategyPath ?? string.Empty, nameof(SelectedBuyStrategyFile));
        SelectRequiredPeriod();
        ResetSimulation();
        StrategyStatus = contract is null ? "관심계약을 선택하세요" : _strategyService.GetLiveStrategyStatus(contract.Symbol);
    }

    private static string[] LoadFiles(string kind, IEnumerable<string>? installed = null)
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "strategy", "ofuture", kind);
        var local = Directory.Exists(directory) ? Directory.EnumerateFiles(directory, "*.cs").Select(Path.GetFileName) : [];
        return [string.Empty, .. local.OfType<string>().Concat(installed ?? [])
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)];
    }

    private void SelectRequiredPeriod()
    {
        if (_selectedAssignment is not { } assignment) return;
        if (OFutureStrategyService.CompletedBarInterval(assignment) is { } interval &&
            SimulationPeriods.FirstOrDefault(period => period.IntervalMinutes == interval) is { } matching)
        {
            SetProperty(ref _selectedPeriod, matching, nameof(SelectedPeriod));
            return;
        }
        if (SupervisorCatalog.TryLoadDefault() is { } catalog &&
            catalog.TryGetBySimulationFile(assignment.MainStrategyPath, out var sup) &&
            SimulationPeriods.FirstOrDefault(period => period.IntervalMinutes == sup.IntervalMinutes) is { } supPeriod)
        {
            SetProperty(ref _selectedPeriod, supPeriod, nameof(SelectedPeriod));
        }
    }

    internal void ResetSimulation()
    {
        _runningSimulation?.Cancel();
        Result = null;
        SimulationChart = null;
        SimulationStatus = _selectedAssignment is null ? "관심계약을 선택하세요" : "시뮬레이션 대기";
    }

    private async Task RunSimulationAsync(object? parameter)
    {
        ResetSimulation();
        if (_selectedAssignment is not { } selected) return;
        if (SelectedPeriod is not { } period || SimulationStartDate is not { } startDate)
        {
            SimulationStatus = "시작일과 봉 주기를 선택하세요.";
            return;
        }

        var assignment = new OFutureStrategyAssignment
        {
            Contract = selected.Contract, MainStrategyPath = selected.MainStrategyPath,
            BuyStrategyPath = selected.BuyStrategyPath, SellStrategyPath = selected.SellStrategyPath
        };
        var seedMoney = SimulationSeedMoney;
        var maxContracts = MaxContracts;
        using var run = new CancellationTokenSource();
        _runningSimulation = run;
        SimulationStatus = $"{assignment.Contract.Symbol} · {period.Name} 시뮬레이션 실행 중";
        try
        {
            var result = await Task.Run(() => _simulationService.RunAsync(
                assignment, seedMoney, startDate, period.IntervalMinutes, maxContracts, run.Token), run.Token);
            if (run.IsCancellationRequested) return;
            SimulationChart = OFutureChartDataAdapter.Simulation(assignment.Contract, result);
            Result = result;
            SimulationStatus = $"완료 · {result.PeriodName} {result.BarsProcessed:N0}개 · {result.FirstBarDate:d} ~ {result.LastBarDate:d}";
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (run.IsCancellationRequested) return;
            SimulationStatus = $"시뮬레이션 실패 · {ex.Message}";
            _loggingService.Log(SimulationStatus);
        }
        finally
        {
            _runningSimulation = null;
        }
    }
}
