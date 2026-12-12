namespace DumbTrader.Services;

internal sealed partial class MonitoringTape
{
    private static long Bucket(DateTimeOffset at, int minutes = 1) =>
        at.UtcTicks / (minutes * TimeSpan.TicksPerMinute);

    internal static decimal? Ratio(long buy, long sell) =>
        buy + sell > 0 ? 100m * (buy - sell) / (buy + sell) : null;

    private sealed record Minute(DateTimeOffset At, DateTimeOffset Received, decimal Open, decimal High,
        decimal Low, decimal Close, long Volume, long Buys, long Sells, long Cvd, decimal Vwap,
        long Total, long Yesterday)
    {
        public Minute Merge(Minute later) => later with
        {
            Open = Open,
            High = Math.Max(High, later.High),
            Low = Math.Min(Low, later.Low),
            Volume = Volume + later.Volume,
            Buys = Buys + later.Buys,
            Sells = Sells + later.Sells
        };
    }

    private sealed class Series(SupervisorInstrument item)
    {
        internal readonly SupervisorInstrument Item = item;
        internal bool Active;
        internal bool Reconnecting;
        internal DateTimeOffset RetryAfter;
        internal DateTimeOffset? OpenedUtc, ClosedUtc, StartedUtc;
        internal DateTimeOffset SessionKnownAt;
        internal DateTimeOffset? LastTradeAt;
        private (DateTimeOffset Received, string Text)? _warning;
        private string _reason = "";
        private long _buy, _sell, _total, _cvd, _volume;
        private decimal _turnover;
        private readonly Dictionary<decimal, long> _profile = [];

        // Keep running minute aggregates plus a limited number of intraminute revisions.
        // Exact decision snapshots are frozen by the publisher, never rebuilt from later data.
        private readonly List<Minute> _minutes = [];
        private readonly Queue<Minute> _recent = [];
        private readonly List<MonitoringDepth> _books = [];
        private readonly Queue<MonitoringDepth> _recentBooks = [];

        internal bool Matches(SupervisorInstrument other) =>
            Item.Id == other.Id && Item.Exchange == other.Exchange && Item.ContractMonth == other.ContractMonth;

        internal void Warn(DateTimeOffset received, string text) => _warning = (received, text);

        private void CheckStockDay(DateTimeOffset at)
        {
            if (Item.Market == "Stock" && (LastTradeAt ?? _books.LastOrDefault()?.AtUtc) is { } prior &&
                MarketTime.KoreaDay(at) != MarketTime.KoreaDay(prior))
                Reset("거래일 변경");
        }

        internal void Reset(string reason)
        {
            StartedUtc = LastTradeAt = null;
            _buy = _sell = _total = _cvd = _volume = 0;
            _turnover = 0;
            _profile.Clear();
            _minutes.Clear();
            _recent.Clear();
            _books.Clear();
            _recentBooks.Clear();
            _reason = reason;
            _warning = null;
        }

        internal void Trade(DateTimeOffset at, DateTimeOffset now, decimal price, long quantity, long total,
            long buy, long sell, long yesterday)
        {
            if (at < LastTradeAt) return;
            if (price <= 0 || quantity < 0 || total < quantity || buy < 0 || sell < 0)
            {
                Warn(now, "체결가·누적량 미확인");
                return;
            }
            CheckStockDay(at);
            if (LastTradeAt.HasValue)
            {
                if (buy == _buy && sell == _sell && total == _total)
                    return;
                else if (buy < _buy || sell < _sell || total < _total)
                    Reset("누적량 재동기화");
                else if (total - _total != quantity)
                    Reset("체결 누락");
            }

            // A subscription starts with a baseline, not a reconstruction of the previous trades.
            var deltaBuy = LastTradeAt.HasValue ? buy - _buy : 0;
            var deltaSell = LastTradeAt.HasValue ? sell - _sell : 0;
            _buy = buy;
            _sell = sell;
            _total = total;
            LastTradeAt = at;
            _warning = null;
            if (quantity == 0)
            {
                Warn(now, "거래량 0");
                return;
            }
            StartedUtc ??= at;
            _cvd += deltaBuy - deltaSell;
            _turnover += price * quantity;
            _volume += quantity;
            if (Item.Market == "OFuture" && Item.MasterTick > 0 && price % Item.MasterTick == 0)
                _profile[price] = _profile.GetValueOrDefault(price) + quantity;

            var current = new Minute(at, now, price, price, price, price, quantity,
                deltaBuy, deltaSell, _cvd, _turnover / _volume, total, yesterday);
            if (_minutes.Count > 0 && Bucket(_minutes[^1].At) == Bucket(at))
                _minutes[^1] = _minutes[^1].Merge(current);
            else
                _minutes.Add(current);
            if (_minutes.Count > 1440) _minutes.RemoveAt(0);
            _recent.Enqueue(_minutes[^1]);
            if (_recent.Count > 512) _recent.Dequeue();
        }

        internal void Depth(DateTimeOffset? at, DateTimeOffset now, decimal[] bids, decimal[] asks,
            long[] bidSizes, long[] askSizes, bool parseFailure)
        {
            if (at < _books.LastOrDefault()?.AtUtc) return;
            if (at.HasValue) CheckStockDay(at.Value);
            var count = Item.Market == "Stock" ? 10 : 5;
            bool valid = !parseFailure && bids.Length == count && asks.Length == count &&
                bidSizes.Length == count && askSizes.Length == count;
            for (int i = 0; valid && i < count; i++)
                valid = bids[i] > 0 && asks[i] > bids[i] && bidSizes[i] >= 0 && askSizes[i] >= 0 &&
                    (i == 0 || bids[i] < bids[i - 1] && asks[i] > asks[i - 1]);
            decimal? spread = null, imbalance = null;
            if (valid)
            {
                var tick = Item.Market == "Stock" ? SupervisorOrderRules.StockTick(bids[0], Item.IsEtf) : Item.MasterTick;
                if (tick > 0 && (asks[0] - bids[0]) % tick == 0)
                    spread = (asks[0] - bids[0]) / tick;
                imbalance = Ratio(bidSizes.Take(5).Sum(), askSizes.Take(5).Sum());
            }
            // Preserve invalid snapshots as missing. Never show a parse failure as zero depth
            // or fall back to an older, apparently fresh quote.
            var depth = new MonitoringDepth(at, now, valid ? bids : [], valid ? asks : [],
                valid ? bidSizes.ToArray() : [], valid ? askSizes.ToArray() : [], imbalance, spread);
            if (_books.Count > 0 && Bucket(_books[^1].ReceivedAtUtc) == Bucket(now))
                _books[^1] = depth;
            else
                _books.Add(depth);
            if (_books.Count > 1440) _books.RemoveAt(0);
            _recentBooks.Enqueue(depth);
            if (_recentBooks.Count > 128) _recentBooks.Dequeue();
        }

        private IEnumerable<Minute> Observed(DateTimeOffset now)
        {
            Minute? last = null;
            foreach (var minute in _minutes)
            {
                if (minute.Received > now || minute.At > now) break;
                last = minute;
                yield return minute;
            }
            if (last == _minutes.LastOrDefault()) yield break;
            var revision = _recent.LastOrDefault(m => m.Received <= now && m.At <= now);
            if (revision != null && (last == null || Bucket(last.At) < Bucket(revision.At)))
                yield return revision;
        }

        private MonitoringDepth[] Depths(DateTimeOffset now)
        {
            var recent = _recentBooks.Where(d => d.ReceivedAtUtc <= now && !(d.AtUtc > now)).ToArray();
            var start = recent.FirstOrDefault()?.ReceivedAtUtc ?? now.AddTicks(1);
            return _books.TakeLast(180).Where(d => d.ReceivedAtUtc < start && !(d.AtUtc > now))
                .Concat(recent).ToArray();
        }

        private MonitoringCandle[] Candles(Minute[] data, int minutes, DateTimeOffset now)
        {
            var candles = new List<MonitoringCandle>();
            var future = Item.Market == "OFuture";
            for (int i = 0; i < data.Length; i++)
            {
                var bar = data[i];
                var key = Bucket(bar.At, minutes);
                while (i + 1 < data.Length && (minutes == 1440 || Bucket(data[i + 1].At, minutes) == key))
                    bar = bar.Merge(data[++i]);
                var complete = minutes != 1440 && key < Bucket(now, minutes) &&
                    StartedUtc?.UtcTicks <= key * minutes * TimeSpan.TicksPerMinute;
                candles.Add(new(bar.At, bar.Received, bar.Open, bar.High, bar.Low, bar.Close, bar.Volume, bar.Vwap,
                    future ? bar.Cvd : null, Ratio(bar.Buys, bar.Sells), complete));
            }
            return candles.ToArray();
        }

        internal MonitoringSnapshot Read(int minutes, DateTimeOffset now, bool connected)
        {
            var data = Observed(now).ToArray();
            var last = data.LastOrDefault();
            var books = Depths(now);
            var book = books.LastOrDefault();
            var stock = Item.Market == "Stock";
            var kst = TimeZoneInfo.ConvertTime(now, MarketTime.Seoul);
            var known = OpenedUtc.HasValue && SessionKnownAt <= now;
            var session = stock ? $"KRX {MarketTime.KoreaDay(last?.At ?? now):yyyy-MM-dd}" :
                known && MarketTime.FutureZone(Item.Exchange) is { } zone
                    ? $"{Item.Exchange} {TimeZoneInfo.ConvertTime(ClosedUtc!.Value, zone):yyyy-MM-dd} 현지 종료"
                    : "세션 미확인";
            if (last != null)
            {
                var reason = _reason.Length == 0 ? "수집 시작" : _reason;
                session += $" · {reason} {TimeZoneInfo.ConvertTime(StartedUtc!.Value, MarketTime.Seoul):HH:mm:ss} 이후";
            }

            var status = !connected ? "연결 단절" : !Active ? "구독 실패" :
                stock && !Regular(kst.DateTime) ? "정규장 외" :
                known && (now < OpenedUtc || now >= ClosedUtc) ? "거래 시간 외" :
                _warning is { } warning && warning.Received <= now ? warning.Text : last == null ? "체결 대기" :
                now - last.At > TimeSpan.FromSeconds(45) ? "체결 정체" : "실시간";
            var bookStatus = !connected ? "연결 단절" :
                book == null ? "호가 대기" :
                now - book.ReceivedAtUtc > TimeSpan.FromSeconds(5) || book.AtUtc < now.AddSeconds(-5) ? "호가 지연" :
                book.BidPrices.Length == 0 ? "호가 누락·역전" :
                book.AtUtc == null ? "호가 수신 시각만 확인" :
                !book.IsFresh(now) ? "호가 단위·잔량 미확인" : "호가 정상";
            var candles = Candles(data, minutes, now);
            return new()
            {
                Candles = candles,
                FiveMinuteCandles = !stock && known ? minutes == 5 ? candles : Candles(data, 5, now) : [],
                OpenedUtc = known ? OpenedUtc : null,
                ClosedUtc = known ? ClosedUtc : null,
                Books = books,
                StartedUtc = last == null ? null : StartedUtc,
                Session = session,
                Status = status,
                BookStatus = bookStatus,
                TotalVolume = last?.Total,
                VolumeMultiple = last?.Yesterday > 0 ? (decimal)last.Total / last.Yesterday : null,
                Profile = last != null && last == _minutes.LastOrDefault()
                    ? _profile.OrderByDescending(x => x.Value).Select(x => new MonitoringVolume(x.Key, x.Value)).ToArray()
                    : []
            };
        }
    }

    internal MonitoringSnapshot Read(SupervisorInstrument item, int minutes = 1, DateTimeOffset? cutoffUtc = null)
    {
        lock (_gate)
        {
            var now = cutoffUtc ?? _clock.GetUtcNow();
            if (_series.TryGetValue(Key(item), out var s) && s.Matches(item))
                return s.Read(minutes is 5 or 10 or 1440 ? minutes : 1, now, _connected);
            return new() { Status = _connected ? "미구독" : "연결 단절", BookStatus = "호가 대기" };
        }
    }
}
