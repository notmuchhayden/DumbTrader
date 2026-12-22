using System.Collections.Concurrent;
using System.Globalization;
using DumbTrader.Models;
using Microsoft.EntityFrameworkCore;

namespace DumbTrader.Services
{
    /// <summary>해외선물 종목/시세/차트 조회를 담당한다 (o3101, o3103, o3104, o3105, o3106, o3107, o3108).</summary>
    public sealed class OFutureDataService
    {
        private readonly DumbTraderDbContext _dbContext;
        private readonly IDbContextFactory<DumbTraderDbContext>? _dbFactory;
        private readonly XingQueryExecutor _queries;
        private long? _syncedMasterEpoch;
        private readonly ConcurrentDictionary<string, IReadOnlyList<OFutureChartData>> _charts = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<(string Symbol, int IntervalMinutes), IReadOnlyList<OFutureMinuteChartData>> _minuteCharts = new();
        private readonly ConcurrentDictionary<(string Symbol, string QueryType), IReadOnlyList<OFutureDailyTradeData>> _dailyTrades = new();
        private readonly object _watchlistQuotesLock = new();
        private IReadOnlyList<OFutureWatchlistQuote> _watchlistQuotes = Array.Empty<OFutureWatchlistQuote>();
        private readonly object _contractsLock = new();
        private readonly object _watchlistLock = new();
        private IReadOnlyList<OFutureContract> _contracts = Array.Empty<OFutureContract>();
        private readonly List<OFutureContract> _watchlist = new();
        internal MarketDataService? MarketData { get; init; }
        private SupervisorInstrument? ChartContract(string symbol)
        {
            if (MarketData==null || _queries.SessionEpoch is not { } epoch || _syncedMasterEpoch!=epoch)
                return null;
            lock (_contractsLock)
            {
                var row=_contracts.FirstOrDefault(c=>c.Symbol==symbol);
                return row==null ? null : XingSupervisorBroker.FutureInstrument(row);
            }
        }

        private const int MaxMinutePages = 100;
        private const int MaxMinuteBars = 200_000;

        private sealed class MinuteHistoryState(string symbol, int intervalMinutes, DateTime earliestDate,
            long requestGeneration, int maxPages)
        {
            public ChartOrigin? Origin { get; init; }
            public string Symbol { get; } = symbol;
            public int IntervalMinutes { get; } = intervalMinutes;
            public DateTime EarliestDate { get; } = earliestDate;
            public long RequestGeneration { get; } = requestGeneration;
            public int MaxPages { get; } = maxPages;
            public int PageCount { get; set; }
            public string ContinuationDate { get; set; } = string.Empty;
            public string ContinuationTime { get; set; } = string.Empty;
            public HashSet<string> ContinuationKeys { get; } = new(StringComparer.Ordinal);
            public HashSet<(string Date, string Time)> BarKeys { get; } = new();
        }

        public event EventHandler? ContractListUpdated;
        public event EventHandler? WatchlistUpdated;
        public event EventHandler<OFutureContract>? ContractInfoUpdated;
        public event EventHandler<OFutureWatchlistQuotesEventArgs>? WatchlistQuotesUpdated;
        public event EventHandler<OFutureQuote>? QuoteUpdated;
        public event EventHandler<OFutureMinuteChartDataEventArgs>? MinuteChartDataUpdated;
        public event EventHandler<OFutureDailyTradeDataEventArgs>? DailyTradeDataUpdated;
        public event EventHandler<OFutureChartDataEventArgs>? ChartDataUpdated;
        public event EventHandler<OFutureRequestErrorEventArgs>? RequestFailed;

        public IReadOnlyList<OFutureContract> Contracts
        {
            get { lock (_contractsLock) return _contracts.ToArray(); }
        }

        public IReadOnlyList<OFutureContract> Watchlist
        {
            get { lock (_watchlistLock) return _watchlist.ToArray(); }
        }

        public bool AddToWatchlist(OFutureContract contract)
        {
            ArgumentNullException.ThrowIfNull(contract);
            if (string.IsNullOrWhiteSpace(contract.Symbol)) return false;
            lock (_watchlistLock)
            {
                if (_watchlist.Any(item => string.Equals(item.Symbol, contract.Symbol, StringComparison.OrdinalIgnoreCase)))
                    return false;

                if (_dbContext.OFutureContracts.Find(contract.Symbol) is not null)
                    return false;

                _dbContext.OFutureContracts.Add(contract);
                _dbContext.SaveChanges();
                _watchlist.Add(contract);
            }
            WatchlistUpdated?.Invoke(this, EventArgs.Empty);
            return true;
        }

        public bool RemoveFromWatchlist(string symbol)
        {
            bool removed;
            lock (_watchlistLock)
            {
                var item = _watchlist.FirstOrDefault(contract => string.Equals(contract.Symbol, symbol, StringComparison.OrdinalIgnoreCase));
                var storedContract = item is null ? null : _dbContext.OFutureContracts.Find(item.Symbol);
                if (item is not null && storedContract is not null)
                {
                    _dbContext.OFutureContracts.Remove(storedContract);
                    _dbContext.SaveChanges();
                    removed = _watchlist.Remove(item);
                }
                else
                {
                    removed = false;
                }
            }
            if (removed) WatchlistUpdated?.Invoke(this, EventArgs.Empty);
            return removed;
        }

        public OFutureDataService(DumbTraderDbContext dbContext, XingQueryExecutor queries,
            IDbContextFactory<DumbTraderDbContext>? dbFactory = null)
        {
            _dbContext = dbContext;
            _dbFactory = dbFactory;
            _queries = queries;
            _watchlist.AddRange(_dbContext.OFutureContracts.AsNoTracking().ToList());
            try
            {
                var cachedMaster = _dbContext.OFutureMasterContracts.AsNoTracking().ToList();
                if (cachedMaster.Count > 0)
                    _contracts = cachedMaster.Select(row => row.ToContract()).ToArray();
            }
            catch
            {
                // EnsureCreatedAndExtended 실행 전이거나 구버전 테스트 픽스처인 경우 무시
            }
        }

        public OFutureContract? FindMasterOrWatchlistContract(string symbol)
        {
            if (string.IsNullOrWhiteSpace(symbol)) return null;
            lock (_contractsLock)
            {
                var master = _contracts.FirstOrDefault(item => string.Equals(item.Symbol, symbol, StringComparison.OrdinalIgnoreCase));
                if (master is not null) return master;
            }
            lock (_watchlistLock)
            {
                return _watchlist.FirstOrDefault(item => string.Equals(item.Symbol, symbol, StringComparison.OrdinalIgnoreCase));
            }
        }

        public async Task<int> SyncContractMasterAsync(bool force = false, CancellationToken cancellationToken = default)
        {
            var epoch = _queries.SessionEpoch;
            if (!force)
            {
                int cachedCount;
                lock (_contractsLock) cachedCount = _contracts.Count;
                if (cachedCount > 0 && epoch is not null && _syncedMasterEpoch == epoch)
                    return cachedCount;
                if (epoch is null)
                    return cachedCount;
            }
            else if (epoch is null)
            {
                return 0;
            }

            var syncedCount = 0;
            await _queries.ReadAsync("o3101",
                (query, _) => XingTrInput.Set(query, "o3101InBlock", ("gubun", "0")),
                query => new XingTrResponse("o3101", query),
                response =>
                {
                    syncedCount = ApplyAndSaveContractList(response);
                    _syncedMasterEpoch = epoch;
                    ContractListUpdated?.Invoke(this, EventArgs.Empty);
                    return false;
                },
                cancellationToken,
                XingRequestPriority.Interactive,
                paged: false,
                lifetime: TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            return syncedCount;
        }

        /// <summary>해외선물 계약 목록 조회. gubun 값은 거래소 API의 구분코드를 그대로 전달한다.</summary>
        public bool RequestContractList(string gubun = "0")
        {
            return Read("o3101", "", query => XingTrInput.Set(query, "o3101InBlock", ("gubun", gubun)), ReceiveContractList);
        }

        /// <summary>
        /// o3103 N분봉 조회. 연속 키와 진행 상태는 이 호출에 귀속된다.
        /// </summary>
        public bool RequestMinuteChartData(string symbol, int intervalMinutes = 1, int count = 2000,
            CancellationToken cancellationToken = default,
            DateTime? earliestDate = null, Action<string>? onStatusChanged = null, long requestGeneration = 0,
            int maxPages = MaxMinutePages, XingRequestPriority priority = XingRequestPriority.Interactive)
        {
            if (string.IsNullOrWhiteSpace(symbol) || symbol.Trim().Length > 8
                || intervalMinutes is < 1 or > 9999 || count is < 1 or > 9999 || maxPages < 1)
                return false;
            var history = new MinuteHistoryState(symbol.Trim().ToUpperInvariant(), intervalMinutes,
                earliestDate ?? DateTime.Today.AddYears(-1), requestGeneration, maxPages)
                { Origin=MarketData?.CaptureChart("OFuture",ChartContract(symbol.Trim().ToUpperInvariant())) };
            return _queries.TryRead("o3103", (query, index) => XingTrInput.Set(query, "o3103InBlock",
                    ("shcode", history.Symbol), ("ncnt", intervalMinutes.ToString(CultureInfo.InvariantCulture)),
                    ("readcnt", (index == 0 ? count : 2000).ToString(CultureInfo.InvariantCulture)),
                    ("cts_date", history.ContinuationDate), ("cts_time", history.ContinuationTime)),
                query => new XingTrResponse("o3103", query), result => ReceiveMinuteChartData(result, history),
                cancellationToken, reason => ReportRequestFailure("o3103", symbol, reason, requestGeneration), onStatusChanged,
                priority, paged: true);
        }

        /// <summary>
        /// o3104 일별 체결 조회. gubun은 API의 조회구분 코드를 전달하고, date는 조회 기준일이다.
        /// 동일 TR의 다음 요청은 DailyTradeDataUpdated 응답 수신 후 실행한다.
        /// </summary>
        public bool RequestDailyTradeData(string symbol, string gubun, DateTime date, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(symbol) || symbol.Trim().Length > 8
                || gubun is not ("0" or "1" or "2"))
                return false;
            var dateKey = date.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            return Read("o3104", symbol, query => XingTrInput.Set(query, "o3104InBlock",
                ("gubun", gubun), ("shcode", symbol.Trim()), ("date", dateKey)),
                result => ReceiveDailyTradeData(result, symbol.Trim(), gubun, dateKey), cancellationToken);
        }

        /// <summary>해당 계약/분 주기에 대해 마지막으로 수신한 페이지를 반환한다.</summary>
        public IReadOnlyList<OFutureMinuteChartData> GetMinuteChartData(string symbol, int intervalMinutes = 1)
            => _minuteCharts.TryGetValue((symbol.Trim().ToUpperInvariant(), intervalMinutes), out var data)
                ? data.ToArray() : Array.Empty<OFutureMinuteChartData>();

        /// <summary>해당 계약에 대해 마지막으로 수신한 일별 체결 조회 결과를 반환한다.</summary>
        public IReadOnlyList<OFutureDailyTradeData> GetDailyTradeData(string symbol, string queryType = "0")
            => _dailyTrades.TryGetValue((symbol.Trim().ToUpperInvariant(), queryType), out var data)
                ? data.ToArray() : Array.Empty<OFutureDailyTradeData>();

        /// <summary>
        /// o3107 해외선물 관심종목 일괄 시세 조회. 생략하면 저장된 관심계약의 코드를 사용한다.
        /// 동일 TR의 다음 요청은 WatchlistQuotesUpdated 응답 수신 후 실행한다.
        /// </summary>
        public bool RequestWatchlistQuotes(IEnumerable<string>? symbols = null)
        {
            var requestedSymbols = (symbols ?? Watchlist.Select(contract => contract.Symbol)).ToArray();
            if (requestedSymbols.Length == 0
                || requestedSymbols.Any(symbol => string.IsNullOrWhiteSpace(symbol) || symbol.Trim().Length > 8))
                return false;
            var distinctSymbols = requestedSymbols.Select(symbol => symbol.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

            return Read("o3107", "", query =>
            {
                query.ClearBlockdata("o3107InBlock");
                query.SetBlockCount("o3107InBlock", distinctSymbols.Length);
                for (var i = 0; i < distinctSymbols.Length; i++)
                    query.SetFieldData("o3107InBlock", "symbol", i, distinctSymbols[i]);
            }, ReceiveWatchlistQuotes);
        }

        /// <summary>마지막으로 수신한 관심종목 일괄 시세 조회 결과를 반환한다.</summary>
        public IReadOnlyList<OFutureWatchlistQuote> GetWatchlistQuotes()
        {
            lock (_watchlistQuotesLock) return _watchlistQuotes.ToArray();
        }

        public bool RequestContractInfo(string symbol)
        {
            if (string.IsNullOrWhiteSpace(symbol)) return false;
            symbol = symbol.Trim().ToUpperInvariant();
            return Read("o3105", symbol, query => XingTrInput.Set(query, "o3105InBlock", ("symbol", symbol)),
                result => ReceiveContractInfo(result, symbol), sharedInput: symbol);
        }

        public bool RequestQuote(string symbol)
        {
            if (string.IsNullOrWhiteSpace(symbol)) return false;
            symbol = symbol.Trim().ToUpperInvariant();
            return Read("o3106", symbol, query => XingTrInput.Set(query, "o3106InBlock", ("symbol", symbol)),
                result => ReceiveQuote(result, symbol), sharedInput: symbol);
        }

        /// <summary>
        /// o3108 일/주/월 차트 요청. periodCode는 리소스/API에서 정의한 주기 코드를 전달하며,
        /// 기본값 "0"는 일봉이다. 요청은 API 제한을 고려해 큐에서 순차 처리된다.
        /// </summary>
        public bool RequestChartData(string symbol, DateTime startDate, DateTime endDate, string periodCode = "0", int count = 2000,
            CancellationToken cancellationToken = default, Action<string>? onStatusChanged = null, long requestGeneration = 0,
            XingRequestPriority priority = XingRequestPriority.Interactive)
        {
            if (string.IsNullOrWhiteSpace(symbol) || startDate > endDate || count is < 1 or > 9999
                || periodCode is not ("0" or "1" or "2"))
                return false;
            var contract = ChartContract(symbol);
            var origin=periodCode=="0" ? MarketData?.CaptureChart("OFuture",contract) : null;
            return Read("o3108", symbol, query => XingTrInput.Set(query, "o3108InBlock",
                ("shcode", symbol), ("gubun", periodCode), ("qrycnt", count.ToString(CultureInfo.InvariantCulture)),
                ("sdate", startDate.ToString("yyyyMMdd", CultureInfo.InvariantCulture)),
                ("edate", endDate.ToString("yyyyMMdd", CultureInfo.InvariantCulture)), ("cts_date", "")),
                result => ReceiveChartData(result, symbol, periodCode, requestGeneration,origin), cancellationToken,
                onStatusChanged, requestGeneration, priority: priority,
                sharedInput: FormattableString.Invariant($"{symbol}|{contract?.Id}|{periodCode}|{count}|{startDate:yyyyMMdd}|{endDate:yyyyMMdd}"));
        }

        public IReadOnlyList<OFutureChartData> GetChartData(string symbol)
            => _charts.TryGetValue(symbol, out var data) ? data.ToArray() : Array.Empty<OFutureChartData>();

        private bool Read(string code, string symbol, Action<IXAQueryService> prepare, Action<XingTrResponse> consume,
            CancellationToken token = default, Action<string>? status = null, long generation = 0, string? sharedInput = null,
            XingRequestPriority priority = XingRequestPriority.Interactive) =>
            _queries.TryReadResource(code, prepare, consume, token,
                reason => ReportRequestFailure(code, symbol, reason, generation), status, priority, sharedInput: sharedInput);

        private void ReportRequestFailure(string trCode, string symbol, string reason, long requestGeneration = 0)
            => RequestFailed?.Invoke(this, new OFutureRequestErrorEventArgs(trCode, symbol, reason, requestGeneration));

        // 해외선물 종목마스터 조회
        private void ReceiveContractList(XingTrResponse query)
        {
            ApplyAndSaveContractList(query);
            _syncedMasterEpoch = _queries.SessionEpoch;
            ContractListUpdated?.Invoke(this, EventArgs.Empty);
        }

        private int ApplyAndSaveContractList(XingTrResponse query)
        {
            var contracts = new List<OFutureContract>();
            var count = Math.Max(0, query.GetBlockCount("o3101OutBlock"));
            for (var i = 0; i < count; i++)
            {
                var contract = ReadContract(query, "o3101OutBlock", i);
                if (!string.IsNullOrWhiteSpace(contract.Symbol))
                    contracts.Add(contract);
            }
            var deduped = contracts
                .GroupBy(c => c.Symbol, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.Last())
                .ToArray();
            lock (_contractsLock) _contracts = deduped;

            try
            {
                var nowUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
                if (_dbFactory is not null)
                {
                    using var db = _dbFactory.CreateDbContext();
                    PersistMasterContracts(db, deduped, nowUtc);
                }
                else
                {
                    PersistMasterContracts(_dbContext, deduped, nowUtc);
                }
            }
            catch
            {
                // 메모리 캐시는 유지하고 DB 저장 실패는 비치명적으로 처리
            }
            return deduped.Length;
        }

        private static void PersistMasterContracts(DumbTraderDbContext db, IReadOnlyList<OFutureContract> contracts, string updatedAtUtc)
        {
            var existing = db.OFutureMasterContracts.ToDictionary(c => c.Symbol, StringComparer.OrdinalIgnoreCase);
            foreach (var item in contracts)
            {
                var entity = OFutureMasterContract.FromContract(item, updatedAtUtc);
                if (!existing.TryGetValue(item.Symbol, out var tracked))
                {
                    db.OFutureMasterContracts.Add(entity);
                    existing[item.Symbol] = entity;
                }
                else
                {
                    db.Entry(tracked).CurrentValues.SetValues(entity);
                }
            }
            db.SaveChanges();
        }

        // 해외선물차트 (N분) 조회
        private bool ReceiveMinuteChartData(XingTrResponse query, MinuteHistoryState history)
        {
            var symbol = ReadString(query, "o3103OutBlock", "shcode");
            var intervalMinutes = history.IntervalMinutes;
            var count = query.GetBlockCount("o3103OutBlock1");
            if (symbol.Length == 0 && count == 0) symbol = history.Symbol;
            if (!string.Equals(history.Symbol, symbol, StringComparison.OrdinalIgnoreCase))
            {
                ReportRequestFailure("o3103", history.Symbol, "응답의 계약코드가 조회 요청과 일치하지 않습니다.", history.RequestGeneration);
                return false;
            }
            var rawData = new List<OFutureMinuteChartData>();
            for (var i = 0; i < count; i++)
            {
                rawData.Add(new OFutureMinuteChartData
                {
                    Symbol = symbol,
                    IntervalMinutes = intervalMinutes,
                    Date = ReadString(query, "o3103OutBlock1", "date", i),
                    Time = ReadString(query, "o3103OutBlock1", "time", i),
                    Open = ReadDoubleOrNaN(query, "o3103OutBlock1", "open", i),
                    High = ReadDoubleOrNaN(query, "o3103OutBlock1", "high", i),
                    Low = ReadDoubleOrNaN(query, "o3103OutBlock1", "low", i),
                    Close = ReadDoubleOrNaN(query, "o3103OutBlock1", "close", i),
                    Volume = ReadLongOrSentinel(query, "o3103OutBlock1", "volume", i)
                });
            }
            history.PageCount++;
            var candidates = rawData.Where(item => IsValidMinuteChartData(item)
                    && DateTime.TryParseExact(item.Date + item.Time, "yyyyMMddHHmmss", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var tradeTime) && tradeTime >= history.EarliestDate)
                .GroupBy(item => (item.Date, item.Time))
                .Select(group => group.Last())
                .ToArray();
            var acceptedBars = new List<OFutureMinuteChartData>(candidates.Length);
            var addedUniqueBar = false;
            var exceededBarLimit = false;
            foreach (var bar in candidates)
            {
                var key = (bar.Date, bar.Time);
                if (!history.BarKeys.Contains(key) && history.BarKeys.Count >= MaxMinuteBars)
                {
                    exceededBarLimit = true;
                    break;
                }

                addedUniqueBar |= history.BarKeys.Add(key);
                acceptedBars.Add(bar);
            }
            var data = acceptedBars.ToArray();
            if (history.Origin is { } origin)
                MarketData?.RecordFuturePage(origin,ChartContract(symbol),intervalMinutes,query.ReceivedAtUtc,
                    data.Select(b=>(b.Symbol,b.Date,b.Time,b.Open,b.High,b.Low,b.Close,b.Volume)));

            var isNext = query.IsNext;
            var continuationDate = ReadString(query, "o3103OutBlock", "cts_date");
            var continuationTime = ReadString(query, "o3103OutBlock", "cts_time");
            var validContinuation = DateTime.TryParseExact(continuationDate, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
                && DateTime.TryParseExact(continuationTime, "HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
            var continuationKey = continuationDate + continuationTime;
            var repeatedContinuation = validContinuation && !history.ContinuationKeys.Add(continuationKey);
            var reachedEarliestDate = rawData.Any(item => DateTime.TryParseExact(item.Date + item.Time, "yyyyMMddHHmmss",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var tradeTime) && tradeTime <= history.EarliestDate);
            var continuePaging = isNext && validContinuation && !repeatedContinuation && data.Length > 0 && addedUniqueBar
                && !reachedEarliestDate && !query.Truncated && history.PageCount < history.MaxPages && history.BarKeys.Count < MaxMinuteBars;
            var isTruncated = exceededBarLimit || query.Truncated || isNext && !continuePaging && !reachedEarliestDate;

            var statusMessage = continuePaging ? $"조회 중 · {history.PageCount}페이지"
                : isTruncated ? "부분 조회 · 빈/반복 페이지 또는 백필 상한에 도달했습니다."
                : data.Length == 0 ? "조회 완료 · 표시할 데이터가 없습니다."
                : "조회 완료";

            var minuteKey = (history.Symbol, intervalMinutes);
            // Paging cursors and the archive above use raw close labels. Legacy charts use opens.
            if (ChartContract(symbol) is { } contract && LocalMarketReader.HongKong(contract.Id))
                foreach (var bar in data)
                {
                    var start = DateTime.ParseExact(bar.Date+bar.Time,"yyyyMMddHHmmss",CultureInfo.InvariantCulture)
                        .AddMinutes(-intervalMinutes);
                    bar.Date=start.ToString("yyyyMMdd",CultureInfo.InvariantCulture);
                    bar.Time=start.ToString("HHmmss",CultureInfo.InvariantCulture);
                }
            var mergedData = _minuteCharts.TryGetValue(minuteKey, out var previous)
                ? previous.Concat(data)
                    .GroupBy(item => (item.Date, item.Time))
                    .Select(group => group.Last())
                    .OrderBy(item => item.Date, StringComparer.Ordinal)
                    .ThenBy(item => item.Time, StringComparer.Ordinal)
                    .ToArray()
                : data.ToArray();
            _minuteCharts[minuteKey] = mergedData;
            MinuteChartDataUpdated?.Invoke(this, new OFutureMinuteChartDataEventArgs
            {
                Symbol = symbol,
                IntervalMinutes = intervalMinutes,
                TimeDifference = ReadLong(query, "o3103OutBlock", "timediff"),
                ReadCount = ReadLong(query, "o3103OutBlock", "readcnt"),
                ContinuationDate = continuationDate,
                ContinuationTime = continuationTime,
                IsNext = continuePaging,
                PageNumber = history.PageCount,
                IsComplete = !continuePaging,
                IsTruncated = isTruncated,
                StatusMessage = statusMessage,
                RequestGeneration = history.RequestGeneration,
                Data = data
            });

            history.ContinuationDate = continuationDate;
            history.ContinuationTime = continuationTime;
            return continuePaging;
        }

        // 해외선물 일별 체결 조회
        private void ReceiveDailyTradeData(XingTrResponse query, string symbol, string queryType, string dateKey)
        {
            var data = new List<OFutureDailyTradeData>();
            var count = Math.Max(0, query.GetBlockCount("o3104OutBlock1"));
            for (var i = 0; i < count; i++)
            {
                data.Add(new OFutureDailyTradeData
                {
                    Symbol = symbol,
                    Date = ReadString(query, "o3104OutBlock1", "chedate", i),
                    Price = ReadDoubleOrNaN(query, "o3104OutBlock1", "price", i),
                    Sign = ReadString(query, "o3104OutBlock1", "sign", i),
                    Change = ReadDoubleOrNaN(query, "o3104OutBlock1", "change", i),
                    ChangeRate = ReadDoubleOrNaN(query, "o3104OutBlock1", "diff", i),
                    Open = ReadDoubleOrNaN(query, "o3104OutBlock1", "open", i),
                    High = ReadDoubleOrNaN(query, "o3104OutBlock1", "high", i),
                    Low = ReadDoubleOrNaN(query, "o3104OutBlock1", "low", i),
                    TradeDirection = ReadString(query, "o3104OutBlock1", "cgubun", i),
                    Volume = ReadLongOrSentinel(query, "o3104OutBlock1", "volume", i)
                });
            }
            data = data.Where(item => DateTime.TryParseExact(item.Date, "yyyyMMdd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out _)
                && item.Volume >= 0 && double.IsFinite(item.Price) && double.IsFinite(item.Change)
                && double.IsFinite(item.ChangeRate) && double.IsFinite(item.Open)
                && double.IsFinite(item.High) && double.IsFinite(item.Low)).ToList();
            _dailyTrades[(symbol.Trim().ToUpperInvariant(), queryType)] = data;
            DailyTradeDataUpdated?.Invoke(this, new OFutureDailyTradeDataEventArgs
            {
                Symbol = symbol,
                QueryType = queryType,
                QueryDate = dateKey,
                Data = data
            });
        }

        // 해외선물 종목 정보
        private void ReceiveContractInfo(XingTrResponse query, string symbol)
        {
            var contract = ReadContract(query, "o3105OutBlock", 0);
            if (!string.Equals(contract.Symbol, symbol.Trim(), StringComparison.OrdinalIgnoreCase)) return;
            ContractInfoUpdated?.Invoke(this, contract);
        }

        // 해외선물 호가
        private void ReceiveQuote(XingTrResponse query, string symbol)
        {
            if (!string.Equals(ReadString(query, "o3106OutBlock", "symbol"), symbol.Trim(), StringComparison.OrdinalIgnoreCase)) return;
            var quote = new OFutureQuote
            {
                Symbol = ReadString(query, "o3106OutBlock", "symbol"),
                Name = ReadString(query, "o3106OutBlock", "symbolname"),
                Price = ReadDouble(query, "o3106OutBlock", "price"),
                Sign = ReadString(query, "o3106OutBlock", "sign"),
                Change = ReadDouble(query, "o3106OutBlock", "change"),
                ChangeRate = ReadDouble(query, "o3106OutBlock", "diff"),
                Volume = ReadDouble(query, "o3106OutBlock", "volume"),
                PreviousClose = ReadDouble(query, "o3106OutBlock", "jnilclose"),
                Open = ReadDouble(query, "o3106OutBlock", "open"),
                High = ReadDouble(query, "o3106OutBlock", "high"),
                Low = ReadDouble(query, "o3106OutBlock", "low"),
                QuoteTime = ReadString(query, "o3106OutBlock", "hotime"),
                TotalAskCount = ReadLong(query, "o3106OutBlock", "offercnt"),
                TotalBidCount = ReadLong(query, "o3106OutBlock", "bidcnt"),
                TotalAskSize = ReadLong(query, "o3106OutBlock", "offer"),
                TotalBidSize = ReadLong(query, "o3106OutBlock", "bid")
            };
            for (var level = 0; level < 5; level++)
            {
                var suffix = (level + 1).ToString(CultureInfo.InvariantCulture);
                quote.AskPrices[level] = ReadDouble(query, "o3106OutBlock", $"offerho{suffix}");
                quote.BidPrices[level] = ReadDouble(query, "o3106OutBlock", $"bidho{suffix}");
                quote.AskSizes[level] = ReadLong(query, "o3106OutBlock", $"offerrem{suffix}");
                quote.BidSizes[level] = ReadLong(query, "o3106OutBlock", $"bidrem{suffix}");
            }
            QuoteUpdated?.Invoke(this, quote);
        }

        // 해외선물 관심종목 일괄 시세 조회
        private void ReceiveWatchlistQuotes(XingTrResponse query)
        {
            var quotes = new List<OFutureWatchlistQuote>();
            var count = Math.Max(0, query.GetBlockCount("o3107OutBlock"));
            for (var i = 0; i < count; i++)
            {
                quotes.Add(new OFutureWatchlistQuote
                {
                    Symbol = ReadString(query, "o3107OutBlock", "symbol", i),
                    Name = ReadString(query, "o3107OutBlock", "symbolname", i),
                    Price = ReadDouble(query, "o3107OutBlock", "price", i),
                    Sign = ReadString(query, "o3107OutBlock", "sign", i),
                    Change = ReadDouble(query, "o3107OutBlock", "change", i),
                    ChangeRate = ReadDouble(query, "o3107OutBlock", "diff", i),
                    Volume = ReadLong(query, "o3107OutBlock", "volume", i),
                    PreviousClose = ReadDouble(query, "o3107OutBlock", "jnilclose", i),
                    Open = ReadDouble(query, "o3107OutBlock", "open", i),
                    High = ReadDouble(query, "o3107OutBlock", "high", i),
                    Low = ReadDouble(query, "o3107OutBlock", "low", i),
                    AskPrice = ReadDouble(query, "o3107OutBlock", "offerho1", i),
                    BidPrice = ReadDouble(query, "o3107OutBlock", "bidho1", i),
                    AskCount = ReadLong(query, "o3107OutBlock", "offercnt1", i),
                    BidCount = ReadLong(query, "o3107OutBlock", "bidcnt1", i),
                    AskSize = ReadLong(query, "o3107OutBlock", "offerrem1", i),
                    BidSize = ReadLong(query, "o3107OutBlock", "bidrem1", i),
                    TotalAskCount = ReadLong(query, "o3107OutBlock", "offercnt", i),
                    TotalBidCount = ReadLong(query, "o3107OutBlock", "bidcnt", i),
                    TotalAskSize = ReadLong(query, "o3107OutBlock", "offer", i),
                    TotalBidSize = ReadLong(query, "o3107OutBlock", "bid", i)
                });
            }
            var data = quotes.ToArray();
            lock (_watchlistQuotesLock) _watchlistQuotes = data;
            WatchlistQuotesUpdated?.Invoke(this, new OFutureWatchlistQuotesEventArgs(data));
        }

        // 해외선물차트 (일주월) 조회
        private void ReceiveChartData(XingTrResponse query, string requestedSymbol, string queryType, long generation,ChartOrigin? origin)
        {
            var symbol = ReadString(query, "o3108OutBlock", "shcode");
            if (symbol.Length == 0) symbol = requestedSymbol.Trim();
            if (!string.Equals(symbol, requestedSymbol.Trim(), StringComparison.OrdinalIgnoreCase)) return;
            var data = new List<OFutureChartData>();
            var count = Math.Max(0, query.GetBlockCount("o3108OutBlock1"));
            for (var i = 0; i < count; i++)
            {
                var bar = new OFutureChartData
                {
                    Symbol = symbol,
                    Date = query.GetFieldData("o3108OutBlock1", "date", i).Trim(),
                    Open = ReadDoubleOrNaN(query, "o3108OutBlock1", "open", i),
                    High = ReadDoubleOrNaN(query, "o3108OutBlock1", "high", i),
                    Low = ReadDoubleOrNaN(query, "o3108OutBlock1", "low", i),
                    Close = ReadDoubleOrNaN(query, "o3108OutBlock1", "close", i),
                    Volume = ReadLongOrSentinel(query, "o3108OutBlock1", "volume", i)
                };
                if (DateTime.TryParseExact(bar.Date, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
                    && bar.Volume >= 0 && double.IsFinite(bar.Open) && double.IsFinite(bar.High)
                    && double.IsFinite(bar.Low) && double.IsFinite(bar.Close)
                    && bar.High >= Math.Max(bar.Open, bar.Close) && bar.Low <= Math.Min(bar.Open, bar.Close))
                    data.Add(bar);
            }
            if (origin!=null && ReadString(query,"o3108OutBlock","shcode")==symbol)
            {
                var end=ReadString(query,"o3108OutBlock","mk_etime");
                MarketData?.RecordFuturePage(origin,ChartContract(symbol),1440,query.ReceivedAtUtc,
                    data.Select(b=>(b.Symbol,b.Date,end,b.Open,b.High,b.Low,b.Close,b.Volume)));
            }
            if (queryType == "0" && generation != 0)
                _charts.AddOrUpdate(symbol, data, (_, previous) => previous.Concat(data)
                    .GroupBy(bar => bar.Date, StringComparer.Ordinal).Select(group => group.Last())
                    .OrderBy(bar => bar.Date, StringComparer.Ordinal).ToArray());
            else
                _charts[symbol] = data;
            ChartDataUpdated?.Invoke(this, new OFutureChartDataEventArgs(symbol, data)
            {
                QueryType = queryType,
                RequestGeneration = generation
            });
        }

        private static OFutureContract ReadContract(XingTrResponse query, string block, int index)
        {
            string Field(string name) => query.GetFieldData(block, name, index).Trim();
            var contract = new OFutureContract
            {
                Symbol = Field("Symbol"),
                Name = Field("SymbolNm"),
                BaseProductCode = Field("BscGdsCd"),
                BaseProductName = Field("BscGdsNm"),
                ExchangeCode = Field("ExchCd"),
                ExchangeName = Field("ExchNm"),
                CurrencyCode = Field("CrncyCd"),
                ProductCode = Field("GdsCd"),
                MaturityYear = Field("LstngYr"),
                MaturityMonth = Field("LstngM"),
                ApplicationDate = Field("ApplDate"),
                TickSize = ParseDouble(Field("UntPrc")),
                TickValue = ParseDouble(Field("MnChgAmt")),
                ContractValue = ParseDouble(Field("CtrtPrAmt")),
                OpeningMargin = ParseDouble(Field("OpngMgn")),
                MaintenanceMargin = ParseDouble(Field("MntncMgn"))
            };
            return contract;
        }

        private static string ReadString(XingTrResponse query, string block, string field, int index = 0)
            => query.GetFieldData(block, field, index).Trim();
        private static bool IsValidMinuteChartData(OFutureMinuteChartData bar)
            => DateTime.TryParseExact(bar.Date, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
                && DateTime.TryParseExact(bar.Time, "HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
                && bar.Volume >= 0 && double.IsFinite(bar.Open) && double.IsFinite(bar.High)
                && double.IsFinite(bar.Low) && double.IsFinite(bar.Close)
                && bar.High >= Math.Max(bar.Open, bar.Close) && bar.Low <= Math.Min(bar.Open, bar.Close);
        private static double ReadDouble(XingTrResponse query, string block, string field, int index = 0)
            => ParseDouble(ReadString(query, block, field, index));
        private static long ReadLong(XingTrResponse query, string block, string field, int index = 0)
            => long.TryParse(ReadString(query, block, field, index), NumberStyles.Any, CultureInfo.InvariantCulture, out var value) ? value : 0;
        private static double ReadDoubleOrNaN(XingTrResponse query, string block, string field, int index = 0)
            => double.TryParse(ReadString(query, block, field, index), NumberStyles.Any, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value)
                ? value : double.NaN;
        private static long ReadLongOrSentinel(XingTrResponse query, string block, string field, int index = 0)
            => long.TryParse(ReadString(query, block, field, index), NumberStyles.Any, CultureInfo.InvariantCulture, out var value) && value >= 0
                ? value : -1;
        private static double ParseDouble(string value)
            => double.TryParse(value, NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0d;
    }
}
