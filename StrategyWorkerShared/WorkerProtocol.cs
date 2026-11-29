using System.IO;
using System.Text;
using System.Text.Json;

namespace DumbTrader.StrategyWorker;

public sealed record WorkerBar(DateTimeOffset OpensAtUtc, DateTimeOffset ClosesAtUtc, double Open,
    double High, double Low, double Close, long Volume);
public sealed record WorkerInput(WorkerBar Bar, WorkerBar[] History, long Position);
public sealed record ScriptResult(bool Success, string Message, int Count);
internal sealed record WorkerRequest(string Operation, string? Source = null, WorkerInput? Input = null,
    string? ProbePath = null, int ProbePort = 0);
internal sealed record WorkerReply(bool Ok, string[] Diagnostics, ScriptResult? Signal = null);

internal static class WorkerProtocol
{
    internal const int MessageLimit = 128 * 1024;
    internal const int MaximumHistory = 64;
    internal const int MaximumSource = 16_000;
    internal static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { MaxDepth = 12 };

    internal static void Write<T>(TextWriter writer, T message)
    {
        var line = JsonSerializer.Serialize(message, Json);
        if (line.Length > MessageLimit) throw new InvalidDataException("Strategy worker message exceeds the size limit.");
        writer.WriteLine(line);
        writer.Flush();
    }

    internal static T? Read<T>(TextReader reader)
    {
        var line = new StringBuilder();
        int character;
        while ((character = reader.Read()) >= 0 && character != '\n')
        {
            if (line.Length >= MessageLimit) throw new InvalidDataException("Strategy worker sent an oversized message.");
            line.Append((char)character);
        }
        if (character < 0 && line.Length == 0) return default;
        return JsonSerializer.Deserialize<T>(line.ToString(), Json);
    }
}
