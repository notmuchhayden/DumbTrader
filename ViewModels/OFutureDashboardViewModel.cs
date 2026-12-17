using System.Collections.ObjectModel;
using System.Collections.Concurrent;
using System.Globalization;
using System.Windows;
using System.Windows.Threading;
using System.Windows.Input;
using DumbTrader.Charts;
using DumbTrader.Core;
using DumbTrader.Models;
using DumbTrader.Services;

namespace DumbTrader.ViewModels
{
    public sealed class OFutureDashboardViewModel : ViewModelBase
    {
        internal MarketDataService? MarketData { get; init; }
        private readonly OFutureDataService _oFutureDataService;
        private readonly OFutureRealDataService _oFutureRealDataService;
        private readonly LoggingService _loggingService;
        private readonly OFutureChartStoreService _chartStore;
        private readonly OFutureLiveBarStore _liveBarStore;
        private readonly IXASessionService _sessionService;
        private readonly OFutureStrategyService _strategyService;
        private readonly MarketSupervisor? _supervisor;
        private readonly ConcurrentDictionary<string, byte> _dashboardSubscriptions = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, (long Generation, CancellationTokenSource Cancellation)> _minuteLookups = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DateTime> _minuteLookupCompleted = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DateTime> _dailyLookupCompleted = new(StringComparer.OrdinalIgnoreCase);
        private long _minuteLookupGeneration;
        private bool _checkingMinuteCache;
        private IReadOnlyList<OFutureChartData> _selectedOFutureChartData = Array.Empty<OFutureChartData>();
        private OFutureRealData? _latestSelectedTrade;
        private volatile bool _isReceivingOFutureData;
        private volatile bool _isActive;
        private bool _hasActivated;
        private long _selectionVersion;
        private readonly OFutureChartEventHistory _chartEvents = new();
        private readonly StockStrategyWorkQueue _tickWork;
        private readonly StrategyTraceHistory _chartTraces = new();
        private readonly System.Collections.Concurrent.ConcurrentQueue<OFutureStrategySignalEventArgs> _pendingManualMarkers = new();
        private readonly ConcurrentDictionary<string, OFutureStrategySignalEventArgs> _pendingManualStatus =
            new(StringComparer.OrdinalIgnoreCase);
        private bool _chartMarkersDirty;
        private int _paperResetVersion;
        private bool _oneMinutePlotDirty;
        private bool _tenMinutePlotDirty;
        private bool _flushingTradeBatch;
        private DateTime _receivingStartedUtc;
        private Guid _receivingSessionId;
        private readonly Dictionary<string, OFutureCompletedBarStrategy> _completedBarStrategies = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DateTime> _dailyBarRequestDates = new(StringComparer.OrdinalIgnoreCase);
        private bool _evaluatingCompletedBars;
        private long _dailyChartRevision;
        private long _oneMinuteRevision;
        private long _tenMinuteRevision;
        private CancellationTokenSource? _selectionCancellation;
        private DateTime? _lastLiveTradeReceivedAtUtc;
        private DateTime? _lastStoredTradeAtUtc;
        private string _strategySignalText = "해외선물 계약을 선택하세요";
        private string _chartStatus = "선택한 계약의 차트 데이터를 불러오는 중";
        private string _requestStatus = "대기";
        private readonly ConcurrentDictionary<long, Task> _chartWriteTasks = new();
        private readonly object _writeTaskLock = new();
        private volatile bool _isShuttingDown;
        private long _nextWriteTaskId;
        private IReadOnlyList<OFutureMinuteChartData> _oneMinuteBars = Array.Empty<OFutureMinuteChartData>();
        private IReadOnlyList<OFutureMinuteChartData> _tenMinuteBars = Array.Empty<OFutureMinuteChartData>();
        private readonly DispatcherTimer _tradeFlushTimer;
        private readonly DispatcherTimer _minuteReconciliationTimer;
        private CancellationTokenSource? _reconciliationCancellation;
        private string _oneMinuteRange = "Latest";
        private string? _minutePlotTradeDate;
        private string _minuteStatus = "분봉 DB 조회 대기";

        public string ChartStatus { get => _chartStatus; private set => SetProperty(ref _chartStatus, value); }
        public string MinuteStatus { get => _minuteStatus; private set => SetProperty(ref _minuteStatus, value); }
        public string RequestStatus { get => _requestStatus; private set { if (SetProperty(ref _requestStatus, value)) OnPropertyChanged(nameof(DashboardStatusText)); } }
        public string ConnectionStatus => _sessionService.IsConnected ? "Xing 연결" : "Xing 연결 끊김";
        public bool IsReceivingOFutureData => _isReceivingOFutureData;
        public string ReceivingStatus => !_isActive ? "화면 비활성" : !_isReceivingOFutureData ? "수신 정지"
            : _dashboardSubscriptions.Count > 0 || _temporarySymbol != null ? "OVC 구독 중" : "OVC 구독 대기";
        public string LastTradeReceivedText => _lastLiveTradeReceivedAtUtc?.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture) ?? "없음";
        public string LastTradeStoredText => _lastStoredTradeAtUtc?.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture) ?? "없음";
        public bool IsTradeStale => !_isActive || !_isReceivingOFutureData || !_sessionService.IsConnected
            || _lastLiveTradeReceivedAtUtc is null || DateTime.UtcNow - _lastLiveTradeReceivedAtUtc.Value > TimeSpan.FromSeconds(30);
        public string DashboardStatusText => $"{ConnectionStatus} · {ReceivingStatus} · 실시간 {(IsTradeStale ? "오래됨/캐시" : "최신")} · 수신 {LastTradeReceivedText} · 저장 {LastTradeStoredText} · {RequestStatus}";

        private ChartData? _oneMinuteChart;
        private ChartData? _tenMinuteChart;
        private ChartData? _dailyChart;
        public ChartData? OneMinuteChart { get => _oneMinuteChart; private set => SetProperty(ref _oneMinuteChart, value); }
        public ChartData? TenMinuteChart { get => _tenMinuteChart; private set => SetProperty(ref _tenMinuteChart, value); }
        public ChartData? DailyChart { get => _dailyChart; private set => SetProperty(ref _dailyChart, value); }

        private bool HasMinuteChartBars => OneMinuteChart?.Bars.Count > 0 || TenMinuteChart?.Bars.Count > 0;

        public string OneMinuteRange { get => _oneMinuteRange; private set => SetProperty(ref _oneMinuteRange, value); }

        public string SelectedContractName => SelectedOFutureCard?.Name ?? string.Empty;
        public string SelectedContractSymbol => SelectedOFutureCard?.Symbol ?? string.Empty;
        public string TradePrice => _latestSelectedTrade?.Price.ToString(CultureInfo.InvariantCulture) ?? "—";
        public string TradeChange => _latestSelectedTrade is null ? "—" : $"{_latestSelectedTrade.ChangeSign}{_latestSelectedTrade.Change} ({_latestSelectedTrade.ChangeRate}%)";
        public string TradeOhl => _latestSelectedTrade is null ? "—" : $"{_latestSelectedTrade.Open} / {_latestSelectedTrade.High} / {_latestSelectedTrade.Low}";
        public string TradeVolume => _latestSelectedTrade is null ? "—" : $"{_latestSelectedTrade.TradeQuantity} / {_latestSelectedTrade.TotalQuantity}";
        public string TradeSideVolume => _latestSelectedTrade is null ? "—" : $"매수 {_latestSelectedTrade.BuyTradeQuantity} / 매도 {_latestSelectedTrade.SellTradeQuantity}";
        public string TradeTimes => _latestSelectedTrade is null ? "—" : $"현지 {_latestSelectedTrade.OverseasDate} {_latestSelectedTrade.TradeTime} / 한국 {_latestSelectedTrade.KoreaDate} {_latestSelectedTrade.KoreaTradeTime}";
        public string StrategySignalText { get => _strategySignalText; private set => SetProperty(ref _strategySignalText, value); }

        public OFutureContract? SelectedOFutureContract
        {
            get
            {
                if (SelectedOFutureCard?.Symbol is not { Length: > 0 } sym) return null;
                return OFutureWatchlist.FirstOrDefault(contract => string.Equals(contract.Symbol, sym, StringComparison.OrdinalIgnoreCase))
                    ?? SelectedOFutureCard.Contract;
            }
            set
            {
                var card = value is null ? null : OFutureCards.FirstOrDefault(item => string.Equals(item.Symbol, value.Symbol, StringComparison.OrdinalIgnoreCase));
                SelectedOFutureCard = card;
            }
        }

        public ObservableCollection<OFutureContract> OFutureWatchlist { get; }
        public ObservableCollection<OFutureCardViewModel> OFutureCards { get; } = new();

        private OFutureCardViewModel? _selectedOFutureCard;
        public OFutureCardViewModel? SelectedOFutureCard
        {
            get => _selectedOFutureCard;
            set
            {
                if (SetProperty(ref _selectedOFutureCard, value))
                {
                    _selectionCancellation?.Cancel();
                    _selectionCancellation?.Dispose();
                    _selectionCancellation = _isActive ? new CancellationTokenSource() : null;
                    _latestSelectedTrade = value is null ? null : _oFutureRealDataService.GetLatestTrade(value.Symbol);
                    _lastLiveTradeReceivedAtUtc = null;
                    _selectionVersion++;
                    RefreshStrategySignalStatus();
                    if (_isActive)
                    {
                        if (value is not null) _ = LoadLatestTradeSnapshotAsync(value.Symbol, _selectionVersion);
                        LoadSelectedOFutureChartData();
                    }
                    UpdatePlot(preserveView: false);
                    NotifyTradeProperties();
                    OnPropertyChanged(nameof(SelectedOFutureContract));
                    if (_isActive && _isReceivingOFutureData) SyncOFutureSubscriptions();
                }
            }
        }

        public ICommand SelectOFutureCardCommand { get; }
        public ICommand SelectOneMinuteRangeCommand { get; }
        public ICommand StartOFutureReceivingCommand { get; }
        public ICommand StopOFutureReceivingCommand { get; }
        public ICommand ToggleOFutureReceivingCommand { get; }

        public void Activate()
        {
            if (_isActive) return;
            if (_isShuttingDown) return;
            _isActive = true;
            _selectionCancellation?.Dispose();
            _selectionCancellation = new CancellationTokenSource();
            if (!_hasActivated)
            {
                _isReceivingOFutureData = true;
                _receivingStartedUtc = DateTime.UtcNow;
                _receivingSessionId = Guid.NewGuid();
                _hasActivated = true;
            }
            _tradeFlushTimer.Start();
            if (_isReceivingOFutureData)
            {
                _reconciliationCancellation?.Cancel();
                _reconciliationCancellation?.Dispose();
                _reconciliationCancellation = new CancellationTokenSource();
                _minuteReconciliationTimer.Start();
            }
            NotifyTradeProperties();
            if (SelectedOFutureCard is not null)
            {
                _ = LoadLatestTradeSnapshotAsync(SelectedOFutureCard.Symbol, _selectionVersion);
                LoadSelectedOFutureChartData();
            }
            else LoadSelectedOFutureChartData();
            SyncOFutureSubscriptions();
            if (_isReceivingOFutureData) QueueMinuteReconciliation();
        }

        public void Deactivate()
        {
            if (!_isActive) return;
            foreach (var symbol in _dashboardSubscriptions.Keys.ToArray())
                _oFutureRealDataService.UnsubscribeTrade(symbol);
            ReleaseTemporary();
            _dashboardSubscriptions.Clear();
            _isActive = false;
            _tradeFlushTimer.Stop();
            _minuteReconciliationTimer.Stop();
            _reconciliationCancellation?.Cancel();
            foreach (var symbol in _minuteLookups.Keys.ToArray()) CancelMinuteLookup(symbol);
            _selectionCancellation?.Cancel();
            NotifyTradeProperties();
        }

        public async Task ShutdownAsync()
        {
            lock (_writeTaskLock) _isShuttingDown = true;
            Deactivate();
            _selectionCancellation?.Dispose();
            _selectionCancellation = null;
            _reconciliationCancellation?.Dispose();
            _reconciliationCancellation = null;
            _oFutureDataService.WatchlistUpdated -= OnOFutureWatchlistUpdated;
            _oFutureDataService.ChartDataUpdated -= OnOFutureChartDataUpdated;
            _oFutureDataService.MinuteChartDataUpdated -= OnOFutureMinuteChartDataUpdated;
            _oFutureDataService.RequestFailed -= OnRequestFailed;
            _oFutureRealDataService.RealDataUpdated -= OnOFutureRealDataUpdated;
            _liveBarStore.BatchStored -= OnLiveBatchStored;
            _strategyService.StrategySignalUpdated -= OnStrategySignalUpdated;
            _strategyService.StrategyConfigurationUpdated -= OnStrategyConfigurationUpdated;
            _oFutureRealDataService.OrderBookUpdated -= OnOFutureOrderBookUpdated;
            if (_supervisor is not null) _supervisor.StateChanged -= OnSupervisorStateChanged;
            await DrainChartWritesAsync().ConfigureAwait(false);
        }

        public OFutureDashboardViewModel(
            OFutureDataService oFutureDataService,
            OFutureRealDataService oFutureRealDataService,
            LoggingService loggingService,
            OFutureChartStoreService chartStore,
            IXASessionService sessionService,
            OFutureStrategyService strategyService, OFutureLiveBarStore liveBarStore)
            : this(oFutureDataService, oFutureRealDataService, loggingService, chartStore, sessionService, strategyService, liveBarStore, null)
        {
        }

        internal OFutureDashboardViewModel(
            OFutureDataService oFutureDataService,
            OFutureRealDataService oFutureRealDataService,
            LoggingService loggingService,
            OFutureChartStoreService chartStore,
            IXASessionService sessionService,
            OFutureStrategyService strategyService, OFutureLiveBarStore liveBarStore,
            MarketSupervisor? supervisor)
        {
            _oFutureDataService = oFutureDataService;
            _oFutureRealDataService = oFutureRealDataService;
            _loggingService = loggingService;
            _tickWork = new(loggingService.Log, "해외선물");
            _chartStore = chartStore;
            _liveBarStore = liveBarStore;
            _liveBarStore.BatchStored += OnLiveBatchStored;
            _sessionService = sessionService;
            _strategyService = strategyService;
            _supervisor = supervisor;
            if (_supervisor is not null)
                _supervisor.StateChanged += OnSupervisorStateChanged;
            _tradeFlushTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _tradeFlushTimer.Tick += (_, _) =>
            {
                if (_flushingTradeBatch || !_isActive) return;
                _flushingTradeBatch = true;
                try
                {
                    FlushManualStrategySignals();
                    foreach (var card in OFutureCards)
                        card.Update(_oFutureRealDataService.GetLatestTrade(card.Symbol),
                            _oFutureRealDataService.GetLatestOrderBook(card.Symbol));
                    RefreshLivePlots();
                    _ = EvaluateCompletedBarsAsync();
                    if (_isActive) OnPropertyChanged(nameof(DashboardStatusText));
                }
                finally { _flushingTradeBatch = false; }
            };
            _minuteReconciliationTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(10) };
            _minuteReconciliationTimer.Tick += (_, _) => QueueMinuteReconciliation();

            OFutureWatchlist = new ObservableCollection<OFutureContract>(_oFutureDataService.Watchlist);
            _oFutureDataService.WatchlistUpdated += OnOFutureWatchlistUpdated;
            _oFutureDataService.ChartDataUpdated += OnOFutureChartDataUpdated;
            _oFutureDataService.MinuteChartDataUpdated += OnOFutureMinuteChartDataUpdated;
            _oFutureDataService.RequestFailed += OnRequestFailed;
            _oFutureRealDataService.RealDataUpdated += OnOFutureRealDataUpdated;
            _strategyService.StrategySignalUpdated += OnStrategySignalUpdated;
            _strategyService.StrategyConfigurationUpdated += OnStrategyConfigurationUpdated;
            _oFutureRealDataService.OrderBookUpdated += OnOFutureOrderBookUpdated;

            SelectOFutureCardCommand = new RelayCommand(SelectOFutureCard);
            SelectOneMinuteRangeCommand = new RelayCommand(SelectOneMinuteRange);
            StartOFutureReceivingCommand = new RelayCommand(StartOFutureReceiving);
            StopOFutureReceivingCommand = new RelayCommand(StopOFutureReceiving);
            ToggleOFutureReceivingCommand = new RelayCommand(ToggleOFutureReceiving);

            RebuildOFutureCards();
            SelectedOFutureCard = OFutureCards.FirstOrDefault();
        }

        private void OnOFutureWatchlistUpdated(object? sender, EventArgs e)
        {
            OnUiThread(() =>
            {
                var selectedSymbol = SelectedOFutureCard?.Symbol;
                var previousSymbols = OFutureWatchlist.Select(contract => contract.Symbol).ToArray();
                OFutureWatchlist.Clear();
                foreach (var contract in _oFutureDataService.Watchlist)
                    OFutureWatchlist.Add(contract);

                var currentSymbols = OFutureWatchlist.Select(contract => contract.Symbol)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var symbol in previousSymbols.Where(symbol => !currentSymbols.Contains(symbol)))
                {
                    _completedBarStrategies.Remove(symbol);
                    _pendingManualStatus.TryRemove(symbol, out _);
                    _dailyBarRequestDates.Remove(symbol);
                    _dailyLookupCompleted.Remove(symbol);
                }
                foreach (var symbol in _minuteLookups.Keys.Where(symbol => !currentSymbols.Contains(symbol)).ToArray())
                {
                    CancelMinuteLookup(symbol);
                    _minuteLookupCompleted.Remove(symbol);
                    _dailyLookupCompleted.Remove(symbol);
                }

                RebuildOFutureCards(selectedSymbol);
                if (_isActive && _isReceivingOFutureData)
                    SyncOFutureSubscriptions();
            });
        }

        private void OnSupervisorStateChanged()
        {
            if (_isShuttingDown) return;
            OnUiThread(() =>
            {
                if (_isShuttingDown) return;
                RebuildOFutureCards(SelectedOFutureCard?.Symbol);
                _chartMarkersDirty = true;
            });
        }

        public void SelectBySymbol(string symbol)
        {
            if (string.IsNullOrWhiteSpace(symbol)) return;
            RebuildOFutureCards(symbol);
            var card = OFutureCards.FirstOrDefault(c => string.Equals(c.Symbol, symbol, StringComparison.OrdinalIgnoreCase));
            if (card is not null)
                SelectedOFutureCard = card;
        }

        private void RebuildOFutureCards(string? selectedSymbol = null)
        {
            var aiItems = _supervisor?.AnalysisEnabled == true ? _supervisor.GetActiveMarketItems("OFuture") : [];
            var aiBySymbol = aiItems.DistinctBy(x => x.Instrument.Symbol, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(x => x.Instrument.Symbol, StringComparer.OrdinalIgnoreCase);

            var contracts = OFutureWatchlist.ToList();
            var saved = contracts.Select(c => c.Symbol).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var temporary = aiItems.Select(x => x.Instrument).Concat(_supervisor?.PendingFutureItems() ?? []);
            foreach (var inst in temporary.OrderBy(i => i.Symbol))
            {
                if (contracts.Any(c => string.Equals(c.Symbol, inst.Symbol, StringComparison.OrdinalIgnoreCase)))
                    continue;
                var resolved = _oFutureDataService.FindMasterOrWatchlistContract(inst.Symbol)
                    ?? new OFutureContract { Symbol = inst.Symbol, Name = inst.Name, ExchangeCode = inst.Exchange };
                contracts.Add(resolved);
            }

            var desiredSymbols = contracts.Select(c => c.Symbol).ToHashSet(StringComparer.OrdinalIgnoreCase);
            for (var i = OFutureCards.Count - 1; i >= 0; i--)
            {
                if (!desiredSymbols.Contains(OFutureCards[i].Symbol))
                    OFutureCards.RemoveAt(i);
            }

            foreach (var contract in contracts)
            {
                var card = OFutureCards.FirstOrDefault(c => string.Equals(c.Symbol, contract.Symbol, StringComparison.OrdinalIgnoreCase));
                if (card is null)
                {
                    card = new OFutureCardViewModel(contract);
                    OFutureCards.Add(card);
                }
                card.IsTemporary = !saved.Contains(contract.Symbol);
                card.Update(
                    _oFutureRealDataService.GetLatestTrade(contract.Symbol),
                    _oFutureRealDataService.GetLatestOrderBook(contract.Symbol));

                if (aiBySymbol.TryGetValue(contract.Symbol, out var aiEntry))
                {
                    card.IsAiManaged = true;
                    card.AiSummaryText = $"{aiEntry.Status.Strategy ?? aiEntry.Status.DirectionLabel} · {aiEntry.Status.State}";
                }
                else
                {
                    card.IsAiManaged = false;
                    card.AiSummaryText = string.Empty;
                }
            }

            selectedSymbol ??= SelectedOFutureCard?.Symbol;
            var nextSelection = OFutureCards.FirstOrDefault(card => string.Equals(card.Symbol, selectedSymbol, StringComparison.OrdinalIgnoreCase))
                ?? OFutureCards.FirstOrDefault();
            if (!ReferenceEquals(SelectedOFutureCard, nextSelection))
                SelectedOFutureCard = nextSelection;
            SyncTemporary();
            if (SelectedOFutureCard is null) LoadSelectedOFutureChartData();
        }

        private void ToggleOFutureReceiving(object? parameter)
        {
            if (_isReceivingOFutureData) StopOFutureReceiving(parameter);
            else StartOFutureReceiving(parameter);
        }

        private void StartOFutureReceiving(object? parameter)
        {
            if (!_isReceivingOFutureData)
            {
                _receivingStartedUtc = DateTime.UtcNow;
                _receivingSessionId = Guid.NewGuid();
                _chartEvents.StartSession(_receivingStartedUtc);
                _chartTraces.Clear();
                _pendingManualStatus.Clear();
                _completedBarStrategies.Clear();
                _dailyBarRequestDates.Clear();
                _chartMarkersDirty = true;
            }
            _isReceivingOFutureData = true;
            _reconciliationCancellation?.Cancel();
            _reconciliationCancellation?.Dispose();
            _reconciliationCancellation = new CancellationTokenSource();
            _minuteReconciliationTimer.Start();
            SyncOFutureSubscriptions();
            QueueMinuteReconciliation();
            NotifyTradeProperties();
            _loggingService.Log("해외선물 실시간 데이터 수신 시작");
        }

        private void StopOFutureReceiving(object? parameter)
        {
            foreach (var symbol in _dashboardSubscriptions.Keys.ToArray())
            {
                _oFutureRealDataService.UnsubscribeTrade(symbol);
                _dashboardSubscriptions.TryRemove(symbol, out _);
            }
            ReleaseTemporary();
            _isReceivingOFutureData = false;
            _tickWork.ClearPending();
            _completedBarStrategies.Clear();
            _minuteReconciliationTimer.Stop();
            _reconciliationCancellation?.Cancel();
            foreach (var symbol in _minuteLookups.Keys.ToArray()) CancelMinuteLookup(symbol);
            NotifyTradeProperties();
            _loggingService.Log("해외선물 실시간 데이터 수신 중지");
        }

        // A display-only owner keeps temporary contracts out of manual strategies and reconciliation.
        private const string TemporaryOwner = "dashboard-ai-selection";
        private string? _temporarySymbol;
        private void ReleaseTemporary()
        {
            if (_temporarySymbol is not { } symbol) return;
            _oFutureRealDataService.UnsubscribeTrade(symbol, TemporaryOwner);
            _oFutureRealDataService.UnsubscribeOrderBook(symbol, TemporaryOwner);
            _temporarySymbol = null;
        }

        private void SyncTemporary()
        {
            var symbol = _isActive && _isReceivingOFutureData && SelectedOFutureCard is { IsTemporary: true } card
                ? card.Symbol : null;
            if (_temporarySymbol == symbol) return;
            ReleaseTemporary();
            if (symbol is null) return;
            _temporarySymbol = symbol;
            if (!_oFutureRealDataService.SubscribeTrade(symbol, TemporaryOwner) |
                !_oFutureRealDataService.SubscribeOrderBook(symbol, TemporaryOwner))
            {
                ReleaseTemporary();
                _loggingService.Log($"해외선물 AI 임시 계약 실시간 구독 실패 · {symbol}");
            }
        }

        private void SyncOFutureSubscriptions()
        {
            if (!_isActive || !_isReceivingOFutureData) return;
            SyncTemporary();
            var watchlistSymbols = OFutureWatchlist.Select(contract => contract.Symbol)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var symbol in _dashboardSubscriptions.Keys.Where(symbol => !watchlistSymbols.Contains(symbol)).ToArray())
            {
                _oFutureRealDataService.UnsubscribeTrade(symbol);
                _dashboardSubscriptions.TryRemove(symbol, out _);
            }

            foreach (var symbol in watchlistSymbols)
            {
                if (_dashboardSubscriptions.TryAdd(symbol, 0) && !_oFutureRealDataService.SubscribeTrade(symbol))
                    _dashboardSubscriptions.TryRemove(symbol, out _);
            }
        }

        private void SelectOFutureCard(object? parameter)
        {
            if (parameter is OFutureCardViewModel card)
                SelectedOFutureCard = card;
        }

        private void OnOFutureRealDataUpdated(object? sender, OFutureRealData e)
        {
            if (_isShuttingDown) return;
            if (_isActive && _isReceivingOFutureData && _dashboardSubscriptions.ContainsKey(e.Symbol)
                && e.ReceivedAtUtc >= _receivingStartedUtc
                && _reconciliationCancellation is { IsCancellationRequested: false } receiving
                && _strategyService.FindAssignment(e.Symbol) is { } assignment
                && !string.IsNullOrWhiteSpace(assignment.MainStrategyPath))
            {
                var generation = _receivingStartedUtc.Ticks;
                var token = receiving.Token;
                var strategy = assignment.MainStrategyPath;
                _tickWork.EnqueueWork(e.Symbol, async () =>
                {
                    if (!token.IsCancellationRequested && generation == _receivingStartedUtc.Ticks
                        && _dashboardSubscriptions.ContainsKey(e.Symbol) && assignment.MainStrategyPath == strategy)
                        await _strategyService.RunOnLiveDataAsync(e, generation, token).ConfigureAwait(false);
                });
            }
            OnUiThread(() =>
            {
                if (!_isActive) return;
                if (string.Equals(SelectedOFutureCard?.Symbol, e.Symbol, StringComparison.OrdinalIgnoreCase))
                {
                    _latestSelectedTrade = e;
                    _lastLiveTradeReceivedAtUtc = e.ReceivedAtUtc;
                    NotifyTradeProperties();
                }
            });
        }

        private async void QueueMinuteReconciliation()
        {
            if (!_isActive || !_isReceivingOFutureData || !_sessionService.IsConnected
                || _reconciliationCancellation is null || _checkingMinuteCache)
                return;
            var token = _reconciliationCancellation.Token;
            _checkingMinuteCache = true;
            try
            {
                var symbols = OFutureWatchlist.Select(contract => contract.Symbol)
                    .Where(symbol => !string.IsNullOrWhiteSpace(symbol)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                foreach (var symbol in symbols)
                {
                    if (token.IsCancellationRequested) break;
                    if (!_minuteLookups.ContainsKey(symbol) && !CheckedRecently(_minuteLookupCompleted, symbol))
                    {
                        var latest = await _chartStore.ReadLatestMinuteBarAsync(symbol, token);
                        if (!token.IsCancellationRequested && _dashboardSubscriptions.ContainsKey(symbol))
                            RequestMinutesIfMissing(symbol, latest);
                    }
                    if (!CheckedRecently(_dailyLookupCompleted, symbol))
                    {
                        var end = DateTime.Today;
                        var start = end.AddYears(-1);
                        var daily = await _chartStore.ReadLatestDailyBarAsync(symbol, token);
                        if (!token.IsCancellationRequested && _dashboardSubscriptions.ContainsKey(symbol))
                            RequestDailyIfMissing(symbol, start, end, _selectionVersion,
                                OFutureChartCachePolicy.ParseDate(daily?.TradeDate), token);
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) { _loggingService.Log($"해외선물 분봉 DB 조회 실패: {ex.Message}"); }
            finally { _checkingMinuteCache = false; }
        }

        private void RequestMinutesIfMissing(string symbol, OFutureMinuteBar? latest)
        {
            if (!_isActive || !_sessionService.IsConnected || _minuteLookups.ContainsKey(symbol)
                || CheckedRecently(_minuteLookupCompleted, symbol)) return;
            if (latest is not null && !IsValidMinuteBar(ToMinuteData(latest))) latest = null;
            var request = OFutureChartCachePolicy.MinuteRequest(latest, _oFutureRealDataService.GetLatestTrade(symbol),
                DateTime.UtcNow, DateTime.Today.AddYears(-1));
            if (request is not { } missing) return;

            var generation = ++_minuteLookupGeneration;
            var cancellation = new CancellationTokenSource();
            _minuteLookups.Add(symbol, (generation, cancellation));
            if (IsSelected(symbol)) ShowCachedMinuteStatus();
            if (!_oFutureDataService.RequestMinuteChartData(symbol, intervalMinutes: 1, count: missing.Count,
                cancellationToken: cancellation.Token, earliestDate: missing.EarliestMinute, requestGeneration: generation,
                maxPages: 1, priority: XingRequestPriority.Background,
                onStatusChanged: status => OnUiThread(() =>
                {
                    if (IsSelected(symbol) && _minuteLookups.TryGetValue(symbol, out var active) && active.Generation == generation)
                        ShowCachedMinuteStatus($"최신 1분봉 · {status}");
                })))
            {
                CompleteMinuteLookup(symbol, generation);
                if (IsSelected(symbol)) ShowCachedMinuteStatus("1분봉 요청을 대기열에 넣지 못했습니다");
            }
        }

        private static bool CheckedRecently(Dictionary<string, DateTime> completed, string symbol)
            => completed.TryGetValue(symbol, out var checkedAt) && DateTime.UtcNow - checkedAt < OFutureChartCachePolicy.RetryInterval;

        private void CancelMinuteLookup(string symbol)
        {
            if (!_minuteLookups.Remove(symbol, out var lookup)) return;
            lookup.Cancellation.Cancel();
            lookup.Cancellation.Dispose();
        }

        private bool CompleteMinuteLookup(string symbol, long generation)
        {
            if (!_minuteLookups.TryGetValue(symbol, out var lookup) || lookup.Generation != generation) return false;
            _minuteLookups.Remove(symbol);
            lookup.Cancellation.Dispose();
            _minuteLookupCompleted[symbol] = DateTime.UtcNow;
            return true;
        }

        private bool IsSelected(string symbol) => _isActive
            && string.Equals(SelectedOFutureCard?.Symbol, symbol, StringComparison.OrdinalIgnoreCase);

        private void OnLiveBatchStored(OFutureMinuteChartData[] bars, DateTime storedAtUtc)
        {
            ApplyLiveMinuteBarsToSelectedChart(bars.Where(IsValidMinuteBar).ToArray());
            OnUiThread(() =>
            {
                _lastStoredTradeAtUtc = storedAtUtc;
                OnPropertyChanged(nameof(LastTradeStoredText));
                OnPropertyChanged(nameof(DashboardStatusText));
            });
        }

        private void ApplyLiveMinuteBarsToSelectedChart(IReadOnlyCollection<OFutureMinuteChartData> bars)
        {
            if (bars.Count == 0) return;
            OnUiThread(() =>
            {
                if (!_isActive) return;
                var symbol = SelectedOFutureCard?.Symbol;
                if (string.IsNullOrWhiteSpace(symbol)) return;
                var selectedBars = bars.Where(bar => string.Equals(bar.Symbol, symbol, StringComparison.OrdinalIgnoreCase)).ToArray();
                var oneMinute = selectedBars.Where(bar => bar.IntervalMinutes == 1).ToArray();
                var tenMinute = selectedBars.Where(bar => bar.IntervalMinutes == 10).ToArray();
                if (oneMinute.Length > 0)
                {
                    _oneMinuteBars = MergeBars(_oneMinuteBars, oneMinute);
                    _oneMinuteRevision++;
                    _oneMinutePlotDirty = true;
                }
                if (tenMinute.Length > 0)
                {
                    _tenMinuteBars = MergeBars(_tenMinuteBars, tenMinute);
                    _tenMinuteRevision++;
                    _tenMinutePlotDirty = true;
                }
            });
        }

        private void RefreshLivePlots()
        {
            if (_paperResetVersion != _strategyService.RiskStore.Journal.ResetVersion)
            {
                _paperResetVersion = _strategyService.RiskStore.Journal.ResetVersion;
                foreach (var (symbol, evaluator) in _completedBarStrategies.ToArray())
                    if (!evaluator.Current) _completedBarStrategies.Remove(symbol);
                RefreshStrategySignalStatus();
                _chartMarkersDirty = true;
            }
            if (_chartMarkersDirty) UpdatePlot();
            if (_chartMarkersDirty || _oneMinutePlotDirty || _tenMinutePlotDirty)
                RefreshMinutePlots(updateOne: _chartMarkersDirty || _oneMinutePlotDirty,
                    updateTen: _chartMarkersDirty || _tenMinutePlotDirty);
            _chartMarkersDirty = _oneMinutePlotDirty = _tenMinutePlotDirty = false;
        }

        private void OnStrategySignalUpdated(object? sender, OFutureStrategySignalEventArgs e)
        {
            _pendingManualStatus.AddOrUpdate(e.Symbol, e, (_, current) =>
                current.ReceivedAtUtc > e.ReceivedAtUtc ? current : e);
            if (e.ChartEvent is null && e.ChartTrace is null) return;
            _pendingManualMarkers.Enqueue(e);
            while (_pendingManualMarkers.Count > 2000) _pendingManualMarkers.TryDequeue(out _);
        }

        private void FlushManualStrategySignals()
        {
            bool IsCurrent(OFutureStrategySignalEventArgs e) =>
                _isReceivingOFutureData && e.ReceivedAtUtc >= _receivingStartedUtc
                && _dashboardSubscriptions.ContainsKey(e.Symbol);

            if (SelectedOFutureCard?.Symbol is { } selected
                && _pendingManualStatus.TryRemove(selected, out var status) && IsCurrent(status))
                StrategySignalText = status.Action == "ERROR"
                    ? $"전략 실행 오류 · {status.Detail} · 주문 미전송"
                    : status.ChartEvent is { Kind: OFutureChartEventKind.Entry or OFutureChartEventKind.Exit } fill
                    ? $"{fill.Action} · {fill.Quantity}계약 가상 체결 · {fill.Price:N4} · 주문 미전송"
                    : $"{status.Action} · {status.Count} · {status.ReceivedAtUtc.ToLocalTime():HH:mm:ss} · OVC 페이퍼(주문 미전송)";

            while (_pendingManualMarkers.TryDequeue(out var signal))
            {
                if (!IsCurrent(signal)) continue;
                var strategy = _strategyService.FindAssignment(signal.Symbol)?.MainStrategyPath;
                if (signal.ChartTrace is { } trace && trace.Strategy == strategy)
                    AddChartTrace(trace, signal.ReceivedAtUtc);
                if (signal.ChartEvent is { Source: "페이퍼" } paper && paper.Strategy == strategy)
                    _chartMarkersDirty = true;
                else if (signal.ChartEvent is { } marker && marker.Strategy == strategy)
                    AddChartEvent(marker with { RunId = _receivingSessionId, PublishedAtUtc = signal.ReceivedAtUtc },
                        signal.ReceivedAtUtc);
            }
        }

        private void AddChartTrace(StrategyTraceFrame trace, DateTime receivedAt)
        {
            if (!_isReceivingOFutureData || receivedAt < _receivingStartedUtc) return;
            _chartTraces.Add(trace);
            if (IsSelected(trace.Symbol)) _chartMarkersDirty = true;
        }

        private void AddChartEvent(OFutureChartEvent marker, DateTime receivedAt)
        {
            if (_isReceivingOFutureData && receivedAt >= _receivingStartedUtc && _chartEvents.Add(marker, receivedAt)
                && IsSelected(marker.Symbol))
                _chartMarkersDirty = true;
        }

        private void OnStrategyConfigurationUpdated(object? sender, EventArgs e)
            => OnUiThread(() =>
            {
                foreach (var (symbol, evaluator) in _completedBarStrategies.ToArray())
                    if (_strategyService.FindAssignment(symbol) is not { } assignment || !evaluator.Matches(assignment))
                        _completedBarStrategies.Remove(symbol);
                _chartMarkersDirty = true;
                RefreshStrategySignalStatus();
            });

        private async Task EvaluateCompletedBarsAsync()
        {
            if (_evaluatingCompletedBars || !_isActive || !_isReceivingOFutureData
                || _reconciliationCancellation is not { } receiving)
                return;

            _evaluatingCompletedBars = true;
            var cancellationToken = receiving.Token;
            var session = _receivingStartedUtc;
            try
            {
                foreach (var symbol in _dashboardSubscriptions.Keys.ToArray())
                {
                    if (cancellationToken.IsCancellationRequested) break;
                    await EvaluateCompletedBarsForSymbolAsync(symbol, session, cancellationToken);
                }
            }
            finally { _evaluatingCompletedBars = false; }
        }

        private async Task EvaluateCompletedBarsForSymbolAsync(string symbol, DateTime session,
            CancellationToken cancellationToken)
        {
            if (!_dashboardSubscriptions.ContainsKey(symbol)
                || _strategyService.FindAssignment(symbol) is not { } assignment
                || OFutureStrategyService.CompletedBarInterval(assignment) is not { } interval
                || _oFutureRealDataService.GetLatestTrade(symbol) is not { } quote
                || quote.ReceivedAtUtc < session
                || quote.ReceivedAtUtc < DateTime.UtcNow.AddMinutes(-1))
                return;

            if (!_completedBarStrategies.TryGetValue(symbol, out var evaluator) || !evaluator.Matches(assignment))
                _completedBarStrategies[symbol] = evaluator = new(_strategyService, assignment, interval);

            try
            {
                if (interval == 0 && OFutureChartCachePolicy.ParseDate(quote.OverseasDate) is { } tradingDate
                    && evaluator.Bucket != default && tradingDate > evaluator.Bucket)
                {
                    _dailyLookupCompleted.Remove(symbol);
                    _dailyBarRequestDates.Remove(symbol);
                }

                if (interval == 0 && OFutureChartCachePolicy.ParseDate(quote.OverseasDate) is { } date)
                {
                    RequestDailyIfMissing(symbol, date.AddDays(-7), date, _selectionVersion,
                        date.AddDays(-1), cancellationToken);
                }

                var previousGuide = evaluator.PriceGuide;
                var traces = new List<StrategyTraceFrame>();
                var markers = await evaluator.EvaluateAsync(quote, cancellationToken, traces);
                if (cancellationToken.IsCancellationRequested || session != _receivingStartedUtc
                    || !_dashboardSubscriptions.ContainsKey(symbol)
                    || !_completedBarStrategies.TryGetValue(symbol, out var current)
                    || !ReferenceEquals(evaluator, current))
                    return;
                if (!evaluator.Current) return;
                if (markers.Count > 0 && IsSelected(symbol)) _chartMarkersDirty = true;
                foreach (var trace in traces) AddChartTrace(trace, quote.ReceivedAtUtc);
                if (IsSelected(symbol) && previousGuide != evaluator.PriceGuide) _chartMarkersDirty = true;
                if (IsSelected(symbol) && markers.LastOrDefault() is { } latest)
                    StrategySignalText = $"{latest.Action} · {latest.Quantity} · 완성 봉 페이퍼 · 주문 미전송";
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (!cancellationToken.IsCancellationRequested && session == _receivingStartedUtc && IsSelected(symbol))
                    StrategySignalText = $"완성 봉 전략 실행 오류 · {ex.Message}";
                _loggingService.Log($"해외선물 완성 봉 전략 실행 오류 ({symbol}): {ex.Message}");
            }
        }

        private void RefreshStrategySignalStatus()
        {
            if (SelectedOFutureCard is null)
            {
                StrategySignalText = "해외선물 계약을 선택하세요";
                return;
            }
            var symbol = SelectedOFutureCard.Symbol;
            StrategySignalText = _strategyService.GetLiveStrategyStatus(symbol);
        }

        private void OnOFutureOrderBookUpdated(object? sender, OFutureOrderBook e)
        {
            // Dashboard now subscribes to OVC only.
        }

        private void LoadSelectedOFutureChartData()
        {
            var card = SelectedOFutureCard;
            if (card is null)
            {
                _selectedOFutureChartData = Array.Empty<OFutureChartData>();
                _oneMinuteBars = Array.Empty<OFutureMinuteChartData>();
                _tenMinuteBars = Array.Empty<OFutureMinuteChartData>();
                RefreshMinutePlots(preserveView: false);
                ChartStatus = "관심계약을 선택하세요";
                MinuteStatus = "관심계약을 선택하세요";
                RequestStatus = "대기";
                return;
            }

            var endDate = DateTime.Today;
            var startDate = endDate.AddYears(-1);
            var symbol = card.Symbol;
            var version = _selectionVersion;
            var cancellationToken = _selectionCancellation?.Token ?? CancellationToken.None;
            _selectedOFutureChartData = Array.Empty<OFutureChartData>();
            _oneMinuteBars = Array.Empty<OFutureMinuteChartData>();
            _tenMinuteBars = Array.Empty<OFutureMinuteChartData>();
            RefreshMinutePlots(preserveView: false);
            ChartStatus = "저장 일봉 조회 중";
            MinuteStatus = "분봉 DB 조회 중";
            RequestStatus = "저장 차트 조회 중";
            _ = LoadSavedChartsAsync(symbol, startDate, endDate, version, cancellationToken);
        }

        private async Task LoadSavedChartsAsync(string symbol, DateTime startDate, DateTime endDate, long version,
            CancellationToken cancellationToken)
        {
            var dailyRevisionAtStart = _dailyChartRevision;
            var oneMinuteRevisionAtStart = _oneMinuteRevision;
            var tenMinuteRevisionAtStart = _tenMinuteRevision;
            try
            {
                var item = SelectedOFutureContract is { } contract ? XingSupervisorBroker.FutureInstrument(contract) : null;
                var dailyTask = _chartStore.ReadDailyBarsAsync(symbol, startDate, endDate, cancellationToken);
                var oneTask = _chartStore.ReadMinuteBarsAsync(symbol, 1, startDate, endDate, cancellationToken);
                var tenTask = _chartStore.ReadMinuteBarsAsync(symbol, 10, startDate, endDate, cancellationToken);
                await Task.WhenAll(dailyTask, oneTask, tenTask).ConfigureAwait(false);
                var daily = dailyTask.Result;
                var one = oneTask.Result;
                var ten = tenTask.Result;
                if (MarketData != null && item?.Symbol == symbol && item != null)
                {
                    var extra = await Task.Run(() => MarketData.FutureChartAsync(item,startDate,endDate,cancellationToken),
                        cancellationToken).ConfigureAwait(false);
                    // Old chart rows only identify the symbol. Never merge them with a verified expiry.
                    if (MarketData.UseFutureChart(item,daily,one,ten,extra))
                    {
                        daily=extra.Daily;
                        one=extra.Minutes.Where(b=>b.IntervalMinutes==1).ToArray();
                        ten=extra.Minutes.Where(b=>b.IntervalMinutes==10).ToArray();
                    }
                }
                var savedDaily = daily.Select(bar => new OFutureChartData
                {
                    Symbol = bar.Symbol, Date = bar.TradeDate, Open = bar.Open, High = bar.High,
                    Low = bar.Low, Close = bar.Close, Volume = bar.Volume
                }).Where(IsValidDailyBar).ToArray();
                var savedOneMinute = one.Select(ToMinuteData).ToArray();
                var savedTenMinute = ten.Select(ToMinuteData).ToArray();
                var aggregatedTenMinute = BuildTenMinuteChartBars(savedOneMinute);
                var savedTenMinuteSource = MergeBars(savedTenMinute, aggregatedTenMinute);
                var latestMinute = one.LastOrDefault(bar => IsValidMinuteBar(ToMinuteData(bar)));
                OnUiThread(() =>
                {
                    if (cancellationToken.IsCancellationRequested || version != _selectionVersion || !IsSelected(symbol)) return;
                    _selectedOFutureChartData = _dailyChartRevision == dailyRevisionAtStart
                        ? savedDaily : MergeDailyBars(savedDaily, _selectedOFutureChartData);
                    _oneMinuteBars = _oneMinuteRevision == oneMinuteRevisionAtStart
                        ? savedOneMinute : MergeBars(savedOneMinute, _oneMinuteBars);
                    _tenMinuteBars = _tenMinuteRevision == tenMinuteRevisionAtStart
                        ? savedTenMinuteSource : MergeBars(savedTenMinuteSource, _tenMinuteBars);
                    UpdatePlot(preserveView: false);
                    RefreshMinutePlots(preserveView: false);
                    ChartStatus = savedDaily.Length > 0 ? $"저장 일봉 {savedDaily.Length}개 표시" : "저장된 일봉이 없습니다";
                    RequestStatus = "저장 차트 조회 완료";
                    ShowCachedMinuteStatus();
                    RequestMinutesIfMissing(symbol, latestMinute);
                    RequestDailyIfMissing(symbol, startDate, endDate, version,
                        OFutureChartCachePolicy.ParseDate(savedDaily.LastOrDefault()?.Date), cancellationToken);
                });

                if (oneTask.Result.Count > 0)
                {
                    try
                    {
                        await _chartStore.RebuildTenMinuteBarsAsync(symbol, startDate, endDate);
                    }
                    catch (Exception ex)
                    {
                        _loggingService.Log($"해외선물 저장 1분봉에서 10분봉 재생성 실패: {symbol}, {ex.Message}");
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
            catch (Exception ex)
            {
                _loggingService.Log($"해외선물 저장 차트 조회 실패: {symbol}, {ex.Message}");
                OnUiThread(() =>
                {
                    if (cancellationToken.IsCancellationRequested || version != _selectionVersion || !IsSelected(symbol)) return;
                    ChartStatus = "DB 차트 조회 실패 · Xing 조회 시도";
                    ShowCachedMinuteStatus("DB 분봉 조회 실패");
                    RequestMinutesIfMissing(symbol, latest: null);
                    RequestDailyIfMissing(symbol, startDate, endDate, version, latest: null, cancellationToken);
                });
            }
        }

        private void RequestDailyIfMissing(string symbol, DateTime startDate, DateTime endDate, long version,
            DateTime? latest, CancellationToken cancellationToken)
        {
            if (!_sessionService.IsConnected || CheckedRecently(_dailyLookupCompleted, symbol)
                || CheckedRecently(_dailyBarRequestDates, symbol)
                || OFutureChartCachePolicy.DailyRequestStart(latest, startDate, endDate) is not { } missingFrom) return;
            var count = Math.Min(2000, (endDate - missingFrom).Days + 1);
            var requestToken = _isReceivingOFutureData && _reconciliationCancellation is { } receiving
                ? receiving.Token : cancellationToken;
            var accepted = _oFutureDataService.RequestChartData(symbol, missingFrom, endDate,
                periodCode: "0", count: count, cancellationToken: requestToken,
                onStatusChanged: status => OnRequestSchedulerStatus(symbol, "o3108", status, version),
                requestGeneration: version, priority: XingRequestPriority.Background);
            if (accepted) _dailyBarRequestDates[symbol] = DateTime.UtcNow;
            if (IsSelected(symbol))
                RequestStatus = accepted ? "누락된 최신 일봉 요청" : "일봉 요청을 대기열에 넣지 못했습니다";
        }

        private static OFutureMinuteChartData ToMinuteData(OFutureMinuteBar bar) => new()
        {
            Symbol = bar.Symbol, IntervalMinutes = bar.IntervalMinutes, Date = bar.TradeDate, Time = bar.TradeTime,
            Open = bar.Open, High = bar.High, Low = bar.Low, Close = bar.Close, Volume = bar.Volume
        };

        private static OFutureMinuteChartData[] BuildTenMinuteChartBars(
            IEnumerable<OFutureMinuteChartData> oneMinuteBars,
            IEnumerable<OFutureMinuteChartData>? changedMinuteBars = null)
        {
            var source = oneMinuteBars;
            if (changedMinuteBars is not null)
            {
                var changedBuckets = changedMinuteBars.Select(GetTenMinuteBucket).Where(bucket => bucket.HasValue)
                    .Select(bucket => bucket!.Value).ToHashSet();
                if (changedBuckets.Count == 0) return Array.Empty<OFutureMinuteChartData>();
                source = source.Where(bar => GetTenMinuteBucket(bar) is { } bucket && changedBuckets.Contains(bucket));
            }

            return OFutureMinuteBarAggregator.AggregateTenMinuteBars(source.Select(bar => new OFutureMinuteBar
            {
                Symbol = bar.Symbol,
                IntervalMinutes = 1,
                TradeDate = bar.Date,
                TradeTime = bar.Time,
                Open = bar.Open,
                High = bar.High,
                Low = bar.Low,
                Close = bar.Close,
                Volume = bar.Volume
            })).Select(ToMinuteData).ToArray();
        }

        private static (string Date, string Time)? GetTenMinuteBucket(OFutureMinuteChartData bar)
        {
            if (!DateTime.TryParseExact(bar.Date + bar.Time, "yyyyMMddHHmmss", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var tradeTime))
                return null;
            var start = new DateTime(tradeTime.Year, tradeTime.Month, tradeTime.Day,
                tradeTime.Hour, tradeTime.Minute - tradeTime.Minute % 10, 0);
            return (start.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
                start.ToString("HHmmss", CultureInfo.InvariantCulture));
        }

        private void OnOFutureMinuteChartDataUpdated(object? sender, OFutureMinuteChartDataEventArgs e)
        {
            if (_isShuttingDown) return;
            var bars = e.Data.Where(IsValidMinuteBar).ToArray();
            if (bars.Length == 0)
            {
                OnUiThread(() =>
                {
                    var handled = e.IsComplete && CompleteMinuteLookup(e.Symbol, e.RequestGeneration);
                    if (handled && IsSelected(e.Symbol))
                        ShowCachedMinuteStatus("Xing에서 새로 저장할 1분봉을 받지 못했습니다");
                });
                return;
            }
            var received = DateTime.UtcNow;
            var stored = bars.Where(IsValidMinuteBar).Select(bar => new OFutureMinuteBar
            {
                Symbol = bar.Symbol, IntervalMinutes = bar.IntervalMinutes, TradeDate = bar.Date, TradeTime = bar.Time,
                Open = bar.Open, High = bar.High, Low = bar.Low, Close = bar.Close, Volume = bar.Volume, ReceivedAtUtc = received
            }).ToArray();
            TrackChartWrite(() => PersistMinuteBarsAsync(stored, e.Symbol));
            OnUiThread(() =>
            {
                var handled = e.IsComplete && CompleteMinuteLookup(e.Symbol, e.RequestGeneration);
                if (!IsSelected(e.Symbol)) return;
                if (e.IntervalMinutes == 1) _oneMinuteRevision++;
                else if (e.IntervalMinutes == 10) _tenMinuteRevision++;
                if (e.IntervalMinutes == 1)
                {
                    _oneMinuteBars = MergeBars(_oneMinuteBars, bars);
                    var changedTenMinute = BuildTenMinuteChartBars(_oneMinuteBars, bars);
                    if (changedTenMinute.Length > 0)
                    {
                        _tenMinuteBars = MergeBars(_tenMinuteBars, changedTenMinute);
                        _tenMinuteRevision++;
                    }
                    RefreshMinutePlots();
                }
                else if (e.IntervalMinutes == 10)
                {
                    _tenMinuteBars = MergeBars(_tenMinuteBars, bars);
                    RefreshMinutePlots(updateOne: false);
                }
                if (handled)
                    ShowCachedMinuteStatus($"Xing {e.IntervalMinutes}분봉 {bars.Length}개 수신");
            });
        }

        private async Task PersistMinuteBarsAsync(IReadOnlyCollection<OFutureMinuteBar> bars, string symbol)
        {
            try
            {
                await _chartStore.UpsertMinuteBarsAsync(bars).ConfigureAwait(false);
                var oneMinuteDates = bars.Where(bar => bar.IntervalMinutes == 1)
                    .Select(bar => DateTime.TryParseExact(bar.TradeDate, "yyyyMMdd", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var date) ? date.Date : (DateTime?)null)
                    .Where(date => date.HasValue).Select(date => date!.Value).ToArray();
                if (oneMinuteDates.Length > 0)
                    await _chartStore.RebuildTenMinuteBarsAsync(symbol, oneMinuteDates.Min(), oneMinuteDates.Max())
                        .ConfigureAwait(false);
                OnUiThread(() =>
                {
                    if (string.Equals(SelectedOFutureCard?.Symbol, symbol, StringComparison.OrdinalIgnoreCase))
                        RequestStatus = $"분봉 {bars.Count}개 저장 완료";
                });
            }
            catch (Exception ex)
            {
                _loggingService.Log($"해외선물 분봉 저장 실패: {ex.Message}");
                OnUiThread(() =>
                {
                    if (string.Equals(SelectedOFutureCard?.Symbol, symbol, StringComparison.OrdinalIgnoreCase))
                        RequestStatus = "분봉 저장 실패 · 기존 DB 데이터 유지";
                });
            }
        }

        private void TrackChartWrite(Func<Task> write)
        {
            TaskCompletionSource completion;
            long id;
            lock (_writeTaskLock)
            {
                if (_isShuttingDown) return;
                id = ++_nextWriteTaskId;
                completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _chartWriteTasks[id] = completion.Task;
            }
            _ = RunWriteAsync();

            async Task RunWriteAsync()
            {
                try { await write().ConfigureAwait(false); }
                finally
                {
                    _chartWriteTasks.TryRemove(id, out _);
                    completion.TrySetResult();
                }
            }
        }

        private async Task DrainChartWritesAsync()
        {
            while (!_chartWriteTasks.IsEmpty)
                await Task.WhenAll(_chartWriteTasks.Values).ConfigureAwait(false);
        }

        private static bool IsValidMinuteBar(OFutureMinuteChartData bar)
            => DateTime.TryParseExact(bar.Date, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
                && DateTime.TryParseExact(bar.Time, "HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
                && bar.Volume >= 0 && double.IsFinite(bar.Open) && double.IsFinite(bar.High) && double.IsFinite(bar.Low) && double.IsFinite(bar.Close)
                && bar.High >= Math.Max(bar.Open, bar.Close) && bar.Low <= Math.Min(bar.Open, bar.Close);

        private static IReadOnlyList<OFutureMinuteChartData> MergeBars(IEnumerable<OFutureMinuteChartData> existing, IEnumerable<OFutureMinuteChartData> incoming)
            => existing.Concat(incoming).GroupBy(bar => (bar.Date, bar.Time))
                .Select(group => group.Last()).OrderBy(bar => bar.Date, StringComparer.Ordinal).ThenBy(bar => bar.Time, StringComparer.Ordinal).ToArray();

        private async Task PersistDailyBarsAsync(IReadOnlyCollection<OFutureDailyBar> bars, string symbol)
        {
            try
            {
                await _chartStore.UpsertDailyBarsAsync(bars).ConfigureAwait(false);
                OnUiThread(() =>
                {
                    if (string.Equals(SelectedOFutureCard?.Symbol, symbol, StringComparison.OrdinalIgnoreCase))
                        RequestStatus = $"일봉 {bars.Count}개 저장 완료";
                });
            }
            catch (Exception ex)
            {
                _loggingService.Log($"해외선물 일봉 저장 실패: {ex.Message}");
                OnUiThread(() =>
                {
                    if (string.Equals(SelectedOFutureCard?.Symbol, symbol, StringComparison.OrdinalIgnoreCase))
                        RequestStatus = "일봉 저장 실패 · 기존 DB 데이터 유지";
                });
            }
        }

        private void RefreshMinutePlots(bool preserveView = true, bool updateOne = true, bool updateTen = true)
        {
            var tradeDate = LatestMinuteTradeDate(_oneMinuteBars, _tenMinuteBars);
            var dateChanged = tradeDate != _minutePlotTradeDate;
            var hadBars = HasMinuteChartBars;
            _minutePlotTradeDate = tradeDate;
            if (updateOne || dateChanged)
            {
                if (!preserveView || dateChanged) OneMinuteChart = null;
                OneMinuteChart = BuildMinuteChart(_oneMinuteBars, 1);
            }
            if (updateTen || dateChanged)
            {
                if (!preserveView || dateChanged) TenMinuteChart = null;
                TenMinuteChart = BuildMinuteChart(_tenMinuteBars, 10);
            }
            if (dateChanged || hadBars != HasMinuteChartBars)
                ShowCachedMinuteStatus();
        }

        private ChartData? BuildMinuteChart(IReadOnlyList<OFutureMinuteChartData> rows, int interval)
        {
            if (SelectedOFutureContract is not { } contract) return null;
            var bars = GetMinuteBarsForPlot(rows, OneMinuteRange, _minutePlotTradeDate, DateTime.Today);
            return OFutureChartDataAdapter.Minute(contract, interval, bars, SelectedChartEvents(), SelectedPriceGuide(),
                traces: SelectedChartTraces());
        }

        private IEnumerable<OFutureChartEvent> SelectedChartEvents()
        {
            if (!_isActive || SelectedOFutureCard?.Symbol is not { } symbol) return [];
            var manual = _chartEvents.ForSymbol(symbol);
            if (_strategyService.FindAssignment(symbol) is { } assignment && !string.IsNullOrWhiteSpace(assignment.MainStrategyPath))
                manual = manual.Concat(_strategyService.RiskStore.Journal.ChartEvents(
                    PaperJournal.Key(symbol, assignment.MainStrategyPath, OFutureStrategyService.CompletedBarInterval(assignment)), _loggingService));
            var ai = _supervisor?.GetChartEvents("OFuture", symbol) ?? [];
            return manual.Concat(ai).OrderBy(e => e.Timestamp);
        }

        private IEnumerable<StrategyTraceFrame> SelectedChartTraces()
        {
            if (!_isActive || SelectedOFutureCard?.Symbol is not { } symbol) return [];
            var manual = _chartTraces.ForSymbol(symbol);
            var ai = _supervisor?.GetChartTraces("OFuture", symbol) ?? [];
            return manual.Concat(ai);
        }

        private OFuturePriceGuide? SelectedPriceGuide() =>
            SelectedOFutureCard?.Symbol is { } symbol
                ? (_completedBarStrategies.TryGetValue(symbol, out var evaluator) && evaluator.PriceGuide is { } manual
                    ? manual
                    : _supervisor?.GetFuturePriceGuide(symbol))
                : null;

        internal static string? LatestMinuteTradeDate(
            IReadOnlyList<OFutureMinuteChartData> oneMinuteBars, IReadOnlyList<OFutureMinuteChartData> tenMinuteBars)
        {
            // The cache and MergeBars supply chronological order and use exchange trade dates.
            var one = oneMinuteBars.LastOrDefault(IsValidMinuteBar)?.Date;
            var ten = tenMinuteBars.LastOrDefault(IsValidMinuteBar)?.Date;
            return string.CompareOrdinal(one, ten) >= 0 ? one : ten;
        }

        internal static OFutureMinuteChartData[] GetMinuteBarsForPlot(
            IReadOnlyList<OFutureMinuteChartData> data, string range, string? latestTradeDate, DateTime today)
        {
            var firstDate = range switch
            {
                "Week" => today.AddDays(-6).ToString("yyyyMMdd", CultureInfo.InvariantCulture),
                "Month" => today.AddMonths(-1).ToString("yyyyMMdd", CultureInfo.InvariantCulture),
                _ => null
            };
            var lastDate = today.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            return data.Where(IsValidMinuteBar)
                .Where(bar => range == "Latest" ? bar.Date == latestTradeDate : firstDate is null
                    || (string.CompareOrdinal(bar.Date, firstDate) >= 0 && string.CompareOrdinal(bar.Date, lastDate) <= 0))
                .OrderBy(bar => bar.Date, StringComparer.Ordinal)
                .ThenBy(bar => bar.Time, StringComparer.Ordinal)
                .ToArray();
        }

        private void SelectOneMinuteRange(object? parameter)
        {
            if (parameter is not string range || range is not ("Latest" or "Week" or "Month" or "All")
                || string.Equals(OneMinuteRange, range, StringComparison.Ordinal)) return;
            OneMinuteRange = range;
            RefreshMinutePlots(preserveView: false);
            ShowCachedMinuteStatus();
        }

        private void ShowCachedMinuteStatus(string? detail = null)
        {
            var display = HasMinuteChartBars
                ? OFutureChartCachePolicy.ParseDate(_minutePlotTradeDate) is { } date
                    ? $"최근 거래일 {date:yyyy-MM-dd} 분봉 표시" : "선택 기간의 분봉 표시"
                : _sessionService.IsConnected ? "선택 기간에 분봉이 없습니다"
                    : "선택 기간에 분봉이 없고 Xing에 연결되어 있지 않습니다";
            if (SelectedOFutureCard is { } card && _minuteLookups.ContainsKey(card.Symbol))
                detail ??= "누락된 최신 1분봉을 Xing에서 조회 중";
            MinuteStatus = detail is null ? display : $"{display} · {detail}";
        }

        private void NotifyTradeProperties()
        {
            OnPropertyChanged(nameof(SelectedContractName));
            OnPropertyChanged(nameof(SelectedContractSymbol));
            OnPropertyChanged(nameof(TradePrice));
            OnPropertyChanged(nameof(TradeChange));
            OnPropertyChanged(nameof(TradeOhl));
            OnPropertyChanged(nameof(TradeVolume));
            OnPropertyChanged(nameof(TradeSideVolume));
            OnPropertyChanged(nameof(TradeTimes));
            OnPropertyChanged(nameof(ConnectionStatus));
            OnPropertyChanged(nameof(IsReceivingOFutureData));
            OnPropertyChanged(nameof(ReceivingStatus));
            OnPropertyChanged(nameof(LastTradeReceivedText));
            OnPropertyChanged(nameof(LastTradeStoredText));
            OnPropertyChanged(nameof(IsTradeStale));
            OnPropertyChanged(nameof(DashboardStatusText));
        }

        private void OnRequestFailed(object? sender, OFutureRequestErrorEventArgs e)
        {
            OnUiThread(() =>
            {
                if (string.Equals(e.TrCode, "o3103", StringComparison.OrdinalIgnoreCase))
                {
                    if (CompleteMinuteLookup(e.Symbol, e.RequestGeneration) && IsSelected(e.Symbol))
                        ShowCachedMinuteStatus($"최신 분봉 조회 · {e.Message}");
                    return;
                }
                if (string.Equals(e.TrCode, "o3108", StringComparison.OrdinalIgnoreCase))
                {
                    if (e.RequestGeneration != _selectionVersion || !IsSelected(e.Symbol)) return;
                    _dailyLookupCompleted[e.Symbol] = DateTime.UtcNow;
                }
                RequestStatus = $"{e.TrCode} 요청 실패: {e.Message}";
                if (string.IsNullOrWhiteSpace(e.Symbol)
                    || string.Equals(SelectedOFutureCard?.Symbol, e.Symbol, StringComparison.OrdinalIgnoreCase))
                    ChartStatus = "API 요청 오류 · 저장된 데이터는 유지됩니다";
            });
        }

        private void OnRequestSchedulerStatus(string symbol, string trCode, string status, long version)
        {
            void UpdateStatus()
            {
                if (version == _selectionVersion && IsSelected(symbol))
                    RequestStatus = $"{trCode} {status}";
            }

            // Keep scheduler status transitions ordered relative to the actual Query send.
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null || dispatcher.CheckAccess()) UpdateStatus();
            else
            {
                try { dispatcher.Invoke(UpdateStatus); }
                catch (InvalidOperationException) when (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished) { }
            }
        }

        private async Task LoadLatestTradeSnapshotAsync(string symbol, long version)
        {
            try
            {
                var snapshot = await _chartStore.ReadLatestTradeAsync(symbol);
                if (snapshot is null) return;
                OnUiThread(() =>
                {
                    if (version != _selectionVersion || !string.Equals(SelectedOFutureCard?.Symbol, symbol, StringComparison.OrdinalIgnoreCase)) return;
                    if (_latestSelectedTrade is not null && _latestSelectedTrade.ReceivedAtUtc >= snapshot.ReceivedAtUtc) return;
                    _latestSelectedTrade = new OFutureRealData
                    {
                        Symbol = snapshot.Symbol, OverseasDate = snapshot.OverseasDate, KoreaDate = snapshot.KoreaDate,
                        TradeTime = snapshot.TradeTime, KoreaTradeTime = snapshot.KoreaTradeTime, Price = snapshot.Price,
                        Change = snapshot.Change, ChangeSign = snapshot.ChangeSign, ChangeRate = snapshot.ChangeRate,
                        Open = snapshot.Open, High = snapshot.High, Low = snapshot.Low, TradeQuantity = snapshot.TradeQuantity,
                        TotalQuantity = snapshot.TotalQuantity, TradeDirection = snapshot.TradeDirection,
                        SellTradeQuantity = snapshot.SellTradeQuantity, BuyTradeQuantity = snapshot.BuyTradeQuantity,
                        ReceivedAtUtc = snapshot.ReceivedAtUtc
                    };
                    _lastStoredTradeAtUtc = snapshot.StoredAtUtc;
                    NotifyTradeProperties();
                });
            }
            catch (Exception ex) { _loggingService.Log($"해외선물 OVC 스냅샷 조회 실패: {symbol}, {ex.Message}"); }
        }

        private void OnOFutureChartDataUpdated(object? sender, OFutureChartDataEventArgs e)
        {
            if (_isShuttingDown || e.QueryType != "0") return;
            var startDate = DateTime.Today.AddYears(-1);
            var endDate = DateTime.Today;
            var incoming = FilterChartData(e.Data, e.Symbol, startDate, endDate)
                .Where(IsValidDailyBar).ToArray();
            if (incoming.Length == 0)
            {
                OnUiThread(() =>
                {
                    if (e.RequestGeneration != 0) _dailyLookupCompleted[e.Symbol] = DateTime.UtcNow;
                    if (e.RequestGeneration == _selectionVersion && IsSelected(e.Symbol))
                    {
                        ChartStatus = "o3108 응답에 유효한 일봉이 없습니다.";
                        RequestStatus = "일봉 데이터 없음";
                    }
                });
                return;
            }

            var receivedAt = DateTime.UtcNow;
            var dailyBars = incoming.Select(item => new OFutureDailyBar
            {
                Symbol = item.Symbol, TradeDate = item.Date, SourceTrCode = "o3108", QueryType = "0",
                Open = item.Open, High = item.High, Low = item.Low, Close = item.Close, SourcePrice = item.Close,
                Volume = item.Volume, ReceivedAtUtc = receivedAt
            }).ToArray();
            TrackChartWrite(() => PersistDailyBarsAsync(dailyBars, e.Symbol));
            OnUiThread(() =>
            {
                if (e.RequestGeneration != 0) _dailyLookupCompleted[e.Symbol] = DateTime.UtcNow;
                if (e.RequestGeneration == 0 || !IsSelected(e.Symbol)) return;
                _dailyChartRevision++;
                _selectedOFutureChartData = MergeDailyBars(_selectedOFutureChartData, incoming);
                UpdatePlot();
                ChartStatus = $"o3108 일봉 최신화 완료 · {incoming.Length}개 봉";
                RequestStatus = "일봉 API 응답 수신";
            });
        }

        private static IReadOnlyList<OFutureChartData> FilterChartData(
            IEnumerable<OFutureChartData> data, string symbol, DateTime startDate, DateTime endDate)
            => data.Where(item => string.Equals(item.Symbol, symbol, StringComparison.OrdinalIgnoreCase)
                    && DateTime.TryParseExact(item.Date, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                    && date.Date >= startDate.Date && date.Date <= endDate.Date)
                .OrderBy(item => item.Date, StringComparer.Ordinal)
                .ToArray();

        private static bool IsValidDailyBar(OFutureChartData item)
            => DateTime.TryParseExact(item.Date, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
                && item.Volume >= 0 && double.IsFinite(item.Open) && double.IsFinite(item.High)
                && double.IsFinite(item.Low) && double.IsFinite(item.Close)
                && item.High >= Math.Max(item.Open, item.Close) && item.Low <= Math.Min(item.Open, item.Close);

        private static IReadOnlyList<OFutureChartData> MergeDailyBars(
            IEnumerable<OFutureChartData> existing, IEnumerable<OFutureChartData> incoming)
            => existing.Concat(incoming).GroupBy(item => item.Date, StringComparer.Ordinal)
                .Select(group => group.Last()).OrderBy(item => item.Date, StringComparer.Ordinal).ToArray();

        private void UpdatePlot(bool preserveView = true)
        {
            if (!preserveView) DailyChart = null;
            DailyChart = SelectedOFutureContract is { } contract
                ? OFutureChartDataAdapter.Daily(contract,
                    _selectedOFutureChartData.Where(row => IsValidDailyBar(row) &&
                        string.Equals(row.Symbol, contract.Symbol, StringComparison.OrdinalIgnoreCase)),
                    SelectedChartEvents(), SelectedPriceGuide(), traces: SelectedChartTraces())
                : null;
        }

        private static void OnUiThread(Action action)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null || dispatcher.CheckAccess()) action();
            else _ = dispatcher.BeginInvoke(action);
        }
    }
}
