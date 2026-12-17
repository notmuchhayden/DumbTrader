using System.Collections.ObjectModel;
using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using DumbTrader.Models;
using Microsoft.EntityFrameworkCore;

namespace DumbTrader.Services
{
    // 전략 실행에 필요한 전역 데이터와 서비스들을 담는 클래스
    public class StrategyGlobals
    {
        public ScriptRiskSettings Risk => ScriptRiskSettings.Find(Context) ?? ScriptRiskSettings.Unavailable;
        public StockInfo Stock { get; set; }
        public RealS3_K3_Data RealData { get; set; }
        public DumbTraderDbContext DbContext { get; set; }
        public LoggingService Logging { get; set; }
        public IStockDataService StockDataService { get; set; }
        public bool IsSimulation { get; set; }
        public int SeedMoney { get; set; }

        // 스크립트 컨텍스트 - 필요에 따라 스크립트 간 데이터 공유용으로 사용
        public Dictionary<string, object> Context { get; set; } = new();
    }

    // 주식 매매 전략을 관장하는 서비스
    public class StrategyService
    {
        private readonly IDbContextFactory<DumbTraderDbContext> _dbFactory;
        private readonly StockDataService _stockDataService;

        // 관심종목과 해당 전략 정보를 담는 리스트
        private ObservableCollection<StrategyStockInfo> _strategyStocks;
        public ObservableCollection<StrategyStockInfo> StrategyStocks => _strategyStocks;

        private readonly ConcurrentDictionary<string, Dictionary<string, object>> _liveContexts = new(StringComparer.Ordinal);

        private readonly ConcurrentDictionary<string, TickPaperSession> _paper = new(StringComparer.Ordinal);
        internal ManualRiskStore RiskStore { get; init; } = ManualRiskStore.Stock;
        private readonly StrategyCandidateRepository? _settings;
        private readonly ExecutionLedgerArchive? _archive;

        private (StrategyCosts, FeeTerm[]) PaperCosts(StrategyInstrument instrument)
        {
            var costs = _settings?.LoadOptions().StockCosts ?? new StrategyEvolutionOptions().StockCosts;
            StrategyEvolutionOptions.ValidateCosts(costs);
            return (costs, _archive?.Terms(instrument) ?? []);
        }

        // 설정 파일 경로
        private readonly string _configPath;

        // Roslyn 스크립트 실행기
        private readonly RoslynScriptRunner _scriptRunner;
        private readonly ConcurrentDictionary<string, byte> _runningStocks = new(StringComparer.Ordinal);
        
        private readonly LoggingService _loggingService;
        private readonly MarketReadState? _marketReadState;

        public StrategyService(IDbContextFactory<DumbTraderDbContext> dbFactory,
            LoggingService loggingService,
            StockDataService stockDataService, MarketReadState? marketReadState = null,
            StrategyCandidateRepository? settings = null, ExecutionLedgerArchive? archive = null)
        {
            _dbFactory = dbFactory;
            _loggingService = loggingService;
            _stockDataService = stockDataService;
            _marketReadState = marketReadState;
            _settings = settings;
            _archive = archive;

            _strategyStocks = new ObservableCollection<StrategyStockInfo>();
            _configPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "config.json");
            _scriptRunner = new RoslynScriptRunner();

            // 앱 시작 시 설정 파일에서 관심종목과 전략 정보 로드
            LoadConfig();
        }

        // 주어진 종목코드에 대해 해당 전략을 실행하는 메서드
        public bool Run(RealS3_K3_Data realData, bool isSimulation, int seedMoney)
        {
            return RunWithResult(realData, isSimulation, seedMoney).Success;
        }

        public StrategyExecutionResult RunWithResult(RealS3_K3_Data realData, bool isSimulation, int seedMoney)
        {
            if (realData == null)
                return FailedExecution();

            var shcode = realData.shcode;
            if (string.IsNullOrWhiteSpace(shcode))
                return FailedExecution();

            var item = _strategyStocks.FirstOrDefault(s => s.Stock?.shcode == shcode);
            if (item?.Strategy == null) return FailedExecution();
            if (isSimulation) return Execute(item, realData, true, seedMoney, new());
            return RunLiveStep(item, realData, seedMoney);
        }

        internal StrategyExecutionResult RunLiveStep(StrategyStockInfo item, RealS3_K3_Data realData, int seedMoney = 0)
        {
            if (TimeOnly.TryParseExact(realData.chetime, "HHmmss", out var time))
                return RunPaperStep(item, realData, StockMinuteBarStore.MarketNow.Date + time.ToTimeSpan()).Result;
            // Untimed inputs can provide indicators only. Never advance the paper ledger.
            var shcode = realData.shcode;
            if (!_runningStocks.TryAdd(shcode, 0))
            {
                return BusyExecution();
            }

            try
            {
                var raw = Execute(item, realData, false, seedMoney, _liveContexts.GetOrAdd(shcode, _ => new()));
                if (raw.MainResult is not { Success: true } signal) return raw;
                var observed = ManualRiskPolicy.ObserveOnly(signal);
                return raw with { Action = observed.Message, MainResult = observed };
            }
            finally { _runningStocks.TryRemove(shcode, out _); }
        }

        internal (StrategyExecutionResult Result, IReadOnlyList<OFutureChartEvent> Events) RunPaperStep(
            StrategyStockInfo item, RealS3_K3_Data tick, DateTime timestamp, long generation = 0)
        {
            var symbol = tick.shcode;
            if (string.IsNullOrWhiteSpace(symbol) || symbol != item.Stock.shcode || tick.price <= 0 ||
                tick.cvolume <= 0 || tick.InvalidCounters || string.IsNullOrWhiteSpace(item.Strategy?.MainStrategyPath))
                return (FailedExecution(), []);
            if (!_runningStocks.TryAdd(symbol, 0)) return (BusyExecution(), []);
            try
            {
                if (!_paper.TryGetValue(symbol, out var session) || !session.Current || session.Strategy != item.Strategy.MainStrategyPath)
                    _paper[symbol] = session = new TickPaperSession(MarketSnapshotBuilder.Stock(item.Stock),
                        item.Strategy.MainStrategyPath, RiskStore.Journal);
                var policy = RiskStore.Current;
                string? source = null;
                var at = new DateTimeOffset(DateTime.SpecifyKind(timestamp, DateTimeKind.Unspecified), TimeSpan.FromHours(9));
                var step = session.EvaluateAsync(tick.price, tick.cvolume, tick.volume, timestamp, at, generation, policy, PaperCosts,
                    (context, _, _) => Task.FromResult(Execute(item, tick, false, policy.StockPaperCapital, context,
                        capturePaperSource: code => source = code))).GetAwaiter().GetResult();
                foreach (var marker in step.Events)
                {
                    if (marker.Kind == OFutureChartEventKind.Signal && source is not null)
                        _marketReadState?.RecordSignal("Stock", symbol, "paper", marker.Action, marker.Quantity,
                            RoslynScriptRunner.ComputeHash(source), DateTimeOffset.UtcNow, marker.Id);
                    var kind = marker.Kind == OFutureChartEventKind.Signal ? "신호" : "체결";
                    _loggingService.Log($"[주식 페이퍼 {kind}] {symbol} · {marker.Action} {marker.Quantity}주 · {marker.Price:N0}원 · {marker.Detail}");
                }
                return step;
            }
            catch
            {
                // Never continue from a fill that failed to commit.
                _paper.TryRemove(symbol, out _);
                throw;
            }
            finally { _runningStocks.TryRemove(symbol, out _); }
        }

        internal Dictionary<string, string> CaptureScripts(StrategyInfo? strategy)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (strategy is null) return result;
            var path = GetScriptFullPath(strategy.MainStrategyPath, "stock");
            if (File.Exists(path)) result[path] = File.ReadAllText(path);
            return result;
        }

        internal StrategyExecutionResult RunSimulationStep(StrategyStockInfo item, RealS3_K3_Data bar,
            int seedMoney, Dictionary<string, object> context, Dictionary<string, string>? scripts = null)
            => Execute(item, bar, true, seedMoney, context, scripts);

        private StrategyExecutionResult Execute(StrategyStockInfo item, RealS3_K3_Data realData,
            bool isSimulation, int seedMoney, Dictionary<string, object> context, Dictionary<string, string>? scripts = null,
            Action<string>? capturePaperSource = null)
        {
            var shcode = realData.shcode;
            var scope = isSimulation ? "시뮬레이션" : "실시간";
            var stage = "주전략";
            var scriptName = string.Empty;
            try
            {
                if (item.Strategy == null)
                    return FailedExecution();

                var mainFullPath = GetScriptFullPath(item.Strategy.MainStrategyPath, "stock");
                if (string.IsNullOrEmpty(mainFullPath))
                    return FailedExecution();
                scriptName = Path.GetFileName(mainFullPath);
                if (!(scripts?.ContainsKey(mainFullPath) ?? File.Exists(mainFullPath)))
                {
                    LogStrategyProblem(shcode, $"[{scope}] 주전략 파일 없음 · {scriptName}");
                    return FailedExecution();
                }
                var authored = StrategySourceFiles.FindStockMain(mainFullPath);
                if (authored is not null && !string.Equals(authored.Details.Symbol, shcode, StringComparison.OrdinalIgnoreCase))
                {
                    LogStrategyProblem(shcode, $"[{scope}] {scriptName} · {authored.Details.Symbol} 전용 전략");
                    return FailedExecution();
                }

                using var dbContext = _dbFactory.CreateDbContext();
                var globals = new StrategyGlobals
                {
                    Stock = item.Stock, RealData = realData, DbContext = dbContext, Context = context,
                    StockDataService = _stockDataService, Logging = _loggingService,
                    IsSimulation = isSimulation, SeedMoney = seedMoney
                };
                var mainCode = scripts is null ? File.ReadAllText(mainFullPath) : scripts[mainFullPath];
                capturePaperSource?.Invoke(mainCode);
                var result = Task.Run(() => _scriptRunner.RunScriptAsync(mainCode, globals, TimeSpan.FromSeconds(5)))
                    .GetAwaiter().GetResult();

                if (result is not ScriptResult scriptResult)
                {
                    LogStrategyProblem(shcode, $"[{scope}] {scriptName} · 주전략이 ScriptResult를 반환하지 않았습니다.");
                    return FailedExecution();
                }

                if (!scriptResult.Success)
                {
                    LogStrategyProblem(shcode, $"[{scope}] {scriptName} · 주전략 실패 · {scriptResult.Message}");
                    return new StrategyExecutionResult(false, scriptResult.Message, scriptResult, null);
                }

                return new StrategyExecutionResult(scriptResult.Success, scriptResult.Message, scriptResult, null);
            }
            catch (Exception ex)
            {
                LogStrategyProblem(shcode, $"[{scope}] {stage} · {scriptName} · 시각 {realData.chetime} · {ex.GetType().Name}: {ex.Message}");
                return FailedExecution();
            }
        }

        private readonly ConcurrentDictionary<string, (string Message, DateTime LoggedAtUtc)> _lastStrategyProblem = new();

        private void LogStrategyProblem(string symbol, string message)
        {
            var now = DateTime.UtcNow;
            // Tick timestamps change even when the same script error is repeated.
            var fingerprint = System.Text.RegularExpressions.Regex.Replace(message, @" · 시각 \d+", "");
            if (_lastStrategyProblem.TryGetValue(symbol, out var previous) && previous.Message == fingerprint
                && now - previous.LoggedAtUtc < TimeSpan.FromSeconds(30)) return;
            _lastStrategyProblem[symbol] = (fingerprint, now);
            _loggingService.Log($"[주식 전략 오류] {symbol} · {message}");
        }

        public void ResetContext(string shcode)
        {
            _liveContexts.TryRemove(shcode, out _);
            _paper.TryRemove(shcode, out _);
        }

        private object? RunScript(string scriptPath, StrategyGlobals globals)
        {
            var task = Task.Run(() => _scriptRunner.RunScriptFromFileAsync(scriptPath, globals, TimeSpan.FromSeconds(5), CancellationToken.None));
            return task.GetAwaiter().GetResult();
        }

        private static StrategyExecutionResult FailedExecution()
        {
            return new StrategyExecutionResult(false, "NONE", null, null);
        }

        private static StrategyExecutionResult BusyExecution()
        {
            return new StrategyExecutionResult(false, "BUSY", null, null);
        }

        public void AddStock(StockInfo stock)
        {
            if (stock == null)
                return;

            if (!_strategyStocks.Any(s => s.Stock.shcode == stock.shcode))
            {
                _strategyStocks.Add(new StrategyStockInfo { Stock = stock });
                SaveConfig();
            }
        }

        public void RemoveStock(StockInfo stock)
        {
            if (stock == null)
                return;

            var toRemove = _strategyStocks.FirstOrDefault(s => s.Stock.shcode == stock.shcode);
            if (toRemove != null)
            {
                _strategyStocks.Remove(toRemove);
                ResetContext(stock.shcode);
                SaveConfig();
            }
        }

        public void LoadConfig()
        {
            if (File.Exists(_configPath))
            {
                try
                {
                    var json = File.ReadAllText(_configPath);
                    var list = JsonSerializer.Deserialize<List<StrategyStockInfo>>(json);

                    _strategyStocks.Clear();
                    _liveContexts.Clear();
                    _paper.Clear();
                    if (list != null)
                    {
                        foreach (var item in list)
                        {
                            if (SupervisorCatalog.IsSimulationFileName(item.Strategy?.MainStrategyPath, out _))
                                item.Strategy!.MainStrategyPath = string.Empty;
                            _strategyStocks.Add(item);
                        }
                    }
                }
                catch (Exception ex)
                {
                    _loggingService.Log($"설정 로드 오류: {ex.Message}");
                }
            }
        }

        public void SaveConfig()
        {
            try
            {
                var json = JsonSerializer.Serialize(_strategyStocks.ToList(), new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(_configPath, json);
            }
            catch (Exception ex)
            {
                _loggingService.Log($"설정 저장 오류: {ex.Message}");
            }
        }

        private string GetScriptFullPath(string scriptFile, string folderName)
        {
            if (string.IsNullOrWhiteSpace(scriptFile))
                return string.Empty;
            
            var relPath = Path.IsPathRooted(scriptFile) ? scriptFile : Path.Combine("strategy", folderName, scriptFile);
            return Path.IsPathRooted(relPath) ? relPath : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, relPath);
        }

        // 프로그램 시작시 관심종목의 데이터를 최신으로 업데이트
        public void UpdateLatestWatchlistData()
        {
            using var dbContext = _dbFactory.CreateDbContext();

            foreach (var item in _strategyStocks)
            {
                if (item.Stock != null)
                {
                    // DB 에서 가장 최근 데이터의 날짜 조회 (문자열 "yyyyMMdd" 형태)
                    var latestData = LocalMarketReader.StockDays(dbContext,item.Stock.shcode)
                        .OrderByDescending(x => x.date)
                        .FirstOrDefault();

                    DateTime sdate;
                    DateTime edate = DateTime.Today;

                    if (latestData != null && DateTime.TryParseExact(latestData.date, "yyyyMMdd", null, System.Globalization.DateTimeStyles.None, out var lastDate))
                    {
                        sdate = lastDate;
                    }
                    else
                    {
                        // 데이터가 아예 없으면 8년치 요청으로 기본 설정
                        sdate = edate.AddYears(-8);
                    }

                    // 최신 날짜가 오늘과 일치하면 스킵
                    if (sdate.Date >= edate.Date)
                        continue;

                    // 주말 제외 처리 로직 (공휴일은 별도 캘린더나 API 없이는 완벽히 거르기 어려우므로 주말만 거름)
                    // 시작일 부터 오늘까지 영업일이 있는지 체크
                    bool hasTradingDay = false;
                    for (DateTime date = sdate.Date; date <= edate.Date; date = date.AddDays(1))
                    {
                        if (date.DayOfWeek != DayOfWeek.Saturday && date.DayOfWeek != DayOfWeek.Sunday)
                        {
                            hasTradingDay = true;
                            break;
                        }
                    }

                    if (!hasTradingDay)
                        continue;

                    _stockDataService.RequestStockChartData(item.Stock.shcode, sdate, edate, XingRequestPriority.Background);
                }
            }
        }
    }
}
