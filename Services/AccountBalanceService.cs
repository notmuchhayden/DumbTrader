using System.Globalization;
using DumbTrader.Models;

namespace DumbTrader.Services;

public sealed record AccountBalanceItem(string Label, string Value);
public sealed record AccountBalanceSection(string Currency, IReadOnlyList<AccountBalanceItem> Items);
internal sealed record AccountBalanceResult(IReadOnlyList<AccountBalanceSection> Sections, string Status);
public sealed record StockHoldingItem(
    string Symbol,
    string Name,
    long Quantity,
    long SellableQuantity,
    double AveragePrice,
    double CurrentPrice,
    long PurchaseAmount,
    long EvaluationAmount,
    long ProfitLoss,
    double ReturnPercent);
public sealed record StockHoldingSummary(
    long TotalPurchaseAmount,
    long TotalEvaluationAmount,
    long TotalProfitLoss,
    double TotalReturnPercent);
internal sealed record StockHoldingsResult(
    IReadOnlyList<StockHoldingItem> Holdings,
    StockHoldingSummary Summary,
    string Status);

public sealed record OFutureHoldingItem(
    string Symbol,
    string Name,
    string CurrencyCode,
    string SideCode,
    string SideLabel,
    long Quantity,
    double AveragePrice,
    double CurrentPrice,
    double ProfitLoss,
    double Commission,
    string MaturityDate);

public sealed record OFutureHoldingSummary(
    long TotalContracts,
    double TotalProfitLoss,
    double TotalCommission,
    string CurrencySummary);

internal sealed record OFutureHoldingsResult(
    IReadOnlyList<OFutureHoldingItem> Holdings,
    OFutureHoldingSummary Summary,
    string Status);

internal sealed class AccountBalanceService(XingQueryExecutor queries, IXASessionService session,
    AccountQuerySession login, OFutureBalanceService futureBalances)
{
    private const string StockTr = "CSPAQ12300";
    private const string OFutureHoldingsTr = "CIDBQ01500";
    private const string DomesticFutureTr = "CFOBQ10500";
    private const string ReturnTr = "FOCCQ33600";

    private static string AccountType(AccountInfo account) => account.AccountDetailName.Replace(" ", "", StringComparison.Ordinal);

    internal static bool IsStock(AccountInfo account) => AccountType(account) is "종합매매" or "위탁" or "주식" or "국내주식";
    internal static bool IsOFuture(AccountInfo account) => AccountType(account).StartsWith("해외선물", StringComparison.Ordinal);

    internal async Task<AccountBalanceResult> QueryAsync(AccountInfo account, CancellationToken token)
    {
        try
        {
            if (AccountType(account).StartsWith("해외선물", StringComparison.Ordinal))
            {
                var result = await futureBalances.QueryAsync(new("1", account.AccountNumber, login.RequirePassword(account.AccountNumber)), token)
                    .ConfigureAwait(false);
                if (!result.Success) return new([], "해외선물 잔고 조회 실패 · 증권사 응답을 확인하세요.");
                var rows = result.Rows.Select(FutureSection).Where(row => row.Items.Count > 0).ToArray();
                return new(rows, rows.Length == 0 ? "조회된 잔고가 없습니다." : "");
            }

            var type = AccountType(account);
            var code = IsStock(account) ? StockTr : type.StartsWith("선물옵션", StringComparison.Ordinal) ||
                type.StartsWith("국내선물", StringComparison.Ordinal) || type.StartsWith("국내파생", StringComparison.Ordinal)
                ? DomesticFutureTr : null;
            if (code is null) return new([], "이 계좌 유형의 잔고 조회 항목이 없습니다.");

            var section = await ReadAsync(code, account.AccountNumber, (result, number) =>
                {
                    var echo = result.GetFieldData(code + "OutBlock1", "AcntNo", 0);
                    if (!XingAccountAccess.Matches(echo, number))
                        throw new XingQueryException("response_error", "잔고 응답의 계좌가 요청과 일치하지 않습니다.");
                    string Field(string name) => result.GetFieldData(code + "OutBlock2", name, 0);
                    return code == StockTr ? StockSection(Field) : DomesticFutureSection(Field);
                }, token).ConfigureAwait(false);
            return section.Items.Count == 0 ? new([], "조회된 잔고가 없습니다.") : new([section], "");
        }
        catch (XingQueryException error)
        {
            return new([], FailureStatus(error));
        }
    }

    internal Task<StockPeriodReturn?> QueryStockReturnAsync(AccountInfo account, DateTime start, DateTime end,
        CancellationToken token) => ReadAsync(ReturnTr, account.AccountNumber,
            (response, number) => AccountService.ReadPeriodReturn(response, number, start, end), token,
            [("QrySrtDt", start.ToString("yyyyMMdd", CultureInfo.InvariantCulture)),
             ("QryEndDt", end.ToString("yyyyMMdd", CultureInfo.InvariantCulture)), ("TermTp", "1")]);

    internal async Task<StockHoldingsResult> QueryStockHoldingsAsync(AccountInfo account, CancellationToken token)
    {
        if (!IsStock(account))
            return new([], new(0, 0, 0, 0), "국내주식(종합매매·위탁) 계좌를 선택하면 보유 주식 현황을 조회할 수 있습니다.");

        try
        {
            var holdings = new List<StockHoldingItem>();
            var number = string.Empty;
            await queries.ReadAsync(StockTr, (query, _) =>
                {
                    number = XingAccountAccess.RequireMember(session, account.AccountNumber);
                    XingTrInput.Set(query, StockTr + "InBlock1",
                        ("RecCnt", "1"), ("AcntNo", number), ("Pwd", login.RequirePassword(number)),
                        ("BalCreTp", "0"), ("CmsnAppTpCode", "0"), ("D2balBaseQryTp", "0"), ("UprcTpCode", "0"));
                }, query => new XingTrResponse(StockTr, query), response =>
                {
                    var echo = response.GetFieldData(StockTr + "OutBlock1", "AcntNo", 0);
                    if (!XingAccountAccess.Matches(echo, number))
                        throw new XingQueryException("response_error", "잔고 응답의 계좌가 요청과 일치하지 않습니다.");

                    const string block = StockTr + "OutBlock3";
                    var count = response.GetBlockCount(block);
                    for (var i = 0; i < count; i++)
                    {
                        var qty = ParseLong(response.GetFieldData(block, "BalQty", i));
                        if (qty <= 0) continue;
                        var rawSymbol = response.GetFieldData(block, "IsuNo", i).Trim();
                        var symbol = rawSymbol.StartsWith("A", StringComparison.OrdinalIgnoreCase) && rawSymbol.Length > 1
                            ? rawSymbol[1..]
                            : rawSymbol;
                        var name = response.GetFieldData(block, "IsuNm", i).Trim();
                        var sellable = ParseLong(response.GetFieldData(block, "SellAbleQty", i));
                        var avgPrice = ParseDouble(response.GetFieldData(block, "AvrUprc", i));
                        var nowPrice = ParseDouble(response.GetFieldData(block, "NowPrc", i));
                        var purchase = ParseLong(response.GetFieldData(block, "PchsAmt", i));
                        var evaluation = ParseLong(response.GetFieldData(block, "BalEvalAmt", i));
                        var pnl = ParseLong(response.GetFieldData(block, "EvalPnl", i));
                        var retPct = purchase > 0 ? (double)pnl / purchase * 100.0 : ParseDouble(response.GetFieldData(block, "PnlRat", i));

                        holdings.Add(new(symbol, name, qty, sellable, avgPrice, nowPrice, purchase, evaluation, pnl, retPct));
                    }
                    return !string.IsNullOrWhiteSpace(response.ContinueKey);
                }, token, XingRequestPriority.Interactive, paged: true, lifetime: TimeSpan.FromSeconds(25)).ConfigureAwait(false);

            var totalPurchase = holdings.Sum(h => h.PurchaseAmount);
            var totalEval = holdings.Sum(h => h.EvaluationAmount);
            var totalPnl = holdings.Sum(h => h.ProfitLoss);
            var totalRet = totalPurchase > 0 ? (double)totalPnl / totalPurchase * 100.0 : 0.0;
            var summary = new StockHoldingSummary(totalPurchase, totalEval, totalPnl, totalRet);
            var status = holdings.Count == 0 ? "보유 중인 주식이 없습니다." : $"보유 종목 {holdings.Count}건 조회 완료";
            return new(holdings, summary, status);
        }
        catch (XingQueryException error)
        {
            return new([], new(0, 0, 0, 0), FailureStatus(error));
        }
    }

    internal async Task<OFutureHoldingsResult> QueryOFutureHoldingsAsync(AccountInfo account, CancellationToken token)
    {
        if (!IsOFuture(account))
            return new([], new(0, 0, 0, ""), "해외선물 계좌를 선택하면 보유 해외선물 현황을 조회할 수 있습니다.");

        try
        {
            var holdings = new List<OFutureHoldingItem>();
            var number = string.Empty;
            var queryDate = DateTime.UtcNow.AddHours(9).ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            await queries.ReadAsync(OFutureHoldingsTr, (query, _) =>
                {
                    number = XingAccountAccess.RequireMember(session, account.AccountNumber);
                    XingTrInput.Set(query, OFutureHoldingsTr + "InBlock1",
                        ("RecCnt", "1"), ("AcntTpCode", "1"), ("AcntNo", number),
                        ("Pwd", login.RequirePassword(number)), ("QryDt", queryDate), ("FcmAcntNo", ""));
                }, query => new XingTrResponse(OFutureHoldingsTr, query), response =>
                {
                    var echo = response.GetFieldData(OFutureHoldingsTr + "OutBlock1", "AcntNo", 0);
                    if (!string.IsNullOrWhiteSpace(echo) && !XingAccountAccess.Matches(echo, number))
                        throw new XingQueryException("response_error", "해외선물 잔고 응답의 계좌가 요청과 일치하지 않습니다.");

                    const string block = OFutureHoldingsTr + "OutBlock2";
                    var count = response.GetBlockCount(block);
                    for (var i = 0; i < count; i++)
                    {
                        var qty = ParseLong(response.GetFieldData(block, "BalQty", i));
                        if (qty <= 0) continue;

                        var symbol = response.GetFieldData(block, "IsuCodeVal", i).Trim();
                        if (string.IsNullOrWhiteSpace(symbol)) continue;
                        var name = response.GetFieldData(block, "IsuNm", i).Trim();
                        if (string.IsNullOrWhiteSpace(name)) name = symbol;
                        var currency = response.GetFieldData(block, "CrcyCodeVal", i).Trim();
                        if (string.IsNullOrWhiteSpace(currency)) currency = "USD";
                        var sideCode = response.GetFieldData(block, "BnsTpCode", i).Trim();
                        var tpName = response.GetFieldData(block, "TpCodeNm", i).Trim();
                        var sideLabel = sideCode switch
                        {
                            "2" => "매수(롱)",
                            "1" => "매도(숏)",
                            _ => string.IsNullOrWhiteSpace(tpName) ? sideCode : tpName
                        };
                        var avgPrice = ParseDouble(response.GetFieldData(block, "PchsPrc", i));
                        var nowPrice = ParseDouble(response.GetFieldData(block, "OvrsDrvtNowPrc", i));
                        var pnl = ParseDouble(response.GetFieldData(block, "AbrdFutsEvalPnlAmt", i));
                        var commission = ParseDouble(response.GetFieldData(block, "CsgnCmsn", i));
                        var maturity = response.GetFieldData(block, "DueDt", i).Trim();

                        holdings.Add(new(symbol, name, currency, sideCode, sideLabel, qty, avgPrice, nowPrice, pnl, commission, maturity));
                    }
                    return !string.IsNullOrWhiteSpace(response.ContinueKey);
                }, token, XingRequestPriority.Interactive, paged: true, lifetime: TimeSpan.FromSeconds(25)).ConfigureAwait(false);

            var totalContracts = holdings.Sum(h => h.Quantity);
            var totalPnl = holdings.Sum(h => h.ProfitLoss);
            var totalCommission = holdings.Sum(h => h.Commission);
            var currencies = holdings.Select(h => h.CurrencyCode).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var currencySummary = currencies.Length switch
            {
                0 => "",
                1 => currencies[0],
                _ => string.Join(" · ", holdings.GroupBy(h => h.CurrencyCode, StringComparer.OrdinalIgnoreCase)
                    .Select(g =>
                    {
                        var sum = g.Sum(x => x.ProfitLoss);
                        var sign = sum > 0 ? "+" : "";
                        return $"{g.Key} {sign}{sum:N2}";
                    }))
            };
            var summary = new OFutureHoldingSummary(totalContracts, totalPnl, totalCommission, currencySummary);
            var status = holdings.Count == 0
                ? $"[{account.AccountNumber}] 보유 중인 해외선물 미결제 계약이 없습니다."
                : $"[{account.AccountNumber}] 해외선물 미결제 계약 {holdings.Count}건 ({totalContracts:N0}계약) 조회 완료";
            return new(holdings, summary, status);
        }
        catch (XingQueryException error)
        {
            return new([], new(0, 0, 0, ""), FailureStatus(error));
        }
    }

    private static long ParseLong(string text) =>
        long.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : 0;

    private static double ParseDouble(string text) =>
        double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : 0.0;

    private async Task<T> ReadAsync<T>(string code, string account, Func<XingTrResponse, string, T> read,
        CancellationToken token, (string, string)[]? options = null)
    {
        var value = default(T)!;
        var number = string.Empty;
        await queries.ReadAsync(code, (query, _) =>
            {
                number = XingAccountAccess.RequireMember(session, account);
                XingTrInput.Set(query, code + "InBlock1",
                    [("RecCnt", "1"), ("AcntNo", number), ("Pwd", login.RequirePassword(number)), .. options ?? []]);
            }, query => new XingTrResponse(code, query), response =>
            {
                value = read(response, number);
                return false;
            }, token, XingRequestPriority.Interactive, paged: false, lifetime: TimeSpan.FromSeconds(25)).ConfigureAwait(false);
        return value;
    }

    internal static string FailureStatus(XingQueryException error) => error.Code switch
    {
        "credential_missing" or "credential_error" or "broker_offline" or "not_entitled" => error.Message,
        "response_error" => "증권사 잔고 응답을 확인할 수 없습니다.",
        "broker_error" => "증권사가 조회를 거절했습니다. 계좌 관리에서 계좌 비밀번호를 확인하세요.",
        _ => "계좌 정보를 조회하지 못했습니다. 잠시 후 다시 조회하세요."
    };

    private static AccountBalanceSection StockSection(Func<string, string> read)
    {
        var summary = AccountService.ReadStockSummary(read);
        return Section("KRW", ("예수금", summary?.Deposit?.ToString("N0")), ("잔고 평가액", summary?.BalanceValue?.ToString("N0")),
            ("잔고 손익률", summary?.ProfitRate?.ToString("N2") is { } rate ? rate + "%" : null),
            ("투자원금", summary?.Investment?.ToString("N0")), ("투자손익", summary?.Profit?.ToString("N0")),
            ("주문가능금액", Amount(read("MnyOrdAbleAmt"), "N0")));
    }

    private static AccountBalanceSection DomesticFutureSection(Func<string, string> read) => Section("KRW",
        ("예수금", Amount(read("Dps"), "N0")), ("예탁금총액", Amount(read("DpsamtTotamt"), "N0")),
        ("선물손익", Amount(read("FutsPnlAmt"), "N0")), ("증거금", Amount(read("Mgn"), "N0")),
        ("주문가능금액", Amount(read("OrdAbleAmt"), "N0")), ("인출가능금액", Amount(read("WthdwAbleAmt"), "N0")));

    private static AccountBalanceSection FutureSection(OFutureBalanceRow row) => Section(row.CurrencyCode,
        ("예수금", Amount(row.Deposit, "N2")), ("평가자산", Amount(row.EvaluationAsset, "N2")),
        ("평가손익", Amount(row.EvaluationPnl, "N2")), ("청산손익", Amount(row.LiquidationPnl, "N2")),
        ("증거금", Amount(row.ConsignmentMargin, "N2")), ("주문가능금액", Amount(row.OrderableAmount, "N2")),
        ("인출가능금액", Amount(row.WithdrawableAmount, "N2")));

    private static string? Amount(string value, string format) => decimal.TryParse(value, NumberStyles.Number,
        CultureInfo.InvariantCulture, out var amount) ? amount.ToString(format) : null;

    private static AccountBalanceSection Section(string currency, params (string Label, string? Value)[] values) =>
        new(currency, values.Where(item => item.Value is not null).Select(item => new AccountBalanceItem(item.Label, item.Value!)).ToArray());
}
