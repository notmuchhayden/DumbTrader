namespace DumbTrader.Models
{
    // H1_(KOSPI) / HA_(KOSDAQ) 실시간 호가잔량
    public sealed class StockRealOrderBookData
    {
        public string shcode { get; init; } = string.Empty;
        public string hotime { get; init; } = string.Empty;
        internal string FeedCode { get; init; } = "";
        internal string Auction { get; init; } = "";
        internal bool InvalidDepth { get; init; }
        public int[] offerho10 { get; init; } = new int[10];
        public int[] bidho10 { get; init; } = new int[10];
        public long[] offerrem10 { get; init; } = new long[10];
        public long[] bidrem10 { get; init; } = new long[10];
        public long totofferrem { get; init; }
        public long totbidrem { get; init; }
    }
}
