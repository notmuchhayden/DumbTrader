using System.IO;
using System.Text.Json;
using DumbTrader.Models;

namespace DumbTrader.Services;

internal sealed class SupervisorCatalog
{
    private readonly string _root;
    private readonly RoslynScriptRunner _scripts = new();

    internal SupervisorCatalog(string root)
    {
        _root = Path.GetFullPath(root);
        var strategies = JsonSerializer.Deserialize<SupervisorStrategy[]>(File.ReadAllText(Path.Combine(_root, "catalog.json")),
            JsonSerializerOptions.Web) ?? [];
        if (strategies.Any(item => item is null || string.IsNullOrWhiteSpace(item.Id) || item.IntervalMinutes is < 1 or > 60 ||
            item.Markets is not { Length: > 0 } || item.Directions is not { Length: > 0 } || item.HoldingSides is null ||
            !File.Exists(ScriptPath(item.File))))
            throw new InvalidOperationException("전략 카탈로그에 잘못된 등록이 있습니다.");
        Strategies = strategies.ToDictionary(item => item.Id, StringComparer.Ordinal);
    }

    internal IReadOnlyDictionary<string, SupervisorStrategy> Strategies { get; }

    internal static bool Supports(SupervisorStrategy strategy, string market, string direction) =>
        strategy.Markets.Contains(market, StringComparer.Ordinal) &&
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

    internal async Task<SupervisorScriptOrder?> EvaluateAsync(SupervisorAssignment assignment,
        SupervisorScriptInput input, CancellationToken token)
    {
        var result = await _scripts.RunScriptAsync(assignment.Source, input, TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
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
