using DumbTrader.Core;
using DumbTrader.Models;
using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;

namespace DumbTrader.ViewModels
{
    public sealed class StockOrderBookLevelViewModel : ViewModelBase
    {
        private long _price;
        private long _volume;
        private double _volumeRatio;
        private int _priceSign;
        private bool _isCurrentPrice;

        public long Price
        {
            get => _price;
            private set
            {
                if (SetProperty(ref _price, value))
                    OnPropertyChanged(nameof(PriceText));
            }
        }

        public long Volume
        {
            get => _volume;
            private set
            {
                if (SetProperty(ref _volume, value))
                    OnPropertyChanged(nameof(VolumeText));
            }
        }

        public double VolumeRatio
        {
            get => _volumeRatio;
            private set => SetProperty(ref _volumeRatio, value);
        }

        public int PriceSign
        {
            get => _priceSign;
            private set => SetProperty(ref _priceSign, value);
        }

        public bool IsCurrentPrice
        {
            get => _isCurrentPrice;
            private set => SetProperty(ref _isCurrentPrice, value);
        }

        public string PriceText => Price > 0 ? Price.ToString("N0", CultureInfo.InvariantCulture) : string.Empty;
        public string VolumeText => Volume > 0 ? Volume.ToString("N0", CultureInfo.InvariantCulture) : string.Empty;

        internal void Update(long price, long volume, long maxVolume, long basePrice, long currentPrice)
        {
            Price = price;
            Volume = volume;
            VolumeRatio = price > 0 && volume > 0 && maxVolume > 0
                ? Math.Clamp((double)volume / maxVolume, 0.04, 1.0)
                : 0.0;
            PriceSign = price <= 0 || basePrice <= 0 ? 0 : price > basePrice ? 1 : price < basePrice ? -1 : 0;
            IsCurrentPrice = price > 0 && currentPrice > 0 && price == currentPrice;
        }

        internal void RefreshHighlight(long basePrice, long currentPrice)
        {
            PriceSign = Price <= 0 || basePrice <= 0 ? 0 : Price > basePrice ? 1 : Price < basePrice ? -1 : 0;
            IsCurrentPrice = Price > 0 && currentPrice > 0 && Price == currentPrice;
        }
    }

    public sealed class StockRecentTickViewModel
    {
        public StockRecentTickViewModel(long price, long volume, bool isBuy)
        {
            Price = price;
            Volume = volume;
            IsBuy = isBuy;
        }

        public long Price { get; }
        public long Volume { get; }
        public bool IsBuy { get; }
        public string PriceText => Price > 0 ? Price.ToString("N0", CultureInfo.InvariantCulture) : string.Empty;
        public string VolumeText => Volume > 0 ? Volume.ToString("N0", CultureInfo.InvariantCulture) : string.Empty;
    }

    public class StockCardViewModel : ViewModelBase
    {
        private const int OrderBookDepth = 10;
        private const int MaxRecentTicks = 10;

        public StockCardViewModel()
        {
            for (var i = 0; i < OrderBookDepth; i++)
            {
                AskLevels.Add(new StockOrderBookLevelViewModel());
                BidLevels.Add(new StockOrderBookLevelViewModel());
            }
        }

        public ObservableCollection<StockOrderBookLevelViewModel> AskLevels { get; } = new();
        public ObservableCollection<StockOrderBookLevelViewModel> BidLevels { get; } = new();
        public ObservableCollection<StockRecentTickViewModel> RecentTicks { get; } = new();

        private string _hname = string.Empty;
        public string hname
        {
            get => _hname;
            set => SetProperty(ref _hname, value);
        }

        private string _shcode = string.Empty;
        public string shcode
        {
            get => _shcode;
            set => SetProperty(ref _shcode, value);
        }

        private long _price;
        public long price
        {
            get => _price;
            set
            {
                if (SetProperty(ref _price, value))
                {
                    OnPropertyChanged(nameof(PriceText));
                    RefreshOrderBookHighlights();
                }
            }
        }

        private long _change;
        public long change
        {
            get => _change;
            set
            {
                if (SetProperty(ref _change, value))
                {
                    OnPropertyChanged(nameof(ChangeSign));
                    OnPropertyChanged(nameof(ChangeText));
                }
            }
        }

        private string _sign = string.Empty;
        public string sign
        {
            get => _sign;
            set
            {
                if (SetProperty(ref _sign, value))
                {
                    OnPropertyChanged(nameof(ChangeSign));
                    OnPropertyChanged(nameof(ChangeText));
                }
            }
        }

        private float _drate;
        public float drate
        {
            get => _drate;
            set
            {
                if (SetProperty(ref _drate, value))
                    OnPropertyChanged(nameof(RateText));
            }
        }

        private long _open;
        public long open
        {
            get => _open;
            set => SetProperty(ref _open, value);
        }

        private long _high;
        public long high
        {
            get => _high;
            set => SetProperty(ref _high, value);
        }

        private long _low;
        public long low
        {
            get => _low;
            set => SetProperty(ref _low, value);
        }

        private long _basePrice;
        public long BasePrice
        {
            get => _basePrice;
            set
            {
                if (SetProperty(ref _basePrice, value))
                    RefreshOrderBookHighlights();
            }
        }

        private long _bidho;
        public long bidho
        {
            get => _bidho;
            set => SetProperty(ref _bidho, value);
        }

        private long _offerho;
        public long offerho
        {
            get => _offerho;
            set => SetProperty(ref _offerho, value);
        }

        private long _totalOfferRem;
        public long TotalOfferRem
        {
            get => _totalOfferRem;
            set => SetProperty(ref _totalOfferRem, value);
        }

        private long _totalBidRem;
        public long TotalBidRem
        {
            get => _totalBidRem;
            set => SetProperty(ref _totalBidRem, value);
        }

        private string _orderBookTime = "--:--:--";
        public string OrderBookTime
        {
            get => _orderBookTime;
            set => SetProperty(ref _orderBookTime, value);
        }

        private long _volume;
        public long Volume
        {
            get => _volume;
            set => SetProperty(ref _volume, value);
        }

        private bool _isAiManaged;
        public bool IsAiManaged
        {
            get => _isAiManaged;
            set => SetProperty(ref _isAiManaged, value);
        }

        private string _strategyLabel = "미지정";
        public string StrategyLabel
        {
            get => _strategyLabel;
            set => SetProperty(ref _strategyLabel, value);
        }

        private string _stopPriceText = "—";
        public string StopPriceText
        {
            get => _stopPriceText;
            set => SetProperty(ref _stopPriceText, value);
        }

        private string _executionStateText = "대기";
        public string ExecutionStateText
        {
            get => _executionStateText;
            set => SetProperty(ref _executionStateText, value);
        }

        public int ChangeSign => sign is "1" or "2" || change > 0 ? 1 : sign is "4" or "5" || change < 0 ? -1 : 0;
        public string PriceText => price > 0 ? price.ToString("N0", CultureInfo.InvariantCulture) : "—";
        public string ChangeText
        {
            get
            {
                if (change == 0) return "0";
                var abs = Math.Abs(change).ToString("N0", CultureInfo.InvariantCulture);
                return ChangeSign > 0 ? $"▲{abs}" : ChangeSign < 0 ? $"▼{abs}" : abs;
            }
        }
        public string RateText => drate > 0
            ? $"+{drate.ToString("0.00", CultureInfo.InvariantCulture)}%"
            : $"{drate.ToString("0.00", CultureInfo.InvariantCulture)}%";

        public void UpdateFromRealData(RealS3_K3_Data data)
        {
            price = data.price;
            change = data.change;
            sign = data.sign;
            drate = data.drate;
            open = data.open;
            high = data.high;
            low = data.low;
            bidho = data.bidho;
            offerho = data.offerho;
            if (data.volume > 0) Volume = data.volume;

            if (BasePrice <= 0 && data.price > 0)
            {
                var signedChange = data.sign is "4" or "5" ? -Math.Abs(data.change) : Math.Abs(data.change);
                var inferred = data.price - signedChange;
                if (inferred > 0) BasePrice = inferred;
            }

            if (data.cvolume > 0 && data.price > 0)
            {
                var isBuy = data.cgubun == "+" || (data.cgubun != "-" && data.offerho > 0 && data.price >= data.offerho);
                RecentTicks.Insert(0, new StockRecentTickViewModel(data.price, data.cvolume, isBuy));
                while (RecentTicks.Count > MaxRecentTicks)
                    RecentTicks.RemoveAt(RecentTicks.Count - 1);
            }

            if (data.chetime is { Length: >= 6 })
                OrderBookTime = $"{data.chetime[..2]}:{data.chetime[2..4]}:{data.chetime[4..6]}";
        }

        public void UpdateFromAskBid(StockCurrentAskBidPriceData data)
        {
            if (!string.IsNullOrWhiteSpace(data.hname)) hname = data.hname;
            if (data.jnilclose > 0) BasePrice = data.jnilclose;
            if (data.price > 0) price = data.price;
            change = data.change;
            sign = data.sign;
            drate = data.diff;
            if (data.open > 0) open = data.open;
            if (data.high > 0) high = data.high;
            if (data.low > 0) low = data.low;
            if (data.volume > 0) Volume = data.volume;
            if (data.bidho10[0] > 0) bidho = data.bidho10[0];
            if (data.offerho10[0] > 0) offerho = data.offerho10[0];
            TotalOfferRem = data.offer;
            TotalBidRem = data.bid;
            FormatOrderBookTime(data.hotime);
            ApplyOrderBookArrays(data.offerho10, data.offerrem10, data.bidho10, data.bidrem10);
        }

        public void UpdateFromOrderBook(StockRealOrderBookData data)
        {
            if (data.bidho10[0] > 0) bidho = data.bidho10[0];
            if (data.offerho10[0] > 0) offerho = data.offerho10[0];
            TotalOfferRem = data.totofferrem;
            TotalBidRem = data.totbidrem;
            FormatOrderBookTime(data.hotime);
            ApplyOrderBookArrays(data.offerho10, data.offerrem10, data.bidho10, data.bidrem10);
        }

        private void ApplyOrderBookArrays(int[] offerPrices, long[] offerVolumes, int[] bidPrices, long[] bidVolumes)
        {
            var maxVol = Math.Max(
                offerVolumes.Length > 0 ? offerVolumes.Max() : 0,
                bidVolumes.Length > 0 ? bidVolumes.Max() : 0);
            var baseP = BasePrice > 0 ? BasePrice : open;

            // 매도 10호가 -> 1호가 순으로 상단 10행 채우기
            for (var row = 0; row < OrderBookDepth; row++)
            {
                var idx = OrderBookDepth - 1 - row;
                AskLevels[row].Update(offerPrices[idx], offerVolumes[idx], maxVol, baseP, price);
                BidLevels[row].Update(bidPrices[row], bidVolumes[row], maxVol, baseP, price);
            }
        }

        private void RefreshOrderBookHighlights()
        {
            var baseP = BasePrice > 0 ? BasePrice : open;
            for (var i = 0; i < OrderBookDepth; i++)
            {
                AskLevels[i].RefreshHighlight(baseP, price);
                BidLevels[i].RefreshHighlight(baseP, price);
            }
        }

        private void FormatOrderBookTime(string hotime)
        {
            if (hotime is { Length: >= 6 })
                OrderBookTime = $"{hotime[..2]}:{hotime[2..4]}:{hotime[4..6]}";
        }
    }
}
