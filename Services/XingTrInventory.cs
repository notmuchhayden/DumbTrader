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
