using System.Globalization;
using Row = System.Collections.Generic.Dictionary<string, object?>;

namespace DumbTrader.Services;

internal sealed partial class MonitoringResearch
{
    private static string Text(Row? row, string name) => row?.GetValueOrDefault(name) as string ?? "";

    private static decimal? Number(Row? row, string name) => row?.GetValueOrDefault(name) switch
    {
        decimal value => value,
        string raw when decimal.TryParse(raw, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out var parsed) => parsed,
        _ => null
    };

    private static string Show(decimal? value, string suffix = "") =>
        value?.ToString("#,0.##", CultureInfo.InvariantCulture) is string text ? text + suffix : "—";

    private static string Quote(decimal? price) =>
        price?.ToString("#,0.#########", CultureInfo.InvariantCulture) ?? "—";

    internal static decimal? Breadth(Row? row, out bool counted)
    {
        counted = false;
        var supplied = Number(row, "uprate");
        if (Number(row, "highjo") is decimal up && Number(row, "lowjo") is decimal down &&
            Number(row, "unchgjo") is decimal flat && up >= 0 && down >= 0 && flat >= 0)
        {
            if (up + down + flat == 0) return null;
            var calculated = 100 * up / (up + down + flat);
            if (supplied is >= 0 and <= 100 && Math.Abs(supplied.Value - calculated) <= 0.01m) return supplied;
            counted = true;
            return calculated;
        }
        return supplied is >= 0 and <= 100 ? supplied : null;
    }

    internal static MonitoringSector Sector(string code, string name, BrokerQueryResult response,
        string symbol, out decimal? relative)
    {
        var members = response.Rows.Where(r => Text(r, "shcode").Length == 6 &&
                Text(r, "shcode").All(char.IsAsciiLetterOrDigit) && Number(r, "diff") != null)
            .GroupBy(r => Text(r, "shcode")).Select(g => g.First()).ToArray();
        var chosen = members.FirstOrDefault(r => Text(r, "shcode") == symbol);
        // Always use the change reported for the same page, not a price from the next query.
        relative = Number(chosen, "diff") - Number(chosen, "jdiff");
        return new(code, name, Number(chosen ?? members.FirstOrDefault(), "jdiff"),
            members.Length == 0 ? null : 100m * members.Count(r => Number(r, "diff") > 0) / members.Length,
            members.Length, response.Status != "ok" || response.HasMore || members.Length != response.Rows.Count,
            response.ReceivedAtUtc);
    }

    internal static DateTimeOffset? Time(string date, string time, TimeZoneInfo? zone) =>
        zone is not null && MarketTime.TryTime(date, time, out var local) &&
        MarketTime.TryUtc(local, zone, out var utc) ? utc : null;

    internal static bool TrySession(Row? row, TimeZoneInfo? zone, out DateTimeOffset? open, out DateTimeOffset? close)
    {
        open = close = null;
        var start = Time(Text(row, "sessionStartDate"), Text(row, "sessionStartTime"), zone);
        var end = Time(Text(row, "sessionEndDate"), Text(row, "sessionEndTime"), zone);
        if (start == null || end == null || start >= end || end - start > TimeSpan.FromDays(1)) return false;
        if (Text(row, "tradeDateLocal").Length > 0 || Text(row, "tradeDateKorea").Length > 0)
        {
            var local = Time(Text(row, "tradeDateLocal"), Text(row, "tradeTimeLocal"), zone);
            var korea = Time(Text(row, "tradeDateKorea"), Text(row, "tradeTimeKorea"), MarketTime.Seoul);
            if (local == null || local != korea) return false;
        }
        open = start;
        close = end;
        return true;
    }

    internal static MonitoringBar[] Bars(BrokerQueryResult? result, TimeZoneInfo? zone, int minutes)
    {
        if (result?.ReceivedAtUtc is not { } received || zone == null) return [];
        var bars = new SortedDictionary<DateTimeOffset, MonitoringBar>();
        foreach (var row in result.Rows)
        {
            var daily = minutes == 1440;
            var futureDaily = result.TrCode == "o3108";
            var time = futureDaily ? Text(row, "mk_etime") : daily ? "153000" : Text(row, "tradeTime");
            var date = Text(row, futureDaily ? "date" : "tradeDate");
            var closed = daily ? Time(date,time,zone) : LocalMarketReader.BrokerClose(result.TrCode,date,time,minutes,zone,result.InstrumentId);
            if (closed is not { } at || at > received ||
                zone == MarketTime.Seoul && !Regular(time) ||
                zone == MarketTime.Seoul && TimeZoneInfo.ConvertTime(at, zone).TimeOfDay > TimeSpan.FromHours(15.5) ||
                Number(row, "volume") is not decimal volume || volume < 0 ||
                Number(row, "open") is not decimal open || Number(row, "high") is not decimal high ||
                Number(row, "low") is not decimal low || Number(row, "close") is not decimal close ||
                low > Math.Min(open, close) || high < Math.Max(open, close) ||
                zone == MarketTime.Seoul && low <= 0) continue;
            bars[at] = new(at, open, high, low, close, volume);
        }
        return bars.Values.ToArray();
    }

    private static bool Regular(string time) => string.CompareOrdinal(time, "090000") >= 0 &&
        string.CompareOrdinal(time, "153000") <= 0;

    internal static MonitoringPoint[] Points(BrokerQueryResult? result, string field, DateOnly? confirmedDay = null,
        int intervalMinutes = 0)
    {
        if (result?.ReceivedAtUtc is not { } received) return [];
        var points = new SortedDictionary<DateTimeOffset, MonitoringPoint>();
        foreach (var row in result.Rows)
        {
            var date = Text(row, "date");
            var time = Text(row, "time");
            if (result.TrCode == "t1664")
            {
                // dt can also be a daily YYYYMMDD. Never attach a daily row to an intraday axis.
                if (confirmedDay == null || confirmedDay != MarketTime.KoreaDay(received)) continue;
                date = confirmedDay.Value.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
                time = Text(row, "dt");
                if (time.Length == 4) time += "00";
            }
            var pageTime = row.GetValueOrDefault("receivedAtUtc") as DateTimeOffset? ?? received;
            if (!Regular(time) || Time(date, time, MarketTime.Seoul)?.AddMinutes(intervalMinutes) is not { } at ||
                at > pageTime || TimeZoneInfo.ConvertTime(at, MarketTime.Seoul).TimeOfDay > TimeSpan.FromHours(15.5) ||
                Number(row, field) is not decimal value) continue;
            points.TryAdd(at, new(at, value, pageTime));
        }
        return points.Values.ToArray();
    }

    internal static (MonitoringPoint[] Flow, MonitoringPoint[] Strength) Trades(
        BrokerQueryResult? result, MonitoringBar[] bars, int minutes)
    {
        if (result?.ReceivedAtUtc is not { } received || minutes is not (1 or 5 or 10)) return ([], []);
        var day = MarketTime.KoreaDay(received).ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var flow = new SortedDictionary<DateTimeOffset, MonitoringPoint>();
        var strength = new SortedDictionary<DateTimeOffset, MonitoringPoint>();
        foreach (var row in result.Rows)
        {
            if (Time(day, Text(row, "chetime"), MarketTime.Seoul) is not { } at ||
                Number(row, "msvolumetm") is not decimal buy || Number(row, "mdvolumetm") is not decimal sell ||
                buy < 0 || sell < 0 || buy + sell <= 0) continue;
            // t1302 lacks a date. Accept a point only when its time, close and total
            // matched quantity identify a single same-day t8412 bar.
            var candidates = bars.Where(b => (at == b.AtUtc || at.AddMinutes(minutes) == b.AtUtc) &&
                b.AtUtc <= received && b.Close == Number(row, "close") && b.Volume == buy + sell).Take(2).ToArray();
            if (candidates.Length != 1) continue;
            var end = candidates[0].AtUtc;
            flow.TryAdd(end, new(end, 100 * (buy - sell) / (buy + sell), received));
            if (Number(row, "chdegree") is >= 0 and decimal value)
                strength.TryAdd(end, new(end, value, received));
        }
        return (flow.Values.ToArray(), strength.Values.ToArray());
    }

    private readonly object _seriesLock = new();
    private readonly Dictionary<string, List<MonitoringPoint>> _series = new();

    private MonitoringPoint[] Append(string series, DateTimeOffset? received, decimal? value)
    {
        lock (_seriesLock)
        {
            if (!_series.TryGetValue(series, out var points))
            {
                if (_series.Count >= 64) _series.Remove(_series.Keys.First());
                _series[series] = points = [];
            }
            if (received is { } instant && value.HasValue && (points.Count == 0 || instant > points[^1].AtUtc))
            {
                if (points.Count > 0 && MarketTime.KoreaDay(points[^1].AtUtc) != MarketTime.KoreaDay(instant)) points.Clear();
                points.Add(new(instant, value.Value, instant));
                if (points.Count > 160) points.RemoveAt(0);
            }
            return points.Where(point => point.AtUtc <= received).ToArray();
        }
    }
}
