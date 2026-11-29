using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using DumbTrader.Charts;
using DumbTrader.Core;
using DumbTrader.Models;
using DumbTrader.Services;

namespace DumbTrader.ViewModels
{
    public enum OFutureChartQueryPeriod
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

    public sealed class OFutureDetailViewModel : ViewModelBase, IDisposable
    {
        private readonly OFutureDataService _oFutureDataService;
        private readonly LoggingService _loggingService;
        public OFutureStrategyViewModel StrategyViewModel { get; }
        private DateTime _requestedStartDate;
        private DateTime _requestedEndDate;
        private bool _disposed;

        public ObservableCollection<OFutureContract> OFutureWatchlist { get; }
        public StrategyInstrument? CandidateInstrument => SelectedOFutureContract is { } contract
            ? MarketSnapshotBuilder.Instrument(contract) : null;

        private OFutureContract? _selectedOFutureContract;
        public OFutureContract? SelectedOFutureContract
        {
            get => _selectedOFutureContract;
            set
            {
                if (SetProperty(ref _selectedOFutureContract, value))
                {
                    OnPropertyChanged(nameof(CandidateInstrument));
                    StrategyViewModel.SetSelectedContract(value);
                    if (value is null)
                    {
                        ChartData = new ObservableCollection<OFutureChartData>();
                    }
                    else
                    {
                        QueryOFutureChartData(OFutureChartQueryPeriod.AYear);
                    }
                }
            }
        }

        private ObservableCollection<OFutureChartData> _chartData = new();
        public ObservableCollection<OFutureChartData> ChartData
        {
            get => _chartData;
            private set
            {
                if (SetProperty(ref _chartData, value))
                    UpdateChart();
            }
        }

        public ICommand QueryOFutureChartDataCommand { get; }
        private ChartData? _displayChart;
        public ChartData? DisplayChart
        {
            get => _displayChart;
            private set => SetProperty(ref _displayChart, value);
        }

        public OFutureDetailViewModel(OFutureDataService oFutureDataService, LoggingService loggingService,
            OFutureStrategyViewModel strategyViewModel)
        {
            _oFutureDataService = oFutureDataService;
            _loggingService = loggingService;
            StrategyViewModel = strategyViewModel;
            OFutureWatchlist = new ObservableCollection<OFutureContract>(_oFutureDataService.Watchlist);
            StrategyViewModel.SetSelectedContract(null);
            _oFutureDataService.WatchlistUpdated += OnOFutureWatchlistUpdated;
            _oFutureDataService.ChartDataUpdated += OnOFutureChartDataUpdated;
            QueryOFutureChartDataCommand = new RelayCommand(_ =>
                QueryOFutureChartData(OFutureChartQueryPeriod.AYear));
        }

        private void OnOFutureWatchlistUpdated(object? sender, EventArgs e)
        {
            OnUiThread(() =>
            {
                var selectedSymbol = SelectedOFutureContract?.Symbol;
                OFutureWatchlist.Clear();
                foreach (var contract in _oFutureDataService.Watchlist)
                    OFutureWatchlist.Add(contract);

                if (selectedSymbol is not null)
                    SelectedOFutureContract = OFutureWatchlist.FirstOrDefault(item => item.Symbol == selectedSymbol);
            });
        }

        private void OnOFutureChartDataUpdated(object? sender, OFutureChartDataEventArgs e)
        {
            if (SelectedOFutureContract is null || !string.Equals(e.Symbol, SelectedOFutureContract.Symbol, StringComparison.OrdinalIgnoreCase))
                return;

            OnUiThread(() =>
            {
                if (_disposed || !string.Equals(e.Symbol, SelectedOFutureContract?.Symbol, StringComparison.OrdinalIgnoreCase)) return;
                var filteredData = e.Data
                    .Where(data => TryParseOFutureDate(data.Date, out var date)
                        && date.Date >= _requestedStartDate.Date
                        && date.Date <= _requestedEndDate.Date)
                    .OrderBy(data => data.Date, StringComparer.Ordinal)
                    .ToList();
                _loggingService.Log($"해외선물 차트 데이터 업데이트: 계약코드={e.Symbol}, 데이터={filteredData.Count}건");
                ChartData = new ObservableCollection<OFutureChartData>(filteredData);
            });
        }

        // 선물 차트 조회
        private void QueryOFutureChartData(OFutureChartQueryPeriod period)
        {
            var selectedContract = SelectedOFutureContract;
            if (selectedContract is null)
            {
                ChartData = new ObservableCollection<OFutureChartData>();
                return;
            }

            _requestedEndDate = DateTime.Today;
            _requestedStartDate = period switch
            {
                OFutureChartQueryPeriod.OneDay => _requestedEndDate.AddDays(-1),
                OFutureChartQueryPeriod.AWeek => _requestedEndDate.AddDays(-7),
                OFutureChartQueryPeriod.AMonth => _requestedEndDate.AddMonths(-1),
                OFutureChartQueryPeriod.ThreeMonths => _requestedEndDate.AddMonths(-3),
                OFutureChartQueryPeriod.SixMonths => _requestedEndDate.AddMonths(-6),
                OFutureChartQueryPeriod.AYear => _requestedEndDate.AddYears(-1),
                OFutureChartQueryPeriod.ThreeYears => _requestedEndDate.AddYears(-3),
                OFutureChartQueryPeriod.FiveYears => _requestedEndDate.AddYears(-5),
                OFutureChartQueryPeriod.All => _requestedEndDate.AddYears(-10),
                _ => _requestedEndDate.AddYears(-1)
            };

            var cachedData = _oFutureDataService.GetChartData(selectedContract.Symbol)
                .Where(data => TryParseOFutureDate(data.Date, out var date)
                    && date.Date >= _requestedStartDate.Date
                    && date.Date <= _requestedEndDate.Date)
                .OrderBy(data => data.Date, StringComparer.Ordinal)
                .ToList();
            ChartData = new ObservableCollection<OFutureChartData>(cachedData);

            if (!_oFutureDataService.RequestChartData(
                    selectedContract.Symbol,
                    _requestedStartDate,
                    _requestedEndDate,
                    periodCode: "0",
                    count: 2000))
            {
                _loggingService.Log($"해외선물 차트 조회 요청 실패: {selectedContract.Symbol}");
            }
        }

        private void UpdateChart()
        {
            DisplayChart = SelectedOFutureContract is { } contract
                ? OFutureChartDataAdapter.Daily(contract, ChartData) : null;
        }

        private static bool TryParseOFutureDate(string value, out DateTime date)
            => DateTime.TryParseExact(value, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

        private static void OnUiThread(Action action)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null || dispatcher.CheckAccess()) action();
            else _ = dispatcher.BeginInvoke(action);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _oFutureDataService.WatchlistUpdated -= OnOFutureWatchlistUpdated;
            _oFutureDataService.ChartDataUpdated -= OnOFutureChartDataUpdated;
            GC.SuppressFinalize(this);
        }
    }
}
