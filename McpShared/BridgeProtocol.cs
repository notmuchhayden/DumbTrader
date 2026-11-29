using System.Buffers.Binary;
using System.IO;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace DumbTrader.Mcp;

public sealed record McpError(string Code, string Message, bool Retryable, string TraceId);
public sealed record BridgeRequest(string TraceId, Guid ClientId, string Credential, string Tool, JsonElement Arguments);
public sealed record BridgeReply(string TraceId, JsonElement? Data, McpError? Error);

public static class BridgeProtocol
{
    public const string ListTool = "$list";
    public const int RequestLimit = 160 * 1024;
    public const int ReplyLimit = 1024 * 1024;
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { MaxDepth = 24 };
    public static JsonElement Empty { get; } = JsonSerializer.SerializeToElement(new { }, Json);
    public static string PipeName
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            var sid = identity.User?.Value ?? throw new InvalidOperationException("Windows user SID unavailable.");
            return "DumbTrader.Mcp.v1." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sid)))[..24];
        }
    }

    public static async Task<T> ReadAsync<T>(Stream stream, int limit, CancellationToken token)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0 || length > limit) throw new InvalidDataException("Invalid IPC frame size.");
        var body = new byte[length];
        await stream.ReadExactlyAsync(body, token).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(body, Json) ?? throw new InvalidDataException("Empty IPC message.");
    }

    public static async Task WriteAsync<T>(Stream stream, T message, int limit, CancellationToken token)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(message, Json);
        if (body.Length > limit) throw new InvalidDataException("IPC frame is too large.");
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, body.Length);
        await stream.WriteAsync(header, token).ConfigureAwait(false);
        await stream.WriteAsync(body, token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);
    }

    public static BridgeReply Failure(string id, string code, string message, bool retryable = false) =>
        new(id, null, new(code, message, retryable, id));

    public static async Task<BridgeReply> SendAsync(BridgeRequest request, CancellationToken cancellationToken,
        string? pipeName = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        using var client = new NamedPipeClientStream(".", pipeName ?? PipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
        try
        {
            await client.ConnectAsync(1500, deadline.Token).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return Failure(request.TraceId, "APP_OFFLINE", "Start DumbTrader and enable its local MCP bridge.", true);
        }
        catch (UnauthorizedAccessException)
        {
            return Failure(request.TraceId, "FORBIDDEN", "The pipe is restricted to the current Windows user.");
        }
        try
        {
            await WriteAsync(client, request, RequestLimit, deadline.Token).ConfigureAwait(false);
            var reply = await ReadAsync<BridgeReply>(client, ReplyLimit, deadline.Token).ConfigureAwait(false);
            if (reply.TraceId != request.TraceId) throw new InvalidDataException("Mismatched IPC reply ID.");
            return reply;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Failure(request.TraceId, "BUSY", "The market read timed out.", true);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException)
        {
            return Failure(request.TraceId, "BUSY", "The bridge closed before the read completed.", true);
        }
    }
}
