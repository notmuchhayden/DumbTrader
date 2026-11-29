using System.Globalization;
using System.IO;
using System.Text.Json;
using DumbTrader.Models;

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

    private string DirectoryFor(bool stock) => Path.Combine(strategyDirectory, stock ? "main" : "ofuture");
    private static string DetailsPath(string path) => path + ".strategy.json";

    internal StrategySourceFile? FindLatest(StrategyInstrument instrument)
        => Enumerate(instrument.Market == "Stock")
            .Where(file => file.Details.Market == instrument.Market
                && string.Equals(file.Details.Symbol, instrument.Symbol, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(file => file.Details.CreatedAtUtc)
            .FirstOrDefault();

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

    internal StrategySourceFile Save(StrategyInstrument instrument, StrategySourceDetails details, string code, CancellationToken token)
    {
        var folder = Directory.CreateDirectory(DirectoryFor(instrument.Market == "Stock")).FullName;
        var label = string.IsNullOrWhiteSpace(instrument.ContractName) ? instrument.Symbol : instrument.ContractName.Trim();
        var invalid = Path.GetInvalidFileNameChars();
        var name = new string(label.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray());
        var timestamp = details.CreatedAtUtc.ToLocalTime();
        var stagingCode = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".tmp");
        var stagingDetails = stagingCode + ".json";
        try
        {
            File.WriteAllText(stagingCode, code);
            File.WriteAllText(stagingDetails, JsonSerializer.Serialize(details));
            for (;; timestamp = timestamp.AddTicks(1))
            {
                token.ThrowIfCancellationRequested();
                var stamp = timestamp.ToString("yyyyMMdd_HHmmss_fffffff", CultureInfo.InvariantCulture);
                var path = Path.Combine(folder, $"{name}_{stamp}.cs");
                var metadata = DetailsPath(path);
                if (File.Exists(path) || File.Exists(metadata)) continue;
                try { File.Move(stagingDetails, metadata); }
                catch (IOException) when (File.Exists(metadata)) { continue; }
                try { File.Move(stagingCode, path); }
                catch
                {
                    File.Delete(metadata);
                    throw;
                }
                return new(path, details);
            }
        }
        finally
        {
            File.Delete(stagingCode);
            File.Delete(stagingDetails);
        }
    }
}
