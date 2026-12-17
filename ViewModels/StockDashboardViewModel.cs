using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Globalization;
using System.Windows.Input;
using System.Windows.Threading;
using DumbTrader.Charts;
using DumbTrader.Core;
using DumbTrader.Models;
using DumbTrader.Services;
using Microsoft.EntityFrameworkCore;

namespace DumbTrader.ViewModels
{
    public class StockDashboardViewModel : ViewModelBase
    {
        internal MarketDataService? MarketData { get; init; }
        private readonly StrategyService _strategyService;
        private readonly IDbContextFactory<DumbTraderDbContext> _dbFactory;
        private long _dailyLoadVersion;
        private readonly Dictionary<string, CancellationTokenSource> _dailyRequests = new();
        private readonly Dictionary<string, DateTime> _shortHistory = new();
        private long? _dailyEpoch;
        private string _dailyStatus = string.Empty;
        public string DailyStatus
        {
            get => _dailyStatus;
            private set => SetProperty(ref _dailyStatus, value);
        }
        private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
        private readonly StockRealDataService _stockRealDataService;
        private readonly LoggingService _loggingService;
        private readonly StockStrategyWorkQueue _strategyWork;
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Generation, string Strategy,
            IReadOnlyList<StockStrategyPriceLevel> Levels)> _pendingStrategyLevels = new();
        private long _strategyGeneration;
        private bool _shuttingDown;
        private int _paperResetVersion;
        private readonly StrategyTraceHistory _traces = new();
        private readonly Dictionary<string, (string Strategy, IReadOnlyList<StockStrategyPriceLevel> Levels)> _levels = new();
        private readonly Dictionary<string, SortedDictionary<DateTime, StockMinuteBar>> _minutes = new();
        private readonly Dictionary<(string Symbol, string Date, string Time), StockMinuteBar> _pendingMinuteBars = new();
        private readonly Dictionary<string, DateTime> _minuteRequests = new();
        private IReadOnlyList<StockMinuteBar> _savedMinutes = [];
        private readonly StockMinuteBarStore _minuteStore;
        private readonly StockDataService _stockDataService;
        private readonly MarketSupervisor? _supervisor;
        private DateTime _minuteSaveDue;
        private DateTime _minutePruneDue;
        private bool _minuteSaveRunning;
        private long _minuteLoadVersion;
        private readonly Dictionary<string, RealS3_K3_Data> _latestQuotes = new();
        private readonly Dictionary<string, StockCurrentAskBidPriceData> _latestAskBids = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, StockRealOrderBookData> _latestOrderBooks = new(StringComparer.OrdinalIgnoreCase);
        private DateTime _sessionDate;
        private bool _chartDirty;
        private string _chartPeriod = "일봉";
        public IReadOnlyList<string> ChartPeriods { get; } = new[] { "1분봉", "일봉", "주봉", "월봉" };
        public string ChartPeriod
        {
            get => _chartPeriod;
            set
            {
                if (SetProperty(ref _chartPeriod, value))
                    UpdateChart();
            }
        }
        private readonly Dictionary<string, MarketType> _dashboardFeeds = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DateTime> _initialSnapshots = new(StringComparer.OrdinalIgnoreCase);
        private long? _feedEpoch;
        private DateTime _retryAt = DateTime.MaxValue;
        private int _syncQueued;
        private bool _isReceivingRealData;
        public bool IsReceivingRealData
        {
            get => _isReceivingRealData;
            private set => SetProperty(ref _isReceivingRealData, value);
        }
        private string _strategySignalText = string.Empty;
        public string StrategySignalText { get => _strategySignalText; private set => SetProperty(ref _strategySignalText, value); }

        // 관심 종목 리스트
        public ObservableCollection<StrategyStockInfo> Watchlist { get; }

        // 카드 뷰모델 컬렉션 (DashboardView에서 바인딩)
        public ObservableCollection<StockCardViewModel> StockCards { get; } = new ObservableCollection<StockCardViewModel>();

        private StockCardViewModel? _selectedStockCard;
        public StockCardViewModel? SelectedStockCard
        {
            get => _selectedStockCard;
            set
            {
                if (SetProperty(ref _selectedStockCard, value))
                {
                    _latestSelectedRealData = value is not null ? _latestQuotes.GetValueOrDefault(value.shcode) : null;
                    StrategySignalText = string.Empty;
                    _selectedChartData = [];
                    _ = LoadSelectedChartDataAsync();
                    _savedMinutes = [];
                    _ = LoadSelectedMinutesAsync(value?.shcode);
                    UpdateChart();
                }
            }
        }

        private ChartData? _displayChart;
        public ChartData? DisplayChart
        {
            get => _displayChart;
            private set => SetProperty(ref _displayChart, value);
        }

        private List<StockChartData> _selectedChartData = new();
        private RealS3_K3_Data? _latestSelectedRealData;

        // 종목 선택 명령 (예: 상세보기로 이동)
        public ICommand SelectStockCommand { get; }
        // 실시간 데이터 수신 제어 명령
        public ICommand StartReceivingCommand { get; }
        // 실시간 데이터 수신 중지 명령
        public ICommand StopReceivingCommand { get; }
        public ICommand ToggleReceivingCommand { get; }

        public StockDashboardViewModel(StrategyService strategyService,
            IDbContextFactory<DumbTraderDbContext> dbFactory,
            StockRealDataService stockRealDataService,
            LoggingService loggingService, StockDataService stockDataService,
            StockMinuteBarStore minuteStore)
            : this(strategyService, dbFactory, stockRealDataService, loggingService, stockDataService, minuteStore, null)
        {
        }

        internal StockDashboardViewModel(StrategyService strategyService,
            IDbContextFactory<DumbTraderDbContext> dbFactory,
            StockRealDataService stockRealDataService,
            LoggingService loggingService, StockDataService stockDataService,
            StockMinuteBarStore minuteStore,
            MarketSupervisor? supervisor)
        {
            _strategyService = strategyService;
            _dbFactory = dbFactory;
            _stockRealDataService = stockRealDataService;
            _loggingService = loggingService;
            _strategyWork = new(loggingService.Log);
            _minuteStore = minuteStore;
            _stockDataService = stockDataService;
            _supervisor = supervisor;
            if (_supervisor is not null)
                _supervisor.StateChanged += OnSupervisorStateChanged;
            stockDataService.StockMinuteBarsUpdated += (_, bars) =>
                _ = _dispatcher.InvokeAsync(() => ApplyServerMinuteBars(bars));
            var chartTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            chartTimer.Tick += (_, _) =>
            {
                if (_shuttingDown) return;
                MaintainSubscriptions();
                if (SelectedStockCard != null && _dailyEpoch != _stockDataService.SessionEpoch)
                    _ = LoadSelectedChartDataAsync();
                MaintainMinutes();
                foreach (var symbol in _pendingStrategyLevels.Keys)
                    if (_pendingStrategyLevels.TryRemove(symbol, out var result)
                        && IsCurrentStrategy(symbol, result.Generation, result.Strategy))
                    {
                        _levels[symbol] = (result.Strategy, result.Levels);
                        if (SelectedStockCard?.shcode == symbol) _chartDirty = true;
                    }
                if (_paperResetVersion != _strategyService.RiskStore.Journal.ResetVersion)
                {
                    _paperResetVersion = _strategyService.RiskStore.Journal.ResetVersion;
                    _chartDirty = true;
                }
                if (!_chartDirty) return;
                _chartDirty = false;
                UpdateChart();
            };
            chartTimer.Start();

            Watchlist = _strategyService.StrategyStocks;

            _stockRealDataService.RealDataUpdated += OnRealDataUpdated;
            _stockRealDataService.OrderBookUpdated += OnOrderBookUpdated;
            stockDataService.CurrentAskBidPriceDataUpdated += OnAskBidDataUpdated;
            stockDataService.StockChartDataInfoUpdated += (_, chart) => _ = _dispatcher.InvokeAsync(() =>
            {
                if (_shuttingDown) return;
                FinishDailyRequest(chart.shcode);
                if (SelectedStockCard?.shcode != chart.shcode) return;
                _ = LoadSelectedChartDataAsync(refresh: false);
            });

            // Watchlist 변경 감지
            Watchlist.CollectionChanged += OnWatchlistChanged;
            StartReceivingCommand = new RelayCommand(StartRealData);
            StopReceivingCommand = new RelayCommand(StopRealData);
            ToggleReceivingCommand = new RelayCommand(ToggleRealData);
            SelectStockCommand = new RelayCommand(SelectStock);

            StartRealData(null);
        }

        private void OnWatchlistChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            // Coalesce reset/add bursts and leave the collection notification before calling Xing.
            if (_shuttingDown || Interlocked.Exchange(ref _syncQueued, 1) != 0) return;
            _ = _dispatcher.InvokeAsync(() =>
            {
                Interlocked.Exchange(ref _syncQueued, 0);
                if (_shuttingDown) return;
                SyncSubscriptions();
            }, DispatcherPriority.DataBind);
        }

        private void OnSupervisorStateChanged()
        {
            if (_shuttingDown) return;
            _ = _dispatcher.InvokeAsync(() =>
            {
                if (_shuttingDown) return;
                SyncStockCards();
                _chartDirty = true;
            });
        }

        public void SelectBySymbol(string symbol)
        {
            if (string.IsNullOrWhiteSpace(symbol)) return;
            SyncStockCards();
            var match = StockCards.FirstOrDefault(c => string.Equals(c.shcode, symbol, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
                SelectedStockCard = match;
        }

        // Watchlist의 변경에 따라 실시간 데이터 구독을 관리하는 메서드
        private void ToggleRealData(object? parameter)
        {
            if (IsReceivingRealData) StopRealData(parameter);
            else StartRealData(parameter);
        }

        private void StartRealData(object? parameter)
        {
            if (_shuttingDown || IsReceivingRealData) return;
            IsReceivingRealData = true;
            SyncSubscriptions();
            _loggingService.Log("주식 실시간 데이터 수신 시작");
        }

        internal void MaintainSubscriptions()
        {
            if (_shuttingDown || !IsReceivingRealData) return;
            var now = DateTime.UtcNow;
            if (_stockDataService.SessionEpoch != _feedEpoch || now >= _retryAt)
                SyncSubscriptions();
            foreach (var (symbol, due) in _initialSnapshots.ToArray())
            {
                if (now < due) continue;
                _initialSnapshots.Remove(symbol);
                if (!_dashboardFeeds.ContainsKey(symbol) || _latestOrderBooks.ContainsKey(symbol)) continue;
                try { _stockDataService.RequestCurrentAskBidPrice(symbol); }
                catch (Exception ex) { _loggingService.Log($"[주식] {symbol} 초기 호가 조회 실패 · {ex.Message}"); }
            }
        }

        private void SyncSubscriptions()
        {
            var epoch = IsReceivingRealData ? _stockDataService.SessionEpoch : null;
            var changed = epoch != _feedEpoch;
            if (changed)
            {
                Interlocked.Increment(ref _strategyGeneration);
                _strategyWork.ClearPending();
                _pendingStrategyLevels.Clear();
            }
            _feedEpoch = epoch;
            _retryAt = DateTime.MaxValue;
            var wanted = new Dictionary<string, MarketType>(StringComparer.OrdinalIgnoreCase);
            if (epoch.HasValue)
                foreach (var item in Watchlist)
                    if (item.Stock is { } stock && !string.IsNullOrWhiteSpace(stock.shcode))
                        wanted[stock.shcode] = stock.gubun == "2" ? MarketType.KOSDAQ : MarketType.KOSPI;

            foreach (var (symbol, board) in _dashboardFeeds.ToArray())
            {
                if (!changed && wanted.TryGetValue(symbol, out var desired) && desired == board) continue;
                _dashboardFeeds.Remove(symbol);
                _initialSnapshots.Remove(symbol);
                _latestOrderBooks.Remove(symbol);
                _latestAskBids.Remove(symbol);
                _latestQuotes.Remove(symbol);
                try { _stockRealDataService.UnsubscribeStockRealData(symbol, board); }
                catch (Exception ex) { _loggingService.Log($"[주식] {symbol} 구독 해제 실패 · {ex.Message}"); }
            }

            foreach (var (symbol, board) in wanted)
            {
                if (_dashboardFeeds.ContainsKey(symbol)) continue;
                try
                {
                    _stockRealDataService.SubscribeStockRealData(symbol, board);
                    _dashboardFeeds.Add(symbol, board);
                    _initialSnapshots[symbol] = DateTime.UtcNow.AddSeconds(2);
                }
                catch (Exception ex)
                {
                    _retryAt = DateTime.UtcNow.AddSeconds(5);
                    _loggingService.Log($"[주식] {symbol} 체결·호가 구독 실패 · 5초 후 재시도 · {ex.Message}");
                }
            }
            if (!_shuttingDown) SyncStockCards();
        }

        private void StopRealData(object? parameter)
        {
            IsReceivingRealData = false;
            SyncSubscriptions();
            Interlocked.Increment(ref _strategyGeneration);
            _strategyWork.ClearPending();
            _pendingStrategyLevels.Clear();

            _loggingService.Log("실시간 데이터 수신 중지");
        }

        internal void StopBackgroundStrategyWork()
        {
            _shuttingDown = true;
            CancelDailyRequests();
            Watchlist.CollectionChanged -= OnWatchlistChanged;
            IsReceivingRealData = false;
            SyncSubscriptions();
            Interlocked.Increment(ref _strategyGeneration);
            _strategyWork.ClearPending();
            _pendingStrategyLevels.Clear();
        }



        private void SyncStockCards()
        {
            var previousSelected = SelectedStockCard?.shcode;
            var aiItems = _supervisor?.GetActiveMarketItems("Stock") ?? [];
            var aiBySymbol = aiItems.ToDictionary(x => x.Instrument.Symbol, StringComparer.OrdinalIgnoreCase);

            var desiredSymbols = new List<(string Symbol, string Name, string? ManualStrategy)>();
            foreach (var item in Watchlist)
            {
                if (string.IsNullOrWhiteSpace(item.Stock?.shcode)) continue;
                desiredSymbols.Add((item.Stock.shcode, item.Stock.hname, item.Strategy?.MainStrategyPath));
            }
            foreach (var (inst, _) in aiItems)
            {
                if (desiredSymbols.Any(d => string.Equals(d.Symbol, inst.Symbol, StringComparison.OrdinalIgnoreCase)))
                    continue;
                desiredSymbols.Add((inst.Symbol, inst.Name, null));
            }

            var desiredSet = desiredSymbols.Select(d => d.Symbol).ToHashSet(StringComparer.OrdinalIgnoreCase);
            for (var i = StockCards.Count - 1; i >= 0; i--)
            {
                if (!desiredSet.Contains(StockCards[i].shcode))
                    StockCards.RemoveAt(i);
            }

            foreach (var (symbol, name, manualStrategy) in desiredSymbols)
            {
                var card = StockCards.FirstOrDefault(c => string.Equals(c.shcode, symbol, StringComparison.OrdinalIgnoreCase));
                if (card is null)
                {
                    card = new StockCardViewModel
                    {
                        hname = name,
                        shcode = symbol
                    };
                    if (_latestAskBids.TryGetValue(symbol, out var cachedAskBid))
                        card.UpdateFromAskBid(cachedAskBid);
                    if (_latestQuotes.TryGetValue(symbol, out var cachedQuote))
                        card.UpdateFromRealData(cachedQuote);
                    if (_latestOrderBooks.TryGetValue(symbol, out var cachedBook))
                        card.UpdateFromOrderBook(cachedBook);
                    else if (!_latestAskBids.ContainsKey(symbol) && !Watchlist.Any(w => w.Stock?.shcode == symbol))
                        _stockDataService.RequestCurrentAskBidPrice(symbol);
                    StockCards.Add(card);
                }
                else if (!string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(card.hname))
                {
                    card.hname = name;
                }

                if (aiBySymbol.TryGetValue(symbol, out var aiEntry))
                {
                    card.IsAiManaged = true;
                    card.StrategyLabel = aiEntry.Status.Strategy ?? aiEntry.Status.DirectionLabel;
                    card.StopPriceText = aiEntry.Status.StopLossPrice is > 0 and var stop
                        ? $"{stop:N0}"
                        : aiEntry.Status.TrailingStopPercent is > 0 and var trail ? $"트레일 {trail:G4}%" : "자동계산";
                    card.ExecutionStateText = aiEntry.Status.State;
                    if (card.price == 0 && aiEntry.Status.LastPrice is > 0 and var lp)
                        card.price = (long)lp;
                }
                else
                {
                    card.IsAiManaged = false;
                    card.StrategyLabel = string.IsNullOrWhiteSpace(manualStrategy) ? "미지정" : manualStrategy;
                    card.StopPriceText = "—";
                    card.ExecutionStateText = !IsReceivingRealData ? "대기" : !_feedEpoch.HasValue ? "로그인 대기" :
                        _dashboardFeeds.ContainsKey(symbol) ? "수신 중" : "구독 재시도";
                }
            }

            if (SelectedStockCard is null || !StockCards.Contains(SelectedStockCard))
                SelectedStockCard = StockCards.FirstOrDefault(c => string.Equals(c.shcode, previousSelected, StringComparison.OrdinalIgnoreCase))
                    ?? StockCards.FirstOrDefault();
        }

        private void OnAskBidDataUpdated(object? sender, StockCurrentAskBidPriceData e)
        {
            if (_shuttingDown || string.IsNullOrWhiteSpace(e.shcode)) return;
            if (!_dispatcher.CheckAccess())
            {
                _ = _dispatcher.InvokeAsync(() => OnAskBidDataUpdated(sender, e));
                return;
            }
            _latestAskBids[e.shcode] = e;
            var card = StockCards.FirstOrDefault(c => string.Equals(c.shcode, e.shcode, StringComparison.OrdinalIgnoreCase));
            if (card is null) return;
            card.UpdateFromAskBid(e);
            if (_latestQuotes.TryGetValue(e.shcode, out var tick)) card.UpdateFromRealData(tick);
            if (_latestOrderBooks.TryGetValue(e.shcode, out var book)) card.UpdateFromOrderBook(book);
        }

        private void OnOrderBookUpdated(object? sender, StockRealOrderBookData e)
        {
            if (_shuttingDown || string.IsNullOrWhiteSpace(e.shcode)) return;
            if (!_dispatcher.CheckAccess())
            {
                _ = _dispatcher.InvokeAsync(() => OnOrderBookUpdated(sender, e));
                return;
            }
            _latestOrderBooks[e.shcode] = e;
            var card = StockCards.FirstOrDefault(c => string.Equals(c.shcode, e.shcode, StringComparison.OrdinalIgnoreCase));
            card?.UpdateFromOrderBook(e);
        }

        private void OnRealDataUpdated(object? sender, RealS3_K3_Data e)
        {
            if (_shuttingDown) return;
            if (!_dispatcher.CheckAccess())
            {
                _ = _dispatcher.InvokeAsync(() => OnRealDataUpdated(sender, e));
                return;
            }
            if (e.price > 0 && DateTime.TryParseExact(e.chetime, "HHmmss", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var time))
            {
                var timestamp = StockMinuteBarStore.MarketNow.Date.Add(time.TimeOfDay);
                EnsureSession(timestamp.Date);
                _latestQuotes[e.shcode] = e;
                RecordMinute(e.shcode, timestamp, e.price, e.cvolume);
            }
            // 해당 종목의 카드를 찾아서 업데이트
            var card = StockCards.FirstOrDefault(c => c.shcode == e.shcode);
            if (card != null)
            {
                card.UpdateFromRealData(e);

                if (_isReceivingRealData && _dashboardFeeds.ContainsKey(e.shcode)
                    && Watchlist.FirstOrDefault(item => item.Stock?.shcode == e.shcode) is { Strategy: { } strategy } item
                    && !string.IsNullOrWhiteSpace(strategy.MainStrategyPath))
                {
                    var assignment = new StrategyStockInfo
                    {
                        Stock = item.Stock,
                        Strategy = new() { MainStrategyPath = strategy.MainStrategyPath }
                    };
                    var generation = _strategyGeneration;
                    var date = StockMinuteBarStore.MarketNow.Date;
                    _strategyWork.Enqueue(e.shcode, () => EvaluateTick(assignment, e, generation, date));
                }
            }

            if (SelectedStockCard?.shcode == e.shcode)
            {
                _latestSelectedRealData = e;
                _chartDirty = true;
            }
        }

        private void EvaluateTick(StrategyStockInfo assignment, RealS3_K3_Data quote, long generation, DateTime date)
        {
            if (generation != Volatile.Read(ref _strategyGeneration)
                || date != StockMinuteBarStore.MarketNow.Date) return;
            if (!TimeOnly.TryParseExact(quote.chetime, "HHmmss", out var time)) return;
            var timestamp = date + time.ToTimeSpan();
            var (result, events) = _strategyService.RunPaperStep(assignment, quote, timestamp, generation);
            if (generation != Volatile.Read(ref _strategyGeneration)) return;
            var strategy = assignment.Strategy.MainStrategyPath;
            if (result.MainResult is { Success: true } signal)
                _pendingStrategyLevels[quote.shcode] = (generation, strategy, signal.StockPriceLevels);
            var frames = result.ChartTraces(assignment, timestamp).ToArray();
            if (events.Count == 0 && frames.Length == 0) return;
            _ = _dispatcher.InvokeAsync(() =>
            {
                if (date != StockMinuteBarStore.MarketNow.Date || !IsCurrentStrategy(quote.shcode, generation, strategy)) return;
                foreach (var frame in frames) AddTrace(frame);
                if (events.Count > 0 && SelectedStockCard?.shcode == quote.shcode) _chartDirty = true;
            });
        }

        private bool IsCurrentStrategy(string symbol, long generation, string strategy) =>
            !_shuttingDown && _isReceivingRealData && generation == _strategyGeneration
            && Watchlist.Any(item => item.Stock?.shcode == symbol && item.Strategy?.MainStrategyPath == strategy);

        private void SelectStock(object? parameter)
        {
            if (parameter is StockCardViewModel card)
            {
                SelectedStockCard = card;
            }
        }

        private void UpdateChart()
        {
            if (SelectedStockCard is not { } card)
            {
                DisplayChart = null;
                return;
            }

            List<StockChartData> rows;
            if (ChartPeriod == "1분봉")
                rows = GetMinuteChart(card.shcode);
            else
            {
                rows = _selectedChartData.ToList();
                if (_latestSelectedRealData is { } quote)
                    ApplyLatestRealData(rows, quote);
                if (ChartPeriod is "주봉" or "월봉")
                    rows = AggregateChartBars(rows);
            }

            var assignment = Watchlist.FirstOrDefault(item => item.Stock.shcode == card.shcode);
            var stock = assignment?.Stock;
            var instrument = StockChartDataAdapter.Instrument(card.shcode, card.hname, stock?.gubun, ChartPeriod);
            var guide = _levels.GetValueOrDefault(card.shcode);
            var manualLevels = assignment?.Strategy.MainStrategyPath == guide.Strategy ? guide.Levels : null;
            var aiLevels = _supervisor?.GetStockChartLevels(card.shcode) ?? [];
            var combinedLevels = (manualLevels ?? []).Concat(aiLevels).ToArray();
            var aiEvents = _supervisor?.GetChartEvents("Stock", card.shcode) ?? [];
            var manualStrategy = assignment?.Strategy?.MainStrategyPath;
            var paper = string.IsNullOrEmpty(manualStrategy) ? [] :
                _strategyService.RiskStore.Journal.ChartEvents(PaperJournal.Key(card.shcode, manualStrategy), _loggingService);
            var combinedSignals = paper.Concat(aiEvents).OrderBy(e => e.Timestamp).ToArray();
            var strategyName = aiLevels.Count > 0 ? $"AI:{card.StrategyLabel}" : guide.Strategy;
            if (SelectedStockCard?.shcode == card.shcode && card.IsAiManaged)
                StrategySignalText = $"[AI 운용] {card.StrategyLabel} · {card.ExecutionStateText}";
            else
            {
                var last = combinedSignals.LastOrDefault(e => e.Source == "페이퍼" && e.Strategy == assignment?.Strategy?.MainStrategyPath);
                StrategySignalText = last is null ? "" :
                    $"페이퍼 · {last.Timestamp:HH:mm:ss} {LoggingService.TradeActionLabel(last.Action)} {last.Quantity:N0}주 " +
                    (last.Kind == OFutureChartEventKind.Signal ? "신호" : $"체결 · 보유 {last.PositionAfter:N0}주");
            }
            var aiTraces = _supervisor?.GetChartTraces("Stock", card.shcode) ?? [];
            var combinedTraces = _traces.ForSymbol(card.shcode).Concat(aiTraces).ToArray();
            DisplayChart = StockChartDataAdapter.Create(instrument, rows, combinedSignals,
                combinedLevels.Length > 0 ? combinedLevels : null,
                combinedTraces, strategyName);
        }

        private void FinishDailyRequest(string symbol)
        {
            if (!_dailyRequests.Remove(symbol, out var request)) return;
            request.Cancel();
            request.Dispose();
        }

        private void CancelDailyRequests()
        {
            foreach (var symbol in _dailyRequests.Keys.ToArray()) FinishDailyRequest(symbol);
            _shortHistory.Clear();
        }

        private async Task LoadSelectedChartDataAsync(bool refresh = true)
        {
            var version = ++_dailyLoadVersion;
            DailyStatus = string.Empty;
            var epoch = _stockDataService.SessionEpoch;
            if (_dailyEpoch != epoch) CancelDailyRequests();
            _dailyEpoch = epoch;
            if (SelectedStockCard?.shcode is not { } symbol) return;
            var startDate = DateTime.Today.AddYears(-8).ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            try
            {
                var rows = await Task.Run(async () =>
                {
                    await using var db = await _dbFactory.CreateDbContextAsync().ConfigureAwait(false);
                    var saved = await LocalMarketReader.StockDays(db,symbol).Where(x => string.Compare(x.date, startDate) >= 0)
                        .OrderBy(x => x.date).ToListAsync().ConfigureAwait(false);
                    return MarketData == null ? saved : await MarketData.StockChartAsync(symbol,saved,
                        DateTime.Today.AddYears(-8),DateTime.Today,CancellationToken.None).ConfigureAwait(false);
                });
                if (_shuttingDown || version != _dailyLoadVersion) return;
                _selectedChartData = rows;
                _chartDirty = true;
                if (rows.Count > 1) return;
                var today = StockMinuteBarStore.MarketNow.Date;
                if (!refresh) _shortHistory[symbol] = today;
                if (_shortHistory.GetValueOrDefault(symbol) == today || _dailyEpoch is null)
                {
                    DailyStatus = _dailyEpoch is null ? "일봉 조회 로그인 대기" : "과거 일봉 부족";
                    return;
                }
                // Auto-roll changes selection every five seconds. Let queued history finish and cache it.
                if (_dailyRequests.ContainsKey(symbol))
                {
                    DailyStatus = "일봉 조회 대기";
                    return;
                }
                var request = new CancellationTokenSource();
                _dailyRequests.Add(symbol, request);
                RequestDailyHistory(symbol, request.Token, 1);
            }
            catch (Exception ex)
            {
                if (_shuttingDown || version != _dailyLoadVersion) return;
                DailyStatus = "일봉 조회 실패";
                _loggingService.Log($"[주식 차트] {symbol} · 일봉 조회 실패: {ex.Message}");
            }
        }

        private void RequestDailyHistory(string symbol, CancellationToken token, int attempt)
        {
            if (token.IsCancellationRequested) return;
            if (SelectedStockCard?.shcode != symbol || _dailyEpoch != _stockDataService.SessionEpoch)
            {
                FinishDailyRequest(symbol);
                return;
            }
            DailyStatus = $"일봉 조회 중 ({attempt}/3)";
            var today = StockMinuteBarStore.MarketNow.Date;
            if (!_stockDataService.ExecuteStockChartRequest(symbol, today.AddYears(-1), today,
                XingRequestPriority.Interactive, token, error => _ = RetryAsync(error)))
                _ = RetryAsync("요청 등록 실패");

            async Task RetryAsync(string error)
            {
                if (token.IsCancellationRequested) return;
                _loggingService.Log($"[주식 차트] {symbol} · t8410 {attempt}/3 · {error}");
                if (attempt == 3 || SelectedStockCard?.shcode != symbol)
                {
                    if (SelectedStockCard?.shcode == symbol) DailyStatus = "일봉 조회 실패";
                    FinishDailyRequest(symbol);
                    return;
                }
                DailyStatus = "일봉 재시도 대기";
                try { await Task.Delay(TimeSpan.FromSeconds(attempt == 1 ? 5 : 15), token); }
                catch (OperationCanceledException) { return; }
                RequestDailyHistory(symbol, token, attempt + 1);
            }
        }

        private void EnsureSession(DateTime date)
        {
            if (_sessionDate == date) return;
            _sessionDate = date;
            _minutes.Clear();
            _minuteRequests.Clear();
            _latestQuotes.Clear();
            _levels.Clear();
            _latestSelectedRealData = null;
            _traces.Clear();
            _ = LoadSelectedMinutesAsync(SelectedStockCard?.shcode);
        }


        private void AddTrace(StrategyTraceFrame frame)
        {
            EnsureSession(StockMinuteBarStore.MarketNow.Date);
            _traces.Add(frame);
            if (SelectedStockCard?.shcode == frame.Symbol) _chartDirty = true;
        }

        private void RecordMinute(string symbol, DateTime timestamp, long price, long volume)
        {
            var minute = timestamp.AddTicks(-(timestamp.Ticks % TimeSpan.TicksPerMinute));
            if (!_minutes.TryGetValue(symbol, out var bars))
                _minutes[symbol] = bars = new();
            if (!bars.TryGetValue(minute, out var bar))
            {
                bar = new StockMinuteBar(symbol, minute.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
                    minute.ToString("HHmm", CultureInfo.InvariantCulture), price, price, price, price, 0, false);
            }
            if (bar.IsServer) return;
            bar = bar with { High = Math.Max(bar.High, price), Low = Math.Min(bar.Low, price),
                Close = price, Volume = bar.Volume + Math.Abs(volume) };
            bars[minute] = bar;
            QueueMinute(bar);
        }

        private void ApplyServerMinuteBars(IReadOnlyList<StockMinuteBar> bars)
        {
            foreach (var bar in bars)
            {
                QueueMinute(bar);
                if (!DateTime.TryParseExact(bar.TradeDate + bar.TradeTime, "yyyyMMddHHmm",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var timestamp) || timestamp.Date != _sessionDate) continue;
                if (!_minutes.TryGetValue(bar.Symbol, out var symbolBars)) _minutes[bar.Symbol] = symbolBars = new();
                symbolBars[timestamp] = bar;
            }
            _chartDirty = true;
        }

        private void QueueMinute(StockMinuteBar bar)
        {
            var key = (bar.Symbol, bar.TradeDate, bar.TradeTime);
            if (bar.IsServer || !_pendingMinuteBars.TryGetValue(key, out var existing) || !existing.IsServer)
                _pendingMinuteBars[key] = bar;
        }

        private void MaintainMinutes()
        {
            var marketTime = StockMinuteBarStore.MarketNow;
            if (_isReceivingRealData && marketTime.Date == _sessionDate)
            {
                foreach (var item in Watchlist)
                {
                    if (item.Stock?.shcode is not { Length: > 0 } symbol
                        || !_latestQuotes.TryGetValue(symbol, out var latest)
                        || !DateTime.TryParseExact(latest.chetime, "HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
                        || marketTime - marketTime.Date.Add(time.TimeOfDay) > TimeSpan.FromMinutes(35)
                        || (_minuteRequests.TryGetValue(symbol, out var last) && marketTime - last < TimeSpan.FromMinutes(30))) continue;
                    if (_stockDataService.RequestLatestStockMinuteBars(symbol, marketTime.Date)) _minuteRequests[symbol] = marketTime;
                }
            }
            if (!_minuteSaveRunning && marketTime >= _minuteSaveDue)
                _ = FlushMinutesAsync(marketTime);
        }

        private async Task FlushMinutesAsync(DateTime marketTime)
        {
            _minuteSaveDue = marketTime.AddSeconds(5);
            var prune = marketTime >= _minutePruneDue;
            if (_pendingMinuteBars.Count == 0 && !prune) return;
            _minuteSaveRunning = true;
            var batch = _pendingMinuteBars.Values.ToArray();
            _pendingMinuteBars.Clear();
            try
            {
                await _minuteStore.SaveAsync(batch, marketTime.Date, prune);
                if (prune) _minutePruneDue = marketTime.Date.AddDays(1);
            }
            catch (Exception ex)
            {
                foreach (var bar in batch)
                    if (!_pendingMinuteBars.ContainsKey((bar.Symbol, bar.TradeDate, bar.TradeTime))) QueueMinute(bar);
                _loggingService.Log($"주식 분봉 저장 실패: {ex.Message}");
            }
            finally { _minuteSaveRunning = false; }
        }

        private async Task LoadSelectedMinutesAsync(string? symbol)
        {
            var version = ++_minuteLoadVersion;
            if (symbol is null) return;
            try
            {
                var day = StockMinuteBarStore.MarketNow.Date;
                var bars = await Task.Run(async () =>
                {
                    var saved = await _minuteStore.ReadAsync(symbol,day).ConfigureAwait(false);
                    return MarketData == null ? saved : await MarketData.StockMinutesAsync(symbol,saved,day,
                        CancellationToken.None).ConfigureAwait(false);
                });
                if (version != _minuteLoadVersion) return;
                _savedMinutes = bars;
                if (ChartPeriod == "1분봉") _chartDirty = true;
            }
            catch (Exception ex) { _loggingService.Log($"주식 분봉 조회 실패 ({symbol}): {ex.Message}"); }
        }

        private List<StockChartData> GetMinuteChart(string symbol)
        {
            var bars = _minutes.TryGetValue(symbol, out var current) ? _savedMinutes.Concat(current.Values) : _savedMinutes;
            var oldest = StockMinuteBarStore.MarketNow.Date.AddDays(-6).ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            return bars.Where(bar => string.CompareOrdinal(bar.TradeDate, oldest) >= 0)
                .GroupBy(bar => bar.TradeDate + bar.TradeTime).OrderBy(group => group.Key, StringComparer.Ordinal)
                .Select(group =>
                {
                    var bar = group.OrderBy(item => item.IsServer).Last();
                    return new StockChartData { date = group.Key, open = bar.Open, high = bar.High,
                        low = bar.Low, close = bar.Close, jdiff_vol = bar.Volume };
                }).ToList();
        }

        private List<StockChartData> AggregateChartBars(IEnumerable<StockChartData> bars) =>
            bars.Select(bar => (Bar: bar, Date: DateTime.TryParseExact(bar.date, "yyyyMMdd",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? (DateTime?)date : null))
                .Where(item => item.Date.HasValue).OrderBy(item => item.Date)
                .GroupBy(item => StockChartDataAdapter.BucketStart(item.Date!.Value, ChartPeriod))
                .Select(group => new StockChartData
                {
                    date = group.Key.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
                    open = group.First().Bar.open, high = group.Max(item => item.Bar.high),
                    low = group.Min(item => item.Bar.low), close = group.Last().Bar.close,
                    jdiff_vol = group.Sum(item => item.Bar.jdiff_vol)
                }).ToList();

        private static void ApplyLatestRealData(List<StockChartData> chartData, RealS3_K3_Data realData)
        {
            var today = StockMinuteBarStore.MarketNow.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            var liveCandle = new StockChartData
            {
                shcode = realData.shcode,
                date = today,
                open = realData.open != 0 ? realData.open : realData.price,
                high = realData.high != 0 ? realData.high : realData.price,
                low = realData.low != 0 ? realData.low : realData.price,
                close = realData.price,
                jdiff_vol = realData.volume,
                value = realData.value,
                sign = realData.sign
            };

            var todayIndex = chartData.FindIndex(x => x.date == today);
            if (todayIndex >= 0)
            {
                chartData[todayIndex] = liveCandle;
            }
            else
            {
                chartData.Add(liveCandle);
            }
        }
    }
}
