using System.IO;
using System.Text.Json;

namespace DumbTrader.Services;

internal sealed record SupervisorCodexSettings(string? Model, string? Effort)
{
    private static readonly string[] KnownEfforts = ["none", "minimal", "low", "medium", "high", "xhigh", "max", "ultra"];

    internal static SupervisorCodexSettings FromInput(string? model, string? effort)
    {
        model = string.IsNullOrWhiteSpace(model) ? null : model.Trim();
        effort = string.IsNullOrWhiteSpace(effort) ? null : effort.Trim();
        if (model is { } id && (id.Length > 128 ||
            !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '/')))
            throw new ArgumentException("Codex 모델 ID 형식을 확인하세요.");
        if (effort is not null && !KnownEfforts.Contains(effort, StringComparer.Ordinal))
            throw new ArgumentException("지원하는 추론 강도를 선택하세요.");
        return new(model, effort);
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
