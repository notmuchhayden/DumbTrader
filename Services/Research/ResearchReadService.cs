using System.Globalization;
using System.Text.Json;
using DumbTrader.Mcp;

namespace DumbTrader.Services;

internal sealed class ResearchReadService(ResearchStore store)
{
    internal object Read(MarketTool tool, JsonElement json)
    {
        var args = new MarketReadArguments(tool, json);
        args.Validate();
        return tool.Name switch
        {
            "get_evidence" => Evidence(Identifier(args.Required("evidenceId"))),
            "get_decision" => Decision(Identifier(args.Required("decisionId"))),
            "get_daily_memory" => Memory(args.Required("date")),
            _ => throw MarketReadArguments.Invalid("Unknown research tool.")
        };
    }

    private object Evidence(Guid id)
    {
        var key = id.ToString("N");
        if (store.FindEvidence(key) is { } observation) return new { schemaVersion = 1, observation };
        if (store.FindSnapshotEvidence(key) is { } snapshot) return new { schemaVersion = 1, snapshot };
        if (store.FindBrokerQueryEvidence(key) is { } brokerQuery) return new { schemaVersion = 1, brokerQuery };
        throw Missing();
    }

    private object Decision(Guid id)
    {
        var decision = store.FindDecision(id) ?? throw Missing();
        return new
        {
            schemaVersion = 1, decision.DecisionId, decision.JobId, decision.CompletedAtUtc,
            result = ResearchJson.Read<ResearchAnalysisResult>(decision.Body)
        };
    }

    private object Memory(string key)
    {
        if (!DateOnly.TryParseExact(key, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw MarketReadArguments.Invalid("Expected the Korea calendar date YYYY-MM-DD.");
        var memory = store.Memory(day) ?? throw Missing();
        return new { schemaVersion = 1, memory };
    }

    private static Guid Identifier(string value) => Guid.TryParse(value, out var id)
        ? id : throw MarketReadArguments.Invalid("Expected a valid research ID.");
    private static MarketReadException Missing() => new("NOT_FOUND", "No matching research record exists.");
}
