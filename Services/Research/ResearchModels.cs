using System.IO;
using System.Text.Json;
using DumbTrader.Mcp;

namespace DumbTrader.Services;

internal sealed record ObservationInput(string ExternalId, string Subject, string Period, DateOnly? PublicationDate,
    DateTimeOffset? PublishedAtUtc, string Value, string Unit, string Title, string SourceUrl, string Quality);

internal sealed record ResearchObservation(string EvidenceId, string SourceId, string ExternalId, string Subject,
    string Period, DateOnly? PublicationDate, DateTimeOffset? PublishedAtUtc, DateTimeOffset ReceivedAtUtc,
    int Revision, string Value, string Unit, string Title, string SourceUrl, string Quality);

internal sealed record ResearchJobRequest(string Cause, string Kind, string Subject, DateTimeOffset AsOfUtc,
    DateTimeOffset ExpiresAtUtc, string InputJson, int Priority = 10);

internal sealed record ResearchJob(Guid Id, ResearchJobRequest Request, string State, int Attempts,
    DateTimeOffset AvailableAtUtc, DateTimeOffset? LeaseUntilUtc, string? Error);

internal sealed record ResearchLease(ResearchJob Job, Guid Token);

internal sealed record SourceHealth(string Id, string State, int CallsToday, int Failures,
    DateTimeOffset? LastSuccessUtc, DateTimeOffset NextAttemptUtc);

internal sealed record ResearchDecision(Guid DecisionId, Guid JobId, DateTimeOffset CompletedAtUtc, string Body);

internal sealed record DailyMemoryRevision(DateOnly Day, int Revision, string Status, string Hash, string? PreviousHash,
    string Body, DateTimeOffset AsOfUtc, string? InputHash = null);

internal static class ResearchJson
{
    public static string Write<T>(T item) => JsonSerializer.Serialize(item, BridgeProtocol.Json);
    public static T Read<T>(string json) => JsonSerializer.Deserialize<T>(json, BridgeProtocol.Json)
        ?? throw new InvalidDataException("Research record was empty.");
}
