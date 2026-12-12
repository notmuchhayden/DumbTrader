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
        private XARealService _S3_ = new XARealService();
        // KOSDAQ 체결
        private XARealService _K3_ = new XARealService();
        // KOSPI 호가잔량
        private XARealService _H1_ = new XARealService();
        // KOSDAQ 호가잔량
        private XARealService _HA_ = new XARealService();
        // Subscribed shcode 저장
        private Dictionary<string, MarketType> _subscribtions = new Dictionary<string, MarketType>();
        private readonly Dictionary<string, HashSet<string>> _subscriptionOwners = new();
        public IReadOnlyDictionary<string, MarketType> Subscriptions => _subscribtions;

        // S3_/K3_ 실시간 체결 데이터 업데이트 이벤트
        public event EventHandler<RealS3_K3_Data>? RealDataUpdated;
        // H1_/HA_ 실시간 호가잔량 업데이트 이벤트
        public event EventHandler<StockRealOrderBookData>? OrderBookUpdated;

        public StockRealDataService()
        {
            
            _S3_.LoadFromResFile("Res\\S3_.res");
            _K3_.LoadFromResFile("Res\\K3_.res");
            _H1_.LoadFromResFile("Res\\H1_.res");
            _HA_.LoadFromResFile("Res\\HA_.res");

            _S3_.AddReceiveRealDataEventHandler(S3K3_ReceiveRealData);
            _K3_.AddReceiveRealDataEventHandler(S3K3_ReceiveRealData);
            _H1_.AddReceiveRealDataEventHandler(H1HA_ReceiveRealData);
            _HA_.AddReceiveRealDataEventHandler(H1HA_ReceiveRealData);
        }

        // 단일 종목 실시간 데이터 구독
        public void SubscribeStockRealData(string shcode, MarketType marketType, string owner = "dashboard", bool refresh = false)
        {
            if (_subscriptionOwners.TryGetValue(shcode, out var owners) && !refresh)
            {
                owners.Add(owner);
                return;
            }
            if (marketType == MarketType.KOSPI)
            {
                _S3_.SetFieldData("InBlock", "shcode", shcode);
                _S3_.AdviseRealData();
                _H1_.SetFieldData("InBlock", "shcode", shcode);
                _H1_.AdviseRealData();
            }
            else if (marketType == MarketType.KOSDAQ)
            {
                _K3_.SetFieldData("InBlock", "shcode", shcode);
                _K3_.AdviseRealData();
                _HA_.SetFieldData("InBlock", "shcode", shcode);
                _HA_.AdviseRealData();
            }
            _subscribtions[shcode] = marketType;
            if (owners is null) _subscriptionOwners.Add(shcode, [owner]);
            else owners.Add(owner);
        }

        // 단일 종목 실시간 데이터 구독 해제
        public void UnsubscribeStockRealData(string stockCode, MarketType marketType, string owner = "dashboard")
        {
            if (!_subscriptionOwners.TryGetValue(stockCode, out var owners) || !owners.Remove(owner) || owners.Count > 0)
                return;
            if (marketType == MarketType.KOSPI)
            {
                _S3_.UnadviseRealDataWithKey(stockCode);
                _H1_.UnadviseRealDataWithKey(stockCode);
            }
            else if (marketType == MarketType.KOSDAQ)
            {
                _K3_.UnadviseRealDataWithKey(stockCode);
                _HA_.UnadviseRealDataWithKey(stockCode);
            }
            _subscribtions.Remove(stockCode);
            _subscriptionOwners.Remove(stockCode);
        }

        public void UnsubscribeAll()
        {
            _S3_.UnadviseRealData();
            _K3_.UnadviseRealData();
            _H1_.UnadviseRealData();
            _HA_.UnadviseRealData();
            _subscribtions.Clear();
            _subscriptionOwners.Clear();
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
            var realData = new RealS3_K3_Data
            {
                chetime = feed.GetFieldData("OutBlock", "chetime").Trim(),
                sign = feed.GetFieldData("OutBlock", "sign").Trim(),
                change = long.Parse(feed.GetFieldData("OutBlock", "change").Trim()),
                drate = float.Parse(feed.GetFieldData("OutBlock", "drate").Trim()),
                price = long.Parse(feed.GetFieldData("OutBlock", "price").Trim()),
                opentime = feed.GetFieldData("OutBlock", "opentime").Trim(),
                open = long.Parse(feed.GetFieldData("OutBlock", "open").Trim()),
                hightime = feed.GetFieldData("OutBlock", "hightime").Trim(),
                high = long.Parse(feed.GetFieldData("OutBlock", "high").Trim()),
                lowtime = feed.GetFieldData("OutBlock", "lowtime").Trim(),
                low = long.Parse(feed.GetFieldData("OutBlock", "low").Trim()),
                cgubun = feed.GetFieldData("OutBlock", "cgubun").Trim(),
                cvolume = long.Parse(feed.GetFieldData("OutBlock", "cvolume").Trim()),
                volume = long.Parse(feed.GetFieldData("OutBlock", "volume").Trim()),
                value = long.Parse(feed.GetFieldData("OutBlock", "value").Trim()),
                mdvolume = long.Parse(feed.GetFieldData("OutBlock", "mdvolume").Trim()),
                mdchecnt = long.Parse(feed.GetFieldData("OutBlock", "mdchecnt").Trim()),
                msvolume = long.Parse(feed.GetFieldData("OutBlock", "msvolume").Trim()),
                mschecnt = long.Parse(feed.GetFieldData("OutBlock", "mschecnt").Trim()),
                cpower = float.Parse(feed.GetFieldData("OutBlock", "cpower").Trim()),
                w_avrg = long.Parse(feed.GetFieldData("OutBlock", "w_avrg").Trim()),
                offerho = long.Parse(feed.GetFieldData("OutBlock", "offerho").Trim()),
                bidho = long.Parse(feed.GetFieldData("OutBlock", "bidho").Trim()),
                status = feed.GetFieldData("OutBlock", "status").Trim(),
                jnilvolume = long.Parse(feed.GetFieldData("OutBlock", "jnilvolume").Trim()),
                shcode = feed.GetFieldData("OutBlock", "shcode").Trim(),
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
