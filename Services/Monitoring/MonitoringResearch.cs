using System.Globalization;
using System.IO;

namespace DumbTrader.Services;

// One rolling quota for every market, panel and selection. Reservation runs inside
// the physical XAQuery send, after cache lookup and request coalescing.
internal sealed class MonitoringBudget(TimeProvider clock)
{
    internal const int Limit = 60;
    internal const int WindowMinutes = 10;
    internal static string ExhaustedMessage =>
        $"[모니터링] 과거 조회 예산 소진 ({Limit}/{Limit}건, 최근 {WindowMinutes}분)";
    private readonly Queue<DateTimeOffset> _sent = new();

    private bool Available(bool reserve)
    {
        lock (_sent)
        {
            var now = clock.GetUtcNow();
            while (_sent.TryPeek(out var sent) && now - sent >= TimeSpan.FromMinutes(WindowMinutes)) _sent.Dequeue();
            if (_sent.Count >= Limit) return false;
            if (reserve) _sent.Enqueue(now);
            return true;
        }
    }

    internal bool Exhausted => !Available(false);
    internal bool Reserve() => Available(true);
    internal bool ReservePage() => Reserve() ? true : throw new XingQueryException("budget_exhausted", ExhaustedMessage);
    internal int Remaining
    {
        get { lock (_sent) return Available(false) ? Limit - _sent.Count : 0; }
    }
}

internal sealed partial class MonitoringResearch(BrokerQueryCatalog catalog, TimeProvider clock,
    OFutureDataService? futureMaster = null, MarketDataService? marketData = null)
{
    private readonly MonitoringBudget _budget = new(clock);
    internal long? SessionEpoch => catalog.SessionEpoch;

    private sealed class Refresh(SupervisorInstrument item, int minutes, long epoch, CancellationToken token,
        IProgress<MonitoringResearchSnapshot>? progress, BrokerQueryCatalog queries, MonitoringBudget budget, DateOnly today)
    {
        internal MonitoringResearchSnapshot Frame = new(item.Id, minutes);
        internal SupervisorInstrument Target => item;
        internal CancellationToken Token => token;
        internal MonitoringBar[]? Confirmed;
        internal readonly List<string> Notes = [];
        internal readonly List<MonitoringSource> Sources = [];
        internal long Epoch => epoch;
        internal bool Current() => !token.IsCancellationRequested && epoch == queries.SessionEpoch;

        internal MonitoringResearchSnapshot Snapshot(string? stage = null)
        {
            token.ThrowIfCancellationRequested();
            var status = !Current() ? "Xing 연결 변경" :
                budget.Exhausted || Sources.Any(s => s.Reason == "budget_exhausted") ? MonitoringBudget.ExhaustedMessage :
                stage ?? (Sources.Any(s => s.Partial || s.Quality != "ok") ? "조회값 · 일부 미확인" : "조회값");
            return Frame with
            {
                Status = status, ReceivedAtUtc = Sources.Max(source => source.ReceivedAtUtc),
                Details = string.Join(Environment.NewLine, Notes),
                Sources = Sources.ToArray()
            };
        }

        internal void Report(string stage)
        {
            if (Current()) progress?.Report(Snapshot(stage));
        }

        internal async Task<BrokerQueryResult?> Read(string code, string? scope = null, string? category = null)
        {
            token.ThrowIfCancellationRequested();
            // Cache hits and joining a pending read cost nothing. The catalog calls
            // budget.Reserve at the point of each physical send, including continuations.
            if (!Current()) return null;
            var target = scope ?? item.Id;
            var query = code switch
            {
                "t3320" => "stock.sector", "t8412" => "stock.minute_bars", "t8410" => "stock.daily_bars",
                "t1101" => "stock.order_book", "t1405" => "stock.market_alert", "t1901" => "stock.etf_nav",
                "t1702" => "stock.investor_flow", "o3103" => "future.minute_bars",
                "o3105" => "future.contract_info", "o3106" => "future.order_book", _ => null
            };
            try
            {
                BrokerQueryResult result;
                if (query == null)
                    result = await queries.ReadMonitoringAsync(code, target, minutes == 1440 ? 5 : minutes,
                        budget.ReservePage, Current, token, cacheOnly: budget.Exhausted).ConfigureAwait(false);
                else
                {
                    string Date(int delta) => today.AddDays(delta).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    var input = new BrokerQueryInput(item.Id, code is "t8410" or "t1702" ? Date(-30) : null,
                        code == "t8410" ? Date(0) : code == "t1702" ? Date(-1) : null,
                        code is "t8412" or "o3103" ? minutes.ToString(CultureInfo.InvariantCulture) : category);
                    result = await queries.RunAsync(query, BrokerQueryCatalog.Version, input, budget.ReservePage, token, Current,
                        cacheOnly: budget.Exhausted)
                        .ConfigureAwait(false);
                }
                if (!Current()) return null;
                Sources.Add(new(code, result.InstrumentId, result.Status, result.ReceivedAtUtc,
                    result.HasMore || result.Status == "partial", result.MissingReason));
                return result;
            }
            catch (Exception error) when (error is XingQueryException or IOException or InvalidDataException or UnauthorizedAccessException)
            {
                Sources.Add(new(code, target, "unavailable", null, false,
                    error is XingQueryException xing ? xing.Code : "resource_error"));
                return null;
            }
        }
    }

    internal async Task<MonitoringResearchSnapshot> ReadAsync(SupervisorInstrument instrument, int intervalMinutes,
        CancellationToken token, IProgress<MonitoringResearchSnapshot>? progress = null, string? sectorCode = null,
        string[]? metrics = null)
    {
        token.ThrowIfCancellationRequested();
        var empty = new MonitoringResearchSnapshot(instrument.Id, intervalMinutes);
        if (catalog.SessionEpoch is not { } epoch) return empty with { Status = "Xing 미연결" };
        var expected = $"{instrument.Market}/{instrument.Exchange}/{instrument.Symbol}" +
            (instrument.ContractMonth is null ? "" : "@" + instrument.ContractMonth);
        if (instrument.Id != expected || instrument.Market is not ("Stock" or "OFuture") ||
            intervalMinutes is not (1 or 5 or 10 or 1440))
            return empty with { Status = "종목·주기 미확인" };
        var refresh = new Refresh(instrument, intervalMinutes, epoch, token, progress, catalog,
            _budget, MarketTime.KoreaDay(clock.GetUtcNow()));
        if (marketData != null && marketData.Mode(instrument) == MarketMode.Enabled)
        {
            var now = clock.GetUtcNow();
            if (!marketData.BackfillEnabled)
                return empty with { Status="로컬 전용 · 보충 조회 중지" };
            if (instrument.Market == "Stock" && await marketData.IsClosedAsync(instrument,now,token).ConfigureAwait(false))
            {
                return await ClosedStockAsync(refresh,instrument,intervalMinutes,now,metrics,token).ConfigureAwait(false);
            }
            if (instrument.Market == "OFuture" && await marketData.IsClosedAsync(instrument,now,token).ConfigureAwait(false) &&
                (await marketData.GetBarsAsync(new(instrument,intervalMinutes),new(MarketUse.LocalOnly,now),token)
                    .ConfigureAwait(false)).Status == MarketStatus.Complete)
                return empty with { Status="저장 자료 · 확인된 세션",MarketSummary=instrument.Exchange };
        }
        var selected = marketData?.Mode(instrument)==MarketMode.Enabled ? metrics : null;
        if (instrument.Market == "OFuture")
            await Future(refresh, instrument, selected).ConfigureAwait(false);
        else
            await Stock(refresh, instrument, sectorCode,selected).ConfigureAwait(false);
        return refresh.Snapshot();
    }

    private async Task ReadBars(Refresh refresh, bool future, TimeZoneInfo? zone)
    {
        var daily = refresh.Frame.IntervalMinutes == 1440;
        if (marketData?.Mode(refresh.Target)==MarketMode.Enabled && zone!=null)
        {
            var result = await marketData.GetBarsAsync(new(refresh.Target,refresh.Frame.IntervalMinutes,40),
                new(MarketUse.Chart,clock.GetUtcNow(),Reserve:_budget.ReservePage,Authorized:refresh.Current,
                    Lifetime:refresh.Token),refresh.Token).ConfigureAwait(false);
            // Database-only prices have their own display path. They must never enter
            // the supervisor's evidence snapshot as a newly received observation.
            var code = future ? daily ? "o3108" : "o3103" : daily ? "t8410" : "t8412";
            var verified = result.Items.Where(b=>b.Source==code && b.ReceivedUtc.HasValue).ToArray();
            refresh.Confirmed = verified.Select(b=>b.ToChart()).ToArray();
            refresh.Notes.Add($"봉 {result.Items.Length}개 · {result.Source} · {result.Status} {result.Reason}");
            if (result.Source is "Xing" or "Mixed" && verified.Length>0)
            {
                var at=verified.Max(b=>b.ReceivedUtc);
                refresh.Frame=refresh.Frame with { Bars=verified.Where(b=>b.ReceivedUtc==at).Select(b=>b.ToChart()).ToArray() };
                refresh.Sources.Add(new(code,refresh.Target.Id,result.Status==MarketStatus.Complete ? "ok" : "partial",
                    at,result.Status!=MarketStatus.Complete,result.Reason));
            }
            return;
        }
        var history = await refresh.Read(future ? daily ? "o3108" : "o3103" : daily ? "t8410" : "t8412").ConfigureAwait(false);
        refresh.Frame = refresh.Frame with { Bars = Bars(history, zone, refresh.Frame.IntervalMinutes) };
    }

    private static async Task ReadBook(Refresh refresh, bool future)
    {
        refresh.Report("호가 조회 중");
        var book = await refresh.Read(future ? "o3106" : "t1101").ConfigureAwait(false);
        var row = book?.Rows.FirstOrDefault();
        var bid = Number(row, "bestBid");
        var ask = Number(row, "bestAsk");
        if (bid is null || ask is null || bid >= ask || !future && bid <= 0) return;
        // Both TRs supply only a time of day. The lookup cannot certify a date or freshness.
        refresh.Frame = refresh.Frame with { BestBid = bid, BestAsk = ask, BookReceivedAtUtc = book?.ReceivedAtUtc };
        refresh.Notes.Add($"최우선 호가 {Quote(bid)} / {Quote(ask)} · 조회값, 관측 일시 미확인");
    }

    private async Task Future(Refresh refresh, SupervisorInstrument item,string[]? metrics)
    {
        var master = futureMaster?.FindMasterOrWatchlistContract(item.Symbol);
        if (item.ContractMonth is null || item.Exchange == "UNKNOWN" || master != null &&
            (!string.Equals(master.ExchangeCode, item.Exchange, StringComparison.OrdinalIgnoreCase) ||
             MarketReadService.FormatContractMonth(master.MaturityYear, master.MaturityMonth) != item.ContractMonth))
        {
            refresh.Sources.Add(new("o3101", item.Id, "unavailable", null, false, "unverified_contract"));
            refresh.Frame = refresh.Frame with { MarketSummary = "거래소·월물 미확인" };
            return;
        }
        var contract = await refresh.Read("o3105").ConfigureAwait(false);
        var row = contract?.Rows.FirstOrDefault();
        string Field(string name) => Text(row, name);
        var currency = Field("currency");
        var tick = Number(row, "tickSize");
        if (contract?.Status != "ok" || tick is not > 0 ||
            item.MasterTick > 0 && tick != item.MasterTick ||
            !string.IsNullOrEmpty(item.Currency) && item.Currency != currency ||
            !string.IsNullOrEmpty(item.BaseProductCode) && item.BaseProductCode != Field("baseProduct") ||
            master != null && (master.BaseProductCode != Field("baseProduct") || master.CurrencyCode != currency ||
                master.TickSize > 0 && (decimal)master.TickSize != tick))
        {
            refresh.Frame = refresh.Frame with { MarketSummary = "계약 명세 미확인" };
            refresh.Notes.Add("월물·상품·통화·틱 대조 보류");
            return;
        }
        var zone = MarketTime.FutureZone(item.Exchange);
        var valid = TrySession(row, zone, out var start, out var end);
        refresh.Frame = refresh.Frame with
        {
            MarketSummary = $"{item.Exchange} · {Field("baseProduct")} · {item.ContractMonth}",
            InstrumentSummary = $"틱 {Quote(tick)} · {Quote(Number(row, "tickValue"))} {currency}",
            SessionOpenedUtc = start, SessionClosedUtc = end
        };
        refresh.Notes.Add($"o3105 · 최종 거래 가능일 {Field("lastTradableDate")} · 최종거래일 {Field("lastTradingDate")}");
        refresh.Notes.Add($"증거금 개시 {Show(Number(row, "openingMargin"))} · 유지 {Show(Number(row, "maintenanceMargin"))} {currency} · 기준 {Field("appliedDate")}");
        refresh.Notes.Add(valid ? $"현지 {Field("sessionStartDate")} {Field("sessionStartTime")} ~ {Field("sessionEndDate")} {Field("sessionEndTime")}" :
            "현지 거래 시각·세션 미확인");
        refresh.Report("월물 차트 조회 중");
        await ReadBars(refresh, true, valid ? zone : null).ConfigureAwait(false);
        if (metrics==null || metrics.Contains("5단 잔량") || metrics.Contains("월물 간 가격차"))
            await ReadBook(refresh, true).ConfigureAwait(false);
    }
}
