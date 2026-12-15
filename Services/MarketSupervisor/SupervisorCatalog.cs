using System.IO;
using System.Text.Json;
using DumbTrader.Models;

namespace DumbTrader.Services;

internal sealed class SupervisorCatalog
{
    public const string SimulationPrefix = "supervisor_";

    private readonly string _root;
    private readonly RoslynScriptRunner _scripts = new();

    internal SupervisorCatalog(string root)
    {
        ScalpingPolicy.Observation.Validate();
        _root = Path.GetFullPath(root);
        var strategies = JsonSerializer.Deserialize<SupervisorStrategy[]>(File.ReadAllText(Path.Combine(_root, "catalog.json")),
            JsonSerializerOptions.Web) ?? [];
        if (strategies.Any(item => item is null || string.IsNullOrWhiteSpace(item.Id) || item.IntervalMinutes is < 1 or > 60 ||
            item.Markets is not { Length: > 0 } || item.Directions is not { Length: > 0 } || item.HoldingSides is null ||
            item.Trigger != "ClosedBar" || item.AllowedHorizons is not { Length: > 0 } ||
            item.AllowedHorizons.Any(h => h is not ("Auto" or "Day" or "Swing")) ||
            RealtimeStrategies.Find(item.Id) != null || !File.Exists(ScriptPath(item.File))))
            throw new InvalidOperationException("전략 카탈로그에 잘못된 등록이 있습니다.");
        Strategies = strategies.ToDictionary(item => item.Id, StringComparer.Ordinal);
        SourceHashes = strategies.ToDictionary(s => s.Id, s => RoslynScriptRunner.ComputeHash(ReadSource(s)), StringComparer.Ordinal);
    }

    internal IEnumerable<SupervisorStrategy> Eligible(string market, TradingProfile profile) =>
        Strategies.Values.Concat(RealtimeStrategies.All)
            .Where(s => s.Markets.Contains(market) && profile.Allows(s));

    internal RealtimeRule LoadRealtimeRule(string id = RealtimeStrategies.Id)
    {
        var strategy = RealtimeStrategies.Find(id) ?? throw new InvalidDataException("미등록 실시간 전략");
        return RealtimeRule.Compile(File.ReadAllText(Path.Combine(_root,strategy.File)));
    }

    internal string PolicyHash(SupervisorStrategy strategy, TradingProfile profile, string? ruleSource = null) =>
        RoslynScriptRunner.ComputeHash(JsonSerializer.Serialize(new
        {
            Version = 1, profile, strategy,
            Source = strategy.Trigger == "Realtime" ? RealtimeStrategies.Hash + "/" +
                RoslynScriptRunner.ComputeHash(ruleSource ?? throw new InvalidDataException("단타 스크립트 누락")) : SourceHashes[strategy.Id]
        }));

    internal static SupervisorCatalog? TryLoadDefault()
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "strategy", "supervisor");
            return Directory.Exists(path) && File.Exists(Path.Combine(path, "catalog.json"))
                ? new SupervisorCatalog(path)
                : null;
        }
        catch
        {
            return null;
        }
    }

    internal IReadOnlyDictionary<string, string> SourceHashes { get; }
    internal IReadOnlyDictionary<string, SupervisorStrategy> Strategies { get; }

    internal static string SimulationFileName(SupervisorStrategy strategy) => $"{SimulationPrefix}{strategy.Id}.cs";

    internal static bool IsSimulationFileName(string? fileName, out string strategyId)
    {
        strategyId = string.Empty;
        if (string.IsNullOrWhiteSpace(fileName)) return false;
        var name = Path.GetFileName(fileName);
        if (!name.StartsWith(SimulationPrefix, StringComparison.OrdinalIgnoreCase) ||
            !name.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            return false;
        strategyId = name.Substring(SimulationPrefix.Length, name.Length - SimulationPrefix.Length - 3);
        return strategyId.Length > 0;
    }

    internal bool TryGetBySimulationFile(string? fileName, out SupervisorStrategy strategy)
    {
        if (IsSimulationFileName(fileName, out var id) && Strategies.TryGetValue(id, out var found))
        {
            strategy = found;
            return true;
        }
        strategy = default!;
        return false;
    }

    internal string ReadSource(SupervisorStrategy strategy) => File.ReadAllText(ScriptPath(strategy.File));

    internal string FullScriptPath(SupervisorStrategy strategy) => ScriptPath(strategy.File);

    internal static bool Supports(SupervisorStrategy strategy, string market, string direction) =>
        !(market == "Stock" && direction == "short") && strategy.Markets.Contains(market, StringComparer.Ordinal) &&
        strategy.Directions.Contains(direction, StringComparer.Ordinal);

    internal static bool CanManage(SupervisorStrategy strategy, SupervisorPosition? position) =>
        position is null || (position.LongQuantity == 0 || strategy.HoldingSides.Contains("long")) &&
        (position.ShortQuantity == 0 || strategy.HoldingSides.Contains("short"));

    internal async Task<SupervisorAssignment> AssignAsync(string accountKey, string instrumentId,
        SupervisorStrategy strategy, DateTimeOffset now, CancellationToken token)
    {
        var path = ScriptPath(strategy.File);
        var source = await File.ReadAllTextAsync(path, token).ConfigureAwait(false);
        if (source.Length is 0 or > 65536)
            throw new InvalidOperationException("전략 스크립트 크기를 확인하세요.");
        return new(accountKey, instrumentId, strategy.Id, source, RoslynScriptRunner.ComputeHash(source), now);
    }

    internal Task<SupervisorScriptOrder?> EvaluateAsync(SupervisorAssignment assignment,
        SupervisorScriptInput input, CancellationToken token) =>
        EvaluateSourceAsync(assignment.Source, input, token);

    internal async Task<SupervisorScriptOrder?> EvaluateSourceAsync(string source,
        SupervisorScriptInput input, CancellationToken token)
    {
        var result = await _scripts.RunScriptAsync(source, input, TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
        return result switch
        {
            null => null,
            SupervisorScriptOrder order => order,
            _ => throw new InvalidOperationException("전략은 SupervisorScriptOrder 또는 null을 반환해야 합니다.")
        };
    }

    private string ScriptPath(string file)
    {
        if (string.IsNullOrWhiteSpace(file) || file.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || Path.GetFileName(file) != file ||
            !string.Equals(Path.GetExtension(file), ".cs", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("전략 파일은 카탈로그 폴더의 .cs 파일이어야 합니다.");
        return Path.Combine(_root, file);
    }
}
