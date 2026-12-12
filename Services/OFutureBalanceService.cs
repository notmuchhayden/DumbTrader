using System.Globalization;

namespace DumbTrader.Services;

/// <summary>해외선물 예수금과 잔고 현황을 조회한다 (CIDBQ03000).</summary>
public sealed class OFutureBalanceService(XingQueryExecutor queries, LoggingService logging, IXASessionService session)
{
    private const string TrCode = "CIDBQ03000";
    private const string Block = TrCode + "OutBlock2";

    public async Task<OFutureBalanceResult> QueryAsync(OFutureBalanceRequest request, CancellationToken cancellationToken = default)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.AccountTypeCode) ||
            string.IsNullOrWhiteSpace(request.AccountNumber) || string.IsNullOrWhiteSpace(request.Password))
            return new(false, "계좌 구분 코드, 계좌번호와 비밀번호가 필요합니다.", []);
        if (request.AccountTypeCode.Length != 1 || request.AccountNumber.Length > 20 || request.Password.Length > 8)
            return new(false, "계좌 정보의 길이가 올바르지 않습니다.", []);
        if (!string.IsNullOrEmpty(request.TradeDate) && !DateOnly.TryParseExact(request.TradeDate, "yyyyMMdd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            return new(false, "거래일자는 YYYYMMDD 형식이어야 합니다.", []);

        var rows = new List<OFutureBalanceRow>();
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        var pages = 0;
        try
        {
            await queries.ReadAsync(TrCode, (query, _) =>
                {
                    var account = XingAccountAccess.RequireMember(session, request.AccountNumber);
                    XingTrInput.Set(query, TrCode + "InBlock1", ("RecCnt", "1"), ("AcntTpCode", request.AccountTypeCode),
                        ("AcntNo", account), ("AcntPwd", request.Password), ("TrdDt", request.TradeDate ?? string.Empty));
                },
                query => new XingTrResponse(TrCode, query), result =>
                {
                    rows.AddRange(ReadRows(result, request.AccountNumber));
                    pages++;
                    if (result.Truncated)
                        throw new XingQueryException("response_error", "해외선물 잔고 응답이 잘렸습니다.");
                    // CIDBQ03000 (headtype B) can signal another page without a continuation key or any rows.
                    if (!result.IsNext) return false;
                    var key = (result.ContinueKey ?? string.Empty).Trim('\0', ' ', '\t', '\r', '\n');
                    if (pages >= 20 || (key.Length > 0 && !seenKeys.Add(key)))
                        throw new XingQueryException("response_error", "해외선물 잔고 연속 조회가 완료되지 않았습니다.");
                    return true;
                }, cancellationToken, XingRequestPriority.Interactive, paged: true,
                lifetime: TimeSpan.FromSeconds(25)).ConfigureAwait(false);
            return new(true, "해외선물 예수금과 잔고 조회를 완료했습니다.", rows.ToArray());
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (XingQueryException error)
        {
            logging.Log($"{TrCode} 조회 실패 ({error.Code})");
            return new(false, error.Message, []);
        }
        catch (Exception error)
        {
            logging.Log($"{TrCode} 응답 처리 실패 ({error.GetType().Name})");
            return new(false, "해외선물 잔고 응답을 읽지 못했습니다.", []);
        }
    }

    private static OFutureBalanceRow[] ReadRows(XingTrResponse response, string account)
    {
        var echoed = response.GetFieldData(TrCode + "OutBlock1", "AcntNo", 0);
        if (!XingAccountAccess.MatchesOptionalEcho(echoed, account))
            throw new XingQueryException("response_error", "잔고 응답의 계좌가 조회 요청과 일치하지 않습니다.");
        var rows = new OFutureBalanceRow[response.GetBlockCount(Block)];
        for (var row = 0; row < rows.Length; row++)
        {
            string Field(string name) => response.GetFieldData(Block, name, row).Trim('\0', ' ', '\t', '\r', '\n');
            if (!XingAccountAccess.MatchesOptionalEcho(Field("AcntNo"), account))
                throw new XingQueryException("response_error", "잔고 응답의 계좌가 조회 요청과 일치하지 않습니다.");
            rows[row] = new(Field("AcntNo"), Field("TrdDt"), Field("CrcyObjCode"), Field("OvrsFutsDps"),
                Field("CustmMnyioAmt"), Field("AbrdFutsLqdtPnlAmt"), Field("AbrdFutsCmsnAmt"), Field("PrexchDps"),
                Field("EvalAssetAmt"), Field("AbrdFutsCsgnMgn"), Field("AbrdFutsAddMgn"), Field("AbrdFutsWthdwAbleAmt"),
                Field("AbrdFutsOrdAbleAmt"), Field("AbrdFutsEvalPnlAmt"), Field("LastSettPnlAmt"),
                Field("OvrsOptSettAmt"), Field("OvrsOptBalEvalAmt"));
        }
        return rows;
    }
}

public sealed record OFutureBalanceRequest(string AccountTypeCode, string AccountNumber, string Password, string? TradeDate = null);
public sealed record OFutureBalanceRow(string AccountNumber, string TradeDate, string CurrencyCode, string Deposit,
    string CustomerCashFlow, string LiquidationPnl, string Commission, string PreExchangeDeposit, string EvaluationAsset,
    string ConsignmentMargin, string AdditionalMargin, string WithdrawableAmount, string OrderableAmount,
    string EvaluationPnl, string LastSettlementPnl, string OverseasOptionSettlement, string OverseasOptionBalanceEvaluation);
public sealed record OFutureBalanceResult(bool Success, string Message, IReadOnlyList<OFutureBalanceRow> Rows);
