using System.IO;
using System.Text.Json;

namespace DumbTrader.Services;

internal sealed record StrategySourceDetails(string Market, string Symbol, int IntervalMinutes, string Description, string Summary)
{
    public const string Format = "dumbtrader-main-script-v1";
    public string SourceFormat { get; init; } = Format;
    public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;
}

internal sealed record StrategySourceFile(string Path, StrategySourceDetails Details);

internal sealed class StrategySourceFiles(string strategyDirectory)
{
    internal static StrategySourceFiles Installed { get; } = new(Path.Combine(AppContext.BaseDirectory, "strategy"));

    private string DirectoryFor(bool stock) => Path.Combine(strategyDirectory, stock ? "stock" : "ofuture");
    private static string DetailsPath(string path) => path + ".strategy.json";

    internal IEnumerable<string> FutureMainNames()
        => Enumerate(false).Select(file => Path.GetFileName(file.Path));

    internal StrategySourceFile? FindFutureMain(string fileName)
    {
        if (Path.GetFileName(fileName) != fileName || !fileName.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            return null;
        return Read(Path.Combine(DirectoryFor(false), fileName), "OFuture");
    }

    internal static StrategySourceFile? FindStockMain(string fullPath) =>
        Read(fullPath, "Stock");

    private IEnumerable<StrategySourceFile> Enumerate(bool stock)
    {
        var folder = DirectoryFor(stock);
        if (!Directory.Exists(folder)) yield break;
        foreach (var path in Directory.EnumerateFiles(folder, "*.cs", SearchOption.TopDirectoryOnly))
            if (Read(path, stock ? "Stock" : "OFuture") is { } file)
                yield return file;
    }

    private static StrategySourceFile? Read(string path, string market)
    {
        var metadata = DetailsPath(path);
        if (!File.Exists(metadata) || !File.Exists(path)) return null;
        try
        {
            var details = JsonSerializer.Deserialize<StrategySourceDetails>(File.ReadAllText(metadata));
            return details is { SourceFormat: StrategySourceDetails.Format, IntervalMinutes: 0 or 1 or 10 }
                && details.Market == market && !string.IsNullOrWhiteSpace(details.Symbol)
                && !string.IsNullOrWhiteSpace(details.Description)
                ? new(path, details) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}
