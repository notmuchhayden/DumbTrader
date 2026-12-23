using System.Globalization;

namespace DumbTrader.Services;

internal sealed class BackfillCoordinator(XingQueryExecutor archive, TimeProvider clock)
{
    private readonly record struct Request(string Scope, string Id, string Spec, int Minutes, DateOnly From, DateOnly To, long Epoch);
    private sealed record Waiter(Func<bool> Current, Func<bool> Reserve, CancellationToken Token)
    {
        internal bool Active => !Token.IsCancellationRequested && Current();
    }
    private sealed class Pending
    {
        internal readonly Guid? Owner = MarketRequestTrace.Current?.Id;
        internal readonly CancellationTokenSource Stop = new();
        internal readonly List<Waiter> Consumers = [];
        internal Task<Batch> Work = null!;
    }
    internal sealed record Batch(MarketBar[] Bars, bool Persisted = true, string? Failure = null);
    internal delegate Task<bool> WriteBatch(MarketBar[] bars, Func<bool> current, CancellationToken token);

    private readonly object _gate = new();
    private readonly Dictionary<Request,Pending> _active = [];
    private long _joined;
    internal long Joined => Interlocked.Read(ref _joined);

    internal async Task<MarketBar[]> ReadAsync(SupervisorInstrument item,int minutes,DateOnly from,DateOnly to,
        long epoch,Func<bool> current,Func<bool> reserve,CancellationToken token) =>
        (await FillAsync(item,minutes,from,to,epoch,"legacy",current,reserve,null,token).ConfigureAwait(false)).Bars;

    internal async Task<Batch> FillAsync(SupervisorInstrument item,int minutes,DateOnly from,DateOnly to,
        long epoch,string scope,Func<bool> current,Func<bool> reserve,WriteBatch? save,CancellationToken token)
    {
        if (from > to || to == DateOnly.MaxValue) return new([],false,"InvalidRequest");
        // t8412 accepts calendar bounds. o3103 always starts at the newest page.
        var key = new Request(scope,item.Id,MarketDataService.BarsKey(scope,new(item,minutes)).Spec,minutes,from,to,epoch);
        List<Task<Batch>> tasks = [];
        lock (_gate)
        {
            var cursor = from;
            var overlaps = _active.Keys.Where(k=>k.Scope==scope && k.Id==item.Id && k.Spec==key.Spec && k.Minutes==minutes &&
                k.Epoch==epoch && k.From<=to && k.To>=from &&
                (item.Market=="Stock" || k.From<=from && k.To>=to)).OrderBy(k=>k.From).ToArray();
            foreach (var existing in overlaps)
            {
                if (cursor>to) break;
                if (existing.To<cursor) continue;
                if (existing.From>cursor) Add(key with { From=cursor, To=existing.From.AddDays(-1) });
                Add(existing);
                cursor=existing.To.AddDays(1);
            }
            if (cursor<=to) Add(key with { From=cursor });
        }
        void Add(Request part) => tasks.Add(JoinAsync(item,part,current,reserve,save,token));
        var results=await Task.WhenAll(tasks).ConfigureAwait(false);
        if (!current() || archive.SessionEpoch != epoch) throw new OperationCanceledException(token);
        if (MarketSessionResolver.Dates(item,from,to) is not { } range) return new([],false,"UnknownSession");
        return new(results.SelectMany(p=>p.Bars).Where(b=>b.OpenUtc>=range.FromUtc && b.OpenUtc<range.ToUtc)
            .OrderBy(b=>b.OpenUtc).DistinctBy(b=>b.OpenUtc).ToArray(),results.All(p=>p.Persisted),
            results.FirstOrDefault(p=>p.Failure!=null)?.Failure);
    }

    private async Task<Batch> JoinAsync(SupervisorInstrument item,Request key,Func<bool> current,
        Func<bool> reserve,WriteBatch? save,CancellationToken token)
    {
        var epoch=key.Epoch;
        var waiter = new Waiter(current,reserve,token);
        if (!waiter.Active || archive.SessionEpoch != epoch) throw new OperationCanceledException(token);
        Pending pending;
        lock (_gate)
        {
            if (!_active.TryGetValue(key,out pending!))
            {
                if (_active.Count >= 12) throw new XingQueryException("busy","과거 자료 대기열 포화");
                _active[key] = pending = new();
                pending.Consumers.Add(waiter);
                Waiter[] Subscribers() { lock (_gate) return pending.Consumers.ToArray(); }
                pending.Work = Task.Run(() => LoadAsync(item,key.Minutes,key.From,key.To,epoch,save,
                    () => Subscribers().Any(w=>w.Active),
                    () => ResearchQueryBudget.ReserveAny(Subscribers().Where(w => w.Active).Select(w => w.Reserve)),
                    pending.Stop.Token));
            }
            else
            {
                pending.Consumers.Add(waiter);
                MarketRequestTrace.Current?.Linked(pending.Owner);
                archive.TrafficLog?.Chart(item.Market == "Stock" ? "t8412" : "o3103",
                    "backfill_join", pending.Owner, key.Minutes);
                Interlocked.Increment(ref _joined);
            }
        }
        try
        {
            var rows = await pending.Work.WaitAsync(token).ConfigureAwait(false);
            if (!waiter.Active || archive.SessionEpoch != epoch) throw new OperationCanceledException(token);
            return rows;
        }
        finally
        {
            bool last;
            lock (_gate)
            {
                pending.Consumers.Remove(waiter);
                last = pending.Consumers.Count == 0;
                if (last) _active.Remove(key);
            }
            if (last)
            {
                if (!pending.Work.IsCompleted) pending.Stop.Cancel();
                _ = pending.Work.ContinueWith(done => { _ = done.Exception; pending.Stop.Dispose(); },
                    CancellationToken.None,TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);
            }
        }
    }

    private async Task<Batch> LoadAsync(SupervisorInstrument item,int interval,DateOnly from,DateOnly to,
        long epoch,WriteBatch? save,Func<bool> current,Func<bool> reserve,CancellationToken token)
    {
        var zone = LocalMarketReader.Zone(item);
        if (zone == null || interval is not (1 or 5 or 10) || from > to) return new([],false,"InvalidRequest");
        var asOf = clock.GetUtcNow();
        bool stock = item.Market == "Stock";
        string code = stock ? "t8412" : "o3103";
        string input = code + "InBlock", header = code + "OutBlock", output = code + "OutBlock1";
        string volumeField = stock ? "jdiff_vol" : "volume";
        var fields = new Dictionary<string, string[]>
        {
            [header] = ["shcode", "cts_date", "cts_time"],
            [output] = ["date", "time", "open", "high", "low", "close", volumeField]
        };
        string dateKey = "", timeKey = "";
        var cursors = new HashSet<(string, string)>();
        var bars = new Dictionary<DateTimeOffset, MarketBar>();
        int pages = 0;
        bool bounded = false;
        string? failure = null;
        try
        {
            await archive.ReadAsync(code, (q, _) =>
            {
                if (archive.SessionEpoch != epoch || !current())
                    throw new InvalidOperationException("과거 자료 조회 중 세션 변경");
                if (!reserve()) throw new XingQueryException("budget_exhausted","과거 조회 예산 소진");
                // Set clears the entire block. Include the cursor and symbol on every page.
                var width=interval.ToString(CultureInfo.InvariantCulture);
                if (stock)
                    XingTrInput.Set(q,input,("shcode",item.Symbol),("ncnt",width),("qrycnt","1000"),
                        ("cts_date",dateKey),("cts_time",timeKey),("nday","0"),
                        ("sdate",from.ToString("yyyyMMdd",CultureInfo.InvariantCulture)),("stime",""),
                        ("edate",to.ToString("yyyyMMdd",CultureInfo.InvariantCulture)),("etime",""),
                        ("comp_yn","N"),("krx_mmk_gubun","K"));
                else
                    XingTrInput.Set(q,input,("shcode",item.Symbol),("ncnt",width),("readcnt","1000"),
                        ("cts_date",dateKey),("cts_time",timeKey));
            }, q => new XingTrResponse(code, q, fields: fields, maxRows: 1000), response =>
            {
                var count = response.GetBlockCount(output);
                if (count == 0)
                    return false;
                if (!response.GetFieldData(header, "shcode", 0).Trim().Equals(item.Symbol, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("과거 분봉 응답 종목 불일치");
                bool reachedStart = false;
                for (int n = 0; n < count; n++)
                {
                    string Field(string key) => response.GetFieldData(output, key, n).Trim();
                    bool Number(string key, out decimal value) => decimal.TryParse(Field(key), NumberStyles.Number, CultureInfo.InvariantCulture, out value);
                    if (!DateOnly.TryParseExact(Field("date"), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                        continue;
                    if (day < from)
                    {
                        reachedStart = true;
                        continue;
                    }

                    if (day > to || LocalMarketReader.BrokerClose(code, Field("date"), Field("time"), interval, zone,item.Id)is not { } at || at > asOf)
                        continue;
                    if (Number("open", out var open) && Number("high", out var high) && Number("low", out var low) && Number("close", out var close) && long.TryParse(Field(volumeField), out var volume) && low > 0 && low <= Math.Min(close, open) && high >= Math.Max(close, open) && volume >= 0)
                        bars.TryAdd(at, new(at.AddMinutes(-interval), at, open, high, low, close, volume,code,clock.GetUtcNow()));
                }

                if (response.Truncated) { bounded = true; return false; }
                if (reachedStart || !response.IsNext)
                    return false;
                dateKey = response.GetFieldData(header, "cts_date", 0).Trim();
                timeKey = response.GetFieldData(header, "cts_time", 0).Trim();
                bounded = ++pages >= 5 || response.Truncated || string.IsNullOrEmpty(dateKey) || !cursors.Add((dateKey, timeKey));
                return !bounded;
            }, token, XingRequestPriority.Research, paged: true, lifetime: TimeSpan.FromMinutes(2)).ConfigureAwait(false);
        }
        catch (XingQueryException ex) when (bars.Count>0)
        {
            // Preserve verified earlier pages when a later page cannot be sent.
            failure=ex.Code;
        }

        if (bounded) System.Diagnostics.Trace.TraceWarning("과거 봉 페이지 제한 · 남은 범위 재검사 필요");
        token.ThrowIfCancellationRequested();
        bool Valid() => current() && archive.SessionEpoch == epoch;
        if (!Valid()) throw new OperationCanceledException(token);
        var rows = bars.Values.OrderBy(b=>b.ClosedUtc).ToArray();
        var persisted = save == null || rows.Length == 0 || await save(rows,Valid,token).ConfigureAwait(false);
        return new(rows,persisted,failure ?? (bounded ? "PartialPage" : null));
    }
}
