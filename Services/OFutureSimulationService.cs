using System.Globalization;
using DumbTrader.Models;
using Microsoft.EntityFrameworkCore;

namespace DumbTrader.Services
{
    /// <summary>저장된 해외선물 봉과 사용자 main 전략으로 단일 계약의 현금결제 시뮬레이션을 수행한다.</summary>
    public sealed class OFutureSimulationService
    {
        private sealed record SimulationBar(
            string Date, string Time, double Open, double High, double Low, double Close, long Volume)
        {
            public DateTime Timestamp => DateTime.ParseExact(Date + Time, "yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        }

        private readonly IDbContextFactory<DumbTraderDbContext> _dbFactory;
        private readonly OFutureStrategyService _strategyService;

        public OFutureSimulationService(
            IDbContextFactory<DumbTraderDbContext> dbFactory,
            OFutureStrategyService strategyService)
        {
            _dbFactory = dbFactory;
            _strategyService = strategyService;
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
            if (intervalMinutes is not (0 or 1 or 10))
                throw new InvalidOperationException("시뮬레이션 주기는 일봉, 1분봉 또는 10분봉이어야 합니다.");
            if (OFutureStrategyService.GetStrategyContractMismatch(assignment) is { } mismatch)
                throw new InvalidOperationException(mismatch);
            if (OFutureStrategyService.CompletedBarInterval(assignment) is { } requiredInterval && requiredInterval != intervalMinutes)
                throw new InvalidOperationException($"{assignment.MainStrategyPath}의 시뮬레이션 주기를 {(requiredInterval == 0 ? "일봉" : $"{requiredInterval}분봉")}으로 선택하세요.");
            if (!double.IsFinite(contract.TickSize) || contract.TickSize <= 0
                || !double.IsFinite(contract.TickValue) || contract.TickValue <= 0
                || !double.IsFinite(contract.OpeningMargin) || contract.OpeningMargin <= 0)
                throw new InvalidOperationException("계약의 틱 크기·틱 가치·개시증거금이 없어 손익을 계산할 수 없습니다.");
            costs ??= new();
            StrategyEvolutionOptions.ValidateCosts(costs);

            var scriptCode = await _strategyService.LoadMainScriptAsync(assignment, cancellationToken).ConfigureAwait(false);
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            var bars = await LoadBarsAsync(db, contract.Symbol, intervalMinutes, cancellationToken).ConfigureAwait(false);
            if (bars.Count == 0)
                throw new InvalidOperationException(intervalMinutes == 0
                    ? "저장된 일봉이 없습니다. 먼저 해외선물 차트 데이터를 조회하세요."
                    : $"저장된 {intervalMinutes}분봉이 없습니다. 먼저 대시보드에서 해당 주기를 조회하세요.");

            var firstTradingBar = bars.FirstOrDefault(bar => ParseDate(bar.Date) >= startDate.Date);
            if (firstTradingBar is null)
                throw new InvalidOperationException("선택한 시작일 이후의 저장 데이터가 없습니다.");

            var context = new Dictionary<string, object>();
            var ledger = new StrategyLedger(MarketSnapshotBuilder.Instrument(contract), costs, seedMoney, maxContracts);
            var chartBars = new List<OFutureChartBar>();
            var chartEvents = new List<OFutureChartEvent>();
            OFuturePriceGuide? priceGuide = null;
            var runId = Guid.NewGuid();
            OFutureChartEvent? pending = null;
            var strategy = assignment.MainStrategyPath;
            var authored = StrategySourceFiles.Installed.FindFutureMain(strategy) is not null;
            var barsProcessed = 0;
            DateTime? lastTradingDate = null;
            string Side() => ledger.Position > 0 ? "LONG" : ledger.Position < 0 ? "SHORT" : "FLAT";

            foreach (var bar in bars)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var barDate = ParseDate(bar.Date);
                var simData = CreateRealData(contract.Symbol, bar, intervalMinutes);

                // 종가에서 나온 신호는 다음 봉 시가에 체결해 같은 봉 종가를 미리 아는 편향을 줄인다.
                if (pending is not null && barDate >= startDate.Date)
                {
                    var action = pending.Action == "BUY" ? StrategyAction.Buy : StrategyAction.Sell;
                    var before = ledger.Position;
                    var previousCosts = ledger.Metrics.TotalCosts;
                    var quantity = authored ? (int)Math.Clamp(pending.Quantity, 0, maxContracts) : maxContracts;
                    ledger.Fill(new StrategySignal(action, quantity, "수동 전략", 0), bar.Open);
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
                            Detail = quantity == 0 ? "미체결 · 신호 수량이 0 이하"
                                : before == 0 ? "미체결 · 증거금 또는 비용 조건" : "미체결 · 동일 방향 포지션"
                        };
                    }
                }
                pending = null;

                var execution = await _strategyService.RunSimulationStepAsync(
                    scriptCode, contract, simData, db, context, seedMoney + ledger.Realized,
                    Side(), Math.Abs(ledger.Position), cancellationToken).ConfigureAwait(false);
                if (!execution.Success)
                    throw new InvalidOperationException($"전략 실행 실패 ({bar.Date} {bar.Time}): {execution.Action}");

                if (barDate >= startDate.Date)
                {
                    if (execution.MainResult?.FuturePriceLevels is { } levels)
                        priceGuide = new(levels, ledger.Position);
                    else if (priceGuide is not null)
                        priceGuide = priceGuide with { Position = ledger.Position };
                    barsProcessed++;
                    ledger.Mark(bar.Close);
                    lastTradingDate = bar.Timestamp;
                    chartBars.Add(new OFutureChartBar(bar.Timestamp, bar.Open, bar.High, bar.Low, bar.Close, bar.Volume));
                    if (execution.Action is "BUY" or "SELL")
                    {
                        pending = new OFutureChartEvent(Guid.NewGuid(), bar.Timestamp, bar.Close,
                            execution.MainResult?.Count ?? 0, execution.Action, OFutureChartEventKind.Signal,
                            contract.Symbol, strategy, "모의")
                        {
                            RunId = runId, IntervalMinutes = intervalMinutes
                        };
                        chartEvents.Add(pending);
                    }
                }
            }

            if (pending is not null)
                chartEvents[^1] = pending with { Detail = "미체결 · 다음 봉 없음" };

            var metrics = ledger.Metrics;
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
                Metrics = metrics,
                IntervalMinutes = intervalMinutes,
                ChartBars = chartBars.AsReadOnly(),
                ChartEvents = chartEvents.AsReadOnly(),
                PriceGuide = priceGuide
            };
        }

        private static async Task<List<SimulationBar>> LoadBarsAsync(
            DumbTraderDbContext db, string symbol, int intervalMinutes, CancellationToken cancellationToken)
        {
            if (intervalMinutes == 0)
            {
                var daily = await db.OFutureDailyBars.AsNoTracking()
                    .Where(item => item.Symbol == symbol && item.SourceTrCode == "o3108" && item.QueryType == "0")
                    .OrderBy(item => item.TradeDate)
                    .ToListAsync(cancellationToken).ConfigureAwait(false);
                return daily.Select(item => new SimulationBar(item.TradeDate, "000000", item.Open,
                        item.High, item.Low, item.Close, item.Volume))
                    .Where(IsValid).ToList();
            }

            var minute = await db.OFutureMinuteBars.AsNoTracking()
                .Where(item => item.Symbol == symbol && item.IntervalMinutes == intervalMinutes)
                .OrderBy(item => item.TradeDate).ThenBy(item => item.TradeTime)
                .ToListAsync(cancellationToken).ConfigureAwait(false);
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
