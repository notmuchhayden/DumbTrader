using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Text.Json;
using DumbTrader.Mcp;

internal sealed class StdioServer(Guid clientId, string? grantsPath = null, string? pipeName = null)
{
    private const string CurrentVersion = "2025-11-25";
    private static readonly string[] Versions = [CurrentVersion, "2025-06-18", "2025-03-26"];
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _pending = new();
    private readonly SemaphoreSlim _output = new(1);
    private bool _initialized;

    public async Task RunAsync(TextReader input, TextWriter output)
    {
        using var stopped = new CancellationTokenSource();
        var line = new StringBuilder();
        var buffer = new char[4096];
        var tooLarge = false;
        try
        {
            int count;
            while ((count = await input.ReadAsync(buffer.AsMemory(), stopped.Token)) > 0)
            {
                for (var index = 0; index < count; index++)
                {
                    var character = buffer[index];
                    if (character == '\n')
                    {
                        if (tooLarge) await WriteAsync(output, Error(null, -32600, "Message exceeds size limit."), stopped.Token);
                        else await AcceptAsync(line.ToString(), output, stopped.Token);
                        tooLarge = false;
                        line.Clear();
                    }
                    else if (!tooLarge)
                    {
                        line.Append(character);
                        tooLarge = line.Length > BridgeProtocol.RequestLimit / 2;
                    }
                }
            }
        }
        finally
        {
            await stopped.CancelAsync();
            await _output.WaitAsync();
            _output.Release();
        }
    }

    private async Task AcceptAsync(string text, TextWriter output, CancellationToken stopped)
    {
        JsonElement request;
        try { request = JsonSerializer.Deserialize<JsonElement>(text, BridgeProtocol.Json); }
        catch (JsonException)
        {
            await WriteAsync(output, Error(null, -32700, "Invalid JSON."), stopped);
            return;
        }

        if (request.ValueKind != JsonValueKind.Object || !ReadString(request, "jsonrpc", out var version) ||
            version != "2.0" || !ReadString(request, "method", out var method))
        {
            await WriteAsync(output, Error(null, -32600, "Invalid request."), stopped);
            return;
        }

        request.TryGetProperty("params", out var parameters);
        if (!request.TryGetProperty("id", out var id))
        {
            if (method == "notifications/cancelled" && parameters.ValueKind == JsonValueKind.Object &&
                parameters.TryGetProperty("requestId", out var cancelled) && _pending.TryGetValue(IdKey(cancelled), out var work))
            {
                try { await work.CancelAsync(); }
                catch (ObjectDisposedException) { }
            }
            return;
        }
        if (id.ValueKind is not (JsonValueKind.Number or JsonValueKind.String))
        {
            await WriteAsync(output, Error(null, -32600, "Invalid request ID."), stopped);
            return;
        }

        if (method == "initialize")
        {
            if (_initialized || !ReadString(parameters, "protocolVersion", out var requested))
            {
                await WriteAsync(output, Error(id, -32602, "Invalid protocol negotiation."), stopped);
                return;
            }
            _initialized = true;
            await WriteAsync(output, Result(id, new
            {
                protocolVersion = Versions.Contains(requested) ? requested : CurrentVersion,
                capabilities = new { tools = new { } },
                serverInfo = new { name = "DumbTrader", version = "1.0.0" },
                instructions = "Read cached market data and recorded signals. Start and enable the bridge in DumbTrader. Use list_instruments for canonical IDs. Snapshot IDs identify the exact cached response."
            }), stopped);
            return;
        }
        if (method == "ping")
        {
            await WriteAsync(output, Result(id, new { }), stopped);
            return;
        }
        if (!_initialized || method is not ("tools/list" or "tools/call"))
        {
            await WriteAsync(output, Error(id, -32601, "Method unavailable."), stopped);
            return;
        }

        var tool = BridgeProtocol.ListTool;
        var arguments = BridgeProtocol.Empty;
        if (method == "tools/call")
        {
            if (!ReadString(parameters, "name", out tool) || tool == BridgeProtocol.ListTool ||
                (parameters.TryGetProperty("arguments", out arguments) && arguments.ValueKind != JsonValueKind.Object))
            {
                await WriteAsync(output, Error(id, -32602, "Invalid tool call."), stopped);
                return;
            }
            if (arguments.ValueKind == JsonValueKind.Undefined) arguments = BridgeProtocol.Empty;
        }

        var key = IdKey(id);
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(stopped);
        if (_pending.Count >= 8 || !_pending.TryAdd(key, cancellation))
        {
            cancellation.Dispose();
            await WriteAsync(output, Error(id, -32000, "Request capacity exceeded or ID already in use."), stopped);
            return;
        }
        _ = CompleteAsync(output, id, key, tool, arguments, cancellation);
    }

    private async Task CompleteAsync(TextWriter output, JsonElement id, string key, string tool,
        JsonElement arguments, CancellationTokenSource cancellation)
    {
        var traceId = Guid.NewGuid().ToString("N");
        try
        {
            var token = cancellation.Token;
            var settings = new ClientGrants(grantsPath).Current;
            var grant = settings.Clients.SingleOrDefault(grant => grant.Id == clientId);
            var reply = grant is null
                ? BridgeProtocol.Failure(traceId, "FORBIDDEN", "Register this client in DumbTrader settings.")
                : await BridgeProtocol.SendAsync(new(traceId, clientId, grant.Credential, tool, arguments), token, pipeName);
            if (tool == BridgeProtocol.ListTool)
            {
                // The protected grant can describe tools offline. Every call is authorized again by the app.
                var tools = reply.Data is { } data ? (object)data :
                    reply.Error?.Code == "APP_OFFLINE" && settings.Enabled && grant is not null
                        ? MarketTools.All.Where(item => MarketTools.Allows(grant.Scope, item)).ToArray()
                        : Array.Empty<MarketTool>();
                await WriteAsync(output, Result(id, new { tools }), token);
            }
            else
            {
                var body = reply.Data ?? JsonSerializer.SerializeToElement(reply.Error, BridgeProtocol.Json);
                await WriteAsync(output, Result(id, new
                {
                    content = new[] { new { type = "text", text = body.GetRawText() } },
                    structuredContent = body,
                    isError = reply.Error is not null
                }), token);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"DumbTrader MCP request failed ({exception.GetType().Name}, {traceId}).");
            try { await WriteAsync(output, Error(id, -32603, "DumbTrader bridge request failed."), cancellation.Token); }
            catch (IOException) { }
            catch (OperationCanceledException) { }
        }
        finally
        {
            _pending.TryRemove(key, out _);
            cancellation.Dispose();
        }
    }

    private async Task WriteAsync(TextWriter output, object message, CancellationToken cancellationToken)
    {
        await _output.WaitAsync(cancellationToken);
        try
        {
            await output.WriteLineAsync(JsonSerializer.Serialize(message, BridgeProtocol.Json));
            await output.FlushAsync(cancellationToken);
        }
        finally { _output.Release(); }
    }

    private static bool ReadString(JsonElement value, string name, out string text)
    {
        if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var field)
            && field.ValueKind == JsonValueKind.String)
        {
            text = field.GetString()!;
            return true;
        }
        text = "";
        return false;
    }

    private static string IdKey(JsonElement id) => id.ValueKind == JsonValueKind.String ? "s:" + id.GetString() : id.GetRawText();
    private static object Result(JsonElement id, object result) => new { jsonrpc = "2.0", id, result };
    private static object Error(JsonElement? id, int code, string message) => new { jsonrpc = "2.0", id, error = new { code, message } };
}
