using System.Globalization;

namespace DumbTrader.Services;

// Both the account tab and the supervisor must agree on intraday positions.
// Cash available for NEW orders is deliberately separate from marked account equity.
internal sealed record StockAccountSnapshot(StockHoldingItem[] Rows, decimal? Available, decimal? Equity,
    decimal? Evaluation, bool Incomplete)
{
    internal static string Symbol(string value)
    {
        var code = value.Trim('\0',' ','\t','\r','\n').ToUpperInvariant();
        if (code.Length == 7 && code[0] == 'A') return code[1..];
        if (code.Length == 12 && code.StartsWith("KR7",StringComparison.Ordinal)) return code.Substring(3,6);
        return code;
    }

    private static decimal? Number(string? text) =>
        decimal.TryParse(text?.Trim('\0',' ','\t','\r','\n'),NumberStyles.Number,CultureInfo.InvariantCulture,out var n) ? n : null;

    internal static StockAccountSnapshot Parse(IXAQueryService q, bool executionBasis)
    {
        const string summary = "CSPAQ12300OutBlock2";
        var block = executionBasis ? "t0424OutBlock1" : "CSPAQ12300OutBlock3";
        decimal? Value(string name) => Number(q.GetFieldData(executionBasis ? "t0424OutBlock" : summary,name,0));
        var evaluation = Value(executionBasis ? "tappamt" : "BalEvalAmt");
        var equity = Value(executionBasis ? "sunamt" : "DpsastTotamt");
        if (!executionBasis && (equity is null or <= 0) && Value("D2Dps") is { } cash && evaluation is >= 0)
            equity = cash + evaluation;
        var rows = new List<StockHoldingItem>();
        var count = q.GetBlockCount(block);
        var incomplete = count < 0;
        for (int i=0;i<count;i++)
        {
            string Read(string name) => (q.GetFieldData(block,name,i) ?? "").Trim('\0',' ','\t','\r','\n');
            decimal? N(string name) => Number(Read(name));
            var code = Symbol(Read(executionBasis ? "expcode" : "IsuNo"));
            var settled = N(executionBasis ? "janqty" : "BalQty");
            var trading = executionBasis ? settled : N("BnsBaseBalQty");
            var qty = trading ?? settled;
            // A settlement-only row can still include units sold today.
            if (!executionBasis && trading == null && (N("CrdaySellExecQty") > 0 || N("CrdayBuyExecQty") > 0))
            {
                incomplete = true;
                continue;
            }
            var valuation = N(executionBasis ? "appamt" : "BalEvalAmt");
            var sellable = N(executionBasis ? "mdposqt" : "SellAbleQty");
            var avg = N(executionBasis ? "pamt" : "AvrUprc");
            var loan = Read(executionBasis ? "loandt" : "LoanDt");
            if (qty == 0 && valuation is not > 0 && sellable is not > 0 && settled is not > 0) continue;
            if (qty is null or <= 0 or > long.MaxValue || decimal.Truncate(qty.Value)!=qty || code.Length!=6 || avg is null or <=0 ||
                sellable is null or < 0 || sellable > qty || decimal.Truncate(sellable.Value)!=sellable)
            {
                incomplete = true;
                continue;
            }
            var current = N(executionBasis ? "price" : "NowPrc") ?? 0;
            var purchase = N(executionBasis ? "mamt" : "PchsAmt");
            if (purchase is null or <=0) purchase = avg * qty;
            if (valuation is null or <=0) valuation = current * qty;
            var profit = N(executionBasis ? "dtsunik" : "EvalPnl") ?? (valuation.Value-purchase.Value);
            var available = loan is "" or "00000000" ? (long)sellable.Value : 0L;
            rows.Add(new(code,Read(executionBasis ? "hname" : "IsuNm"),(long)qty.Value,available,
                (double)avg.Value,(double)current,(long)purchase.Value,(long)valuation.Value,(long)profit,
                purchase > 0 ? (double)(100 * profit / purchase.Value) : 0));
        }
        return new(rows.ToArray(),executionBasis ? null : Value("MgnRat100pctOrdAbleAmt"),equity,evaluation,incomplete);
    }

    internal static async Task<StockAccountSnapshot> ReadAsync(XingQueryExecutor queries, string account,
        Func<string> password, Action validate, XingRequestPriority priority, CancellationToken token,
        string[]? expectedSymbols = null, bool allowMaskedEcho = false)
    {
        async Task<StockAccountSnapshot> Pages(bool execution)
        {
            var code = execution ? "t0424" : "CSPAQ12300";
            string cursor = "";
            var seen = new HashSet<string>();
            var rows = new List<StockHoldingItem>();
            StockAccountSnapshot? first = null;
            bool incomplete = false;
            await queries.ReadAsync(code, (q, page) =>
            {
                validate();
                if (page >= 20) throw new XingQueryException("response_error","주식 잔고 연속 조회 한도 초과");
                if (execution)
                    XingTrInput.Set(q,"t0424InBlock",("accno",account),("passwd",password()),("prcgb","1"),
                        ("chegb","2"),("dangb","0"),("charge","1"),("cts_expcode",cursor));
                else
                    XingTrInput.Set(q,"CSPAQ12300InBlock1",("RecCnt","1"),("AcntNo",account),("Pwd",password()),
                        ("BalCreTp","0"),("CmsnAppTpCode","0"),("D2balBaseQryTp","0"),("UprcTpCode","0"));
            }, q =>
            {
                if (!execution)
                {
                    var echo = (q.GetFieldData("CSPAQ12300OutBlock1","AcntNo",0) ?? "").TrimEnd('\0',' ');
                    // The account tab requires a full echo. The broker has already checked login membership.
                    var matches = allowMaskedEcho ? XingAccountAccess.MatchesOptionalEcho(echo,account)
                        : XingAccountAccess.Matches(echo,account);
                    if (!matches) throw new XingQueryException("response_error","잔고 응답 계좌 불일치");
                }
                var next = !q.IsNext ? null : execution ? q.GetFieldData("t0424OutBlock","cts_expcode",0).Trim() : q.ContinueKey;
                return (Data:Parse(q,execution), Next:next, More:q.IsNext);
            }, page =>
            {
                first ??= page.Data;
                rows.AddRange(page.Data.Rows);
                incomplete |= page.Data.Incomplete;
                if (!page.More) return false;
                cursor = page.Next ?? "";
                if ((execution && cursor.Length==0) || (cursor.Length>0 && !seen.Add(cursor)))
                    throw new XingQueryException("response_error","주식 잔고 연속 조회 키 오류");
                return true;
            },token,priority,true,TimeSpan.FromSeconds(25)).ConfigureAwait(false);
            if (first == null) throw new XingQueryException("response_error","주식 잔고 응답 없음");
            if (first.Evaluation > 0 && (rows.Count == 0 ||
                !execution && rows.Sum(row => row.EvaluationAmount) < first.Evaluation))
                incomplete = true;
            return first with { Rows=rows.ToArray(), Incomplete=incomplete };
        }
        var primary = await Pages(false).ConfigureAwait(false);
        bool Missing(StockAccountSnapshot snapshot) => expectedSymbols?.Any(symbol =>
            !snapshot.Rows.Any(item => item.Symbol==symbol)) == true;
        if (!primary.Incomplete && !Missing(primary) && primary.Equity is >0) return primary;
        try
        {
            var fallback = await Pages(true).ConfigureAwait(false);
            if (primary.Rows.Length > 0 && fallback.Rows.Length == 0)
                return primary with { Incomplete=true };
            return fallback with
            {
                Available = primary.Available,
                Equity = fallback.Equity is >0 ? fallback.Equity : primary.Equity,
                Incomplete = fallback.Incomplete || Missing(fallback) || (primary.Evaluation>0 && fallback.Rows.Length==0)
            };
        }
        catch (XingQueryException ex) when (ex.Code is "timeout" or "busy" or "broker_error" or "resource_error" or "response_error")
        {
            // Preserve the ability to cancel a verified pending order even if detail lookup failed.
            return primary with { Incomplete=primary.Incomplete || Missing(primary) };
        }
    }
}
