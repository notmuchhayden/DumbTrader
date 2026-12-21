using System.Globalization;
using System.Windows;
using DumbTrader.Models;
using Microsoft.EntityFrameworkCore;

namespace DumbTrader.Services;

internal sealed partial class XingSupervisorBroker
{
    private int _futurePage;
    private int _stockPage;

    public async Task<SupervisorUniverse> ReadUniverseAsync(IReadOnlySet<string> markets, CancellationToken token)
    {
        var epoch = RequireEpoch();
        await using var db = await factory.CreateDbContextAsync(token).ConfigureAwait(false);
        var stocksEnabled = markets.Contains("Stock");
        var futuresEnabled = markets.Contains("OFuture");
        StockInfo[] stockList = stocksEnabled ? await db.Stocks.AsNoTracking().ToArrayAsync(token).ConfigureAwait(false) : [];
        if (stocksEnabled && stockList.Length == 0 && stockMaster is not null)
        {
            try
            {
                await stockMaster.SyncStockMasterAsync(force: false, token).ConfigureAwait(false);
                stockList = await db.Stocks.AsNoTracking().ToArrayAsync(token).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsQueryFailure(ex, token)) { }
        }

        OFutureContract[] masterContracts = [];
        if (futuresEnabled)
        {
            try
            {
                masterContracts = (await db.OFutureMasterContracts.AsNoTracking().ToArrayAsync(token).ConfigureAwait(false))
                    .Select(row => row.ToContract()).ToArray();
            }
            catch (Microsoft.Data.Sqlite.SqliteException ex) when (ex.SqliteErrorCode == 1)
            {
                // 테스트 픽스처 등 OFutureMasterContracts 미생성 환경 호환
            }
        }

        if (futuresEnabled && masterContracts.Length == 0 && futureMaster is not null)
        {
            try
            {
                await futureMaster.SyncContractMasterAsync(force: false, token).ConfigureAwait(false);
                masterContracts = futureMaster.Contracts.ToArray();
            }
            catch (Exception ex) when (IsQueryFailure(ex, token)) { }
        }

        var eligibleFutures = masterContracts
            .Where(row => !string.IsNullOrWhiteSpace(row.Symbol) && !watchlists.IsManual("OFuture", row.Symbol))
            .GroupBy(row => row.Symbol, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToArray();

        var stockInstruments = stockList
            .Where(row => !string.IsNullOrWhiteSpace(row.shcode) && !watchlists.IsManual("Stock", row.shcode) && !IsExcludedStockMaster(row))
            .Select(row =>
            {
                var id = MarketReadService.InstrumentId(row);
                var parts = id.Split('/');
                var exchange = parts.Length >= 2 ? parts[1] : "KRX";
                return new SupervisorInstrument(id, "Stock", row.shcode, row.hname, exchange, null)
                {
                    Currency = "KRW",
                    IsEtf = row.etfgubun == "1"
                };
            });

        var futureInstruments = eligibleFutures
            .Select(row => FutureInstrument(row))
            .OfType<SupervisorInstrument>();

        var market = stockInstruments.Concat(futureInstruments)
            .GroupBy(row => row.Id, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

        var scanAt = clock.GetUtcNow();
        var stockScan = stocksEnabled && (marketData == null ||
            StockAnalysisPolicy.ScanAllowed(scanAt,marketData.StockCalendar(scanAt)));
        if (stocksEnabled && !stockScan && !futuresEnabled)
            return new(market,[], "국내주식 장외 · 잔고 및 미체결 관리") { ScannedAt = scanAt };
        var rawReadings = new List<SupervisorCandidate>();
        var failures = new List<string>();
        var live = (feeds?.FreshMovers(epoch,clock.GetUtcNow()) ?? []).Where(q => market.ContainsKey(q.Instrument.Id) && (stockScan || q.Instrument.Market!="Stock")).ToArray();
        rawReadings.AddRange(live);
        var freshIds = live.Select(q=>q.Instrument.Id).ToHashSet();

        var fullRanking = false;
        var stockMap = market.Values.Where(item => item.Market == "Stock")
            .ToDictionary(item => item.Symbol, StringComparer.OrdinalIgnoreCase);
        if (stockScan && stockMap.Count > 0)
        {
            var stockScanCount = 0;
            if (feeds?.CanUseStockRanking(clock.GetUtcNow(),live.Count(q=>q.Instrument.Market=="Stock")) == true)
            {
                // One rotating ranking request between full scans. Never extend the full-scan TTL.
                var page = (int)((uint)(Interlocked.Increment(ref _stockPage)-1) % 7);
                var venue = page % 2 == 0 ? "1" : "2";
                var outside = await TryScanAsync(() => (page / 2) switch
                {
                    0 => StockTradingValueMoversAsync(venue,stockMap,epoch,token),
                    1 => StockChangeRateMoversAsync(venue,stockMap,epoch,token),
                    2 => StockMoversAsync(venue,stockMap,epoch,token),
                    _ => StockVolumeSurgeMoversAsync(stockMap,epoch,token)
                },token).ConfigureAwait(false);
                if (outside != null) rawReadings.AddRange(RotationCandidates(outside,freshIds));
                failures.Add(outside == null ? "국내 순환 조회 지연" : $"국내 실시간 + 순환 순위 {page+1}/7");
                stockScanCount = 1;
            }
            else
            {
                foreach (var venue in new[] { "1", "2" })
                {
                    if (await TryScanAsync(() => StockTradingValueMoversAsync(venue, stockMap, epoch, token), token).ConfigureAwait(false) is { } byValue)
                    {
                        rawReadings.AddRange(byValue);
                        stockScanCount++;
                    }
                    if (await TryScanAsync(() => StockChangeRateMoversAsync(venue, stockMap, epoch, token), token).ConfigureAwait(false) is { } byRate)
                    {
                        rawReadings.AddRange(byRate);
                        stockScanCount++;
                    }
                    if (await TryScanAsync(() => StockMoversAsync(venue, stockMap, epoch, token), token).ConfigureAwait(false) is { } byVolume)
                    {
                        rawReadings.AddRange(byVolume);
                        stockScanCount++;
                    }
                }

                if (await TryScanAsync(() => StockVolumeSurgeMoversAsync(stockMap, epoch, token), token).ConfigureAwait(false) is { } surge)
                {
                    rawReadings.AddRange(surge);
                    stockScanCount++;
                }

                fullRanking = stockScanCount == 7;
            }

            if (stockScanCount == 0)
                failures.Add("국내주식 시장 조회 지연");
        }

        try
        {
            var day = KoreaDay(clock.GetUtcNow()).ToString("yyyy-MM", CultureInfo.InvariantCulture);
            var activeFutures = market.Values.Where(row => row.Market == "OFuture" &&
                string.CompareOrdinal(row.ContractMonth, day) >= 0)
                .ToDictionary(row => row.Symbol, StringComparer.OrdinalIgnoreCase);

            if (activeFutures.Count > 0)
            {
                // 1순위: 상품별 근월물(가장 빠른 만기월) 우선 스캔
                var frontMonths = activeFutures.Values
                    .GroupBy(row => $"{row.Exchange}:{row.BaseProductCode ?? row.Symbol[..Math.Min(3, row.Symbol.Length)]}", StringComparer.OrdinalIgnoreCase)
                    .Select(group => group.OrderBy(row => row.ContractMonth, StringComparer.Ordinal).ThenBy(row => row.Symbol, StringComparer.Ordinal).First());

                var prioritySymbols = frontMonths
                    .Where(row => !freshIds.Contains(row.Id))
                    .DistinctBy(row => row.Symbol, StringComparer.OrdinalIgnoreCase)
                    .Take(40)
                    .ToArray();

                if (prioritySymbols.Length > 0)
                    rawReadings.AddRange(await FutureMoversAsync(prioritySymbols, activeFutures, epoch, "근월물", token).ConfigureAwait(false));

                // 2순위: 나머지 활성 계약 순환 탐색
                var remaining = activeFutures.Values
                    .Where(row => !freshIds.Contains(row.Id) && prioritySymbols.All(p => !string.Equals(p.Symbol, row.Symbol, StringComparison.OrdinalIgnoreCase)))
                    .OrderBy(row => row.ContractMonth, StringComparer.Ordinal)
                    .ThenBy(row => row.Exchange, StringComparer.Ordinal)
                    .ThenBy(row => row.Symbol, StringComparer.Ordinal)
                    .Chunk(40)
                    .ToArray();

                if (remaining.Length > 0)
                {
                    var page = (int)((uint)(Interlocked.Increment(ref _futurePage) - 1) % (uint)remaining.Length);
                    rawReadings.AddRange(await FutureMoversAsync(remaining[page], activeFutures, epoch, "순환탐색", token).ConfigureAwait(false));
                    failures.Add($"해외선물 근월물+{page + 1}/{remaining.Length}페이지");
                }
            }
        }
        catch (Exception ex) when (IsQueryFailure(ex, token))
        {
            failures.Add("해외선물 시장 조회 지연");
        }

        CheckEpoch(epoch);

        if (feeds != null)
        {
            // Batch queries can take longer than a scout quote's lifetime.
            var finished = clock.GetUtcNow();
            rawReadings.RemoveRange(0,live.Length);
            var fresh = feeds.FreshMovers(epoch,finished).Where(q=>market.ContainsKey(q.Instrument.Id) && (stockScan || q.Instrument.Market!="Stock")).ToArray();
            if (fullRanking)
            {
                feeds.Scanned(finished);
                feeds.CompareCoverage("Stock",finished,rawReadings,fresh);
            }
            if (futuresEnabled) feeds.CompareCoverage("OFuture",finished,rawReadings,fresh);
            rawReadings.InsertRange(0,fresh);
        }
        var mergedCandidates = MergeCandidates(rawReadings);
        var tradableCandidates = mergedCandidates.Where(IsTradableCandidate).ToArray();
        var status = failures.Count == 0
            ? $"시장 스캔 완료 (후보 {tradableCandidates.Length}/{mergedCandidates.Length}건)"
            : $"{string.Join(" · ", failures)} · 후보 {tradableCandidates.Length}건";

        return new SupervisorUniverse(market, tradableCandidates, status)
        {
            RawScannedCount = mergedCandidates.Length, ScannedAt = clock.GetUtcNow()
        };
    }

    private static bool IsExcludedStockMaster(StockInfo row)
    {
        if (string.IsNullOrWhiteSpace(row.hname)) return true;
        return row.hname.Contains("스팩", StringComparison.OrdinalIgnoreCase)
            || row.hname.Contains("SPAC", StringComparison.OrdinalIgnoreCase)
            || row.hname.Contains("ETN", StringComparison.OrdinalIgnoreCase);
    }

    private static SupervisorCandidate[] MergeCandidates(IEnumerable<SupervisorCandidate> items) =>
        items.GroupBy(row => row.Instrument.Id, StringComparer.Ordinal)
            .Select(group =>
            {
                var first = group.First();
                var sources = group.SelectMany(x => x.Sources).Distinct(StringComparer.Ordinal).ToArray();
                return new SupervisorCandidate(
                    first.Instrument,
                    group.Select(x => x.LastPrice).FirstOrDefault(v => v is > 0) ?? first.LastPrice,
                    group.Select(x => x.ChangePercent).FirstOrDefault(v => v is not null) ?? first.ChangePercent,
                    group.Select(x => x.Volume).FirstOrDefault(v => v is > 0) ?? first.Volume)
                {
                    TradingValue = group.Select(x => x.TradingValue).FirstOrDefault(v => v is > 0),
                    VolumeSurgePercent = group.Select(x => x.VolumeSurgePercent).FirstOrDefault(v => v is > 0),
                    DayOpen = group.Select(x => x.DayOpen).FirstOrDefault(v => v is > 0),
                    DayHigh = group.Select(x => x.DayHigh).FirstOrDefault(v => v is > 0),
                    DayLow = group.Select(x => x.DayLow).FirstOrDefault(v => v is > 0),
                    BestBid = group.Select(x => x.BestBid).FirstOrDefault(v => v is > 0),
                    BestAsk = group.Select(x => x.BestAsk).FirstOrDefault(v => v is > 0),
                    ObservedUtc = first.ObservedUtc,
                    Sources = sources,
                    IsWatchlist = group.Any(x => x.IsWatchlist || x.Instrument.IsWatchlist)
                };
            })
            .ToArray();

    internal static IEnumerable<SupervisorCandidate> RotationCandidates(IEnumerable<SupervisorCandidate> rows,
        IReadOnlySet<string> subscribed)
    {
        var candidates = rows.Where(c => !subscribed.Contains(c.Instrument.Id) && IsTradableCandidate(c))
            .DistinctBy(c => c.Instrument.Id).ToDictionary(c => c.Instrument.Id);
        return MarketFeedCoordinator.RankCandidates(candidates.Values).Take(4).Select(i => candidates[i.Id]);
    }

    internal static bool IsTradableCandidate(SupervisorCandidate candidate)
    {
        if (candidate.IsWatchlist || candidate.Instrument.IsWatchlist)
            return false;

        if (candidate.LastPrice is not > 0 || candidate.Volume is not > 0)
            return false;

        if (candidate.BestBid is > 0 && candidate.BestAsk is > 0 && candidate.BestAsk >= candidate.BestBid)
        {
            var spreadRatio = (candidate.BestAsk.Value - candidate.BestBid.Value) / candidate.BestBid.Value;
            if (spreadRatio > 0.015m)
                return false;
        }

        if (candidate.Instrument.Market == "Stock")
        {
            // 동전주(1,000원 미만) 및 극소 거래량/거래대금 제외
            if (candidate.LastPrice.Value < 1_000m || candidate.Volume.Value < 5_000)
                return false;
            // t1463/t1441의 value 단위는 백만원(300 = 3억원). value 미수신 시 가격*거래량으로 추정
            var estimatedMillionKrw = candidate.TradingValue ?? (candidate.LastPrice.Value * candidate.Volume.Value / 1_000_000m);
            if (estimatedMillionKrw < 300m)
                return false;
        }
        else if (candidate.Instrument.Market == "OFuture")
        {
            if (candidate.Volume.Value < 10)
                return false;
        }

        return true;
    }

    private static async Task<SupervisorCandidate[]?> TryScanAsync(Func<Task<SupervisorCandidate[]>> action, CancellationToken token)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (Exception ex) when (IsQueryFailure(ex, token))
        {
            return null;
        }
    }

    private Task<SupervisorCandidate[]> StockMoversAsync(string venue, Dictionary<string, SupervisorInstrument> markets,
        long epoch, CancellationToken token) => OnceAsync("t1452", epoch, q => XingTrInput.Set(q, "t1452InBlock",
        ("gubun", venue), ("jnilgubun", "1"), ("sdiff", "0"), ("ediff", "0"), ("jc_num", "0"),
        ("sprice", "0"), ("eprice", "0"), ("volume", "0"), ("idx", "0")),
        q => Enumerable.Range(0, q.GetBlockCount("t1452OutBlock1"))
            .Select(i => markets.TryGetValue(Text(q, "t1452OutBlock1", "shcode", i), out var item)
                ? new SupervisorCandidate(item, SafeDecimal(q, "t1452OutBlock1", "price", i),
                    SafeDecimal(q, "t1452OutBlock1", "diff", i), SafeInteger(q, "t1452OutBlock1", "volume", i))
                {
                    Sources = ["거래량상위"],
                    IsWatchlist = item.IsWatchlist
                }
                : null)
            .OfType<SupervisorCandidate>().ToArray(), token);

    private Task<SupervisorCandidate[]> StockTradingValueMoversAsync(string venue, Dictionary<string, SupervisorInstrument> markets,
        long epoch, CancellationToken token) => OnceAsync("t1463", epoch, q => XingTrInput.Set(q, "t1463InBlock",
        ("gubun", venue), ("jnilgubun", "0"), ("jc_num", "0"), ("sprice", "1000"), ("eprice", "0"),
        ("volume", "5000"), ("idx", "0"), ("jc_num2", "0"), ("exchgubun", "K")),
        q => Enumerable.Range(0, q.GetBlockCount("t1463OutBlock1"))
            .Select(i => markets.TryGetValue(Text(q, "t1463OutBlock1", "shcode", i), out var item)
                ? new SupervisorCandidate(item, SafeDecimal(q, "t1463OutBlock1", "price", i),
                    SafeDecimal(q, "t1463OutBlock1", "diff", i), SafeInteger(q, "t1463OutBlock1", "volume", i))
                {
                    TradingValue = SafeDecimal(q, "t1463OutBlock1", "value", i),
                    Sources = ["거래대금상위"],
                    IsWatchlist = item.IsWatchlist
                }
                : null)
            .OfType<SupervisorCandidate>().ToArray(), token);

    private Task<SupervisorCandidate[]> StockChangeRateMoversAsync(string venue, Dictionary<string, SupervisorInstrument> markets,
        long epoch, CancellationToken token) => OnceAsync("t1441", epoch, q => XingTrInput.Set(q, "t1441InBlock",
        ("gubun1", venue), ("gubun2", "0"), ("gubun3", "0"), ("jc_num", "0"), ("sprice", "1000"),
        ("eprice", "0"), ("volume", "10000"), ("idx", "0"), ("jc_num2", "0"), ("exchgubun", "K")),
        q => Enumerable.Range(0, q.GetBlockCount("t1441OutBlock1"))
            .Select(i => markets.TryGetValue(Text(q, "t1441OutBlock1", "shcode", i), out var item)
                ? new SupervisorCandidate(item, SafeDecimal(q, "t1441OutBlock1", "price", i),
                    SafeDecimal(q, "t1441OutBlock1", "diff", i), SafeInteger(q, "t1441OutBlock1", "volume", i))
                {
                    TradingValue = SafeDecimal(q, "t1441OutBlock1", "value", i),
                    VolumeSurgePercent = SafeDecimal(q, "t1441OutBlock1", "voldiff", i),
                    DayOpen = SafeDecimal(q, "t1441OutBlock1", "open", i),
                    DayHigh = SafeDecimal(q, "t1441OutBlock1", "high", i),
                    DayLow = SafeDecimal(q, "t1441OutBlock1", "low", i),
                    BestBid = SafeDecimal(q, "t1441OutBlock1", "bidho1", i),
                    BestAsk = SafeDecimal(q, "t1441OutBlock1", "offerho1", i),
                    Sources = ["등락률상위"],
                    IsWatchlist = item.IsWatchlist
                }
                : null)
            .OfType<SupervisorCandidate>().ToArray(), token);

    private Task<SupervisorCandidate[]> StockVolumeSurgeMoversAsync(Dictionary<string, SupervisorInstrument> markets,
        long epoch, CancellationToken token) => OnceAsync("t1466", epoch, q => XingTrInput.Set(q, "t1466InBlock",
        ("gubun", "0"), ("type1", "0"), ("type2", "0"), ("jc_num", "0"), ("sprice", "1000"),
        ("eprice", "0"), ("volume", "10000"), ("idx", "0"), ("jc_num2", "0"), ("exchgubun", "K")),
        q => Enumerable.Range(0, q.GetBlockCount("t1466OutBlock1"))
            .Select(i => markets.TryGetValue(Text(q, "t1466OutBlock1", "shcode", i), out var item)
                ? new SupervisorCandidate(item, SafeDecimal(q, "t1466OutBlock1", "price", i),
                    SafeDecimal(q, "t1466OutBlock1", "diff", i), SafeInteger(q, "t1466OutBlock1", "volume", i))
                {
                    VolumeSurgePercent = SafeDecimal(q, "t1466OutBlock1", "voldiff", i),
                    DayOpen = SafeDecimal(q, "t1466OutBlock1", "open", i),
                    DayHigh = SafeDecimal(q, "t1466OutBlock1", "high", i),
                    DayLow = SafeDecimal(q, "t1466OutBlock1", "low", i),
                    Sources = ["거래급증"],
                    IsWatchlist = item.IsWatchlist
                }
                : null)
            .OfType<SupervisorCandidate>().ToArray(), token);

    public Task<SupervisorCandidate[]> ReadAnalysisQuotesAsync(SupervisorInstrument[] items,
        Func<SupervisorInstrument[]> beforeSend, CancellationToken token)
    {
        var epoch = RequireEpoch();
        var symbols = items.ToDictionary(i => i.Symbol, StringComparer.Ordinal);
        return items[0].Market == "Stock"
            ? StockBatchQuotesAsync(items, symbols, epoch, token, beforeSend)
            : FutureMoversAsync(items, symbols, epoch, "AI 호가", token, beforeSend);
    }

    public async Task<SupervisorCandidate[]> ReadBatchQuotesAsync(SupervisorInstrument[] items, CancellationToken token)
    {
        var epoch = RequireEpoch();
        var symbols = items.ToDictionary(i => i.Symbol, StringComparer.Ordinal);
        var quotes = items[0].Market == "Stock"
            ? await StockBatchQuotesAsync(items, symbols, epoch, token).ConfigureAwait(false)
            : await FutureMoversAsync(items, symbols, epoch, "재분석", token).ConfigureAwait(false);
        return quotes.Select(q => q with { IsWatchlist = q.Instrument.IsWatchlist, Sources = ["일괄 시세"] }).ToArray();
    }

    private Task<SupervisorCandidate[]> StockBatchQuotesAsync(SupervisorInstrument[] selected,
        Dictionary<string, SupervisorInstrument> markets, long epoch, CancellationToken token,
        Func<SupervisorInstrument[]>? beforeSend = null) =>
        OnceAsync("t8407", epoch, q =>
        {
            var targets = beforeSend?.Invoke() ?? selected;
            XingTrInput.Set(q, "t8407InBlock", ("nrec", targets.Length.ToString(CultureInfo.InvariantCulture)),
                ("shcode", string.Concat(targets.Select(s => s.Symbol))));
        },
            q => Enumerable.Range(0, q.GetBlockCount("t8407OutBlock1"))
                .Select(i => markets.TryGetValue(Text(q, "t8407OutBlock1", "shcode", i), out var item)
                    ? new SupervisorCandidate(item, SafeDecimal(q, "t8407OutBlock1", "price", i),
                        SafeDecimal(q, "t8407OutBlock1", "diff", i), SafeInteger(q, "t8407OutBlock1", "volume", i))
                    {
                        TradingValue = SafeDecimal(q, "t8407OutBlock1", "value", i),
                        DayOpen = SafeDecimal(q, "t8407OutBlock1", "open", i),
                        DayHigh = SafeDecimal(q, "t8407OutBlock1", "high", i),
                        DayLow = SafeDecimal(q, "t8407OutBlock1", "low", i),
                        BestBid = SafeDecimal(q, "t8407OutBlock1", "bidho", i),
                        BestAsk = SafeDecimal(q, "t8407OutBlock1", "offerho", i),
                        Sources = ["일괄 시세"],
                        IsWatchlist = item.IsWatchlist
                    }
                    : null)
                .OfType<SupervisorCandidate>().ToArray(), token, beforeSend is null ? XingRequestPriority.Background : XingRequestPriority.AnalysisQuote);

    private Task<SupervisorCandidate[]> FutureMoversAsync(SupervisorInstrument[] selected,
        Dictionary<string, SupervisorInstrument> markets, long epoch, string sourceLabel, CancellationToken token,
        Func<SupervisorInstrument[]>? beforeSend = null) =>
        OnceAsync("o3107", epoch, q =>
        {
            selected = beforeSend?.Invoke() ?? selected;
            q.ClearBlockdata("o3107InBlock");
            q.SetBlockCount("o3107InBlock", selected.Length);
            for (var i = 0; i < selected.Length; i++) q.SetFieldData("o3107InBlock", "symbol", i, selected[i].Symbol);
        }, q => Enumerable.Range(0, q.GetBlockCount("o3107OutBlock"))
            .Select(i => markets.TryGetValue(Text(q, "o3107OutBlock", "symbol", i), out var item)
                ? new SupervisorCandidate(item, SafeDecimal(q, "o3107OutBlock", "price", i),
                    SafeDecimal(q, "o3107OutBlock", "diff", i), SafeInteger(q, "o3107OutBlock", "volume", i))
                {
                    DayOpen = SafeDecimal(q, "o3107OutBlock", "open", i),
                    DayHigh = SafeDecimal(q, "o3107OutBlock", "high", i),
                    DayLow = SafeDecimal(q, "o3107OutBlock", "low", i),
                    BestBid = SafeDecimal(q, "o3107OutBlock", "bidho1", i),
                    BestAsk = SafeDecimal(q, "o3107OutBlock", "offerho1", i),
                    Sources = [sourceLabel],
                    IsWatchlist = item.IsWatchlist
                }
                : null)
            .OfType<SupervisorCandidate>().ToArray(), token, beforeSend is null ? XingRequestPriority.Background : XingRequestPriority.AnalysisQuote);

    internal static SupervisorInstrument? FutureInstrument(OFutureContract row, bool isWatchlist = false)
    {
        var id = MarketReadService.InstrumentId(row);
        var marker = id.LastIndexOf('@');
        if (marker < 0 || MarketTime.FutureZone(row.ExchangeCode.Trim().ToUpperInvariant()) is null) return null;
        return new(id, "OFuture", row.Symbol, row.Name, row.ExchangeCode.Trim().ToUpperInvariant(), id[(marker + 1)..])
        {
            MasterTick = (decimal)row.TickSize, TickValue = (decimal)row.TickValue, Margin = (decimal)row.OpeningMargin,
            Currency = row.CurrencyCode,
            BaseProductCode = string.IsNullOrWhiteSpace(row.BaseProductCode) ? null : row.BaseProductCode.Trim(),
            IsWatchlist = isWatchlist
        };
    }

    public async Task<SupervisorQuote> ReadQuoteAsync(SupervisorInstrument instrument, int intervalMinutes, CancellationToken token)
    {
        var epoch = RequireEpoch();
        var stock = instrument.Market == "Stock";
        var zone = stock ? MarketTime.Seoul : MarketTime.FutureZone(instrument.Exchange)
            ?? throw new InvalidOperationException("거래소 시간대를 식별할 수 없습니다.");
        var bars = marketData == null ? null :
            await marketData.RecentConfirmedAsync(instrument, intervalMinutes, epoch, token).ConfigureAwait(false);
        if (bars == null)
        {
            bars = await BarsAsync(instrument, intervalMinutes, stock, zone, epoch, token).ConfigureAwait(false);
            if (marketData != null)
                bars = marketData.ValidateLiveBars(instrument,intervalMinutes,epoch,bars,clock.GetUtcNow());
        }
        CheckEpoch(epoch);
        return stock
            ? await StockQuoteAsync(instrument, bars, epoch, token).ConfigureAwait(false)
            : await FutureQuoteAsync(instrument, bars, zone, epoch, token).ConfigureAwait(false);
    }

    public Task<SupervisorQuote> ReadScalpQuoteAsync(SupervisorInstrument item, long epoch, CancellationToken token)
    {
        CheckEpoch(epoch);
        if (item.Market == "Stock") return StockQuoteAsync(item,[],epoch,token);
        var zone = MarketTime.FutureZone(item.Exchange) ?? throw new InvalidOperationException("거래소 시간대 미확인");
        return FutureQuoteAsync(item,[],zone,epoch,token);
    }

    private Task<SupervisorBar[]> BarsAsync(SupervisorInstrument instrument, int minutes, bool stock,
        TimeZoneInfo zone, long epoch, CancellationToken token)
    {
        var code = stock ? "t8412" : "o3103";
        var count = minutes.ToString(CultureInfo.InvariantCulture);
        return OnceAsync(code, epoch, q =>
        {
            if (stock)
                XingTrInput.Set(q, "t8412InBlock", ("shcode", instrument.Symbol), ("ncnt", count), ("qrycnt", "80"),
                    ("nday", "0"), ("sdate", ""), ("stime", ""), ("edate", "99999999"), ("etime", ""),
                    ("cts_date", ""), ("cts_time", ""), ("comp_yn", "N"), ("krx_mmk_gubun", "K"));
            else
                XingTrInput.Set(q, "o3103InBlock", ("shcode", instrument.Symbol), ("ncnt", count),
                    ("readcnt", "80"), ("cts_date", ""), ("cts_time", ""));
        }, q =>
        {
            if (Text(q, code + "OutBlock", "shcode") != instrument.Symbol)
                throw new InvalidOperationException("분봉 조회 종목이 일치하지 않습니다.");
            var now = clock.GetUtcNow();
            var block = code + "OutBlock1";
            return Enumerable.Range(0, q.GetBlockCount(block)).Select(i =>
            {
                var opened = LocalAt(Text(q, block, "date", i), Text(q, block, "time", i), zone);
                var closed = opened?.AddMinutes(minutes);
                return closed is { } at && at <= now
                    ? new SupervisorBar(at, Decimal(q, block, "open", i), Decimal(q, block, "high", i),
                        Decimal(q, block, "low", i), Decimal(q, block, "close", i),
                        Integer(q, block, stock ? "jdiff_vol" : "volume", i)) : null;
            }).OfType<SupervisorBar>().Where(bar => bar.High >= bar.Low && bar.Close > 0 && bar.Volume >= 0)
                .DistinctBy(bar => bar.ClosedAt).OrderBy(bar => bar.ClosedAt).ToArray();
        }, token);
    }

    private async Task<SupervisorQuote> StockQuoteAsync(SupervisorInstrument instrument, SupervisorBar[] bars,
        long epoch, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token).ConfigureAwait(false);
        var fund = instrument.IsEtf || await db.Stocks.AsNoTracking().AnyAsync(row => row.shcode == instrument.Symbol && row.etfgubun == "1", token)
            .ConfigureAwait(false);
        return await OnceAsync("t1101", epoch, q => XingTrInput.Set(q, "t1101InBlock", ("shcode", instrument.Symbol)), q =>
        {
            const string block = "t1101OutBlock";
            if (Text(q, block, "shcode") != instrument.Symbol) throw new InvalidOperationException("호가 조회 종목이 일치하지 않습니다.");
            var now = clock.GetUtcNow();
            var local = TimeZoneInfo.ConvertTime(now, MarketTime.Seoul);
            var price = Decimal(q, block, "price");
            var floor = Decimal(q, block, "dnlmtprice");
            var ceiling = Decimal(q, block, "uplmtprice");
            var bid = SafeDecimal(q, block, "bidho1") ?? 0m;
            var ask = SafeDecimal(q, block, "offerho1") ?? 0m;
            var at = KoreaTime(KoreaDay(now), Text(q, block, "hotime"));
            var book = bid > 0 && ask > 0;
            var sessionOpen = local.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) &&
                local.Hour >= 9 && local.TimeOfDay < TimeSpan.FromHours(15.5);
            return new SupervisorQuote(instrument, at ?? DateTimeOffset.MinValue, price, SupervisorOrderRules.StockTick(price, fund),
                "KRW", floor, ceiling, bars)
            {
                Tradable = at is not null && sessionOpen && book && floor > 0 && price >= floor && price <= ceiling,
                IsFund = fund,
                SessionOpen = new DateTimeOffset(local.Date.AddHours(9),local.Offset),
                SessionClose = new DateTimeOffset(local.Date.AddHours(15.5),local.Offset),
                BookObservedAt = at,
                BookReceivedAt = now,
                AskDepth = long.TryParse(Text(q, block, "offerrem1"),out var offers) ? offers : 0,
                BidDepth = long.TryParse(Text(q, block, "bidrem1"),out var bids) ? bids : 0,
                BestBid = bid,
                BestAsk = ask
            };
        }, token).ConfigureAwait(false);
    }

    private Task<SupervisorQuote> FutureQuoteAsync(SupervisorInstrument instrument, SupervisorBar[] bars,
        TimeZoneInfo zone, long epoch, CancellationToken token) =>
        OnceAsync("o3105", epoch, q => XingTrInput.Set(q, "o3105InBlock", ("symbol", instrument.Symbol)), q =>
        {
            const string block = "o3105OutBlock";
            string Field(string name) => Text(q, block, name);
            var contract = MarketReadService.FormatContractMonth(Field("LstngYr"), Field("LstngM"));
            if (Field("Symbol") != instrument.Symbol || Field("ExchCd").ToUpperInvariant() != instrument.Exchange ||
                contract is null || instrument.ContractMonth != contract)
                throw new InvalidOperationException("시세 조회의 해외선물 거래소·계약월이 일치하지 않습니다.");
            var now = clock.GetUtcNow();
            var opened = LocalAt(Field("OvsStrDay"), Field("OvsStrTm"), zone);
            var closed = LocalAt(Field("OvsEndDay"), Field("OvsEndTm"), zone);
            var at = LocalAt(Field("OvsDate"), Field("TrdTm"), zone);
            var lastDay = ParseDay(Field("MtrtDt"));
            var expiry = ParseDay(Field("FnlDlDt"));
            var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).Date);
            var price = Decimal(q, block, "TrdP");
            var tick = Decimal(q, block, "UntPrc");
            return new SupervisorQuote(instrument, at ?? DateTimeOffset.MinValue, price,
                tick, Field("CrncyCd").ToUpperInvariant(), 0, 0, bars)
            {
                Tradable = at is not null && opened <= now && now < closed && day < lastDay && day < expiry,
                SessionOpen = opened, SessionClose = closed,
                FinalTradeDay = expiry < lastDay ? expiry : lastDay,
                EntryMargin = Math.Max(Decimal(q, block, "OpngMgn"), Decimal(q, block, "MntncMgn")),
                TickValue = SafeDecimal(q, block, "MnChgAmt") ?? 0m
            };
        }, token);

    private async Task<OFutureContract?> ResolveFutureContractAsync(string symbol, CancellationToken token)
    {
        if (futureMaster?.FindMasterOrWatchlistContract(symbol) is { } cached)
            return cached;

        await using var db = await factory.CreateDbContextAsync(token).ConfigureAwait(false);
        try
        {
            var master = await db.OFutureMasterContracts.AsNoTracking()
                .SingleOrDefaultAsync(value => value.Symbol == symbol, token).ConfigureAwait(false);
            if (master is not null)
                return master.ToContract();
        }
        catch
        {
            // 테이블 미존재 환경 대비
        }

        return await db.OFutureContracts.AsNoTracking()
            .SingleOrDefaultAsync(value => value.Symbol == symbol, token).ConfigureAwait(false);
    }

    internal static SupervisorDispatch FutureDispatch(bool attempted, OFutureOrderResult result, string code)
    {
        if (attempted && result.Success && long.TryParse(result.OrderNumber, out var number) && number > 0)
            return new(true, number.ToString(CultureInfo.InvariantCulture));
        var detail = result.Success ? "유효한 주문번호가 없습니다." : result.Message;
        return new(attempted, null, $"{code} · {detail}");
    }

    public async Task<SupervisorDispatch> SubmitAsync(SupervisorAccountState account, SupervisorQuote quote,
        SupervisorScriptOrder order, Func<bool> stillCurrent, CancellationToken token)
    {
        var instrument = quote.Instrument;
        var password = Password(account.Account);
        var attempted = false;
        bool Current() => Epoch == account.Epoch && account.ConnectionGeneration == queries.ConnectionGeneration && stillCurrent();
        void Mark() => attempted = true;
        if (instrument.Market == "Stock")
        {
            var request = new CSPAT00600InBlock1
            {
                AcntNo = account.Account.Number, InptPwd = password, IsuNo = instrument.Symbol, OrdQty = order.Quantity,
                OrdPrc = (double)order.LimitPrice, BnsTpCode = order.Side == SupervisorOrderSide.Buy ? "2" : "1",
                OrdprcPtnCode = "00", MgntrnCode = "000", OrdCndiTpCode = "0"
            };
            var task = await Application.Current.Dispatcher.InvokeAsync(
                () => stocks.PlaceReviewedOrderAsync(request, Current, Mark, token), System.Windows.Threading.DispatcherPriority.Normal, token).Task.ConfigureAwait(false);
            CSPAT00600OrderResult receipt;
            try { receipt = await task.ConfigureAwait(false); }
            catch (OperationCanceledException) when (!attempted) { return new(false,null); }
            return new(attempted, receipt.OutBlock2?.OrdNo is > 0 and var number
                ? number.ToString(CultureInfo.InvariantCulture) : null);
        }

        var row = await ResolveFutureContractAsync(instrument.Symbol, token).ConfigureAwait(false);
        // Keep the contract identity and risk currency checks independent of the
        // reserved SPACE fields in the order TR.
        if (row is null || FutureInstrument(row)?.Id != instrument.Id || row.CurrencyCode != quote.Currency ||
            instrument.ContractMonth is null)
            return new(false, null, "CIDBT00100 · 계약 원장, 통화 또는 만기월 불일치");
        var requestFuture = new OFutureOrderRequest
        {
            OrderDate = DateKey(account.TradeDay), AccountNumber = account.Account.Number, Password = password,
            Symbol = instrument.Symbol, OrderPatternCode = "2",
            BuySellCode = order.Side == SupervisorOrderSide.Buy ? "2" : "1",
            Price = (double)order.LimitPrice, Quantity = order.Quantity
        };
        var dispatch = await Application.Current.Dispatcher.InvokeAsync(
            () => futures.PlaceGuardedOrderAsync(requestFuture, Current, Mark, token), System.Windows.Threading.DispatcherPriority.Normal, token).Task.ConfigureAwait(false);
        OFutureOrderResult result;
        try { result = await dispatch.ConfigureAwait(false); }
        catch (OperationCanceledException) when (!attempted) { return new(false,null,"CIDBT00100 · 전송 전 취소"); }
        return FutureDispatch(attempted, result, "CIDBT00100");
    }

    public async Task<SupervisorCancel> CancelAsync(SupervisorAccountState account, SupervisorInstrument instrument,
        SupervisorBrokerOrder pendingOrder, Func<bool> stillCurrent, CancellationToken token)
    {
        bool Current() => Epoch == account.Epoch && account.ConnectionGeneration == queries.ConnectionGeneration && stillCurrent();
        if (!Current() || pendingOrder.Remaining <= 0)
            return new(false, "취소 전 세션 변경 또는 잔량 없음");
        var password = Password(account.Account);
        if (instrument.Market == "Stock")
        {
            if (!long.TryParse(pendingOrder.Number, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ordNo) || ordNo <= 0)
                return new(false, "취소할 원주문번호 오류");
            var cancelTask = await Application.Current.Dispatcher.InvokeAsync(
                () => stocks.CancelReviewedOrderAsync(new CSPAT00800InBlock1
                {
                    OrgOrdNo = ordNo, AcntNo = account.Account.Number, InptPwd = password,
                    IsuNo = instrument.Symbol, OrdQty = pendingOrder.Remaining
                },Current,null,token),
                System.Windows.Threading.DispatcherPriority.Normal, token).Task.ConfigureAwait(false);
            var cancelResult = await cancelTask.ConfigureAwait(false);
            return new(cancelResult.Success);
        }

        var row = await ResolveFutureContractAsync(instrument.Symbol, token).ConfigureAwait(false);
        if (row is null) return new(false, "CIDBT01000 · 계약 원장 미확인");
        var cancelReq = new OFutureOrderRequest
        {
            OrderDate = DateKey(account.TradeDay), AccountNumber = account.Account.Number, Password = password,
            Symbol = instrument.Symbol, OriginalOrderNumber = pendingOrder.Number
        };
        var futCancelTask = await Application.Current.Dispatcher.InvokeAsync(
            () => futures.CancelCoreAsync(cancelReq, Current, null, token),
            System.Windows.Threading.DispatcherPriority.Normal, token).Task.ConfigureAwait(false);
        var futCancel = await futCancelTask.ConfigureAwait(false);
        return new(futCancel.Success, futCancel.Success ? null : $"CIDBT01000 · {futCancel.Message}");
    }

    public async Task<SupervisorDispatch> ModifyAsync(SupervisorAccountState account, SupervisorQuote quote,
        SupervisorBrokerOrder pendingOrder, decimal newLimitPrice, Func<bool> stillCurrent, CancellationToken token)
    {
        bool Current() => Epoch == account.Epoch && account.ConnectionGeneration == queries.ConnectionGeneration && stillCurrent();
        if (!Current() || pendingOrder.Remaining <= 0 || newLimitPrice <= 0)
            return new(false, null, "정정 전 세션 변경 또는 잔량·가격 오류");
        var instrument = quote.Instrument;
        var password = Password(account.Account);
        var attempted = false;
        void Mark() => attempted = true;
        if (instrument.Market == "Stock")
        {
            if (!long.TryParse(pendingOrder.Number, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ordNo) || ordNo <= 0)
                return new(false, null);
            var modTask = await Application.Current.Dispatcher.InvokeAsync(
                () => stocks.ModifyReviewedOrderAsync(new CSPAT00700InBlock1
                {
                    OrgOrdNo = ordNo, AcntNo = account.Account.Number, InptPwd = password, IsuNo = instrument.Symbol,
                    OrdQty = pendingOrder.Remaining, OrdPrc = (double)newLimitPrice, OrdprcPtnCode = "00", OrdCndiTpCode = "0"
                }, Current, Mark, token),
                System.Windows.Threading.DispatcherPriority.Normal, token).Task.ConfigureAwait(false);
            var modResult = await modTask.ConfigureAwait(false);
            return new(attempted, modResult.OutBlock2?.OrdNo is > 0 and var newNo
                ? newNo.ToString(CultureInfo.InvariantCulture) : null);
        }

        var row = await ResolveFutureContractAsync(instrument.Symbol, token).ConfigureAwait(false);
        if (row is null || FutureInstrument(row)?.Id != instrument.Id || instrument.ContractMonth is null)
            return new(false, null, "CIDBT00900 · 계약 원장 또는 만기월 불일치");
        var modReq = new OFutureOrderRequest
        {
            OrderDate = DateKey(account.TradeDay), AccountNumber = account.Account.Number, Password = password,
            OriginalOrderNumber = pendingOrder.Number, Symbol = instrument.Symbol, OrderPatternCode = "2",
            BuySellCode = pendingOrder.Side == SupervisorOrderSide.Buy ? "2" : "1",
            Price = (double)newLimitPrice, Quantity = pendingOrder.Remaining
        };
        var futModTask = await Application.Current.Dispatcher.InvokeAsync(
            () => futures.ModifyCoreAsync(modReq, Current, Mark, token),
            System.Windows.Threading.DispatcherPriority.Normal, token).Task.ConfigureAwait(false);
        var futMod = await futModTask.ConfigureAwait(false);
        return FutureDispatch(attempted, futMod, "CIDBT00900");
    }

    private static decimal? SafeDecimal(IXAQueryService q, string block, string field, int row = 0) =>
        decimal.TryParse(Text(q, block, field, row), NumberStyles.Number, CultureInfo.InvariantCulture, out var number) ? number : null;

    private static long? SafeInteger(IXAQueryService q, string block, string field, int row = 0) =>
        long.TryParse(Text(q, block, field, row), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) && number >= 0 ? number : null;

    private static DateTimeOffset? LocalAt(string date, string time, TimeZoneInfo zone) =>
        time.Length >= 6 && MarketTime.TryTime(date, time[..6], out var local) && MarketTime.TryUtc(local, zone, out var utc) ? utc : null;

    private static bool IsQueryFailure(Exception ex, CancellationToken token) => !token.IsCancellationRequested &&
        ex is InvalidOperationException or TimeoutException or OperationCanceledException or XingQueryException;
}
