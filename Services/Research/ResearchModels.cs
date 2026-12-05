using System.IO;
using System.Text.Json;
using DumbTrader.Mcp;

namespace DumbTrader.Services;

internal static class ResearchJson
{
    public static string Write<T>(T item) => JsonSerializer.Serialize(item, BridgeProtocol.Json);
    public static T Read<T>(string json) => JsonSerializer.Deserialize<T>(json, BridgeProtocol.Json)
        ?? throw new InvalidDataException("Research record was empty.");
}
