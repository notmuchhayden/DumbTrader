using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;

namespace DumbTrader.Services;

internal sealed record SupervisorBook(decimal? Bid, decimal? Ask, DateTimeOffset? AsOfUtc,
    DateTimeOffset? ReceivedUtc, string Source, string Status)
{
    internal bool Historical { get; init; }
    internal string? RawTime { get; init; }
    internal static SupervisorBook FromQuery(BrokerQueryResult result)
    {
        var row = result.Rows.FirstOrDefault();
        var asOf = result.AsOfUtc;
        if (asOf is null && result.ReceivedAtUtc is { } received &&
            row?.GetValueOrDefault("quoteTimeKorea") is string raw &&
            MarketTime.TryTime(MarketTime.KoreaDay(received).ToString("yyyyMMdd"), raw, out var local) &&
            MarketTime.TryUtc(local, MarketTime.Seoul, out var utc)) asOf = utc;
        return new(row?.GetValueOrDefault("bestBid") as decimal?, row?.GetValueOrDefault("bestAsk") as decimal?,
            asOf, result.ReceivedAtUtc, $"{result.TrCode}/{result.Source}",
            $"{result.Status} · {result.Rows.Count}행 {result.MissingReason} {result.TimeoutDetail}")
        {
            Historical = result.Status != "ok",
            RawTime = (row?.GetValueOrDefault("quoteTimeKorea") ?? row?.GetValueOrDefault("quoteTime")) as string
        };
    }

    public string Quality => (Bid is > 0, Ask is > 0) switch
    {
        (false, false) => "호가 없음",
        (false, true) => "매수호가 없음",
        (true, false) => "매도호가 없음",
        _ => Ask < Bid ? "호가 역전" : "양방향"
    };

    internal bool Recent(DateTimeOffset now) =>
        !Historical && ReceivedUtc is { } received && Fresh(received, now) &&
        (AsOfUtc is not { } at || Fresh(at, now)) && (Bid > 0 || Ask > 0) && Quality != "호가 역전";

    private static bool Fresh(DateTimeOffset at, DateTimeOffset now) =>
        at <= now && now - at <= TimeSpan.FromSeconds(5);

    internal string Describe(DateTimeOffset now)
    {
        string Stamp(DateTimeOffset? time) => time is not { } at ? "미확인" :
            $"{TimeZoneInfo.ConvertTime(at, MarketTime.Seoul):MM-dd HH:mm:ss.fff} KST " +
            (at > now ? "(시각 불일치)" : $"({(now - at).TotalSeconds:F1}초 전{(now - at > TimeSpan.FromSeconds(5) ? " · 지연" : "")})");
        return $"{(Recent(now) ? "" : "참고 전용 · ")}{Quality} · 매수 {Bid?.ToString() ?? "—"} / 매도 {Ask?.ToString() ?? "—"} · {Source} · {Status.Trim()} " +
            $"· 기준 {Stamp(AsOfUtc)} · 수신 {Stamp(ReceivedUtc)}";
    }
}

internal sealed partial class CodexSupervisorAnalyst
{
    // Only analysis reads share these snapshots. Execution still uses its own validated feed.
    private sealed class BookSlot
    {
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal volatile SupervisorBook? Snapshot;
        internal DateTimeOffset RetryAt;
        internal string Failure = "";
    }

    private readonly ConcurrentDictionary<(long Epoch, string Id), BookSlot> _slots = new();
    private BookSlot Slot(long epoch, string id) => _slots.GetOrAdd((epoch, id), _ => new());

    private SupervisorBook? Latest(SupervisorInstrument item, long epoch, SupervisorBook? local)
    {
        var now = clock.GetUtcNow();
        var live = feed?.AnalysisBook(item, epoch);
        if (live?.Status == "실시간 수신" && live.Recent(now)) return live;
        return new[] { Slot(epoch, item.Id).Snapshot, local, live }
            .Where(b => b is not null && (b.ReceivedUtc is null || now - b.ReceivedUtc <= TimeSpan.FromMinutes(5)))
            .OrderByDescending(b => b!.Recent(now)).ThenByDescending(b => b!.ReceivedUtc).FirstOrDefault();
    }

    private SupervisorBook Unavailable(BookSlot slot, SupervisorBook? previous, string source, string reason)
    {
        slot.RetryAt = clock.GetUtcNow().AddSeconds(12);
        slot.Failure = reason;
        return slot.Snapshot = previous is null ? new(null, null, null, null, source, reason) :
            previous with { Status = $"갱신 실패 · {reason}" };
    }

    internal async Task<SupervisorEvidence> ReadBookAsync(string key, SupervisorInstrument item, long epoch,
        SupervisorBook? local, Func<CancellationToken, Task<SupervisorEvidence>> read, CancellationToken token)
    {
        var slot = Slot(epoch, item.Id);
        await slot.Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var book = Latest(item, epoch, local);
            var now = clock.GetUtcNow();
            var reason = "";
            var code = item.Market == "Stock" ? "t1101" : "o3106";
            var budget = scheduler?.QuoteBudget(code) ?? TimeSpan.FromSeconds(4);
            if (book?.Recent(now) == true) reason = "최신 호가 재사용";
            else if (slot.RetryAt > now) reason = $"재시도 보류 · {slot.Failure}";
            else if (scheduler is null || scheduler.CanQueueResearch(budget, out reason, quote: true, code: code))
            {
                using var waiting = CancellationTokenSource.CreateLinkedTokenSource(token);
                waiting.CancelAfter(budget);
                void CheckLive()
                {
                    if (feed?.AnalysisBook(item, epoch)?.Recent(clock.GetUtcNow()) != true) return;
                    try { waiting.Cancel(); } catch (ObjectDisposedException) { }
                }
                if (feed is not null) feed.AnalysisBookChanged += CheckLive;
                try
                {
                    CheckLive();
                    var result = await read(waiting.Token).ConfigureAwait(false);
                    if (result.Book is { } fetched && fetched.Recent(clock.GetUtcNow()))
                    {
                        slot.Snapshot = fetched;
                        slot.RetryAt = default;
                        return result;
                    }
                    if (result.Book is { } fallback && (book?.ReceivedUtc is null || fallback.ReceivedUtc > book.ReceivedUtc))
                        book = fallback;
                    reason = result.Book?.Status ?? "호가 미수신";
                }
                catch (Exception ex) when (!token.IsCancellationRequested && IsToolFailure(ex))
                {
                    reason = $"{ex.GetType().Name} · {ex.Message}";
                }
                finally
                {
                    if (feed is not null) feed.AnalysisBookChanged -= CheckLive;
                }
                token.ThrowIfCancellationRequested();
                if (feed?.AnalysisBook(item, epoch) is { } arrived && arrived.Recent(clock.GetUtcNow()))
                {
                    book = arrived;
                    reason = "개별 조회 중 실시간 대체";
                }
                else
                {
                    if (waiting.IsCancellationRequested) reason = $"개별 호가 {budget.TotalSeconds:F0}초 제한 · {reason}";
                    book = Unavailable(slot, book, "get_orderbook", reason);
                }
            }
            now = clock.GetUtcNow();
            book = Latest(item, epoch, book) ?? new(null, null, null, null, "get_orderbook", reason);
            book = book with { Status = reason };
            var detail = book.Describe(now);
            return new(key, item.DisplayLabel, null, book.AsOfUtc, book.ReceivedUtc ?? now,
                JsonSerializer.Serialize(new { item.Id, orderBook = detail }))
                { InstrumentId = item.Id, Book = book, SupportsEntry = false };
        }
        finally { slot.Gate.Release(); }
    }

    private Task<SupervisorEvidence> ReadCatalogBookAsync(string key, SupervisorInstrument item, long epoch,
        Func<bool> reserve, Func<bool> current, CancellationToken token, Action<BrokerQueryResult>? count)
    {
        async Task<SupervisorEvidence> Fetch(CancellationToken lifetime)
        {
            var id = item.Market == "Stock" ? "stock.order_book" : "future.order_book";
            var result = await _tools.ReadAsync(id, new(item.Id, null, null, null), reserve, lifetime, current).ConfigureAwait(false);
            count?.Invoke(result);
            var book = SupervisorBook.FromQuery(result);
            return new(key, item.DisplayLabel, null, book.AsOfUtc, book.ReceivedUtc ?? clock.GetUtcNow(),
                JsonSerializer.Serialize(result, JsonSerializerOptions.Web))
            {
                Book = book, InstrumentId = item.Id,
                SupportsEntry = result.Status == "ok" && item.Market == "Stock" && book.Recent(clock.GetUtcNow()),
                Observations = MonitoringDecisionObservations.Query(result, item, null)
            };
        }
        return ReadBookAsync(key, item, epoch, null, Fetch, token);
    }

    internal async Task LoadBooksAsync(ISupervisorBroker broker, SupervisorInstrument[] items, long epoch,
        Guid sessionId, Dictionary<string, SupervisorBook> books, CancellationToken token)
    {
        if (items.Length == 0) return;
        var timer = Stopwatch.StartNew();
        var stock = items[0].Market == "Stock";
        var source = stock ? "t8407" : "o3107";
        var requested = 0;
        var replaced = 0;
        var reused = 0;
        var live = 0;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        var budget = scheduler?.QuoteBudget(source) ?? TimeSpan.FromSeconds(3);
        limit.CancelAfter(budget);
        foreach (var page in items.DistinctBy(i => i.Id).Chunk(stock ? 50 : 40))
        {
            token.ThrowIfCancellationRequested();
            if (broker.Epoch != epoch) throw new InvalidOperationException("호가 조회 전 로그인 세션 변경");
            var held = new List<BookSlot>();
            var pending = new List<SupervisorInstrument>();
            var reason = "응답 종목 누락";
            var querying = false;
            try
            {
                // Acquire overlapping pages in the same order, then recheck after other readers finish.
                foreach (var item in page.OrderBy(i => i.Id, StringComparer.Ordinal))
                {
                    var slot = Slot(epoch, item.Id);
                    var book = Latest(item, epoch, books.GetValueOrDefault(item.Id));
                    if (book?.Recent(clock.GetUtcNow()) != true)
                    {
                        await slot.Gate.WaitAsync(limit.Token).ConfigureAwait(false);
                        held.Add(slot);
                        book = Latest(item, epoch, book);
                    }
                    if (book is not null) books[item.Id] = book;
                    if (book?.Recent(clock.GetUtcNow()) == true)
                    {
                        if (book.Status == "실시간 수신") live++;
                        else reused++;
                    }
                    else if (slot.RetryAt > clock.GetUtcNow())
                        books[item.Id] = book ?? new(null, null, null, null, source, slot.Failure);
                    else pending.Add(item);
                }
                if (pending.Count > 0 && (scheduler is null ||
                    scheduler.CanQueueResearch(budget - timer.Elapsed, out reason, quote: true, code: source)))
                {
                    reason = "응답 종목 누락";
                    limit.Token.ThrowIfCancellationRequested();
                    querying = true;
                    var targets = pending.ToArray();
                    using var queued = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
                    var stage = 0; // 0 queued, 1 preparing, 2 replaced by live data
                    bool HasLive(SupervisorInstrument i) =>
                        feed?.AnalysisBook(i, epoch)?.Recent(clock.GetUtcNow()) == true;
                    void CheckLive()
                    {
                        if (Volatile.Read(ref stage) != 0 || !targets.All(HasLive) ||
                            Interlocked.CompareExchange(ref stage, 2, 0) != 0) return;
                        try { queued.Cancel(); } catch (ObjectDisposedException) { }
                    }
                    SupervisorInstrument[] BeforeSend()
                    {
                        if (Interlocked.CompareExchange(ref stage, 1, 0) != 0)
                            throw new OperationCanceledException(queued.Token);
                        var missing = targets.Where(i => !HasLive(i)).ToArray();
                        if (missing.Length == 0)
                        {
                            Interlocked.Exchange(ref stage, 2);
                            queued.Cancel();
                            throw new OperationCanceledException(queued.Token);
                        }
                        return missing;
                    }
                    SupervisorCandidate[] rows;
                    if (feed is not null) feed.AnalysisBookChanged += CheckLive;
                    try
                    {
                        CheckLive();
                        rows = await broker.ReadAnalysisQuotesAsync(targets, BeforeSend, queued.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (Volatile.Read(ref stage) == 2 && !token.IsCancellationRequested)
                    {
                        rows = [];
                    }
                    finally
                    {
                        if (feed is not null) feed.AnalysisBookChanged -= CheckLive;
                        foreach (var i in targets)
                        {
                            if (feed?.AnalysisBook(i, epoch) is not { } arrived || !arrived.Recent(clock.GetUtcNow())) continue;
                            books[i.Id] = arrived;
                            pending.Remove(i);
                            replaced++;
                        }
                        requested += targets.Length;
                    }
                    var received = clock.GetUtcNow();
                    var byId = rows.DistinctBy(r => r.Instrument.Id).ToDictionary(r => r.Instrument.Id);
                    foreach (var item in pending.ToArray())
                    {
                        if (!byId.TryGetValue(item.Id, out var row)) continue;
                        var slot = Slot(epoch, item.Id);
                        if (row.BestBid is not > 0 && row.BestAsk is not > 0)
                        {
                            books[item.Id] = Unavailable(slot, books.GetValueOrDefault(item.Id), source, "응답에 호가 없음");
                            pending.Remove(item);
                            continue;
                        }
                        books[item.Id] = slot.Snapshot = new(row.BestBid, row.BestAsk, null, received, source, "응답 수신");
                        slot.RetryAt = default;
                        pending.Remove(item);
                    }
                }
            }
            catch (Exception ex) when (!token.IsCancellationRequested && IsToolFailure(ex))
            {
                reason = (limit.IsCancellationRequested ? $"일괄 조회 시간 초과({budget.TotalSeconds:F0}초)" : "일괄 조회 실패") +
                    $" · {(!querying ? "중복 요청 대기 중 미전송" : source)} · {ex.Message}";
            }
            finally
            {
                if (!token.IsCancellationRequested)
                    foreach (var item in pending)
                        books[item.Id] = Unavailable(Slot(epoch, item.Id), books.GetValueOrDefault(item.Id), source, reason);
                foreach (var slot in held) slot.Gate.Release();
            }
            token.ThrowIfCancellationRequested();
            if (broker.Epoch != epoch) throw new InvalidOperationException("호가 조회 중 로그인 세션 변경");
            foreach (var item in page)
                books[item.Id] = Latest(item, epoch, books.GetValueOrDefault(item.Id)) ??
                    new(null, null, null, null, source, reason);
        }
        var now = clock.GetUtcNow();
        reasoningSink?.AppendStep(sessionId, new AiReasoningStepLog(0, now, "batch_orderbook",
            $"후보 호가 일괄 조회 · 양방향 {items.Count(i => books[i.Id].Quality == "양방향" && books[i.Id].Recent(now))}/{items.Length}건" +
            $" · 실시간 {live} · 캐시 {reused} · TR 대기 등록 {requested}종목 · 대기/조회 중 실시간 대체 {replaced}종목",
            string.Join("\n", items.Select(i => $"{i.DisplayLabel} · {books[i.Id].Describe(now)}" +
                (stock || feed is null ? "" : $" · {feed.FutureDiagnostics(i.Symbol, now)}"))), timer.ElapsedMilliseconds));
    }

    internal static string? LookupError(string? id, string market, SupervisorUniverse universe,
        Func<string, bool> isCandidate)
    {
        if (id is null) return "InstrumentId 누락(null)";
        if (string.IsNullOrWhiteSpace(id)) return "InstrumentId 빈 값";
        if (id != id.Trim()) return "InstrumentId 앞뒤 공백";
        if (!id.StartsWith(market + "/", StringComparison.Ordinal)) return "시장 불일치 또는 표준 ID 형식 오류";
        if (!universe.Instruments.TryGetValue(id, out var item)) return "종목 마스터에 없는 ID";
        if (item.Market != market) return "계좌와 종목의 시장 불일치";
        return isCandidate(id) ? null : "이번 분석의 전체 후보에 없는 종목";
    }
}
