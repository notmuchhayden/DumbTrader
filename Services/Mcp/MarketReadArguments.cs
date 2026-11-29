using System.Globalization;
using System.Text.Json;
using DumbTrader.Mcp;

namespace DumbTrader.Services;

public sealed class MarketReadException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

internal sealed class MarketReadArguments(MarketTool tool, JsonElement json)
{
    public void Validate()
    {
        if (json.ValueKind != JsonValueKind.Object)
            throw Invalid("Expected an object for arguments.");
        var fields = tool.InputSchema.GetProperty("properties");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in json.EnumerateObject())
        {
            if (!fields.TryGetProperty(field.Name, out var schema) || !seen.Add(field.Name))
                throw Invalid("Unknown or duplicate argument.");
            var expected = schema.GetProperty("type").GetString();
            if (expected switch
                {
                    "string" => field.Value.ValueKind != JsonValueKind.String || field.Value.GetString()!.Length > 256,
                    "integer" => field.Value.ValueKind != JsonValueKind.Number || !field.Value.TryGetInt32(out _),
                    "boolean" => field.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False),
                    _ => true
                })
                throw Invalid("Argument has an invalid value or type.");
        }
        if (Text("cursor") is not null && seen.Count != 1)
            throw Invalid("Pass only cursor when following a paged result.");
    }

    public string? Text(string name) => json.TryGetProperty(name, out var item) ? item.GetString() : null;
    public bool Flag(string name) => json.TryGetProperty(name, out var item) && item.GetBoolean();
    public string Required(string name) => Text(name) is { Length: > 0 } text ? text : throw Invalid($"Missing {name}.");

    public int Limit()
    {
        if (!json.TryGetProperty("limit", out var item)) return 100;
        var count = item.GetInt32();
        return count is >= 1 and <= 1000 ? count : throw Invalid("limit must be between 1 and 1000.");
    }

    public DateTimeOffset? Time(string name)
    {
        if (Text(name) is not { } text) return null;
        if (text.Length < 20 || text[10] != 'T' || !(text.EndsWith('Z') ||
                (text.Length >= 25 && text[^6] is '+' or '-' && text[^3] == ':'))
            || !DateTimeOffset.TryParseExact(text,
                ["yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK"],
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var value)
            || value.Year is < 1990 or > 2099)
            throw Invalid($"{name} must be an RFC 3339 timestamp with an explicit offset (1990–2099).");
        return value.ToUniversalTime();
    }

    internal static MarketReadException Invalid(string message) => new("INVALID_ARGUMENT", message);
}
