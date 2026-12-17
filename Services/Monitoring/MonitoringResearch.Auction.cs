using System.Globalization;

namespace DumbTrader.Services;

internal sealed partial class MonitoringResearch
{
    private static string Receipt(DateTimeOffset at) =>
        "수신 " + TimeZoneInfo.ConvertTime(at, MarketTime.Seoul).ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " KST";

    // Kept outside the regular snapshot and decision replay. These TRs lack a trading
    // date and their category codes don't identify a verified session in the .res files.
    internal async Task<string> AuctionAsync(SupervisorInstrument item, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (item.Market != "Stock" || item.Id != $"Stock/{item.Exchange}/{item.Symbol}" ||
            item.Symbol.Length != 6 || !item.Symbol.All(char.IsAsciiLetterOrDigit) ||
            item.Exchange is not ("KOSPI" or "KOSDAQ" or "KRX"))
            return "국내주식 종목 미확인";
        if (catalog.SessionEpoch is not { } epoch) return "Xing 미연결";
        var read = new Refresh(item, 1, epoch, token, null, catalog, _budget, MarketTime.KoreaDay(clock.GetUtcNow()));
        var lines = new List<string>
        {
            $"{item.Symbol} · 예상값 전용 · 거래일·장 구분·순위 조건 미확인 · 시각은 제공 원문",
            AuctionLine("t1486", await read.Read("t1486").ConfigureAwait(false))
        };
        if (item.Exchange is "KOSPI" or "KOSDAQ")
        {
            var master = await read.Read("t8424", "KRX").ConfigureAwait(false);
            var indices = master?.Rows.Where(r => IsMarket(Text(r, "hname"), item.Exchange))
                .Select(r => Text(r, "upcode")).Where(BrokerQueryCatalog.MonitorRequest.IndexCode).Distinct().ToArray();
            lines.Add(indices is [var index]
                ? AuctionLine("t1485", await read.Read("t1485", index).ConfigureAwait(false))
                : "t1485 · 대표 지수 미확인");
            foreach (var code in new[] { "t1488", "t1489" })
                lines.Add(AuctionLine(code, await read.Read(code, item.Exchange).ConfigureAwait(false)));
        }
        else lines.Add("시장 구분 미확인 · 지수·순위 조회 보류");
        token.ThrowIfCancellationRequested();
        if (!read.Current()) return "Xing 연결 변경 · 예상값 재조회 필요";
        if (_budget.Exhausted) lines.Add(MonitoringBudget.ExhaustedMessage);
        return string.Join(Environment.NewLine, lines);
    }

    internal static string AuctionLine(string code, BrokerQueryResult? result)
    {
        var label = code switch
        {
            "t1485" => "예상 지수", "t1486" => "예상 체결가", "t1488" => "예상 등락률 순위",
            "t1489" => "예상 체결량 순위", _ => throw new ArgumentOutOfRangeException(nameof(code))
        };
        var text = $"{code} {label}";
        if (result?.ReceivedAtUtc is not { } at || result.TrCode != code) return text + " · 미확인";
        text += " · " + Receipt(at) + (result.HasMore ? " · 일부" : "") + (result.Status == "stale" ? " · 지연" : "");
        var values = new List<string>();
        foreach (var row in result.Rows)
        {
            if (code is "t1485" or "t1486")
            {
                var time = Text(row, "chetime");
                if (time.Length is not (6 or 8) || !time.All(char.IsAsciiDigit) ||
                    !TimeOnly.TryParseExact(time[..6], "HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ||
                    code == "t1486" && Text(row, "exchname") != "KRX") continue;
                if (Number(row, code == "t1485" ? "jisu" : "price") is not decimal price || price <= 0) continue;
                values.Add(time + " " + (code == "t1485" ? $"{Show(price)}pt {Show(Number(row, "diff"), "%")}"
                    : $"{Show(price)}원 {Show(Number(row, "cvolume"), "주")}"));
            }
            else
            {
                var symbol = Text(row, "shcode");
                if (symbol.Length != 6 || !symbol.All(char.IsAsciiLetterOrDigit) ||
                    Number(row, code == "t1488" ? "diff" : "volume") is not decimal value ||
                    code == "t1489" && value < 0) continue;
                values.Add($"{symbol} {Text(row, "hname")} {Show(value, code == "t1488" ? "%" : "주")}");
            }
            if (values.Count == 3) break;
        }
        return text + (values.Count == 0 ? " · 유효 자료 없음" : " · " + string.Join(" / ", values));
    }
}
