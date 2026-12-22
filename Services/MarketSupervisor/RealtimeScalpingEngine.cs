using DumbTrader.Models;

namespace DumbTrader.Services;

internal sealed record FeedSample(string Market, string Symbol, string Code, DateTimeOffset? EventAt,
    DateTimeOffset Received, long Stamp, decimal Price = 0, long Size = 0, long Total = 0,
    long Buys = 0, long Sells = 0, decimal Bid = 0, decimal Ask = 0, long BidSize = 0,
    long AskSize = 0, bool Invalid = false, string? Status = null, string? Direction = null)
{
    public bool Trade => Code is "S3_" or "K3_" or "OVC";
    public string? BookClock { get; init; }
    public string? Venue { get; init; }
}

internal sealed record RealtimeHolding(int Side, decimal Entry, decimal Level, DateTimeOffset FirstFill);

internal sealed record ScalpingMetrics(int Seconds, decimal? ReturnPct, decimal Rate, long Volume,
    decimal? ValuePerSecond, decimal? Pressure, decimal UnknownRatio, decimal High, decimal Low);
internal sealed record SignalFrame(DateTimeOffset At, string Status, DateTimeOffset? TradeAt,
    DateTimeOffset? BookAt, decimal Bid, decimal Ask, decimal Price, decimal? Imbalance,
    ScalpingMetrics[] Windows, int Direction = 0, bool Triggered = false, long Transition = 0,
    DateTimeOffset? ValidUntil = null)
{
    internal DateTimeOffset? RecheckUntil { get; init; }
    internal long EntryDepth { get; init; }
}

/// <summary>One consumer per feed generation. All decisions use the clock supplied by the caller.</summary>
internal sealed class RealtimeScalpingEngine
{
    private readonly ScalpingPolicy _policy;
    private readonly TimeProvider _clock;
    internal readonly RealtimeRule Rule;
    // Aggregate by source second, preserving the range before the latest print.
    private sealed class Bucket(DateTimeOffset at)
    {
        internal readonly DateTimeOffset At = at;
        internal long Volume, Signed, Known;
        internal int Count;
        internal decimal High, Low, PriorHigh, PriorLow, Last, Value;
        internal void Add(FeedSample t,int side)
        {
            PriorHigh = High;
            PriorLow = Low;
            High = Math.Max(High,t.Price);
            Low = Count == 0 ? t.Price : Math.Min(Low,t.Price);
            Last = t.Price;
            Count++;
            checked
            {
                Volume += t.Size;
                Signed += t.Size * side;
                if (side != 0) Known += t.Size;
                Value += t.Size * t.Price;
            }
        }
    }
    private readonly Queue<Bucket> _trades = new();
    private Bucket? _tail;
    private int _count;
    private FeedSample? _last, _book, _unpairedBook;
    private DateTimeOffset _began, _next, _nextOpposite;
    private DateTimeOffset? _recoverBy;
    internal const string RecheckingBook = "진입 호가 재확인";
    private decimal _entryImbalance, _entrySpread, _entryLimit, _entryPrice;
    private int _latched;
    private decimal _triggerLevel;
    private long _transition;
    private DateTimeOffset? _expires;
    private static readonly int[] Windows = [1, 10, 30, 60];

    internal RealtimeScalpingEngine(ScalpingPolicy policy, TimeProvider clock, RealtimeRule rule)
    {
        Rule = rule;
        policy.Validate();
        _policy = policy;
        _clock = clock;
    }

    internal SignalFrame Reset(string reason)
    {
        _recoverBy = null;
        _trades.Clear();
        _tail = null;
        _count = 0;
        _last = _book = _unpairedBook = null;
        _latched = 0;
        _expires = null;
        return Frame(reason);
    }

    private SignalFrame Frame(string status) => new(_clock.GetUtcNow(), status, _last?.EventAt,
        _book?.EventAt, _book?.Bid ?? 0, _book?.Ask ?? 0, _last?.Price ?? 0, null, []);

    internal SignalFrame Observe(FeedSample sample, decimal tick, RealtimeHolding? holding = null, string? entryDirection = null)
    {
        var now = _clock.GetUtcNow();
        if (sample.Market switch
            {
                "Stock" => sample.Code is not ("S3_" or "K3_" or "HA_" or "H1_"),
                "OFuture" => sample.Code is not ("OVC" or "OVH"),
                _ => true
            } || (_last ?? _book ?? _unpairedBook) is { } source &&
                (source.Symbol != sample.Symbol || source.Market != sample.Market ||
                (source.Code is "K3_" or "HA_") != (sample.Code is "K3_" or "HA_")))
            return Reset("체결·호가 원천 변경");
        // A missing/ambiguous OVH clock invalidates the book, not the separate OVC trade history.
        if (sample.Code == "OVH" && !sample.Invalid && sample.EventAt == null)
        {
            _unpairedBook = sample.Received <= now && sample.Stamp <= _clock.GetTimestamp() &&
                sample.Bid > 0 && sample.Ask > sample.Bid && sample.BidSize > 0 && sample.AskSize > 0 ? sample : null;
            _book = null;
            _expires = null;
            _latched = 0;
            return Frame("호가 시각 확인 대기");
        }
        if (sample.Invalid || sample.EventAt is not { } at || at > sample.Received || sample.Received > now ||
            sample.Stamp > _clock.GetTimestamp()) return Reset("시각·필드 오류");
        if (sample.Trade)
        {
            // A quote can arrive before the first dated trade. Reconstruct only its original
            // exchange timestamp, then apply the usual freshness, sequence and spread checks.
            if (sample.Code == "OVC" && _unpairedBook is { BookClock: { } time, Venue: { } venue } pending &&
                pending.Stamp <= sample.Stamp &&
                MonitoringTape.FutureBookTime(time,at,venue,pending.Received,sample.Received) is { } bookTime)
                _book = pending with { EventAt = bookTime };
            _unpairedBook = null;
            if (sample.Price <= 0 || sample.Size <= 0 || sample.Total < sample.Size ||
                sample.Buys < 0 || sample.Sells < 0) return Reset("체결 수량 오류");
            var side = 0;
            if (_last is { } prior)
            {
                if (at < prior.EventAt || sample.Code != prior.Code || sample.Total - prior.Total != sample.Size ||
                    sample.Buys < prior.Buys || sample.Sells < prior.Sells)
                    return Reset("거래량 단절·역순 수신");
                // Infer side only if the cumulative change accounts for this whole trade.
                if (sample.Buys - prior.Buys == sample.Size && sample.Sells == prior.Sells) side = 1;
                if (sample.Sells - prior.Sells == sample.Size && sample.Buys == prior.Buys) side = -1;
            }
            else _began = at;
            // Some contracts publish trdq/totq and cgubun without cumulative buy/sell totals.
            if (sample.Code == "OVC" && sample.Buys == 0 && sample.Sells == 0)
                side = sample.Direction switch { "+" => 1, "-" => -1, _ => 0 };
            _last = sample;
            if (_tail?.At != at) _trades.Enqueue(_tail = new(at));
            _tail.Add(sample,side);
            _count++;
            while (_trades.Count > 1 && _trades.Peek().At < at - _policy.Warmup - _policy.MaxTradeAge)
                _count -= _trades.Dequeue().Count;
            if (_trades.Count > 1024) return Reset("체결 버퍼 초과");
        }
        else
        {
            _unpairedBook = null;
            if (at < _book?.EventAt || sample.Bid <= 0 || sample.Ask <= sample.Bid ||
                sample.BidSize <= 0 || sample.AskSize <= 0) return Reset("호가 공백·역전");
            _book = sample;
        }
        if (_last is not { } trade || _book is not { } book) return Frame("체결·호가 대기");
        var tradeFresh = Fresh(trade, now, _policy.MaxTradeAge);
        var bookFresh = Fresh(book, now, _policy.MaxBookAge);
        if (!tradeFresh || !bookFresh ||
            (trade.EventAt!.Value - book.EventAt!.Value).Duration() > _policy.MaxSkew)
        {
            // Never authorize on stale depth. An already-triggered entry may wait once
            // for a new book without extending either its TTL or its original price.
            if (sample.Market == "Stock" && holding == null && tradeFresh && !bookFresh &&
                _policy.BookRecoveryMs > 0 && _expires > now && _latched != 0 &&
                trade.Price == _entryPrice && (_recoverBy == null || _recoverBy > now))
            {
                _recoverBy ??= now.AddMilliseconds(_policy.BookRecoveryMs);
                return Frame(RecheckingBook) with
                {
                    Transition = _transition, RecheckUntil = _recoverBy < _expires ? _recoverBy : _expires
                };
            }
            _expires = null;
            return Frame(!tradeFresh ? "체결 지연" : !bookFresh ? "호가 지연" : "체결·호가 시각 차이");
        }
        if (tick <= 0 || trade.Price % tick != 0 || book.Ask % tick != 0 || book.Bid % tick != 0)
        {
            _expires = null;
            return Frame("스프레드·틱 확인");
        }
        if (_recoverBy <= now)
        {
            _expires = _recoverBy = null;
        }
        var wide = book.Ask - book.Bid > tick * _policy.MaxSpreadTicks;
        var end = trade.EventAt.Value;
        if (end - _began < _policy.Warmup || _count < _policy.MinTrades)
            return Frame($"관측 누적 {(end - _began).TotalSeconds:F0}/{_policy.Warmup.TotalSeconds:F0}초");
        var windows = Windows.Select(w => Measure(end, w)).ToArray();
        var imbalance = (book.BidSize - (decimal)book.AskSize) / (book.BidSize + (decimal)book.AskSize);
        var recent = windows[1];
        var direction = 0;
        if (recent.ReturnPct is { } change && recent.Low > 0 && recent.Pressure is { } pressure)
        {
            var input = new RealtimeSignalInput(trade.Price,recent.High,recent.Low,windows[0].Rate,
                recent.Rate,windows[2].Rate,windows[3].Rate,(windows[2].Rate*30-recent.Rate*10)/20,
                change,pressure,imbalance,recent.UnknownRatio,(book.Ask-book.Bid)/tick,recent.Volume,windows[0].ReturnPct,windows[3].ReturnPct,
                holding?.Side ?? 0, holding?.Entry ?? 0, holding?.Level ?? (_policy.Aggressive && _expires > now ? _triggerLevel : 0),
                holding == null ? 0 : (now-holding.FirstFill).TotalSeconds, _policy.Aggressive ? 1 : 0,
                holding == null && _policy.Aggressive && _expires > now ? _latched : 0);
            direction = Rule.Evaluate(input);
            if (direction is < -1 or > 1) return Reset("단타 스크립트 방향 오류");

            // Test only the book contribution. All trade measurements must still
            // support the original strategy, and the actual book must recover to send.
            if (_policy.BookRecoveryMs > 0 && input.PendingDirection != 0 && direction != -_latched)
            {
                var limit = _latched > 0 ? book.Ask : book.Bid;
                if ((wide || direction == 0 || limit != _entryLimit) &&
                    Math.Abs(trade.Price - _entryPrice) <= tick && Math.Abs(limit - _entryLimit) <= tick &&
                    Rule.Evaluate(input with { Imbalance = _entryImbalance, SpreadTicks = _entrySpread }) == _latched)
                {
                    _recoverBy ??= now.AddMilliseconds(_policy.BookRecoveryMs);
                    return Frame(RecheckingBook) with
                    {
                        Transition = _transition, RecheckUntil = _recoverBy < _expires ? _recoverBy : _expires
                    };
                }
            }
        }
        _recoverBy = null;
        if (wide)
        {
            _expires = null;
            return Frame("스프레드·틱 확인");
        }
        var validUntil = sample.Received + (holding == null ? _policy.SignalTtl : ScalpingPolicy.Observation.SignalTtl);
        // A holding can only be reduced. An exit never inherits the entry cooldown.
        if (holding != null)
        {
            var exit = direction == -holding.Side;
            var changed = exit && _latched != direction;
            _latched = exit ? direction : 0;
            _expires = null;
            return new(now,exit ? "전략 무효화 · 청산" : "보유 감시",trade.EventAt,book.EventAt,
                book.Bid,book.Ask,trade.Price,imbalance,windows,_latched,changed,_transition,exit ? validUntil : null);
        }
        var aligned = entryDirection == null || entryDirection == (direction > 0 ? "buy" : "short");
        var fire = direction != 0 && _latched != direction && now >= (aligned ? _next : _nextOpposite) && now < validUntil;
        if (fire)
        {
            _transition++;
            if (aligned)
            {
                _triggerLevel = direction > 0 ? recent.High : recent.Low;
                _entryImbalance = imbalance;
                _entrySpread = (book.Ask - book.Bid) / tick;
                _entryLimit = direction > 0 ? book.Ask : book.Bid;
                _entryPrice = trade.Price;
                _expires = validUntil;
                _next = now + _policy.Cooldown;
            }
            else
            {
                _expires = null;
                _nextOpposite = now + _policy.Cooldown;
            }
        }
        if (direction != _latched && !fire) _expires = null;
        _latched = direction;
        var status = direction == 0 ? "실시간 감시" : direction > 0 ? "상향 돌파" : "하향 돌파";
        return new(now, status, trade.EventAt, book.EventAt, book.Bid, book.Ask, trade.Price,
            imbalance, windows, direction, fire, _transition, _expires)
            { EntryDepth = direction > 0 ? book.AskSize : direction < 0 ? book.BidSize : 0 };
    }

    private bool Fresh(FeedSample s, DateTimeOffset now, TimeSpan max) =>
        now - s.EventAt <= max && now - s.Received <= max && _clock.GetElapsedTime(s.Stamp) <= max;

    private ScalpingMetrics Measure(DateTimeOffset end, int seconds)
    {
        var start = end.AddSeconds(-seconds);
        decimal? baseline = null;
        decimal high = 0, low = 0, value = 0;
        long volume = 0, signed = 0, known = 0;
        int count = 0;
        foreach (var bucket in _trades)
        {
            if (bucket.At <= start)
            {
                if (bucket.At >= start - _policy.MaxTradeAge) baseline = bucket.Last;
                continue;
            }
            count += bucket.Count;
            volume += bucket.Volume;
            signed += bucket.Signed;
            known += bucket.Known;
            value += bucket.Value;
            var priorLow = bucket == _tail ? bucket.PriorLow : bucket.Low;
            high = Math.Max(high,bucket == _tail ? bucket.PriorHigh : bucket.High);
            if (priorLow > 0) low = low == 0 ? priorLow : Math.Min(low,priorLow);
        }
        return new(seconds, baseline > 0 ? (_last!.Price / baseline - 1) * 100 : null,
            (decimal)count / seconds, volume, _last!.Market == "Stock" ? value / seconds : null,
            known > 0 ? (decimal)signed / known : null, volume > 0 ? 1 - (decimal)known / volume : 1, high, low);
    }
}

internal sealed record TradingWindow(string Session, DateTimeOffset Start, DateTimeOffset EntryUntil,
    DateTimeOffset Flatten, DateTimeOffset End)
{
    internal static TradingWindow? Resolve(SupervisorInstrument item, TradingProfile profile,
        IEnumerable<TradingSession> sessions, DateTimeOffset now, ScalpingPolicy policy)
    {
        var known = sessions.Where(s => s.ReceivedUtc <= now && s.EndUtc > now && s.EndUtc > s.StartUtc).OrderBy(s => s.StartUtc).ToArray();
        var live = known.Where(s => s.StartUtc <= now).ToArray();
        if (live.Length != 1 || !profile.Valid) return null;
        var first = live[0];
        var last = first;
        if (profile.Horizon == "Swing")
        {
            // Count trading days, never segments (e.g. a lunch break) or calendar days.
            var count=profile.HoldingSessions ?? 2;
            var days=known.Select(s=>s.TradingDay).Distinct().Take(count).ToArray();
            if (days.Length!=count) return null;
            last=known.Last(s=>s.TradingDay==days[^1]);
            if (last.StartUtc<first.EndUtc) return null;
        }
        if (item.Market == "OFuture" && (item.MasterTick <= 0 || item.Margin <= 0 ||
            item.TickValue <= 0 || item.ContractMonth == null || MarketTime.FutureZone(item.Exchange) == null)) return null;
        var cutoff = first.EndUtc - policy.EntryCutoff;
        return new(first.TradingDay + "/" + first.StartUtc.UtcTicks, first.StartUtc, cutoff,
            last.EndUtc - policy.FlattenBeforeClose, first.EndUtc);
    }

    internal DateTimeOffset ExitBy(DateTimeOffset firstFill, TradingProfile profile, ScalpingPolicy policy) =>
        profile.Horizon == "Scalp" && firstFill + policy.MaxHold < Flatten ? firstFill + policy.MaxHold : Flatten;
}
