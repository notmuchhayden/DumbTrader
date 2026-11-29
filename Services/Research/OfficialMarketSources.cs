using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace DumbTrader.Services;

internal sealed record SourceBatch(IReadOnlyList<ObservationInput> Observations, bool Complete = true);

internal interface IOfficialMarketSource
{
    string Id { get; }
    int RequestsPerPoll { get; }
    int DailyBudget { get; }
    TimeSpan Interval { get; }
    Task<SourceBatch> FetchAsync(string key, DateOnly today, IReadOnlySet<string> stockWatchlist, CancellationToken token);
}

internal sealed class SourceFailure(string code, TimeSpan? retryAfter = null) : Exception(code)
{
    internal string Code { get; } = code;
    internal TimeSpan? RetryAfter { get; } = retryAfter;
}

internal sealed class OfficialMarketSources(HttpClient client)
{
    internal IReadOnlyList<IOfficialMarketSource> All { get; } =
    [
        new Ecos(client), new Dart(client), new Fred(client)
    ];

    private abstract class Source(HttpClient http) : IOfficialMarketSource
    {
        public abstract string Id { get; }
        public virtual int RequestsPerPoll => 1;
        public abstract int DailyBudget { get; }
        public abstract TimeSpan Interval { get; }
        public abstract Task<SourceBatch> FetchAsync(string key, DateOnly today, IReadOnlySet<string> stockWatchlist,
            CancellationToken token);

        protected async Task<JsonDocument> ReadAsync(string address, CancellationToken token)
        {
            using var response = await http.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                throw new SourceFailure("rate_limited", response.Headers.RetryAfter?.Delta);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                || Id == "FRED" && response.StatusCode == HttpStatusCode.BadRequest)
                throw new SourceFailure("authentication_failed");
            if (!response.IsSuccessStatusCode) throw new SourceFailure("http_" + (int)response.StatusCode);
            const int max = 2 * 1024 * 1024;
            if (response.Content.Headers.ContentLength > max) throw new SourceFailure("response_too_large");
            await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var json = new MemoryStream();
            var buffer = new byte[8192];
            int read;
            while ((read = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
            {
                if (json.Length + read > max) throw new SourceFailure("response_too_large");
                json.Write(buffer, 0, read);
            }
            json.Position = 0;
            return await JsonDocument.ParseAsync(json, new JsonDocumentOptions { MaxDepth = 16 }, token).ConfigureAwait(false);
        }

        protected static string Text(JsonElement row, string name) =>
            row.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString()! : "";

        protected static string Date(DateOnly date, string format) => date.ToString(format, CultureInfo.InvariantCulture);
        protected static bool Value(string input) => decimal.TryParse(input, NumberStyles.Float,
            CultureInfo.InvariantCulture, out _);

        protected static JsonElement Array(JsonElement owner, string name) =>
            owner.TryGetProperty(name, out var array) && array.ValueKind == JsonValueKind.Array
                ? array : throw new SourceFailure("invalid_response");
    }

    private sealed class Ecos(HttpClient http) : Source(http)
    {
        public override string Id => "ECOS";
        public override int DailyBudget => 8;
        public override TimeSpan Interval => TimeSpan.FromHours(6);

        public override async Task<SourceBatch> FetchAsync(string key, DateOnly today, IReadOnlySet<string> stockWatchlist,
            CancellationToken token)
        {
            const string table = "722Y001";
            const string series = "0101000";
            var begin = Date(today.AddMonths(-25), "yyyyMM");
            var end = Date(today, "yyyyMM");
            using var data = await ReadAsync($"https://ecos.bok.or.kr/api/StatisticSearch/{Uri.EscapeDataString(key)}/json/kr/1/30/{table}/M/{begin}/{end}/{series}",
                token).ConfigureAwait(false);
            var root = data.RootElement;
            if (root.TryGetProperty("RESULT", out var issue))
                return Text(issue, "CODE") switch
                {
                    "INFO-200" => new([]),
                    "INFO-100" or "ERROR-290" => throw new SourceFailure("authentication_failed"),
                    _ => throw new SourceFailure("provider_error")
                };
            if (!root.TryGetProperty("StatisticSearch", out var body)) throw new SourceFailure("invalid_response");
            var values = new List<ObservationInput>();
            foreach (var row in Array(body, "row").EnumerateArray())
            {
                var period = Text(row, "TIME");
                var value = Text(row, "DATA_VALUE");
                var unit = Text(row, "UNIT_NAME");
                if (period.Length != 6 || !DateOnly.TryParseExact(period + "01", "yyyyMMdd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var month) || month > today || !Value(value) || unit.Length is < 1 or > 24) continue;
                values.Add(new($"{table}/{series}/{period}", "Macro/KR/BaseRate", period, null, null,
                    value, unit, "한국은행 기준금리", "https://ecos.bok.or.kr/", "publication_unknown"));
            }
            return new(values);
        }
    }

    private sealed class Fred(HttpClient http) : Source(http)
    {
        public override string Id => "FRED";
        public override int DailyBudget => 8;
        public override TimeSpan Interval => TimeSpan.FromHours(6);

        public override async Task<SourceBatch> FetchAsync(string key, DateOnly today, IReadOnlySet<string> stockWatchlist,
            CancellationToken token)
        {
            const string series = "FEDFUNDS";
            using var document = await ReadAsync(
                $"https://api.stlouisfed.org/fred/series/observations?series_id={series}&api_key={Uri.EscapeDataString(key)}&file_type=json&sort_order=desc&limit=25",
                token).ConfigureAwait(false);
            var values = new List<ObservationInput>();
            foreach (var row in Array(document.RootElement, "observations").EnumerateArray())
            {
                var date = Text(row, "date");
                var value = Text(row, "value");
                if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None,
                    out var period) || period > today || !Value(value)) continue;
                values.Add(new($"{series}/{date}", "Macro/US/FedFundsEffective", date, null, null,
                    value, "%", "Federal Funds Effective Rate (monthly)", "https://fred.stlouisfed.org/series/FEDFUNDS",
                    "publication_unknown"));
            }
            return new(values);
        }
    }

    private sealed class Dart(HttpClient http) : Source(http)
    {
        public override string Id => "DART";
        public override int RequestsPerPoll => 5;
        public override int DailyBudget => 60;
        public override TimeSpan Interval => TimeSpan.FromHours(2);

        public override async Task<SourceBatch> FetchAsync(string key, DateOnly today, IReadOnlySet<string> stockWatchlist,
            CancellationToken token)
        {
            if (stockWatchlist.Count == 0) return new([]);
            var values = new List<ObservationInput>();
            var pages = 1;
            var begin = Date(today.AddDays(-2), "yyyyMMdd");
            var end = Date(today, "yyyyMMdd");
            for (var page = 1; page <= Math.Min(RequestsPerPoll, pages); page++)
            {
                var pageNo = page.ToString(CultureInfo.InvariantCulture);
                using var document = await ReadAsync($"https://opendart.fss.or.kr/api/list.json?crtfc_key={Uri.EscapeDataString(key)}&bgn_de={begin}&end_de={end}&last_reprt_at=N&page_no={pageNo}&page_count=100",
                    token).ConfigureAwait(false);
                var root = document.RootElement;
                switch (Text(root, "status"))
                {
                    case "013": return new(values);
                    case "010" or "011" or "012": throw new SourceFailure("authentication_failed");
                    case "020": throw new SourceFailure("rate_limited");
                    case "000": break;
                    default: throw new SourceFailure("provider_error");
                }
                if (!root.TryGetProperty("total_page", out var count) || !count.TryGetInt32(out pages) || pages < 1)
                    throw new SourceFailure("invalid_response");
                foreach (var row in Array(root, "list").EnumerateArray())
                {
                    var symbol = Text(row, "stock_code").Trim();
                    var corporation = Text(row, "corp_code");
                    var receipt = Text(row, "rcept_no");
                    var date = Text(row, "rcept_dt");
                    var title = Text(row, "report_nm").Trim();
                    if (!stockWatchlist.Contains(symbol) || corporation.Length != 8 || !corporation.All(char.IsAsciiDigit)
                        || receipt.Length != 14 || !receipt.All(char.IsAsciiDigit) || title.Length is < 1 or > 500
                        || !DateOnly.TryParseExact(date, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                        || day > today) continue;
                    values.Add(new(receipt, "Stock/" + symbol, date, day, null, corporation, "corp_code", title,
                        $"https://dart.fss.or.kr/dsaf001/main.do?rcpNo={receipt}", "date_precision"));
                }
            }
            return new(values, pages <= RequestsPerPoll);
        }
    }
}
