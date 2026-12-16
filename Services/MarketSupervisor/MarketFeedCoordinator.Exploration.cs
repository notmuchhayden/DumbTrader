using System.Collections.Concurrent;
using System.Windows;

namespace DumbTrader.Services;

internal sealed partial class MarketFeedCoordinator
{
    private const string Scout = "supervisor-scout";
    private readonly ConcurrentDictionary<(string Market,string Symbol),SupervisorInstrument> _exploring = new();
    private readonly ConcurrentDictionary<string,(long? Epoch,DateTimeOffset At,SupervisorCandidate Quote)> _liveMovers = new();
    private volatile string[] _scalpMarkets = [];
    private long _failed;
    private long _fullScanTicks;
    private long _scanEpoch = -1;
    private long _explorationVersion;
    private readonly Dictionary<string, DateTimeOffset> _keepUntil = new();
    private readonly Dictionary<string,(int Count,DateTimeOffset Retry)> _failures = new();
    private long _registered;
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

    private const int ScoutCapacity = 24;
    private const int OptionalCapacity = 48;

    private DateTimeOffset? FullScan => Interlocked.Read(ref _fullScanTicks) is > 0 and var ticks
        ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;

    internal string ExplorationStatus => $"탐색 구독 {_exploring.Count} · 운용·분석 등록 {_registered} · 등록 실패 {_failed} · 전 시장 조회 {FullScan:HH:mm:ss} UTC" +
        string.Concat(_coverage.Select(p=>$"\n{p.Key} · {p.Value.Description}"));

    internal void RestrictExploration(string[] markets)
    {
        if (_scalpMarkets.Except(markets).Any()) Explore(markets,_exploring.Values);
    }

    internal void Explore(string[] markets, IEnumerable<SupervisorInstrument> items)
    {
        _scalpMarkets = markets;
        foreach (var id in _coverage.Keys.Except(markets)) _coverage.TryRemove(id,out _);
        var generation = Interlocked.Increment(ref _explorationVersion);
        var candidates = items.Where(i => markets.Contains(i.Market)).DistinctBy(i=>i.Id).ToArray();
        void Apply()
        {
            if (generation != Interlocked.Read(ref _explorationVersion)) return;
            var now = _clock.GetUtcNow();
            var retained = _exploring.Values.Where(i => markets.Contains(i.Market) &&
                _keepUntil.GetValueOrDefault(i.Id)>now);
            var desired = retained.Concat(candidates).Where(Eligible).DistinctBy(i => (i.Market,i.Symbol))
                .GroupBy(i => i.Market).SelectMany(g => g.Take(ScoutCapacity)).ToDictionary(i => (i.Market,i.Symbol));
            foreach (var (key,item) in _exploring)
            {
                if (desired.GetValueOrDefault(key)?.Id == item.Id) continue;
                try
                {
                    if (item.Market == "Stock") _stockFeed?.UnsubscribeStockRealData(item.Symbol,
                        item.Exchange == "KOSDAQ" ? MarketType.KOSDAQ : MarketType.KOSPI,Scout);
                    else _futureFeed?.UnsubscribeTrade(item.Symbol,Scout);
                }
                catch { Interlocked.Increment(ref _failed); }
                _exploring.TryRemove(key,out _);
                _liveMovers.TryRemove(item.Id,out _);
                _keepUntil.Remove(item.Id);
                if (item.Market == "OFuture")
                    lock (_subscriptionGate)
                        if (!_subscribed.ContainsKey(item.Id)) _futureExchanges.TryRemove(item.Symbol,out _);
            }
            foreach (var (key,item) in desired)
            {
                if (_exploring.ContainsKey(key)) continue;
                try
                {
                    if (item.Market == "Stock" && _stockFeed != null)
                        _stockFeed.Subscribe(item.Symbol,item.Exchange == "KOSDAQ" ? MarketType.KOSDAQ : MarketType.KOSPI,Scout,false);
                    else if (item.Market == "OFuture" && _futureFeed?.SubscribeTrade(item.Symbol,Scout)==true)
                        _futureExchanges[item.Symbol] = item.Exchange;
                    else continue;
                    _exploring[key]=item;
                    _keepUntil[item.Id]=now.AddSeconds(45);
                }
                catch { Interlocked.Increment(ref _failed); }
            }
        }
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.CheckAccess()) Apply();
        else _ = dispatcher.BeginInvoke(Apply);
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
