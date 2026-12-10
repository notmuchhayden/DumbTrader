using DumbTrader.Models;
using System.Globalization;

namespace DumbTrader.Services;
internal sealed partial class SupervisorResearchData
{
    internal async Task<SupervisorBar[]> HistoricalBarsAsync(SupervisorInstrument item, int interval, DateOnly from, DateOnly to, DateTimeOffset asOf, CancellationToken token)
    {
        var local = await BarsAsync(item, interval, from, to, asOf, token).ConfigureAwait(false);
        var zone = Zone(item);
        if (zone is null || archive?.SessionEpoch is not { } epoch)
            return local;
        DateOnly LocalDate(DateTimeOffset instant) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, zone).Date);
        if (local.Length >= StrategyEvaluationService.MinimumBars && LocalDate(local[0].ClosedAt) <= from && LocalDate(local[^1].ClosedAt) >= to)
            return local;
        bool stock = item.Market == "Stock";
        string code = stock ? "t8412" : "o3103";
        string input = code + "InBlock", header = code + "OutBlock", output = code + "OutBlock1";
        string volumeField = stock ? "jdiff_vol" : "volume";
        var fields = new Dictionary<string, string[]>
        {
            [header] = ["shcode", "cts_date", "cts_time"],
            [output] = ["date", "time", "open", "high", "low", "close", volumeField]
        };
        string dateKey = "", timeKey = "";
        var cursors = new HashSet<(string, string)>();
        var bars = local.ToDictionary(b => b.ClosedAt);
        int pages = 0;
        bool bounded = false;
        await archive.ReadAsync(code, (q, _) =>
        {
            if (archive.SessionEpoch != epoch)
                throw new InvalidOperationException("과거 자료 조회 중 세션 변경");
            XingTrInput.Set(q, input, ("shcode", item.Symbol), ("ncnt", interval.ToString(CultureInfo.InvariantCulture)), (stock ? "qrycnt" : "readcnt", "1000"), ("cts_date", dateKey), ("cts_time", timeKey));
            if (stock)
                XingTrInput.Set(q, input, ("nday", "0"), ("sdate", from.ToString("yyyyMMdd")), ("stime", ""), ("edate", to.ToString("yyyyMMdd")), ("etime", ""), ("comp_yn", "N"), ("krx_mmk_gubun", "K"));
        }, q => new XingTrResponse(code, q, fields: fields, maxRows: 1000), response =>
        {
            var count = response.GetBlockCount(output);
            if (count == 0)
                return false;
            if (!response.GetFieldData(header, "shcode", 0).Trim().Equals(item.Symbol, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("과거 분봉 응답 종목 불일치");
            bool reachedStart = false;
            for (int n = 0; n < count; n++)
            {
                string Field(string key) => response.GetFieldData(output, key, n).Trim();
                bool Number(string key, out decimal value) => decimal.TryParse(Field(key), NumberStyles.Number, CultureInfo.InvariantCulture, out value);
                if (!DateOnly.TryParseExact(Field("date"), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                    continue;
                if (day < from)
                {
                    reachedStart = true;
                    continue;
                }

                if (day > to || CloseAt(Field("date"), Field("time"), interval, zone)is not { } at || at > asOf)
                    continue;
                if (Number("open", out var open) && Number("high", out var high) && Number("low", out var low) && Number("close", out var close) && long.TryParse(Field(volumeField), out var volume) && low > 0 && low <= Math.Min(close, open) && high >= Math.Max(close, open) && volume >= 0)
                    bars.TryAdd(at, new(at, open, high, low, close, volume));
            }

            if (reachedStart || !response.IsNext)
                return false;
            dateKey = response.GetFieldData(header, "cts_date", 0).Trim();
            timeKey = response.GetFieldData(header, "cts_time", 0).Trim();
            bounded = ++pages >= 5 || response.Truncated || string.IsNullOrEmpty(dateKey) || !cursors.Add((dateKey, timeKey));
            return !bounded;
        }, token, XingRequestPriority.Research, paged: true, lifetime: TimeSpan.FromMinutes(2)).ConfigureAwait(false);
        if (bounded)
            throw new InvalidOperationException("과거 자료 5페이지 범위 초과 또는 연속 키 누락 · 더 짧은 기간의 후속 가설 필요");
        return bars.Values.OrderBy(b => b.ClosedAt).ToArray();
    }
}
