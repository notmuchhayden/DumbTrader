using System.Globalization;
using DumbTrader.Models;
using Microsoft.EntityFrameworkCore;

namespace DumbTrader.Services
{
    public sealed class SimulationService
    {
        internal MarketDataService? MarketData { get; init; }
        private readonly IDbContextFactory<DumbTraderDbContext> _dbFactory;
        private readonly StrategyService _strategyService;
        private readonly LoggingService _loggingService;
        private readonly ExecutionLedgerArchive? _archive;
        private readonly StrategyCandidateRepository? _settings;
        private readonly SupervisorCatalog? _supervisorCatalog;
        private readonly SupervisorStore? _supervisorStore;

        public SimulationService(
            IDbContextFactory<DumbTraderDbContext> dbFactory,
            StrategyService strategyService,
            LoggingService loggingService,
            ExecutionLedgerArchive? archive = null,
            StrategyCandidateRepository? settings = null)
            : this(dbFactory, strategyService, loggingService, archive, settings, null, null)
        {
        }

        internal SimulationService(
            IDbContextFactory<DumbTraderDbContext> dbFactory,
            StrategyService strategyService,
            LoggingService loggingService,
            ExecutionLedgerArchive? archive,
            StrategyCandidateRepository? settings,
            SupervisorCatalog? supervisorCatalog,
            SupervisorStore? supervisorStore)
        {
            _dbFactory = dbFactory;
            _strategyService = strategyService;
            _loggingService = loggingService;
            _archive = archive;
            _settings = settings;
            _supervisorCatalog = supervisorCatalog ?? SupervisorCatalog.TryLoadDefault();
            _supervisorStore = supervisorStore;
        }

        public async Task<SimulationRunResult?> RunAsync(
            StrategyStockInfo watchlist,
            int seedMoney,
            DateTime startDate,
            CancellationToken cancellationToken = default)
        {
            if (watchlist?.Stock == null)
                return null;

            var shcode = watchlist.Stock.shcode;
            if (string.IsNullOrWhiteSpace(shcode))
                return null;

            _loggingService.Log($"시뮬레이션 시작: 종목코드={shcode}, 종목명={watchlist.Stock.hname}, 시작일={startDate:yyyy-MM-dd}, 초기자본={seedMoney}");

            var strategy = watchlist.Strategy;
            var assignment = new StrategyStockInfo
            {
                Stock = watchlist.Stock,
                Strategy = strategy is null ? null : new StrategyInfo
                {
                    MainStrategyPath = strategy.MainStrategyPath
                }
            };

            using var dbContext = _dbFactory.CreateDbContext();

            string startDateKey = startDate.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            var mode=MarketData?.Mode("Stock","SIM") ?? MarketMode.Legacy;
            var chartItems = await LocalMarketReader.StockDays(dbContext,shcode,mode==MarketMode.Legacy ? startDateKey : null)
                .OrderBy(x => x.date).ToListAsync(cancellationToken);
            SignalWindow.Bar[]? prior=null;
            if (mode!=MarketMode.Legacy)
            {
                try
                {
                    chartItems=await MarketData!.SimulationDaysAsync(watchlist.Stock,chartItems,mode,cancellationToken);
                }
                catch (Exception ex) when (mode==MarketMode.Compare && ex is not OperationCanceledException)
                {
                    System.Diagnostics.Trace.TraceWarning("주식 시뮬레이션 입력 대조 실패 {0}",ex.GetType().Name);
                }
                if (mode==MarketMode.Enabled)
                    prior=chartItems.Where(b=>string.CompareOrdinal(b.date,startDateKey)<0)
                        .Select(b=>new SignalWindow.Bar(DateTime.TryParseExact(b.date,"yyyyMMdd",CultureInfo.InvariantCulture,
                            DateTimeStyles.None,out var d) ? d : default,b.open,b.high,b.low,b.close,b.jdiff_vol)).ToArray();
                chartItems=chartItems.Where(b=>string.CompareOrdinal(b.date,startDateKey)>=0).ToList();
            }

            return await Task.Run(() => RunSimulationAsync(assignment, chartItems, seedMoney, prior, cancellationToken), cancellationToken);
        }

        private async Task<SimulationRunResult> RunSimulationAsync(
            StrategyStockInfo watchlist,
            IReadOnlyList<StockChartData> chartItems,
            int seedMoney,
            SignalWindow.Bar[]? prior,
            CancellationToken cancellationToken)
        {
            if (seedMoney <= 0) throw new InvalidOperationException("시뮬레이션 자본금은 0보다 커야 합니다.");
            var options = _settings?.LoadOptions() ?? new StrategyEvolutionOptions();
            var instrument = MarketSnapshotBuilder.Stock(watchlist.Stock);
            var costs = options.StockCosts;
            var terms = _archive?.Terms(instrument) ?? [];
            const int stockMaxQuantity = int.MaxValue;
            var ledger = new StrategyLedger(instrument, costs, seedMoney, stockMaxQuantity);

            var mainPath = watchlist.Strategy?.MainStrategyPath ?? "";
            SupervisorStrategy? supervisorStrategy = null;
            string? supervisorSource = null;
            if (_supervisorCatalog is not null && _supervisorCatalog.TryGetBySimulationFile(mainPath, out var resolved))
            {
                supervisorStrategy = resolved;
                supervisorSource = _supervisorCatalog.ReadSource(resolved);
            }

            var manual = supervisorStrategy is null ? _strategyService.RiskStore.Current : null;
            var scripts = supervisorSource is not null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [mainPath] = supervisorSource }
                : _strategyService.CaptureScripts(watchlist.Strategy);
            var riskSettings = _supervisorStore?.LoadRiskSettings() ?? SupervisorRiskSettings.Default;

            var context = new Dictionary<string, object>();
            if (prior!=null) context[SignalWindow.WarmupKey]=prior;
            var runId = Guid.NewGuid();
            var events = new List<OFutureChartEvent>();
            var traces = new List<StrategyTraceFrame>();
            var orders = new List<ExecutionOrder>();
            var bars = new List<ExecutionBar>();
            var supervisorWindow = new List<SupervisorBar>(64);
            var asOf = DateTimeOffset.UtcNow;
            ExecutionOrder? pending = null;
            var isFund = watchlist.Stock.etfgubun == "1";

            foreach (var item in chartItems)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!MarketTime.TryTime(item.date, item.SessionOpen ?? "090000", out var open)
                    || !MarketTime.TryTime(item.date, item.SessionClose ?? "153000", out var close)
                    || !MarketTime.TryUtc(open, MarketTime.Seoul, out var openUtc)
                    || !MarketTime.TryUtc(close, MarketTime.Seoul, out var closeUtc) || closeUtc <= openUtc || closeUtc > asOf
                    || item.ReceivedAtUtc is { } received && (MarketReadState.AsUtc(received) < closeUtc || MarketReadState.AsUtc(received) > asOf)
                    || item.high < Math.Max(item.open, item.close) || item.low > Math.Min(item.open, item.close))
                    continue;
                var bar = new ExecutionBar(openUtc, closeUtc, item.open, item.high, item.low, item.close, item.jdiff_vol);
                bars.Add(bar);
                if (!BarExecution.Tradable(instrument, bar.Open, bar.Low, bar.Volume)) continue;
                var day = open.Date;
                var exited = false;
                if (pending is not null)
                {
                    var fill = BarExecution.Fill(ledger, instrument, costs, pending, bar, terms,
                        manual: manual, capital: seedMoney + ledger.Realized);
                    exited = fill.Before != 0 && fill.After == 0;
                    orders.Add(fill);
                    if (fill.Filled > 0)
                        events.Add(new(Guid.NewGuid(), day, bar.Open, fill.Filled, fill.Action,
                            fill.Before == 0 ? OFutureChartEventKind.Entry : OFutureChartEventKind.Exit,
                            instrument.Symbol, mainPath, "일봉 시가 추정", fill.SignalId)
                            { RunId = runId, IntervalMinutes = 0, PositionBefore = fill.Before, PositionAfter = fill.After });
                }
                pending = null;
                ledger.Mark(bar.Close);

                if (supervisorStrategy is not null && supervisorSource is not null)
                {
                    supervisorWindow.Add(new SupervisorBar(closeUtc, item.open, item.high, item.low, item.close, item.jdiff_vol));
                    if (supervisorWindow.Count > 80)
                        supervisorWindow.RemoveAt(0);

                    var tick = SupervisorOrderRules.StockTick(item.close, isFund);
                    var canEnterLong = supervisorStrategy.Directions.Contains("buy", StringComparer.Ordinal);
                    var input = new SupervisorScriptInput(
                        supervisorWindow.ToArray(),
                        item.close,
                        tick,
                        Math.Max(0, ledger.Position),
                        0,
                        Math.Max(0, ledger.Position),
                        0,
                        0,
                        0,
                        canEnterLong,
                        false)
                    {
                        Market = "Stock",
                        Symbol = instrument.Symbol
                    };

                    var supOrder = await _supervisorCatalog!.EvaluateSourceAsync(supervisorSource, input, cancellationToken).ConfigureAwait(false);
                    if (input.RecordedTraces.Count > 0)
                        traces.Add(new(instrument.Symbol, mainPath, day, input.RecordedTraces.ToArray()) { IntervalMinutes = 0 });
                    if (supOrder is null) continue;

                    var action = supOrder.Side == SupervisorOrderSide.Buy ? "BUY" : "SELL";
                    var qty = supOrder.Side == SupervisorOrderSide.Buy && ledger.Position == 0
                        ? PositionSizer.SizeSimulationEntry(instrument, seedMoney + ledger.Metrics.NetProfit, bar.Close, stockMaxQuantity, supOrder, riskSettings)
                        : Math.Max(1L, supOrder.Quantity);
                    if (qty <= 0) continue;
                    var signal = BarExecution.Signal(bar, instrument, action, (int)Math.Min(int.MaxValue, qty));
                    events.Add(new(signal.SignalId, day, bar.Close, signal.Requested, action, OFutureChartEventKind.Signal,
                        instrument.Symbol, mainPath, $"카탈로그 전략({supervisorStrategy.Label}) 종가 판단")
                        { RunId = runId, IntervalMinutes = 0 });
                    pending = signal;
                    continue;
                }

                context["HasPosition"] = ledger.Position != 0;
                context["PositionQuantity"] = ledger.Position;
                context["AvailableCapital"] = Math.Max(0.0, seedMoney + ledger.Realized);
                new ScriptRiskSettings(manual!, instrument, costs, seedMoney + ledger.Realized,
                    ledger.Position == 0 ? 0 : ledger.EntryPrice).Attach(context);
                var execution = _strategyService.RunSimulationStep(watchlist, CreateSimulationData(item), seedMoney, context, scripts);
                traces.AddRange(execution.ChartTraces(watchlist, day).Select(frame => frame with { IntervalMinutes = 0 }));
                var main = manual!.Decide(execution.MainResult ?? new(false, "HOLD", 0), ledger, instrument,
                    costs, seedMoney + ledger.Realized, bar.Close, exited);
                if (main.Message == "HOLD") continue;
                var legSignal = BarExecution.Signal(bar, instrument, main.Message, main.Count);
                events.Add(new(legSignal.SignalId, day, bar.Close, main.Count, main.Message, OFutureChartEventKind.Signal,
                    instrument.Symbol, mainPath, "일봉 종가 판단")
                    { RunId = runId, IntervalMinutes = 0 });
                pending = legSignal;
            }
            if (pending is not null) orders.Add(pending with { Before = ledger.Position, After = ledger.Position });
            var m = ledger.Metrics;
            var report = new ExecutionReport(runId, DateTimeOffset.UtcNow, "국내주식 상세", System.IO.Path.GetFileName(mainPath),
                BarExecution.Hash(scripts.Select(x => new { File = System.IO.Path.GetFileName(x.Key), Source = x.Value })),
                BarExecution.Hash(bars), manual?.Version ?? BarExecution.Version, instrument, costs, stockMaxQuantity, seedMoney,
                seedMoney + m.NetProfit, "UTC · 서울 거래 세션", bars.ToArray(), orders.ToArray()) { FeeTerms = terms };
            _archive?.Save(report);
            return new SimulationRunResult(instrument.Symbol, watchlist.Stock.hname, seedMoney, report.Final,
                m.NetProfit, m.Return, m.WinRate, m.Entries, m.Trades, m.Trades, m.HasPosition)
                { ChartBars = chartItems, ChartEvents = events.ToArray(), ChartTraces = traces.ToArray(), Ledger = report };
        }

        private static RealS3_K3_Data CreateSimulationData(StockChartData item)
        {
            return new RealS3_K3_Data
            {
                shcode = item.shcode,
                chetime = item.date,
                sign = item.sign,
                price = item.close,
                open = item.open,
                high = item.high,
                low = item.low,
                volume = item.jdiff_vol,
                value = item.value
            };
        }
    }
}
