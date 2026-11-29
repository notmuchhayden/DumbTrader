using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DumbTrader.Services;

internal sealed record CodexStrategyModel(string? Id, string Name, string[] Efforts, string DefaultEffort)
{
    private const string Default = "기본값";

    internal static IReadOnlyList<CodexStrategyModel> Load()
    {
        var codexDirectory = Environment.GetEnvironmentVariable("CODEX_HOME");
        if (string.IsNullOrWhiteSpace(codexDirectory))
            codexDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        try
        {
            var cachePath = Path.Combine(codexDirectory, "models_cache.json");
            if (File.Exists(cachePath) && JsonSerializer.Deserialize<Cache>(File.ReadAllText(cachePath))?.Models is { } models)
            {
                var choices = models.Where(model => model.Visibility == "list" && model.ApiSupported != false
                        && !string.IsNullOrWhiteSpace(model.Id) && !string.IsNullOrWhiteSpace(model.Name))
                    .Select(model =>
                    {
                        var efforts = model.Efforts?.Select(item => item.Value)
                            .Where(value => !string.IsNullOrWhiteSpace(value)).Distinct().ToArray() ?? [];
                        var defaultEffort = efforts.Contains(model.DefaultEffort) ? model.DefaultEffort : Default;
                        return new CodexStrategyModel(model.Id, model.Name, [Default, .. efforts], defaultEffort);
                    }).ToArray();
                if (choices.Length > 0) return choices;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }

        return
        [
            new(null, "Codex CLI 기본 모델", [Default, "low", "medium", "high"], Default),
            new("gpt-6.2-sol", "GPT-6.2-Sol", [Default, "low", "medium", "high", "xhigh", "max", "ultra"], Default),
            new("gpt-6.2-astra", "GPT-6.2-Astra", [Default, "low", "medium", "high", "xhigh", "max", "ultra"], Default)
        ];
    }

    internal string? GetEffort(string? choice) => choice != Default && Efforts.Contains(choice) ? choice : null;

    private sealed record Cache([property: JsonPropertyName("models")] CachedModel[] Models);
    private sealed record CachedModel(
        [property: JsonPropertyName("slug")] string Id,
        [property: JsonPropertyName("display_name")] string Name,
        [property: JsonPropertyName("visibility")] string Visibility,
        [property: JsonPropertyName("supported_in_api")] bool? ApiSupported,
        [property: JsonPropertyName("supported_reasoning_levels")] CachedEffort[]? Efforts,
        [property: JsonPropertyName("default_reasoning_level")] string DefaultEffort);
    private sealed record CachedEffort([property: JsonPropertyName("effort")] string Value);
}
