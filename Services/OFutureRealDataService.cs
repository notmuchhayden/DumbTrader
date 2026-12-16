using System.Collections.Concurrent;
using System.Globalization;
using DumbTrader.Models;

namespace DumbTrader.Services
{
    /// <summary>해외선물 체결(OVC)과 호가(OVH) 실시간 구독/최신 데이터 관리.</summary>
    public sealed class OFutureRealDataService
    {
        private readonly IXARealService _tradeFeed = XingBridge.Real();
        private readonly IXARealService _orderBookFeed = XingBridge.Real();
        private readonly ConcurrentDictionary<string, OFutureRealData> _latestTrades = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, OFutureOrderBook> _latestOrderBooks = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, HashSet<string>> _bookSubscriptions = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, HashSet<string>> _tradeSubscriptions = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _tradeGate = new();

        public IReadOnlyCollection<string> Subscriptions { get { lock (_tradeGate) return _bookSubscriptions.Keys.ToArray(); } }
        public event EventHandler<OFutureRealData>? RealDataUpdated;
        public event EventHandler<OFutureOrderBook>? OrderBookUpdated;

        public OFutureRealDataService()
        {
            LoadFeed(_tradeFeed, XingTrInventory.FeedPath("OVC", "symbol", "curpr", "trdq", "totq", "kortm"), ReceiveTradeData);
            LoadFeed(_orderBookFeed, XingTrInventory.FeedPath("OVH", "symbol", "hotime", "offerrem5", "bidho1"), ReceiveOrderBookData);
        }

        public bool Subscribe(string symbol)
        {
            if (string.IsNullOrWhiteSpace(symbol)) return false;
            return SubscribeTrade(symbol) & SubscribeOrderBook(symbol);
        }

        public bool SubscribeTrade(string symbol, string owner = "dashboard", bool refresh = false)
        {
            if (string.IsNullOrWhiteSpace(symbol)) return false;
            lock (_tradeGate)
            {
                if (_tradeSubscriptions.TryGetValue(symbol, out var owners))
                {
                    if (refresh)
                    {
                        _tradeFeed.SetFieldData("InBlock", "symbol", symbol);
                        _tradeFeed.AdviseRealData();
                    }
                    owners.Add(owner);
                    return true;
                }
                _tradeFeed.SetFieldData("InBlock", "symbol", symbol);
                _tradeFeed.AdviseRealData();
                _tradeSubscriptions.Add(symbol, [owner]);
            }
            return true;
        }

        public bool SubscribeOrderBook(string symbol, string owner = "dashboard", bool refresh = false)
        {
            if (string.IsNullOrWhiteSpace(symbol)) return false;
            lock (_tradeGate)
            {
                if (!_bookSubscriptions.TryGetValue(symbol, out var owners) || refresh)
                {
                    _orderBookFeed.SetFieldData("InBlock", "symbol", symbol);
                    _orderBookFeed.AdviseRealData();
                }
                if (owners is null) _bookSubscriptions.Add(symbol, owners = []);
                owners.Add(owner);
            }
            return true;
        }

        public bool Unsubscribe(string symbol)
        {
            if (string.IsNullOrWhiteSpace(symbol)) return false;
            UnsubscribeTrade(symbol);
            UnsubscribeOrderBook(symbol);
            return true;
        }

        public bool UnsubscribeTrade(string symbol, string owner = "dashboard")
        {
            if (string.IsNullOrWhiteSpace(symbol)) return false;
            lock (_tradeGate)
            {
                if (!_tradeSubscriptions.TryGetValue(symbol, out var owners) || !owners.Remove(owner) || owners.Count > 0)
                    return true;
                _tradeSubscriptions.Remove(symbol);
                _tradeFeed.UnadviseRealDataWithKey(symbol);
                _latestTrades.TryRemove(symbol, out _);
            }
            return true;
        }

        public bool UnsubscribeOrderBook(string symbol, string owner = "dashboard")
        {
            if (string.IsNullOrWhiteSpace(symbol)) return false;
            lock (_tradeGate)
            {
                if (!_bookSubscriptions.TryGetValue(symbol, out var owners) || !owners.Remove(owner) || owners.Count > 0) return true;
                _orderBookFeed.UnadviseRealDataWithKey(symbol);
                _bookSubscriptions.Remove(symbol);
                _latestOrderBooks.TryRemove(symbol, out _);
            }
            return true;
        }

        public void UnsubscribeAll()
        {
            lock (_tradeGate)
            {
                _tradeFeed.UnadviseRealData();
                _tradeSubscriptions.Clear();
                _latestTrades.Clear();
                _orderBookFeed.UnadviseRealData();
                _bookSubscriptions.Clear();
                _latestOrderBooks.Clear();
            }
        }

        public OFutureRealData? GetLatestTrade(string symbol)
            => _latestTrades.TryGetValue(symbol, out var value) ? value : null;

        public OFutureOrderBook? GetLatestOrderBook(string symbol)
            => _latestOrderBooks.TryGetValue(symbol, out var value) ? value : null;

        private static void LoadFeed(IXARealService feed, string resourcePath, XA_DATASETLib._IXARealEvents_ReceiveRealDataEventHandler callback)
        {
            if (!feed.LoadFromResFile(resourcePath))
                throw new InvalidOperationException($"해외선물 실시간 리소스 로드 실패: {resourcePath}");
            feed.AddReceiveRealDataEventHandler(callback);
        }

        private void ReceiveTradeData(string trCode)
        {
            var validTotals = TryReadLong(_tradeFeed, "trdq", out var quantity)
                & TryReadLong(_tradeFeed, "totq", out var total);
            var sellText = Read(_tradeFeed, "mdvolume");
            var buyText = Read(_tradeFeed, "msvolume");
            var valid = validTotals & long.TryParse(sellText, NumberStyles.Any, CultureInfo.InvariantCulture, out var sells)
                & long.TryParse(buyText, NumberStyles.Any, CultureInfo.InvariantCulture, out var buys);
            var data = new OFutureRealData
            {
                Symbol = Read(_tradeFeed, "symbol"),
                OverseasDate = Read(_tradeFeed, "ovsdate"),
                KoreaDate = Read(_tradeFeed, "kordate"),
                TradeTime = Read(_tradeFeed, "trdtm"),
                KoreaTradeTime = Read(_tradeFeed, "kortm"),
                Price = ReadDoubleOrNaN(_tradeFeed, "curpr"),
                Change = ReadDouble(_tradeFeed, "ydiffpr"),
                ChangeSign = Read(_tradeFeed, "ydiffSign"),
                ChangeRate = ReadDouble(_tradeFeed, "chgrate"),
                Open = ReadDouble(_tradeFeed, "open"),
                High = ReadDouble(_tradeFeed, "high"),
                Low = ReadDouble(_tradeFeed, "low"),
                TradeQuantity = quantity,
                TotalQuantity = total,
                TradeDirection = Read(_tradeFeed, "cgubun"),
                SellTradeQuantity = sells,
                BuyTradeQuantity = buys,
                InvalidCounters = !valid,
                ValidTradeTotals = validTotals && quantity > 0 && total >= quantity &&
                    (valid || sellText.Length == 0 && buyText.Length == 0),
                ReceivedAtUtc = DateTime.UtcNow
            };
            if (data.Symbol.Length == 0 || !double.IsFinite(data.Price)) return;
            _latestTrades[data.Symbol] = data;
            RealDataUpdated?.Invoke(this, data);
        }

        private void ReceiveOrderBookData(string trCode)
        {
            var book = new OFutureOrderBook
            {
                Symbol = Read(_orderBookFeed, "symbol"),
                Time = Read(_orderBookFeed, "hotime"),
                TotalAskCount = ReadLong(_orderBookFeed, "totoffercnt"),
                TotalBidCount = ReadLong(_orderBookFeed, "totbidcnt"),
                TotalAskSize = ReadLong(_orderBookFeed, "totofferrem"),
                TotalBidSize = ReadLong(_orderBookFeed, "totbidrem")
            };
            if (book.Symbol.Length == 0) return;
            for (var level = 0; level < 5; level++)
            {
                var suffix = (level + 1).ToString(CultureInfo.InvariantCulture);
                book.AskPrices[level] = ReadDouble(_orderBookFeed, $"offerho{suffix}");
                book.BidPrices[level] = ReadDouble(_orderBookFeed, $"bidho{suffix}");
                book.InvalidDepth |= !TryReadLong(_orderBookFeed, $"offerrem{suffix}", out book.AskSizes[level]);
                book.InvalidDepth |= !TryReadLong(_orderBookFeed, $"bidrem{suffix}", out book.BidSizes[level]);
                book.AskCounts[level] = ReadLong(_orderBookFeed, $"offerno{suffix}");
                book.BidCounts[level] = ReadLong(_orderBookFeed, $"bidno{suffix}");
            }
            _latestOrderBooks[book.Symbol] = book;
            OrderBookUpdated?.Invoke(this, book);
        }

        private static string Read(IXARealService feed, string field)
            => feed.GetFieldData("OutBlock", field).Trim('\0', ' ', '\r', '\n', '\t');
        private static double ReadDouble(IXARealService feed, string field)
            => double.TryParse(Read(feed, field), NumberStyles.Any, CultureInfo.InvariantCulture, out var value) ? value : 0d;
        private static double ReadDoubleOrNaN(IXARealService feed, string field)
            => double.TryParse(Read(feed, field), NumberStyles.Any, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value)
                ? value : double.NaN;
        private static bool TryReadLong(IXARealService feed, string field, out long value)
            => long.TryParse(Read(feed, field), NumberStyles.Any, CultureInfo.InvariantCulture, out value);
        private static long ReadLong(IXARealService feed, string field)
            => TryReadLong(feed, field, out var value) ? value : 0L;
    }
}
