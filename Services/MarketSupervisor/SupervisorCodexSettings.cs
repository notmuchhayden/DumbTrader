using System.IO;
using System.Text.Json;

namespace DumbTrader.Services;

internal sealed record SupervisorCodexSettings(string? Model, string? Effort)
{
    internal const string Balanced = "균형형";
    internal static readonly string[] Styles = ["보수적", Balanced, "공격적"];
    public string StockStyle { get; init; } = Balanced;
    public string FutureStyle { get; init; } = Balanced;

    internal static readonly Dictionary<string, string> Horizons = new()
    {
        ["Auto"] = "자동", ["Scalp"] = "단타", ["Day"] = "데이트레이딩", ["Swing"] = "스윙"
    };
    public string StockHorizon { get; init; } = "Auto";
    public string FutureHorizon { get; init; } = "Auto";
    internal const int DefaultWatchLimit = 10;
    public int StockWatchLimit { get; init; } = DefaultWatchLimit;
    public int FutureWatchLimit { get; init; } = DefaultWatchLimit;
    internal int WatchLimit(string market) =>
        (market == "Stock" ? StockWatchLimit : FutureWatchLimit) is > 0 and var limit ? limit : DefaultWatchLimit;
    public Guid StockRevision { get; init; }
    public Guid FutureRevision { get; init; }

    internal TradingProfile Profile(string market) => market switch
    {
        "Stock" => new(StockStyle, StockHorizon, StockRevision),
        "OFuture" => new(FutureStyle, FutureHorizon, FutureRevision),
        _ => throw new ArgumentException("지원하지 않는 시장입니다.")
    };

    internal SupervisorCodexSettings Revise(SupervisorCodexSettings previous) => this with
    {
        StockRevision = (StockStyle, StockHorizon) == (previous.StockStyle, previous.StockHorizon)
            ? previous.StockRevision : Guid.NewGuid(),
        FutureRevision = (FutureStyle, FutureHorizon) == (previous.FutureStyle, previous.FutureHorizon)
            ? previous.FutureRevision : Guid.NewGuid()
    };

    internal string StyleFor(string market) => (market == "Stock" ? StockStyle : FutureStyle) switch
    {
        "공격적" => "공격적",
        "보수적" => "보수적",
        _ => Balanced
    };

    internal string StyleInstructions(string market) => StyleFor(market) switch
    {
        "보수적" => "매매 성향은 보수적이다. 신규 진입 전략은 국면 적합성 외에 완성봉과 거래량 등 독립적인 근거가 함께 확인될 때만 배정한다. 신호가 엇갈리면 관망하고 구체적인 재확인 조건을 검토한다.",
        "공격적" => "매매 성향은 공격적이다. 신규 진입 시 시장·시간·유동성 필터, SupportsEntry, AvoidWhen과 모든 금지 조건을 지킨다. 유망 후보의 누락된 호가·봉 자료는 우선 조회한다. 국면과 수급 근거가 충분한 경우 실행 엔진이 검사할 최종 진입 신호만 아직 발생하지 않았다면 적합한 전략을 미리 배정하고 대기 중인 신호를 사유에 명시한다. 신호 충족을 추정하거나 배정 수를 강제하지 않는다. 보유 관리와 청산 규칙은 유지한다.",
        _ => ""
    };
    private static readonly string[] KnownEfforts = ["none", "minimal", "low", "medium", "high", "xhigh", "max", "ultra"];

    internal static SupervisorCodexSettings FromInput(string? model, string? effort,
        string stockStyle = Balanced, string futureStyle = Balanced,
        string stockHorizon = "Auto", string futureHorizon = "Auto")
    {
        model = string.IsNullOrWhiteSpace(model) ? null : model.Trim();
        effort = string.IsNullOrWhiteSpace(effort) ? null : effort.Trim();
        if (model is { } id && (id.Length > 128 ||
            !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '/')))
            throw new ArgumentException("Codex 모델 ID 형식을 확인하세요.");
        if (effort is not null && !KnownEfforts.Contains(effort, StringComparer.Ordinal))
            throw new ArgumentException("지원하는 추론 강도를 선택하세요.");
        if (!Styles.Contains(stockStyle) || !Styles.Contains(futureStyle))
            throw new ArgumentException("시장별 매매 성향을 선택하세요.");
        if (!Horizons.ContainsKey(stockHorizon) || !Horizons.ContainsKey(futureHorizon))
            throw new ArgumentException("시장별 투자 기간을 선택하세요.");
        return new(model, effort) { StockStyle = stockStyle, FutureStyle = futureStyle,
            StockHorizon = stockHorizon, FutureHorizon = futureHorizon };
    }

    internal static IReadOnlyDictionary<string, string[]> CachedModels()
    {
        var home = Environment.GetEnvironmentVariable("CODEX_HOME");
        if (string.IsNullOrWhiteSpace(home))
            home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        var models = new Dictionary<string, string[]>(StringComparer.Ordinal);
        try
        {
            using var stream = File.Open(Path.Combine(home, "models_cache.json"), FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var document = JsonDocument.Parse(stream);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("models", out var list) || list.ValueKind != JsonValueKind.Array)
                return models;
            foreach (var model in list.EnumerateArray())
            {
                if (ReadText(model, "visibility") != "list" || ReadText(model, "slug") is not { Length: > 0 } id)
                    continue;
                var levels = model.TryGetProperty("supported_reasoning_levels", out var values) &&
                    values.ValueKind == JsonValueKind.Array
                    ? values.EnumerateArray().Select(level => ReadText(level, "effort")).OfType<string>()
                        .Where(level => KnownEfforts.Contains(level, StringComparer.Ordinal)).Distinct().ToArray() : [];
                models.TryAdd(id, levels);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        return models;
    }

    internal static string[] EffortsFor(string model, IReadOnlyDictionary<string, string[]> models) =>
        models.TryGetValue(model, out var levels) ? levels : KnownEfforts;

    private static string? ReadText(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var item) &&
        item.ValueKind == JsonValueKind.String ? item.GetString() : null;
}
