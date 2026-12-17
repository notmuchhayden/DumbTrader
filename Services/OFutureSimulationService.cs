using System.Globalization;
using DumbTrader.Models;
using Microsoft.EntityFrameworkCore;

namespace DumbTrader.Services
{
    /// <summary>저장된 해외선물 봉과 사용자 전략으로 단일 계약의 현금결제 시뮬레이션을 수행한다.</summary>
    public sealed class OFutureSimulationService
    {
        private sealed record SimulationBar(
            string Date, string Time, double Open, double High, double Low, double Close, long Volume)
        {
            public DateTime Timestamp => DateTime.ParseExact(Date + Time, "yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        }

        internal MarketDataService? MarketData { get; init; }
        private readonly IDbContextFactory<DumbTraderDbContext> _dbFactory;
        private readonly OFutureStrategyService _strategyService;
        private readonly ExecutionLedgerArchive? _archive;
        private readonly StrategyCandidateRepository? _settings;
        private readonly SupervisorCatalog? _supervisorCatalog;
        private readonly SupervisorStore? _supervisorStore;

        public OFutureSimulationService(
            IDbContextFactory<DumbTraderDbContext> dbFactory,
            OFutureStrategyService strategyService,
            ExecutionLedgerArchive? archive = null,
            StrategyCandidateRepository? settings = null)
            : this(dbFactory, strategyService, archive, settings, null, null)
        {
        }

        internal OFutureSimulationService(
            IDbContextFactory<DumbTraderDbContext> dbFactory,
            OFutureStrategyService strategyService,
            ExecutionLedgerArchive? archive,
            StrategyCandidateRepository? settings,
            SupervisorCatalog? supervisorCatalog,
            SupervisorStore? supervisorStore)
        {
            _dbFactory = dbFactory;
            _strategyService = strategyService;
            _archive = archive;
            _settings = settings;
            _supervisorCatalog = supervisorCatalog ?? SupervisorCatalog.TryLoadDefault();
            _supervisorStore = supervisorStore;
        }

        public async Task<OFutureSimulationRunResult> RunAsync(
            OFutureStrategyAssignment assignment,
            double seedMoney,
            DateTime startDate,
            int intervalMinutes,
            int maxContracts,
            CancellationToken cancellationToken = default,
            StrategyCosts? costs = null)
        {
            ArgumentNullException.ThrowIfNull(assignment);
            var contract = assignment.Contract;
            if (string.IsNullOrWhiteSpace(contract.Symbol))
                throw new InvalidOperationException("해외선물 계약을 선택하세요.");
            if (string.IsNullOrWhiteSpace(assignment.MainStrategyPath))
                throw new InvalidOperationException("해외선물 주전략을 선택하세요.");
            if (!double.IsFinite(seedMoney) || seedMoney <= 0)
                throw new InvalidOperationException("시뮬레이션 자본금은 0보다 커야 합니다.");
            if (maxContracts is < 1 or > 1000)
                throw new InvalidOperationException("계약 수는 1~1000 범위여야 합니다.");
            if (intervalMinutes is not (0 or 1 or 5 or 10))
                throw new InvalidOperationException("시뮬레이션 주기는 일봉, 1분봉, 5분봉 또는 10분봉이어야 합니다.");
            if (OFutureStrategyService.GetStrategyContractMismatch(assignment) is { } mismatch)
                throw new InvalidOperationException(mismatch);
            if (OFutureStrategyService.CompletedBarInterval(assignment) is { } requiredInterval && requiredInterval != intervalMinutes)
                throw new InvalidOperationException($"{assignment.MainStrategyPath}의 시뮬레이션 주기를 {(requiredInterval == 0 ? "일봉" : $"{requiredInterval}분봉")}으로 선택하세요.");
            if (!double.IsFinite(contract.TickSize) || contract.TickSize <= 0
                || !double.IsFinite(contract.TickValue) || contract.TickValue <= 0
                || !double.IsFinite(contract.OpeningMargin) || contract.OpeningMargin <= 0)
                throw new InvalidOperationException("계약의 틱 크기·틱 가치·개시증거금이 없어 손익을 계산할 수 없습니다.");
            costs ??= _settings?.LoadOptions().Costs ?? new StrategyEvolutionOptions().Costs;
            StrategyEvolutionOptions.ValidateCosts(costs);

            var scriptCode = await _strategyService.LoadMainScriptAsync(assignment, cancellationToken).ConfigureAwait(false);
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            var mode=MarketData?.Mode("OFuture","SIM") ?? MarketMode.Legacy;
            List<SimulationBar> bars=mode==MarketMode.Enabled ? [] :
                await LoadBarsAsync(db, contract.Symbol, intervalMinutes, cancellationToken).ConfigureAwait(false);
            if (mode!=MarketMode.Legacy)
            {
                try
                {
                    var item=XingSupervisorBroker.FutureInstrument(contract) ??
                        throw new InvalidOperationException("해외선물 거래소·월물 확인이 필요합니다.");
                    var width=intervalMinutes==0 ? 1440 : intervalMinutes;
                    var rows=await MarketData!.SimulationBarsAsync(item,width,cancellationToken).ConfigureAwait(false);
                    var exchange=MarketTime.FutureZone(item.Exchange)!;
                    var verified=rows.Select(b=>
                    {
                        var local=TimeZoneInfo.ConvertTime(b.OpenUtc,exchange);
                        return new SimulationBar(local.ToString("yyyyMMdd",CultureInfo.InvariantCulture),
                            intervalMinutes==0 ? "000000" : local.ToString("HHmmss",CultureInfo.InvariantCulture),
                            (double)b.Open,(double)b.High,(double)b.Low,(double)b.Close,b.Volume);
                    }).Where(IsValid).ToList();
                    if (mode==MarketMode.Compare) MarketData.CompareSimulation(item,width,bars.SequenceEqual(verified));
                    else bars=verified;
                }
                catch (Exception ex) when (mode==MarketMode.Compare && ex is not OperationCanceledException)
                {
                    System.Diagnostics.Trace.TraceWarning("해외선물 시뮬레이션 입력 대조 실패 {0}",ex.GetType().Name);
                }
            }
            if (mode==MarketMode.Enabled && bars.Count==0)
                throw new InvalidOperationException("이 월물의 수신 시각과 거래소가 확인된 봉이 없습니다. 차트에서 먼저 조회하세요.");
            if (bars.Count == 0)
                throw new InvalidOperationException(intervalMinutes == 0
                    ? "저장된 일봉이 없습니다. 먼저 해외선물 차트 데이터를 조회하세요."
                    : $"저장된 {intervalMinutes}분봉이 없습니다. 먼저 대시보드에서 해당 주기를 조회하세요.");

            var firstTradingBar = bars.FirstOrDefault(bar => ParseDate(bar.Date) >= startDate.Date);
            if (firstTradingBar is null)
                throw new InvalidOperationException("선택한 시작일 이후의 저장 데이터가 없습니다.");

            var context = new Dictionary<string, object>();
            // The loop already processes every earlier bar for warm-up. Disallow
            // a second symbol-only read from the legacy tables on the first signal.
            if (mode==MarketMode.Enabled) context[SignalWindow.WarmupKey]=Array.Empty<SignalWindow.Bar>();
            var instrument = MarketSnapshotBuilder.Instrument(contract);
            var terms = _archive?.Terms(instrument) ?? [];
            var ledger = new StrategyLedger(instrument, costs, seedMoney, maxContracts);
            var chartBars = new List<OFutureChartBar>();
            var chartEvents = new List<OFutureChartEvent>();
            var chartTraces = new List<StrategyTraceFrame>();
            OFuturePriceGuide? priceGuide = null;
            var runId = Guid.NewGuid();
            OFutureChartEvent? pending = null;
            var strategy = assignment.MainStrategyPath;
            SupervisorStrategy? supervisorStrategy = null;
            if (_supervisorCatalog is not null && _supervisorCatalog.TryGetBySimulationFile(strategy, out var resolvedSup))
                supervisorStrategy = resolvedSup;
            var settings = _strategyService.RiskStore.Current;
            var manual = supervisorStrategy is null ? settings with { Contracts = Math.Min(settings.Contracts, maxContracts) } : null;
            var riskSettings = _supervisorStore?.LoadRiskSettings() ?? SupervisorRiskSettings.Default;
            var supervisorWindow = new List<SupervisorBar>(64);
            var replayBars = new List<ExecutionBar>();
            var orders = new List<ExecutionOrder>();
            var zone = MarketTime.FutureZone(contract.ExchangeCode);
            if (terms.Length > 0 && zone is null)
                throw new InvalidOperationException("날짜별 비용을 적용하려면 계약의 거래소 시간대가 필요합니다.");
            // Some older master rows lack a venue. Preserve chart wall time but never join it to a UTC quote.
            DateTimeOffset ChartTime(DateTime value) => zone is not null && MarketTime.TryUtc(value, zone, out var utc)
                ? utc : new DateTimeOffset(value, TimeSpan.Zero);
            ExecutionOrder? order = null;
            var barsProcessed = 0;
            DateTime? lastTradingDate = null;
            string Side() => ledger.Position > 0 ? "LONG" : ledger.Position < 0 ? "SHORT" : "FLAT";

            foreach (var bar in bars)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var barDate = ParseDate(bar.Date);
                var stamp = bar.Timestamp;
                var replayBar = new ExecutionBar(ChartTime(stamp), ChartTime(intervalMinutes == 0
                    ? stamp.AddDays(1) : stamp.AddMinutes(intervalMinutes)), bar.Open, bar.High, bar.Low, bar.Close, bar.Volume);
                if (barDate >= startDate.Date) replayBars.Add(replayBar);
                if (!BarExecution.Tradable(instrument, bar.Open, bar.Low, bar.Volume)) continue;
                var simData = CreateRealData(contract.Symbol, bar, intervalMinutes);

                // 종가에서 나온 신호는 다음 봉 시가에 체결해 같은 봉 종가를 미리 아는 편향을 줄인다.
                var exited = false;
                if (pending is not null && barDate >= startDate.Date)
                {
                    var before = ledger.Position;
                    var previousCosts = ledger.Metrics.TotalCosts;
                    var fill = BarExecution.Fill(ledger, instrument, costs, order!, replayBar, terms,
                        manual: manual, capital: seedMoney + ledger.Realized);
                    exited = fill.Before != 0 && fill.After == 0;
                    orders.Add(fill);
                    if (before != ledger.Position)
                    {
                        chartEvents.Add(new OFutureChartEvent(Guid.NewGuid(), bar.Timestamp, bar.Open,
                            Math.Abs(ledger.Position - before), pending.Action,
                            before == 0 ? OFutureChartEventKind.Entry : OFutureChartEventKind.Exit,
                            contract.Symbol, strategy, "모의", pending.Id,
                            $"체결 비용 {ledger.Metrics.TotalCosts - previousCosts:N2} {contract.CurrencyCode}")
                        {
                            RunId = runId, IntervalMinutes = intervalMinutes,
                            PositionBefore = before, PositionAfter = ledger.Position
                        });
                    }
                    else
                    {
                        chartEvents[^1] = pending with
                        {
                            Detail = pending.Quantity <= 0 ? "미체결 · 신호 수량이 0 이하"
                                : before == 0 ? "미체결 · 증거금 또는 비용 조건" : "미체결 · 동일 방향 포지션"
                        };
                    }
                }
                pending = null;

                var trading = barDate >= startDate.Date;
                if (supervisorStrategy is not null)
                {
                    supervisorWindow.Add(new SupervisorBar(
                        ChartTime(intervalMinutes == 0 ? stamp.AddDays(1) : stamp.AddMinutes(intervalMinutes)),
                        (decimal)bar.Open, (decimal)bar.High, (decimal)bar.Low, (decimal)bar.Close, bar.Volume));
                    if (supervisorWindow.Count > 80)
                        supervisorWindow.RemoveAt(0);

                    if (trading)
                    {
                        barsProcessed++;
                        ledger.Mark(bar.Close);
                        lastTradingDate = bar.Timestamp;
                        chartBars.Add(new OFutureChartBar(bar.Timestamp, bar.Open, bar.High, bar.Low, bar.Close, bar.Volume));

                        var canLong = supervisorStrategy.Directions.Contains("buy", StringComparer.Ordinal);
                        var canShort = supervisorStrategy.Directions.Contains("short", StringComparer.Ordinal);
                        var longQty = Math.Max(0L, ledger.Position);
                        var shortQty = Math.Max(0L, -ledger.Position);
                        var supInput = new SupervisorScriptInput(
                            supervisorWindow.ToArray(),
                            (decimal)bar.Close,
                            (decimal)contract.TickSize,
                            longQty,
                            shortQty,
                            longQty,
                            0,
                            0,
                            0,
                            canLong,
                            canShort)
                        {
                            Market = "OFuture",
                            Symbol = contract.Symbol
                        };

                        var supOrder = await _supervisorCatalog!.EvaluateSourceAsync(scriptCode, supInput, cancellationToken).ConfigureAwait(false);
                        if (supInput.RecordedTraces.Count > 0)
                            chartTraces.Add(new(contract.Symbol, strategy, bar.Timestamp, supInput.RecordedTraces.ToArray())
                                { IntervalMinutes = intervalMinutes });
                        if (supOrder is not null)
                        {
                            var action = supOrder.Side == SupervisorOrderSide.Buy ? "BUY" : "SELL";
                            var isEntry = SupervisorOrderRules.IsEntry(supInput, supOrder);
                            var quantity = isEntry
                                ? PositionSizer.SizeSimulationEntry(instrument, seedMoney + ledger.Metrics.NetProfit, bar.Close, maxContracts, supOrder, riskSettings)
                                : Math.Max(1L, supOrder.Quantity);
                            if (quantity <= 0) continue;
                            var signalOrder = BarExecution.Signal(replayBar, instrument, action, (int)Math.Min(int.MaxValue, quantity));
                            var signal = new OFutureChartEvent(signalOrder.SignalId, bar.Timestamp, bar.Close,
                                signalOrder.Requested, action, OFutureChartEventKind.Signal, contract.Symbol, strategy, "모의",
                                Detail: $"카탈로그({supervisorStrategy.Label})")
                            {
                                RunId = runId, IntervalMinutes = intervalMinutes
                            };
                            chartEvents.Add(signal);
                            order = signalOrder;
                            pending = signal;
                        }
                    }
                    continue;
                }

                new ScriptRiskSettings(manual!, instrument, costs, seedMoney + ledger.Realized,
                    ledger.Position == 0 ? 0 : ledger.EntryPrice).Attach(context);
                var execution = await _strategyService.RunSimulationStepAsync(
                    scriptCode,
                    contract, simData, db, context, seedMoney + ledger.Realized,
                    Side(), Math.Abs(ledger.Position), cancellationToken).ConfigureAwait(false);
                if (execution.MainResult is not { Success: true } main)
                    throw new InvalidOperationException($"전략 실행 실패 ({bar.Date} {bar.Time}): {execution.Action}");

                if (trading)
                {
                    if (main.FuturePriceLevels is { } levels)
                        priceGuide = new(levels, ledger.Position) { Strategy = strategy };
                    else if (priceGuide is not null)
                        priceGuide = priceGuide with { Position = ledger.Position };
                    barsProcessed++;
                    ledger.Mark(bar.Close);
                    lastTradingDate = bar.Timestamp;
                    chartBars.Add(new OFutureChartBar(bar.Timestamp, bar.Open, bar.High, bar.Low, bar.Close, bar.Volume));
                    if (main.Traces is { Count: > 0 } values)
                        chartTraces.Add(new(contract.Symbol, strategy, bar.Timestamp, values.ToArray())
                            { IntervalMinutes = intervalMinutes });
                    var decision = manual!.Decide(main, ledger, instrument, costs, seedMoney + ledger.Realized, bar.Close, exited);
                    if (decision.Message is "BUY" or "SELL")
                    {
                        var quantity = Math.Min(maxContracts, decision.Count);
                        var signalOrder = BarExecution.Signal(replayBar, instrument, decision.Message, quantity);
                        var signal = new OFutureChartEvent(signalOrder.SignalId, bar.Timestamp, bar.Close,
                            quantity, decision.Message, OFutureChartEventKind.Signal, contract.Symbol, strategy, "모의")
                        {
                            RunId = runId, IntervalMinutes = intervalMinutes
                        };
                        chartEvents.Add(signal);
                        order = signalOrder;
                        pending = signal;
                    }
                }
            }

            if (pending is not null)
            {
                chartEvents[^1] = pending with { Detail = "미체결 · 다음 봉 없음" };
                orders.Add(order! with { Before = ledger.Position, After = ledger.Position });
            }

            var metrics = ledger.Metrics;
            var sourceHash = RoslynScriptRunner.ComputeHash(scriptCode);
            var report = new ExecutionReport(runId, DateTimeOffset.UtcNow, "해외선물 상세", strategy,
                sourceHash, BarExecution.Hash(new { intervalMinutes, bars }),
                manual?.Version ?? BarExecution.Version, instrument, costs, maxContracts, seedMoney, seedMoney + metrics.NetProfit,
                (zone is null ? "거래소 현지 시각 · 시간대 미상" : "UTC · " + zone.Id)
                    + (intervalMinutes == 0 ? " · 일봉 날짜 경계 추정" : ""), replayBars.ToArray(), orders.ToArray()) { FeeTerms = terms };
            cancellationToken.ThrowIfCancellationRequested();
            _archive?.Save(report);
            return new OFutureSimulationRunResult(
                contract.Symbol,
                contract.Name,
                contract.CurrencyCode,
                intervalMinutes == 0 ? "일봉" : $"{intervalMinutes}분봉",
                seedMoney,
                seedMoney + metrics.NetProfit,
                metrics.NetProfit,
                metrics.Return,
                metrics.WinRate,
                metrics.Entries,
                metrics.Trades,
                metrics.Trades,
                metrics.HasPosition,
                Side(),
                Math.Abs(ledger.Position),
                barsProcessed,
                firstTradingBar.Timestamp,
                lastTradingDate ?? firstTradingBar.Timestamp)
            {
                Ledger = report,
                Metrics = metrics,
                IntervalMinutes = intervalMinutes,
                BuyFillCount = orders.Count(order => order.Filled > 0 && order.Action == "BUY"),
                SellFillCount = orders.Count(order => order.Filled > 0 && order.Action == "SELL"),
                ChartBars = chartBars.AsReadOnly(),
                ChartEvents = chartEvents.AsReadOnly(),
                ChartTraces = chartTraces.AsReadOnly(),
                PriceGuide = priceGuide
            };
        }

        private static async Task<List<SimulationBar>> LoadBarsAsync(
            DumbTraderDbContext db, string symbol, int intervalMinutes, CancellationToken cancellationToken)
        {
            if (intervalMinutes == 0)
            {
                var daily = await LocalMarketReader.FutureDays(db,symbol)
                    .OrderBy(item => item.TradeDate)
                    .ToListAsync(cancellationToken).ConfigureAwait(false);
                return daily.Select(item => new SimulationBar(item.TradeDate, "000000", item.Open,
                        item.High, item.Low, item.Close, item.Volume))
                    .Where(IsValid).ToList();
            }

            var minute = await LocalMarketReader.FutureMinutes(db,symbol,intervalMinutes)
                .OrderBy(item => item.TradeDate).ThenBy(item => item.TradeTime)
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            if (minute.Count == 0 && intervalMinutes == 5)
            {
                var oneMinute = await LocalMarketReader.FutureMinutes(db,symbol,1)
                    .OrderBy(item => item.TradeDate).ThenBy(item => item.TradeTime)
                    .ToListAsync(cancellationToken).ConfigureAwait(false);
                return oneMinute
                    .Where(item => item.TradeTime.Length >= 4 && double.IsFinite(item.Close) && item.Close > 0)
                    .GroupBy(item =>
                    {
                        var hh = item.TradeTime[..2];
                        var mm = int.TryParse(item.TradeTime.Substring(2, 2), out var m) ? m / 5 * 5 : 0;
                        return $"{item.TradeDate}{hh}{mm:D2}00";
                    }, StringComparer.Ordinal)
                    .OrderBy(g => g.Key, StringComparer.Ordinal)
                    .Select(g =>
                    {
                        var items = g.ToArray();
                        return new SimulationBar(
                            g.Key[..8],
                            g.Key.Substring(8, 6),
                            items[0].Open,
                            items.Max(x => x.High),
                            items.Min(x => x.Low),
                            items[^1].Close,
                            items.Sum(x => x.Volume));
                    })
                    .Where(IsValid).ToList();
            }
            return minute.Select(item => new SimulationBar(item.TradeDate, item.TradeTime, item.Open,
                    item.High, item.Low, item.Close, item.Volume))
                .Where(IsValid).ToList();
        }

        private static bool IsValid(SimulationBar bar)
            => DateTime.TryParseExact(bar.Date, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
                && DateTime.TryParseExact(bar.Time, "HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
                && bar.Volume >= 0 && double.IsFinite(bar.Open) && double.IsFinite(bar.High)
                && double.IsFinite(bar.Low) && double.IsFinite(bar.Close)
                && bar.High >= Math.Max(bar.Open, bar.Close) && bar.Low <= Math.Min(bar.Open, bar.Close);

        private static OFutureRealData CreateRealData(string symbol, SimulationBar bar, int intervalMinutes) => new()
        {
            Symbol = symbol,
            SimulationIntervalMinutes = intervalMinutes,
            OverseasDate = bar.Date,
            KoreaDate = bar.Date,
            TradeTime = bar.Time,
            KoreaTradeTime = bar.Time,
            Price = bar.Close,
            Open = bar.Open,
            High = bar.High,
            Low = bar.Low,
            TradeQuantity = bar.Volume,
            TotalQuantity = bar.Volume,
            ReceivedAtUtc = DateTime.SpecifyKind(bar.Timestamp, DateTimeKind.Utc)
        };

        private static DateTime ParseDate(string date)
            => DateTime.ParseExact(date, "yyyyMMdd", CultureInfo.InvariantCulture);
    }
}
