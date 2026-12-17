using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DumbTrader.Services;

internal interface ISupervisorNews
{
    Task<SupervisorEvidence[]> SearchAsync(string query, CancellationToken token);
    Task<SupervisorEvidence[]> DisclosuresAsync(CancellationToken token);
    Task<SupervisorEvidence> OpenAsync(SupervisorEvidence item, CancellationToken token);
}

internal sealed class SupervisorNews(TimeProvider clock) : ISupervisorNews, IDisposable
{
    private readonly HttpClient _http = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All
    }) { Timeout = TimeSpan.FromSeconds(10) };
    private readonly HttpClient _articles = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseProxy = false,
        AutomaticDecompression = DecompressionMethods.All,
        ConnectCallback = ConnectPublicAsync
    }) { Timeout = TimeSpan.FromSeconds(10) };
    private readonly SemaphoreSlim _searchGate = new(1, 1);
    private readonly Dictionary<string, (DateTimeOffset At, SupervisorEvidence[] Items)> _searches = new();
    private DateTimeOffset _lastSearch;
    private (DateTimeOffset At, SupervisorEvidence[] Items)? _disclosures;

    public async Task<SupervisorEvidence[]> SearchAsync(string query, CancellationToken token)
    {
        if (query.Length is < 5 or > 160) return [];
        await _searchGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var now = clock.GetUtcNow();
            if (_searches.TryGetValue(query, out var hit) && now >= hit.At && now - hit.At < TimeSpan.FromMinutes(5))
                return hit.Items.ToArray();
            var delay = _lastSearch.AddSeconds(6) - now;
            if (delay > TimeSpan.Zero) await Task.Delay(delay, clock, token).ConfigureAwait(false);
            _lastSearch = clock.GetUtcNow();
            var url = $"https://api.gdeltproject.org/api/v2/doc/doc?query={Uri.EscapeDataString(query)}&mode=artlist&format=json&maxrecords=12&timespan=1d&sort=DateDesc";
            using var doc = JsonDocument.Parse(await _http.GetStringAsync(url, token).ConfigureAwait(false));
            if (!doc.RootElement.TryGetProperty("articles", out var items) || items.ValueKind != JsonValueKind.Array)
                return [];
            var results = items.EnumerateArray().Select(row =>
            {
                var title = Text(row, "title");
                var link = PublicUri(Text(row, "url"));
                if (title.Length == 0 || link is null) return null;
                var seen = DateTimeOffset.TryParseExact(Text(row, "seendate"), "yyyyMMdd'T'HHmmss'Z'",
                    CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date)
                    ? date.ToString("O") : "시각 미확인";
                return new SupervisorEvidence(Id(link.AbsoluteUri), title, link.AbsoluteUri, null, clock.GetUtcNow(),
                    $"GDELT 관측 {seen} · {link.Host} · 발표 시각 미확인");
            }).OfType<SupervisorEvidence>().DistinctBy(row => row.Id).ToArray();
            if (results.Length > 0)
            {
                if (_searches.Count >= 32) _searches.Remove(_searches.MinBy(p => p.Value.At).Key);
                _searches[query] = (_lastSearch, results);
            }
            return results.ToArray();
        }
        finally { _searchGate.Release(); }
    }

    public async Task<SupervisorEvidence[]> DisclosuresAsync(CancellationToken token)
    {
        var key = Environment.GetEnvironmentVariable("DUMBTRADER_OPENDART_KEY");
        if (string.IsNullOrWhiteSpace(key)) return [];
        var at = clock.GetUtcNow();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, MarketTime.Seoul).Date);
        if (_disclosures is { } latest && at >= latest.At && at - latest.At < TimeSpan.FromMinutes(5) &&
            MarketTime.KoreaDay(latest.At) == today) return latest.Items;
        var values = new List<SupervisorEvidence>();
        for (var page = 1; page <= 3; page++)
        {
            var url = FormattableString.Invariant($"https://opendart.fss.or.kr/api/list.json?crtfc_key={Uri.EscapeDataString(key)}&bgn_de={today:yyyyMMdd}&end_de={today:yyyyMMdd}&page_no={page}&page_count=100");
            using var doc = JsonDocument.Parse(await _http.GetStringAsync(url, token).ConfigureAwait(false));
            var root = doc.RootElement;
            if (Text(root, "status") == "013") break;
            if (Text(root, "status") != "000" || !root.TryGetProperty("list", out var list))
                throw new InvalidOperationException("OpenDART 공시 조회 응답을 확인하세요.");
            foreach (var row in list.EnumerateArray())
            {
                var symbol = Text(row, "stock_code");
                var receipt = Text(row, "rcept_no");
                var date = Text(row, "rcept_dt");
                if (symbol.Length != 6 || !symbol.All(char.IsAsciiDigit) || receipt.Length != 14 || !receipt.All(char.IsAsciiDigit))
                    continue;
                var urlLink = $"https://dart.fss.or.kr/dsaf001/main.do?rcpNo={receipt}";
                values.Add(new(Id(urlLink), $"{Text(row, "corp_name")} {Text(row, "report_nm")}", urlLink, null, at,
                    $"OpenDART · [{symbol}] · 접수일 {date} · 발표 시각 미확인"));
            }
            if (!root.TryGetProperty("total_page", out var total) || !total.TryGetInt32(out var pages) || page >= pages) break;
        }
        var result = values.DistinctBy(row => row.Id).ToArray();
        _disclosures = (at, result);
        return result;
    }

    public async Task<SupervisorEvidence> OpenAsync(SupervisorEvidence item, CancellationToken token)
    {
        if (item.Url is not { } url || PublicUri(url) is not { } uri)
            throw new InvalidOperationException("조회할 원문 주소를 확인하세요.");
        using var response = await _articles.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var media = response.Content.Headers.ContentType?.MediaType;
        if (media is not ("text/html" or "text/plain" or "application/xhtml+xml"))
            throw new InvalidOperationException("읽을 수 있는 뉴스 원문 형식이 아닙니다.");
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var reader = new System.IO.StreamReader(stream);
        var buffer = new char[65536];
        var count = await reader.ReadBlockAsync(buffer, token).ConfigureAwait(false);
        var body = new string(buffer, 0, count);
        var published = Regex.Match(body, """(?:article:published_time|datePublished)["']?\s*(?:content=["']|:\s*["'])([^"']{10,40})""",
            RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        var publishedAt = published.Success && DateTimeOffset.TryParse(published.Groups[1].Value, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var parsed) ? parsed : (DateTimeOffset?)null;
        body = Regex.Replace(body, @"<(script|style|nav|header|footer)\b[^>]*>.*?</\1>", " ",
            RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
        body = Regex.Replace(body, "<[^>]+>|\\s+", " ", RegexOptions.None, TimeSpan.FromSeconds(1));
        body = WebUtility.HtmlDecode(body).Trim();
        if (body.Length == 0) throw new InvalidOperationException("원문에서 읽을 수 있는 텍스트가 없습니다.");
        return item with { Data = $"{item.Data} · 원문 {body[..Math.Min(2200, body.Length)]}", PublishedAt = publishedAt };
    }

    private static Uri? PublicUri(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == "https" &&
        uri.IsDefaultPort && uri.UserInfo.Length == 0 && uri.HostNameType == UriHostNameType.Dns &&
        uri.IdnHost.Contains('.') && !uri.IdnHost.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ? uri : null;

    private static async ValueTask<System.IO.Stream> ConnectPublicAsync(SocketsHttpConnectionContext context, CancellationToken token)
    {
        var host = context.DnsEndPoint.Host;
        var addresses = await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, token).ConfigureAwait(false);
        foreach (var address in addresses.Where(PublicIp))
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), token).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException) { socket.Dispose(); }
            catch { socket.Dispose(); throw; }
        }
        throw new HttpRequestException("공개 IPv4 기사 서버에 연결할 수 없습니다.");
    }

    private static bool PublicIp(IPAddress address)
    {
        var b = address.GetAddressBytes();
        return b[0] is > 0 and < 224 and not (10 or 127) &&
            !(b[0] == 100 && b[1] is >= 64 and <= 127 || b[0] == 169 && b[1] == 254 ||
              b[0] == 172 && b[1] is >= 16 and <= 31 || b[0] == 192 && b[1] is 0 or 168 ||
              b[0] == 198 && b[1] is 18 or 19);
    }

    private static string Id(string value) => "source/" + RoslynScriptRunner.ComputeHash(value)[..16];
    private static string Text(JsonElement row, string key) => row.TryGetProperty(key, out var child) &&
        child.ValueKind == JsonValueKind.String ? child.GetString() ?? "" : "";

    public void Dispose()
    {
        _http.Dispose();
        _articles.Dispose();
    }
}
