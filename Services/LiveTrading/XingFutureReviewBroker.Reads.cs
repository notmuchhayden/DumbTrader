using System.Globalization;

namespace DumbTrader.Services;

internal sealed partial class XingFutureReviewBroker
{
    private Task<(DateOnly Day, string Currency, decimal Cash)[][]> ReadCashAsync(string key, ReviewedAccount account,
        string password, CancellationToken token) =>
        queries.ReadAsync(key, "CIDBQ03000", (q, _) => Set(q, "CIDBQ03000InBlock1", ("RecCnt", "1"), ("AcntTpCode", "1"),
                ("AcntNo", account.Number), ("AcntPwd", password), ("TrdDt", "")),
            q =>
            {
                const string block = "CIDBQ03000OutBlock2";
                var rows = new List<(DateOnly, string, decimal)>();
                var count = Rows(q, block);
                for (var i = 0; i < count; i++)
                {
                    RequireAccount(Text(q, block, "AcntNo", i), account);
                    rows.Add((Date(Text(q, block, "TrdDt", i)), Text(q, block, "CrcyObjCode", i).ToUpperInvariant(),
                        Money(Text(q, block, "AbrdFutsOrdAbleAmt", i))));
                }
                return (rows.ToArray(), Next(q));
            }, token);

    private Task<(long Long, long Short)[]> ReadPositionsAsync(string key, ReviewedAccount account, string password,
        string symbol, DateOnly day, CancellationToken token) =>
        queries.ReadAsync(key, "CIDBQ01500", (q, _) => Set(q, "CIDBQ01500InBlock1", ("RecCnt", "1"), ("AcntTpCode", "1"),
                ("AcntNo", account.Number), ("Pwd", password), ("QryDt", Day(day)), ("FcmAcntNo", "")),
            q =>
            {
                RequireAccount(Text(q, "CIDBQ01500OutBlock1", "AcntNo"), account);
                const string block = "CIDBQ01500OutBlock2";
                long longs = 0, shorts = 0;
                var count = Rows(q, block);
                for (var i = 0; i < count; i++)
                {
                    if (Text(q, block, "IsuCodeVal", i) != symbol) continue;
                    var qty = Number(Text(q, block, "BalQty", i));
                    switch (Text(q, block, "BnsTpCode", i))
                    {
                        case "2": longs += qty; break;
                        case "1": shorts += qty; break;
                        default: throw new InvalidOperationException("해외선물 잔고 방향을 확인할 수 없습니다.");
                    }
                }
                return ((longs, shorts), Next(q));
            }, token);

    private async Task<LiveBrokerOrder[]> ReadOrderRowsAsync(string key, ReviewedAccount account, string password,
        DateOnly day, CancellationToken token)
    {
        var pages = await queries.ReadAsync(key, "CIDBQ01800", (q, _) => Set(q, "CIDBQ01800InBlock1", ("RecCnt", "1"),
                ("AcntNo", account.Number), ("Pwd", password), ("OrdDt", Day(day)), ("ThdayTpCode", "0"),
                ("OrdStatCode", "0"), ("BnsTpCode", "0"), ("QryTpCode", "0")),
            q =>
            {
                RequireAccount(Text(q, "CIDBQ01800OutBlock1", "AcntNo"), account);
                const string block = "CIDBQ01800OutBlock2";
                var rows = new List<LiveBrokerOrder>();
                var count = Rows(q, block);
                for (var i = 0; i < count; i++)
                {
                    string Field(string field) => Text(q, block, field, i);
                    if (Date(Field("OrdDt")) != day)
                        throw new InvalidOperationException("해외선물 주문 조회의 거래일이 일치하지 않습니다.");
                    var time = Field("OrdTime");
                    var at = time.Length >= 6 ? MarketReadState.KoreaTradeTime(Day(day), time[..6]) : null;
                    var side = Field("BnsTpCode") switch { "2" => "BUY", "1" => "SELL", _ => "" };
                    var quantity = Number(Field("OrdQty"));
                    var filled = Number(Field("ExecQty"));
                    var remaining = Number(Field("UnercQty"));
                    long? original = long.TryParse(Field("OvrsFutsOrgOrdNo"), NumberStyles.Integer, CultureInfo.InvariantCulture,
                        out var parent) && parent > 0 ? parent : null;
                    var status = BrokerStatus(Field("TrdTpNm"), quantity, filled, remaining);
                    rows.Add(new(Number(Field("OvrsFutsOrdNo")), Field("IsuCodeVal"), side, quantity, Money(Field("OvrsDrvtOrdPrc")),
                        filled, remaining, filled == 1 ? Money(Field("AbrdFutsExecPrc")) : null, at ?? DateTimeOffset.MinValue, status, original));
                }
                return (rows.ToArray(), Next(q));
            }, token).ConfigureAwait(false);
        return pages.SelectMany(page => page).GroupBy(row => row.Number)
            .Select(group => group.OrderByDescending(row => row.Filled).ThenBy(row => row.Remaining).First()).ToArray();
    }

    private static string BrokerStatus(string kind, long quantity, long filled, long remaining)
    {
        if (quantity <= 0 || filled > quantity || remaining > quantity - filled) return "unclassified";
        if (remaining > 0 || filled == quantity) return "observed";
        if (kind.Contains("거부", StringComparison.Ordinal) && filled == 0) return "rejected";
        return kind.Contains("취소", StringComparison.Ordinal) ? "cancelled" : "unclassified";
    }

    private async Task<ContractQuote> ReadContractAsync(string key, RunTarget target, CancellationToken token)
    {
        var result = await queries.ReadAsync(key, "o3105", (q, _) => Set(q, "o3105InBlock", ("symbol", target.Instrument.Symbol)), q =>
        {
            string Field(string field) => Text(q, "o3105OutBlock", field);
            var exchange = Field("ExchCd").ToUpperInvariant();
            var zone = MarketTime.FutureZone(exchange) ?? throw new InvalidOperationException("거래소 시간대를 확인할 수 없습니다.");
            DateTimeOffset At(string day, string time) => MarketTime.TryTime(Field(day), Field(time), out var local) &&
                MarketTime.TryUtc(local, zone, out var utc) ? utc : DateTimeOffset.MinValue;
            var year = Number(Field("LstngYr"));
            var month = Number(Field("LstngM"));
            var instrument = FormattableString.Invariant($"OFuture/{exchange}/{Field("Symbol")}@{year:D4}-{month:D2}");
            var last = Date(Field("MtrtDt"));
            var expiry = Date(Field("FnlDlDt"));
            return (new ContractQuote(instrument, Field("CrncyCd").ToUpperInvariant(), Money(Field("TrdP")),
                Money(Field("UntPrc")), Money(Field("MnChgAmt")), Math.Max(Money(Field("OpngMgn")), Money(Field("MntncMgn"))),
                expiry < last ? expiry : last, At("OvsStrDay", "OvsStrTm"), At("OvsEndDay", "OvsEndTm"),
                At("OvsDate", "TrdTm"), clock.GetUtcNow()), (string?)null);
        }, token).ConfigureAwait(false);
        return result.Single();
    }

    private static string? Next(IXAQueryService q) => !q.IsNext ? null : q.ContinueKey.Trim() is { Length: > 0 } key ? key
        : throw new InvalidOperationException("해외선물 연속 조회 키가 없습니다.");

    private static void RequireAccount(string value, ReviewedAccount account)
    {
        if (value != account.Number) throw new MarketReadException("BROKER_ACCOUNT", "해외선물 조회 계좌가 일치하지 않습니다.");
    }

    private static string Text(IXAQueryService q, string block, string field, int row = 0) => q.GetFieldData(block, field, row).Trim();
    private static int Rows(IXAQueryService q, string block) => q.GetBlockCount(block) is >= 0 and <= 10_000 and var count ? count
        : throw new InvalidOperationException("해외선물 조회 자료의 건수를 확인할 수 없습니다.");
    private static void Set(IXAQueryService q, string block, params (string Field, string Value)[] fields)
    {
        q.ClearBlockdata(block);
        foreach (var (name, value) in fields) q.SetFieldData(block, name, 0, value);
    }

    private static decimal Money(string value) => decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var amount) ? amount
        : throw new InvalidOperationException("해외선물 조회 가격·증거금 형식을 확인하세요.");
    private static long Number(string value) => long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) && number >= 0 ? number
        : throw new InvalidOperationException("해외선물 조회 수량 형식을 확인하세요.");
    private static string Day(DateOnly day) => day.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
    private static DateOnly Date(string value) => DateOnly.TryParseExact(value, "yyyyMMdd", CultureInfo.InvariantCulture,
        DateTimeStyles.None, out var day) ? day
        : throw new InvalidOperationException("해외선물 조회 거래일·만기일 형식을 확인하세요.");
}
