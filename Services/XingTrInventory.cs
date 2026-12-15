using System.IO;
using System.Text.Json;

namespace DumbTrader.Services;

internal sealed record XingTrVariant(string[] Files, XingTrResource Schema);
internal sealed record XingTrInventoryEntry(string Kind, string Code, XingTrVariant[] Variants);

internal static class XingTrInventory
{
    internal const string FileName = "broker-tr-inventory.json";
    private static readonly Lazy<Dictionary<string, string>> Installed = new(ReadInstalled);

    internal static XingTrInventoryEntry[] Scan(string directory) =>
        Directory.EnumerateFiles(directory, "*.res")
            .Select(path => (File: Path.GetFileName(path), Schema: XingTrResource.ReadFile(path)))
            .GroupBy(item => (item.Schema.Kind, item.Schema.Code))
            .OrderBy(group => group.Key.Kind, StringComparer.Ordinal).ThenBy(group => group.Key.Code, StringComparer.Ordinal)
            .Select(group => new XingTrInventoryEntry(group.Key.Kind, group.Key.Code, group
                .GroupBy(item => item.Schema.ContentHash, StringComparer.Ordinal)
                .OrderBy(variant => variant.Key, StringComparer.Ordinal)
                .Select(variant => new XingTrVariant(variant.Select(item => item.File).Order(StringComparer.Ordinal).ToArray(),
                    variant.First().Schema)).ToArray())).ToArray();

    private static readonly Lazy<Dictionary<string, XingTrInventoryEntry>> Feeds = new(() =>
        (JsonSerializer.Deserialize<XingTrInventoryEntry[]>(File.ReadAllBytes(
            Path.Combine(AppContext.BaseDirectory, "Res", FileName))) ?? [])
            .Where(e => e.Kind == "Feed").ToDictionary(e => e.Code, StringComparer.Ordinal));

    internal static string FeedPath(string code, string? input, params string[] required)
    {
        if (!Feeds.Value.TryGetValue(code, out var entry) || entry.Variants.Length != 1)
            throw new InvalidDataException($"미등록 또는 버전이 모호한 실시간 TR {code}");
        var variant = entry.Variants[0];
        var name = variant.Files.FirstOrDefault(f => f == code + ".res") ?? variant.Files.First();
        if (name != Path.GetFileName(name)) throw new InvalidDataException("실시간 리소스 파일명 오류");
        var path = Path.Combine(AppContext.BaseDirectory, "Res", name);
        var actual = XingTrResource.ReadFile(path);
        var inputs = actual.Blocks.Single(b => b.Input && b.Name == "InBlock").Fields;
        var outputs = actual.Blocks.Single(b => !b.Input && b.Name == "OutBlock").Fields;
        if (actual.Kind != "Feed" || actual.Code != code || actual.ContentHash != variant.Schema.ContentHash ||
            (input == null ? inputs.Length != 0 : inputs.Length != 1 || inputs[0].Name != input) ||
            required.Any(field => !outputs.Any(f => f.Name == field)))
            throw new InvalidDataException($"실시간 TR 규격 오류 {code}");
        return path;
    }

    internal static bool MatchesInstalled(XingTrResource schema, string file) =>
        Installed.Value.TryGetValue(file, out var hash) && hash == schema.ContentHash;

    private static Dictionary<string, string> ReadInstalled()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Res", FileName);
        try
        {
            using var stream = File.OpenRead(path);
            var entries = JsonSerializer.Deserialize<XingTrInventoryEntry[]>(stream) ?? [];
            return entries.Where(row => row.Kind == "Func").SelectMany(row => row.Variants)
                .SelectMany(variant => variant.Files.Select(file => (file, variant.Schema.ContentHash)))
                .ToDictionary(pair => pair.file, pair => pair.ContentHash, StringComparer.Ordinal);
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException or ArgumentException)
        {
            return new(StringComparer.Ordinal);
        }
    }
}
