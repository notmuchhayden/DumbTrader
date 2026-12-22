using System.Collections.Concurrent;

namespace DumbTrader.Services;

internal sealed partial class MarketFeedCoordinator
{
    private readonly ConcurrentDictionary<(string Market,string Symbol),SupervisorInstrument> _exploring = new();
    private readonly ConcurrentDictionary<string,(long? Epoch,DateTimeOffset At,SupervisorCandidate Quote)> _liveMovers = new();
    private volatile string[] _scalpMarkets = [];
    private long _failed;
    private long _fullScanTicks;
    private long _scanEpoch = -1;
    private readonly Dictionary<string,(int Count,DateTimeOffset Retry)> _failures = new();
    // Compare the same physical scan with the contemporaneous subscribed set, without extra queries.
    internal sealed class Coverage(DateTimeOffset at, HashSet<string> baseline, HashSet<string> subscribed)
    {
        private readonly ConcurrentDictionary<string,double> _late = new();
        internal int Missing => baseline.Count(id=>!subscribed.Contains(id));
        internal void Observe(string id,DateTimeOffset received)
        {
            if (!baseline.Contains(id) || subscribed.Contains(id) || received < at || _late.ContainsKey(id)) return;
            _late.TryAdd(id,(received-at).TotalSeconds);
        }

        internal string Description
        {
            get
            {
                var delays = _late.Values.ToArray();
                var delay = delays.Length == 0 ? "표본 없음" : $"{delays.Average():F1}초";
                return $"조회 후보 {baseline.Count} · 스캔 시 구독 누락 {Missing} · 이후 수신 {delays.Length} · 첫 수신 평균 지연 {delay}";
            }
        }
    }

    private readonly ConcurrentDictionary<string,Coverage> _coverage = new();
    internal void CompareCoverage(string market,DateTimeOffset at,IEnumerable<SupervisorCandidate> snapshot,
        IEnumerable<SupervisorCandidate> live)
    {
        if (!_scalpMarkets.Contains(market)) return;
        HashSet<string> Ids(IEnumerable<SupervisorCandidate> rows) => rows
            .Where(r=>r.Instrument.Market==market && XingSupervisorBroker.IsTradableCandidate(r))
            .Select(r=>r.Instrument.Id).ToHashSet();
        var ids = Ids(snapshot);
        if (ids.Count > 0) _coverage[market] = new(at,ids,Ids(live));
    }

    private SupervisorCodexSettings _limits = new(null,null);
    internal void ApplyLimits(SupervisorCodexSettings settings)
    {
        lock (_subscriptionGate) _limits = settings;
        SyncActiveInstruments(null);
    }
    private SupervisorInstrument[] _scouts = [];
    private Dictionary<string,int> _rank = new();
    private HashSet<string> _protectedIds = [];
    private FeedDecisions _decisions = new();

    // Merge current account decisions. A positive decision on another account wins over watch.
    internal sealed class FeedDecisions
    {
        private readonly HashSet<string> _selected = [], _conditional = [], _watch = [];
        internal void Add(SupervisorSelection selection, bool recheck)
        {
            var id = selection.InstrumentId;
            if (selection.Direction is "buy" or "short" or "sell" or "hold") _selected.Add(id);
            else if (recheck) _conditional.Add(id);
            else if (selection.Direction == "watch") _watch.Add(id);
        }

        internal int Priority(string id) => _selected.Contains(id) ? 2 : _conditional.Contains(id) ? 1 :
            _watch.Contains(id) ? -1 : 0;
    }

    // Rank within each market so contracts and shares never compete on raw volume.
    internal static IEnumerable<SupervisorInstrument> RankCandidates(IEnumerable<SupervisorCandidate> candidates)
    {
        foreach (var market in candidates.GroupBy(c => c.Instrument.Market))
        {
            var rows = market.OrderBy(c => c.Instrument.Id, StringComparer.Ordinal).ToArray();
            var ranks = new Dictionary<string,int>();
            void AddRank(Func<SupervisorCandidate,decimal?> metric)
            {
                int index = 0, rank = 0;
                decimal? previous = null;
                foreach (var row in rows.OrderByDescending(metric))
                {
                    var value = metric(row);
                    if (value != previous) rank = index;
                    previous = value;
                    index++;
                    ranks[row.Instrument.Id] = ranks.GetValueOrDefault(row.Instrument.Id) + rank;
                }
            }
            // t1463/t1441 report millions of KRW. Live price times volume is in KRW.
            AddRank(c => market.Key == "Stock" ? c.TradingValue ?? c.LastPrice * c.Volume / 1_000_000m : c.Volume);
            AddRank(c => c.VolumeSurgePercent);
            AddRank(c => market.Key == "Stock" ? c.ChangePercent :
                c.ChangePercent is decimal change ? Math.Abs(change) : null);
            foreach (var row in rows.OrderBy(c => ranks[c.Instrument.Id])) yield return row.Instrument;
        }
    }

    internal static SupervisorInstrument[] SelectTargets(IEnumerable<SupervisorInstrument> active,
        IEnumerable<SupervisorInstrument> analysis, IEnumerable<SupervisorInstrument> scouts,
        IEnumerable<SupervisorInstrument> research, IReadOnlySet<string> required, IReadOnlyDictionary<string,int> ranks,
        FeedDecisions? decisions = null, SupervisorCodexSettings? limits = null,
        IReadOnlySet<string>? continuingMinutes = null)
    {
        // Watch-only stocks may fill otherwise idle slots for one-minute
        // observations. Never displace a protected, assigned or actionable feed.
        var pool=analysis.ToArray();
        var standby=pool.Where(i=>i.Market=="Stock" && decisions?.Priority(i.Id)==-1)
            .OrderByDescending(i=>continuingMinutes?.Contains(i.Id)==true)
            .ThenBy(i=>ranks.GetValueOrDefault(i.Id,int.MaxValue)).ThenBy(i=>i.Id,StringComparer.Ordinal);
        IEnumerable<SupervisorInstrument> Ranked(IEnumerable<SupervisorInstrument> items) =>
            items.OrderBy(i => ranks.GetValueOrDefault(i.Id,int.MaxValue)).ThenBy(i => i.Id,StringComparer.Ordinal);
        return Ranked(active).Concat(Ranked(pool)).Concat(scouts).Concat(Ranked(research))
            .Where(i => required.Contains(i.Id) || (decisions?.Priority(i.Id) ?? 0) >= 0)
            .Concat(standby)
            .OrderByDescending(i => required.Contains(i.Id))
            .ThenByDescending(i => decisions?.Priority(i.Id) ?? 0)
            .DistinctBy(i => (i.Market,i.Symbol))
            .GroupBy(i => i.Market)
            .SelectMany(group => group.Take(Math.Max(limits?.WatchLimit(group.Key) ?? SupervisorCodexSettings.DefaultWatchLimit,
                group.Count(i => required.Contains(i.Id)))))
            .ToArray();
    }

    private DateTimeOffset? FullScan => Interlocked.Read(ref _fullScanTicks) is > 0 and var ticks
        ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;

    internal string WatchCounts
    {
        get
        {
            lock (_subscriptionGate)
            {
                string Count(string market)
                {
                    var items = _registered.Values.Where(i => i.Market == market).ToArray();
                    return $"{items.Length}/{_limits.WatchLimit(market)} (보호 {items.Count(i => _protectedIds.Contains(i.Id))})";
                }
                return $"AI 실시간 주식 {Count("Stock")} · 해외선물 {Count("OFuture")}";
            }
        }
    }

    internal string ExplorationStatus => $"{WatchCounts} · 등록 실패 {_failed} · 전 시장 조회 {FullScan:HH:mm:ss} UTC" +
        string.Concat(_coverage.Select(p=>$"\n{p.Key} · {p.Value.Description}"));

    internal void RestrictExploration(string[] markets)
    {
        if (!_scalpMarkets.Except(markets).Any()) return;
        _scalpMarkets = _scalpMarkets.Intersect(markets).ToArray();
        foreach (var id in _coverage.Keys.Except(markets)) _coverage.TryRemove(id,out _);
        SyncActiveInstruments(null);
    }

    internal void Explore(string[] markets, IEnumerable<SupervisorInstrument> items)
    {
        var ordered = items.DistinctBy(i => i.Id).ToArray();
        lock (_subscriptionGate)
        {
            _scalpMarkets = markets;
            _rank = ordered.Select((item,index) => (item.Id,index)).ToDictionary(x => x.Id,x => x.index);
            _scouts = ordered.Where(i => markets.Contains(i.Market)).ToArray();
        }
        foreach (var id in _coverage.Keys.Except(markets)) _coverage.TryRemove(id,out _);
        SyncActiveInstruments(null);
    }

    private void Capture(string market,string symbol,decimal price,decimal change,long volume,DateTimeOffset at)
    {
        if (!_exploring.TryGetValue((market,symbol),out var item) || volume <= 0 || price <= 0) return;
        var quote = new SupervisorCandidate(item,price,change,volume)
            { ObservedUtc = at, IsWatchlist=item.IsWatchlist, Sources=["구독 종목 실시간"] };
        _liveMovers[item.Id] = (_executor?.SessionEpoch,at,quote);
        _coverage.GetValueOrDefault(market)?.Observe(item.Id,_clock.GetUtcNow());
    }

    internal SupervisorCandidate[] FreshMovers(long epoch,DateTimeOffset now) => _liveMovers.Values
        .Where(v=>v.Epoch==epoch && v.At<=now && now-v.At<=TimeSpan.FromSeconds(3) &&
            _scalpMarkets.Contains(v.Quote.Instrument.Market)).Select(v=>v.Quote)
        .OrderByDescending(q=>q.ChangePercent).ToArray();

    internal void Scanned(DateTimeOffset now)
    {
        Interlocked.Exchange(ref _scanEpoch,_executor?.SessionEpoch ?? -1);
        Interlocked.Exchange(ref _fullScanTicks,now.UtcTicks);
    }
    internal bool CanUseStockRanking(DateTimeOffset now,int count) =>
        _scalpMarkets.Contains("Stock") && count >= 3 && (_executor?.SessionEpoch ?? -1) == Interlocked.Read(ref _scanEpoch) && FullScan is { } at && at <= now &&
        now-at < TimeSpan.FromMinutes(15) && MarketTime.KoreaDay(now)==MarketTime.KoreaDay(at);
}
