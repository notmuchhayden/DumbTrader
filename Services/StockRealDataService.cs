using DumbTrader.Models;
using System.Linq;

namespace DumbTrader.Services
{
    public enum MarketType
    {
        KOSPI,
        KOSDAQ
    }

    /// <summary>
    /// 증권(주식) 실시간 데이터 처리를 담당하는 서비스. IXARealService를 래핑하여 더 직관적인 API 제공
    /// </summary>
    public class StockRealDataService
    {
        // KOSPI 체결
        private readonly IXARealService _S3_;
        // KOSDAQ 체결
        private readonly IXARealService _K3_;
        // KOSPI 호가잔량
        private readonly IXARealService _H1_;
        // KOSDAQ 호가잔량
        private readonly IXARealService _HA_;
        // Subscribed shcode 저장
        private Dictionary<string, MarketType> _subscribtions = new Dictionary<string, MarketType>();
        private readonly Dictionary<string, HashSet<string>> _depthOwners = new();
        private readonly Dictionary<string, HashSet<string>> _subscriptionOwners = new();
        public IReadOnlyDictionary<string, MarketType> Subscriptions => _subscribtions;

        // S3_/K3_ 실시간 체결 데이터 업데이트 이벤트
        public event EventHandler<RealS3_K3_Data>? RealDataUpdated;
        // H1_/HA_ 실시간 호가잔량 업데이트 이벤트
        public event EventHandler<StockRealOrderBookData>? OrderBookUpdated;

        public StockRealDataService() : this(() => XingBridge.Real()) { }

        internal StockRealDataService(Func<IXARealService> create)
        {
            _S3_ = create();
            _K3_ = create();
            _H1_ = create();
            _HA_ = create();
            void Load(IXARealService feed, string code, params string[] fields)
            {
                var path = feed is XARealService or XingProxy ? XingTrInventory.FeedPath(code, "shcode", fields) : XingTrResource.ResourcePath(code);
                if (!feed.LoadFromResFile(path)) throw new InvalidOperationException($"실시간 TR 로드 실패 {code}");
            }
            Load(_S3_, "S3_", "price", "chetime", "volume", "cvolume");
            Load(_K3_, "K3_", "price", "chetime", "volume", "cvolume");
            Load(_H1_, "H1_", "hotime", "bidho1", "offerrem10");
            Load(_HA_, "HA_", "hotime", "bidho1", "offerrem10");

            _S3_.AddReceiveRealDataEventHandler(S3K3_ReceiveRealData);
            _K3_.AddReceiveRealDataEventHandler(S3K3_ReceiveRealData);
            _H1_.AddReceiveRealDataEventHandler(H1HA_ReceiveRealData);
            _HA_.AddReceiveRealDataEventHandler(H1HA_ReceiveRealData);
        }

        // 단일 종목 실시간 데이터 구독
        public void SubscribeStockRealData(string shcode, MarketType marketType, string owner = "dashboard", bool refresh = false)
            => Subscribe(shcode, marketType, owner, true, refresh);

        internal void Subscribe(string shcode, MarketType marketType, string owner, bool depth, bool refresh = false)
        {
            _subscriptionOwners.TryGetValue(shcode, out var owners);
            _depthOwners.TryGetValue(shcode, out var depthOwners);
            var trade = marketType == MarketType.KOSDAQ ? _K3_ : _S3_;
            var book = marketType == MarketType.KOSDAQ ? _HA_ : _H1_;
            if (owners is null || refresh)
            {
                trade.SetFieldData("InBlock", "shcode", shcode);
                trade.AdviseRealData();
            }
            try
            {
                if (depth && (depthOwners is null || refresh))
                {
                    book.SetFieldData("InBlock", "shcode", shcode);
                    book.AdviseRealData();
                }
                if (depth) (_depthOwners[shcode] = depthOwners ?? new()).Add(owner);
            }
            catch
            {
                // Roll back only a new registration. A refresh may have other owners.
                if (owners is null) trade.UnadviseRealDataWithKey(shcode);
                throw;
            }
            _subscribtions[shcode] = marketType;
            if (owners is null) _subscriptionOwners.Add(shcode, [owner]);
            else owners.Add(owner);
        }

        // 단일 종목 실시간 데이터 구독 해제
        public void UnsubscribeStockRealData(string stockCode, MarketType marketType, string owner = "dashboard")
        {
            if (!_subscriptionOwners.TryGetValue(stockCode, out var owners) || !owners.Remove(owner)) return;
            var releaseBook = _depthOwners.TryGetValue(stockCode, out var depths) &&
                depths.Remove(owner) && depths.Count == 0;
            if (releaseBook) _depthOwners.Remove(stockCode);
            var trade = marketType == MarketType.KOSDAQ ? _K3_ : _S3_;
            var book = marketType == MarketType.KOSDAQ ? _HA_ : _H1_;
            if (owners.Count > 0)
            {
                if (releaseBook) book.UnadviseRealDataWithKey(stockCode);
                return;
            }
            _subscribtions.Remove(stockCode);
            _subscriptionOwners.Remove(stockCode);
            try { trade.UnadviseRealDataWithKey(stockCode); }
            finally { if (releaseBook) book.UnadviseRealDataWithKey(stockCode); }
        }

        public void UnsubscribeAll()
        {
            _S3_.UnadviseRealData();
            _K3_.UnadviseRealData();
            _H1_.UnadviseRealData();
            _HA_.UnadviseRealData();
            _subscribtions.Clear();
            _subscriptionOwners.Clear();
            _depthOwners.Clear();
        }

        public void UnsubscribeDashboard()
        {
            foreach (var (symbol, market) in _subscribtions.ToArray())
                UnsubscribeStockRealData(symbol, market);
        }

        private void S3K3_ReceiveRealData(string trcode)
        {
            // KOSPI/KOSDAQ 체결 데이터 수신 시 처리 로직
            var feed = trcode == "K3_" ? _K3_ : _S3_;
            // Empty optional fields are common in the first tick after subscribing.
            var invalid = false;
            long Number(string field)
            {
                if (long.TryParse(feed.GetFieldData("OutBlock", field), out var n)) return n;
                if (field is "msvolume" or "mdvolume" or "cvolume" or "volume") invalid = true;
                return 0;
            }
            float Rate(string field) => float.TryParse(feed.GetFieldData("OutBlock", field), out var n) && float.IsFinite(n) ? n : 0;
            var code = feed.GetFieldData("OutBlock", "shcode")?.Trim();
            var price = Number("price");
            if (string.IsNullOrEmpty(code) || price <= 0) return;
            var realData = new RealS3_K3_Data
            {
                chetime = feed.GetFieldData("OutBlock", "chetime").Trim(),
                sign = feed.GetFieldData("OutBlock", "sign").Trim(),
                change = Number("change"),
                drate = Rate("drate"),
                price = price,
                opentime = feed.GetFieldData("OutBlock", "opentime").Trim(),
                open = Number("open"),
                hightime = feed.GetFieldData("OutBlock", "hightime").Trim(),
                high = Number("high"),
                lowtime = feed.GetFieldData("OutBlock", "lowtime").Trim(),
                low = Number("low"),
                cgubun = feed.GetFieldData("OutBlock", "cgubun").Trim(),
                cvolume = Number("cvolume"),
                volume = Number("volume"),
                value = Number("value"),
                mdvolume = Number("mdvolume"),
                mdchecnt = Number("mdchecnt"),
                msvolume = Number("msvolume"),
                mschecnt = Number("mschecnt"),
                cpower = Rate("cpower"),
                w_avrg = Number("w_avrg"),
                offerho = Number("offerho"),
                bidho = Number("bidho"),
                status = feed.GetFieldData("OutBlock", "status").Trim(),
                jnilvolume = Number("jnilvolume"),
                shcode = code,
                FeedCode = trcode,
                InvalidCounters = invalid,
                exchname = feed.GetFieldData("OutBlock", "exchname").Trim()
            };

            // 실시간 데이터 업데이트 이벤트 발생
            RealDataUpdated?.Invoke(this, realData);
        }

        private void H1HA_ReceiveRealData(string trcode)
        {
            var feed = trcode == "HA_" ? _HA_ : _H1_;
            var shcode = feed.GetFieldData("OutBlock", "shcode").Trim();
            if (string.IsNullOrWhiteSpace(shcode)) return;

            static int ParseInt(string text) => int.TryParse(text.Trim(), out var v) ? v : 0;
            static long ParseLong(string text) => long.TryParse(text.Trim(), out var v) ? v : 0;

            var offerho10 = new int[10];
            var bidho10 = new int[10];
            var offerrem10 = new long[10];
            var bidrem10 = new long[10];
            var invalidDepth = false;
            for (var i = 0; i < 10; i++)
            {
                offerho10[i] = ParseInt(feed.GetFieldData("OutBlock", $"offerho{i + 1}"));
                bidho10[i] = ParseInt(feed.GetFieldData("OutBlock", $"bidho{i + 1}"));
                invalidDepth |= !long.TryParse(feed.GetFieldData("OutBlock", $"offerrem{i + 1}"), out offerrem10[i]);
                invalidDepth |= !long.TryParse(feed.GetFieldData("OutBlock", $"bidrem{i + 1}"), out bidrem10[i]);
            }

            var data = new StockRealOrderBookData
            {
                shcode = shcode,
                hotime = feed.GetFieldData("OutBlock", "hotime").Trim(),
                InvalidDepth = invalidDepth,
                FeedCode = trcode,
                Auction = feed.GetFieldData("OutBlock", "donsigubun")?.Trim() ?? "",
                offerho10 = offerho10,
                bidho10 = bidho10,
                offerrem10 = offerrem10,
                bidrem10 = bidrem10,
                totofferrem = ParseLong(feed.GetFieldData("OutBlock", "totofferrem")),
                totbidrem = ParseLong(feed.GetFieldData("OutBlock", "totbidrem"))
            };
            OrderBookUpdated?.Invoke(this, data);
        }
    }
}
