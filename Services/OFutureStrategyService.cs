using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using DumbTrader.Models;
using Microsoft.EntityFrameworkCore;

namespace DumbTrader.Services
{
    /// <summary>해외선물의 사용자 전략 신호를 Roslyn 스크립트로 계산한다. 이 서비스는 주문을 제출하지 않는다.</summary>
    public sealed class OFutureStrategyService
    {
        private sealed record SavedStrategy(string Symbol, string MainStrategyPath,
            string SellStrategyPath = "", string BuyStrategyPath = "");

        private readonly IDbContextFactory<DumbTraderDbContext> _dbFactory;
        private readonly OFutureDataService? _oFutureDataService;
        private readonly LoggingService _loggingService;
        private readonly MarketReadState? _marketReadState;
        private readonly RoslynScriptRunner _scriptRunner = new();
        private readonly string _configPath;
        private readonly Dictionary<string, OFutureStrategyAssignment> _assignments = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, SavedStrategy> _savedStrategies = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _assignmentsLock = new();
        private readonly ConcurrentDictionary<string, byte> _runningSymbols = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, Dictionary<string, object>> _liveContexts = new(StringComparer.OrdinalIgnoreCase);

        public ObservableCollection<OFutureStrategyAssignment> StrategyContracts { get; } = new();
        public event EventHandler<OFutureStrategySignalEventArgs>? StrategySignalUpdated;
        public event EventHandler? StrategyConfigurationUpdated;

        public OFutureStrategyService(
            IDbContextFactory<DumbTraderDbContext> dbFactory,
            OFutureDataService oFutureDataService,
            LoggingService loggingService, MarketReadState? marketReadState = null)
            : this(dbFactory, loggingService)
        {
            _oFutureDataService = oFutureDataService;
            _marketReadState = marketReadState;
            LoadConfig();
            SynchronizeWatchlist();
            _oFutureDataService.WatchlistUpdated += OnWatchlistUpdated;
        }

        internal OFutureStrategyService(IDbContextFactory<DumbTraderDbContext> dbFactory, LoggingService loggingService)
        {
            _dbFactory = dbFactory;
            _loggingService = loggingService;
            _configPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ofuture_strategy_config.json");
        }

        public OFutureStrategyAssignment? FindAssignment(string symbol)
        {
            lock (_assignmentsLock)
                return _assignments.TryGetValue(symbol, out var assignment) ? assignment : null;
        }

        public string GetLiveStrategyStatus(string symbol)
        {
            var assignment = FindAssignment(symbol);
            if (assignment is null)
                return "전략 설정 없음 · 상세 화면의 ‘전략’에서 주전략을 선택하세요";
            if (string.IsNullOrWhiteSpace(assignment.MainStrategyPath))
                return "전략 미설정 · 상세 화면의 ‘전략’에서 주전략을 선택하세요";
            if (SupervisorCatalog.TryLoadDefault() is { } supCatalog &&
                supCatalog.TryGetBySimulationFile(assignment.MainStrategyPath, out var supStrategy))
                return $"AI 카탈로그 전략 준비됨: {supStrategy.Label} · {supStrategy.IntervalMinutes}분봉 (시뮬레이션 및 AI 운용 호환)";
            if (ResolveMainScriptPath(assignment.MainStrategyPath) is null)
                return $"전략 파일을 찾을 수 없음: {assignment.MainStrategyPath}";
            if (GetStrategyContractMismatch(assignment) is { } mismatch) return mismatch;
            if (CompletedBarInterval(assignment) is { } interval)
                return $"전략 준비됨: {assignment.MainStrategyPath} · {(interval == 0 ? "일봉" : $"{interval}분봉")} 확정 대기 · 페이퍼 전용";
            return $"전략 준비됨: {assignment.MainStrategyPath} · OVC 신호 대기 · 주문 미전송";
        }

        public void SaveConfig()
        {
            try
            {
                List<SavedStrategy> saved;
                lock (_assignmentsLock)
                {
                    saved = _assignments.Values
                        .Select(item => new SavedStrategy(item.Contract.Symbol, item.MainStrategyPath,
                            item.SellStrategyPath, item.BuyStrategyPath))
                        .ToList();
                    _savedStrategies.Clear();
                    foreach (var item in saved) _savedStrategies[item.Symbol] = item;
                }
                File.WriteAllText(_configPath, JsonSerializer.Serialize(saved, new JsonSerializerOptions { WriteIndented = true }));
                StrategyConfigurationUpdated?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                _loggingService.Log($"해외선물 전략 설정 저장 오류: {ex.Message}");
            }
        }

        public async Task<StrategyExecutionResult?> RunOnLiveDataAsync(
            OFutureRealData realData, long requestGeneration = 0, CancellationToken cancellationToken = default)
        {
            if (realData is null || string.IsNullOrWhiteSpace(realData.Symbol)) return null;
            var assignment = FindAssignment(realData.Symbol);
            if (assignment is null || string.IsNullOrWhiteSpace(assignment.MainStrategyPath)) return null;
            if (NamedCompletedBarStrategy(assignment.MainStrategyPath) is not null) return null;
            if (SupervisorCatalog.IsSimulationFileName(assignment.MainStrategyPath, out _)) return null;
            if (!_runningSymbols.TryAdd(realData.Symbol, 0)) return null;

            try
            {
                var scriptPath = ResolveMainScriptPath(assignment.MainStrategyPath);
                if (scriptPath is null)
                    return PublishFailure(realData, assignment.Contract.Name, "선택한 해외선물 전략 파일을 찾을 수 없습니다.", requestGeneration);

                var code = await File.ReadAllTextAsync(scriptPath, cancellationToken).ConfigureAwait(false);
                await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
                var context = _liveContexts.GetOrAdd(realData.Symbol, _ => new Dictionary<string, object>());
                var result = await RunMainScriptAsync(code, assignment.Contract, realData, db, context,
                    isSimulation: false, seedMoney: 0, cancellationToken: cancellationToken).ConfigureAwait(false);
                if (result.MainResult is { Success: true, Message: "BUY" or "SELL" or "HOLD" } signal)
                {
                    if (signal.Message is "BUY" or "SELL")
                        _marketReadState?.RecordSignal("OFuture", realData.Symbol, "live", signal.Message, signal.Count,
                            RoslynScriptRunner.ComputeHash(code), DateTimeOffset.UtcNow);
                    var hasTimestamp = DateTime.TryParseExact(realData.OverseasDate + realData.TradeTime,
                        "yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.None, out var timestamp);
                    RaiseSignalUpdated(new OFutureStrategySignalEventArgs(
                        realData.Symbol, assignment.Contract.Name, signal.Message, signal.Count, realData.ReceivedAtUtc,
                        requestGeneration: requestGeneration)
                    {
                        ChartTrace = hasTimestamp && signal.Traces is { Count: > 0 }
                            ? new(realData.Symbol, assignment.MainStrategyPath, timestamp, signal.Traces.ToArray())
                            : null,
                        ChartEvent = signal.Message is "BUY" or "SELL" && hasTimestamp
                            ? new OFutureChartEvent(Guid.NewGuid(), timestamp, realData.Price, signal.Count,
                                signal.Message, OFutureChartEventKind.Signal, realData.Symbol,
                                assignment.MainStrategyPath, "실시간", Detail: "주문 미전송")
                            : null
                    });
                    _loggingService.LogFutureStrategyResult(realData.Symbol, Path.GetFileName(scriptPath),
                        "실시간 틱", signal.Message, signal.Count);
                }
                else
                {
                    var message = result.MainResult?.Message ?? result.Action;
                    _loggingService.Log($"해외선물 전략 실행 실패 ({realData.Symbol}): {message}");
                    RaiseSignalUpdated(new OFutureStrategySignalEventArgs(
                        realData.Symbol, assignment.Contract.Name, "ERROR", 0, realData.ReceivedAtUtc, message,
                        requestGeneration));
                }
                return result;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return Failed("해외선물 전략 실행이 취소되었습니다.");
            }
            catch (Exception ex)
            {
                _loggingService.Log($"해외선물 전략 실행 오류 ({realData.Symbol}): {ex.Message}");
                return PublishFailure(realData, assignment.Contract.Name, ex.Message, requestGeneration);
            }
            finally
            {
                _runningSymbols.TryRemove(realData.Symbol, out _);
            }
        }

        public async Task<string> LoadMainScriptAsync(
            OFutureStrategyAssignment assignment, CancellationToken cancellationToken = default)
        {
            var path = ResolveMainScriptPath(assignment.MainStrategyPath);
            if (path is null) throw new InvalidOperationException("주전략 스크립트를 선택하세요.");
            return await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        }

        internal async Task<string?> LoadSideScriptAsync(string fileName, string side, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(fileName)) return null;
            var path = ResolveScriptPath(fileName, side);
            if (path is null)
                throw new InvalidOperationException($"{(side == "buy" ? "매수" : "매도")}전략 파일을 찾을 수 없습니다: {fileName}");
            return await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        }

        public Task<StrategyExecutionResult> RunSimulationStepAsync(
            string scriptCode,
            OFutureContract contract,
            OFutureRealData bar,
            DumbTraderDbContext dbContext,
            Dictionary<string, object> simulationContext,
            double capital,
            string positionSide,
            long positionQuantity,
            CancellationToken cancellationToken = default)
            => RunSimulationStepAsync(scriptCode, null, null, contract, bar, dbContext, simulationContext,
                capital, positionSide, positionQuantity, cancellationToken);

        internal async Task<StrategyExecutionResult> RunSimulationStepAsync(
            string mainCode, string? buyCode, string? sellCode, OFutureContract contract, OFutureRealData bar,
            DumbTraderDbContext db, Dictionary<string, object> context, double capital, string positionSide,
            long positionQuantity, CancellationToken cancellationToken)
        {
            var globals = CreateGlobals(contract, bar, db, context, true, capital, positionSide, positionQuantity);
            var execution = await RunMainScriptAsync(mainCode, globals, false, cancellationToken).ConfigureAwait(false);
            if (execution.MainResult is not { Success: true, Message: "BUY" or "SELL" } signal)
                return execution;
            var sideCode = signal.Message == "BUY" ? buyCode : sellCode;
            if (sideCode is null) return execution;

            globals.MainSignal = signal;
            var value = await _scriptRunner.RunScriptAsync(sideCode, globals, TimeSpan.FromSeconds(20), cancellationToken)
                .ConfigureAwait(false);
            if (value is not ScriptResult sideResult)
                throw new InvalidOperationException("해외선물 매수·매도전략이 ScriptResult를 반환하지 않았습니다.");
            if (sideResult.Success && sideResult.Message != signal.Message && sideResult.Message != "HOLD")
                throw new InvalidOperationException($"{signal.Message} 보조전략이 지원하지 않는 신호를 반환했습니다: {sideResult.Message}");
            return execution with { Success = sideResult.Success && sideResult.Message == signal.Message, OrderResult = sideResult };
        }

        public void ResetLiveContext(string symbol) => _liveContexts.TryRemove(symbol, out _);

        internal static int? CompletedBarInterval(OFutureStrategyAssignment assignment)
        {
            if (NamedCompletedBarStrategy(assignment.MainStrategyPath) is { } strategy
                && string.Equals(strategy.Symbol, assignment.Contract.Symbol, StringComparison.OrdinalIgnoreCase))
                return strategy.Interval;
            return null;
        }

        internal static string? GetStrategyContractMismatch(OFutureStrategyAssignment assignment)
        {
            if (NamedCompletedBarStrategy(assignment.MainStrategyPath) is { } strategy
                && !string.Equals(strategy.Symbol, assignment.Contract.Symbol, StringComparison.OrdinalIgnoreCase))
                return $"{assignment.MainStrategyPath}은(는) {strategy.Symbol} 전용입니다. {assignment.Contract.Symbol}에 맞는 주전략을 선택하세요.";
            return null;
        }

        private static (string Symbol, int Interval)? NamedCompletedBarStrategy(string path)
        {
            if (!string.Equals(Path.GetExtension(path), ".cs", StringComparison.OrdinalIgnoreCase)) return null;
            if (StrategySourceFiles.Installed.FindFutureMain(path) is { Details: var details })
                return (details.Symbol, details.IntervalMinutes);
            var name = Path.GetFileNameWithoutExtension(path);
            var separator = name.IndexOf('_');
            if (separator < 0 || separator == name.Length - 1) return null;
            var symbol = name[(separator + 1)..];
            if (name.StartsWith("daily_", StringComparison.OrdinalIgnoreCase)) return (symbol, 0);
            if (name.StartsWith("minute10_", StringComparison.OrdinalIgnoreCase)) return (symbol, 10);
            return null;
        }

        internal Task<StrategyExecutionResult> RunCompletedBarAsync(
            string code, OFutureContract contract, StrategyBar bar, int interval,
            DumbTraderDbContext db, Dictionary<string, object> context, double capital, long position,
            CancellationToken cancellationToken)
        {
            var data = new OFutureRealData
            {
                Symbol = contract.Symbol,
                OverseasDate = bar.Time.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture),
                TradeTime = bar.Time.ToString("HHmmss", System.Globalization.CultureInfo.InvariantCulture),
                Open = bar.Open, High = bar.High, Low = bar.Low, Price = bar.Close,
                TradeQuantity = bar.Volume, TotalQuantity = bar.Volume
            };
            return RunMainScriptAsync(code, contract, data, db, context, false, capital, cancellationToken,
                position > 0 ? "LONG" : position < 0 ? "SHORT" : "FLAT", Math.Abs(position),
                offload: false, completedBarInterval: interval);
        }

        internal Task<DumbTraderDbContext> CreateBarContextAsync(CancellationToken cancellationToken) =>
            _dbFactory.CreateDbContextAsync(cancellationToken);

        internal void LogCompletedBarResult(OFutureStrategyAssignment assignment, int interval, DateTime timestamp,
            StrategyExecutionResult result, string sourceHash, DateTimeOffset observedAtUtc)
        {
            var evaluation = interval == 0 ? $"일봉 {timestamp:yyyy-MM-dd}" : $"{interval}분봉 {timestamp:yyyy-MM-dd HH:mm}";
            _loggingService.LogFutureStrategyResult(assignment.Contract.Symbol, assignment.MainStrategyPath,
                $"{evaluation} · 페이퍼", result.Action, result.MainResult?.Count ?? 0);
            if (result.Action is "BUY" or "SELL")
                _marketReadState?.RecordSignal("OFuture", assignment.Contract.Symbol, "paper", result.Action,
                    result.MainResult?.Count ?? 0, sourceHash, observedAtUtc);
        }

        private Task<StrategyExecutionResult> RunMainScriptAsync(
            string code,
            OFutureContract contract,
            OFutureRealData realData,
            DumbTraderDbContext dbContext,
            Dictionary<string, object> context,
            bool isSimulation,
            double seedMoney,
            CancellationToken cancellationToken,
            string positionSide = "FLAT",
            long positionQuantity = 0,
            bool offload = true,
            int? completedBarInterval = null)
            => RunMainScriptAsync(code, CreateGlobals(contract, realData, dbContext, context, isSimulation,
                seedMoney, positionSide, positionQuantity, completedBarInterval), offload, cancellationToken);

        private OFutureStrategyGlobals CreateGlobals(OFutureContract contract, OFutureRealData realData,
            DumbTraderDbContext dbContext, Dictionary<string, object> context, bool isSimulation,
            double seedMoney, string positionSide, long positionQuantity, int? completedBarInterval = null)
            => new()
            {
                Contract = contract,
                RealData = realData,
                DbContext = dbContext,
                Logging = _loggingService,
                IsSimulation = isSimulation,
                CompletedBarIntervalMinutes = completedBarInterval ?? realData.SimulationIntervalMinutes,
                SeedMoney = seedMoney,
                SimulationDate = ParseDate(realData),
                PositionSide = positionSide,
                PositionQuantity = positionQuantity,
                Context = context
            };

        private async Task<StrategyExecutionResult> RunMainScriptAsync(string code, OFutureStrategyGlobals globals,
            bool offload, CancellationToken cancellationToken)
        {
            var timeout = TimeSpan.FromSeconds(offload ? 5 : 20);
            var scriptValue = offload
                ? await Task.Run(() => _scriptRunner.RunScriptAsync(code, globals, timeout, cancellationToken),
                    cancellationToken).ConfigureAwait(false)
                : await _scriptRunner.RunScriptAsync(code, globals, timeout, cancellationToken).ConfigureAwait(false);
            if (scriptValue is not ScriptResult scriptResult)
                return Failed("해외선물 주전략이 ScriptResult를 반환하지 않았습니다.");
            if (scriptResult.Success && scriptResult.Message is not ("BUY" or "SELL" or "HOLD"))
                return Failed($"지원하지 않는 전략 신호입니다: {scriptResult.Message}");
            return new StrategyExecutionResult(scriptResult.Success, scriptResult.Message, scriptResult, null);
        }

        private static string? ResolveMainScriptPath(string fileName) => ResolveScriptPath(fileName, "main");

        private static string? ResolveScriptPath(string fileName, string kind)
        {
            if (string.IsNullOrWhiteSpace(fileName) || Path.GetFileName(fileName) != fileName
                || !string.Equals(Path.GetExtension(fileName), ".cs", StringComparison.OrdinalIgnoreCase))
                return null;
            if (kind == "main" && StrategySourceFiles.Installed.FindFutureMain(fileName) is { } generated)
                return generated.Path;
            if (kind == "main" && SupervisorCatalog.TryLoadDefault() is { } catalog &&
                catalog.TryGetBySimulationFile(fileName, out var sup))
                return catalog.FullScriptPath(sup);
            var path = Path.Combine(AppContext.BaseDirectory, "strategy", "ofuture", kind, fileName);
            return File.Exists(path) ? path : null;
        }

        private void LoadConfig()
        {
            if (!File.Exists(_configPath)) return;
            try
            {
                var saved = JsonSerializer.Deserialize<List<SavedStrategy>>(File.ReadAllText(_configPath));
                if (saved is null) return;
                foreach (var item in saved.Where(item => !string.IsNullOrWhiteSpace(item.Symbol)))
                    _savedStrategies[item.Symbol] = item;
            }
            catch (Exception ex)
            {
                _loggingService.Log($"해외선물 전략 설정 로드 오류: {ex.Message}");
            }
        }

        private void OnWatchlistUpdated(object? sender, EventArgs e) => SynchronizeWatchlist();

        private void SynchronizeWatchlist()
        {
            if (_oFutureDataService is null) return;
            var watchlist = _oFutureDataService.Watchlist;
            void Update()
            {
                lock (_assignmentsLock)
                {
                    var symbols = watchlist.Select(item => item.Symbol).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    foreach (var symbol in _assignments.Keys.Where(symbol => !symbols.Contains(symbol)).ToArray())
                    {
                        var removed = _assignments[symbol];
                        _assignments.Remove(symbol);
                        _liveContexts.TryRemove(symbol, out _);
                        StrategyContracts.Remove(removed);
                    }

                    foreach (var contract in watchlist)
                    {
                        if (_assignments.TryGetValue(contract.Symbol, out var current))
                        {
                            current.Contract = contract;
                            continue;
                        }

                        var saved = _savedStrategies.GetValueOrDefault(contract.Symbol);
                        var assignment = new OFutureStrategyAssignment
                        {
                            Contract = contract,
                            MainStrategyPath = saved?.MainStrategyPath ?? string.Empty,
                            SellStrategyPath = saved?.SellStrategyPath ?? string.Empty,
                            BuyStrategyPath = saved?.BuyStrategyPath ?? string.Empty
                        };
                        _assignments[contract.Symbol] = assignment;
                        StrategyContracts.Add(assignment);
                    }
                }
            }

            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher is null || dispatcher.CheckAccess()) Update();
            else _ = dispatcher.BeginInvoke(Update);
        }

        private static DateTime ParseDate(OFutureRealData data)
        {
            if (DateTime.TryParseExact(data.KoreaDate, "yyyyMMdd", null,
                    System.Globalization.DateTimeStyles.None, out var date)) return date.Date;
            if (DateTime.TryParseExact(data.OverseasDate, "yyyyMMdd", null,
                    System.Globalization.DateTimeStyles.None, out date)) return date.Date;
            return data.ReceivedAtUtc.Date;
        }

        private static StrategyExecutionResult Failed(string message)
            => new(false, message, null, null);

        private StrategyExecutionResult PublishFailure(
            OFutureRealData data, string contractName, string message, long requestGeneration)
        {
            RaiseSignalUpdated(new OFutureStrategySignalEventArgs(
                data.Symbol, contractName, "ERROR", 0, data.ReceivedAtUtc, message, requestGeneration));
            return Failed(message);
        }

        private void RaiseSignalUpdated(OFutureStrategySignalEventArgs args)
        {
            try { StrategySignalUpdated?.Invoke(this, args); }
            catch (Exception ex) { _loggingService.Log($"해외선물 전략 신호 화면 반영 오류: {ex.Message}"); }
        }
    }
}
