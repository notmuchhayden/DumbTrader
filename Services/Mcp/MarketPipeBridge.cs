using DumbTrader.Mcp;
using Microsoft.Data.Sqlite;
using System.IO;
using System.IO.Pipes;
using System.Text.Json;

namespace DumbTrader.Services;

internal sealed class MarketPipeBridge(ClientGrants grants, MarketReadService market, LoggingService logging,
    ResearchReadService? research = null, StrategyResearchCommands? commands = null,
    StrategyOperationCommands? operations = null, ExecutionReadService? execution = null,
    BrokerQueryMcpService? brokerQueries = null) : IDisposable
{
    private readonly object _gate = new();
    private CancellationTokenSource? _stop;
    private Task? _workers;
    public bool Running { get { lock (_gate) return _workers is { IsCompleted: false }; } }

    public void Start(string? pipeName = null)
    {
        lock (_gate)
        {
            if (_workers is not null) return;
            _stop = new CancellationTokenSource();
            var token = _stop.Token;
            var name = pipeName ?? BridgeProtocol.PipeName;
            _workers = Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => ListenAsync(name, token))));
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_stop is null) return;
            _stop.Cancel();
            try { _workers!.GetAwaiter().GetResult(); }
            finally
            {
                _stop.Dispose();
                _stop = null;
                _workers = null;
            }
        }
    }

    private async Task ListenAsync(string pipeName, CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 4,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(stopping).ConfigureAwait(false);
                await HandleAsync(server, stopping).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { return; }
            catch (UnauthorizedAccessException)
            {
                logging.Log("로컬 MCP 파이프 접근을 거부했습니다.");
                return;
            }
            catch (IOException)
            {
                try { await Task.Delay(100, stopping).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    private async Task HandleAsync(Stream pipe, CancellationToken stopping)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        timeout.CancelAfter(TimeSpan.FromSeconds(6));
        var token = timeout.Token;
        BridgeRequest request;
        try { request = await BridgeProtocol.ReadAsync<BridgeRequest>(pipe, BridgeProtocol.RequestLimit, token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or OperationCanceledException) { return; }
        if (!Guid.TryParseExact(request.TraceId, "N", out _)) return;
        var id = request.TraceId;
        BridgeReply reply;
        try
        {
            reply = await DispatchAsync(request, token).ConfigureAwait(false);
        }
        catch (MarketReadException ex) { reply = BridgeProtocol.Failure(id, ex.Code, ex.Message); }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { return; }
        catch (OperationCanceledException) { reply = BridgeProtocol.Failure(id, "BUSY", "The market read timed out.", true); }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6)
        {
            reply = BridgeProtocol.Failure(id, "BUSY", "The local market cache is busy.", true);
        }
        catch (Exception ex)
        {
            logging.Log($"로컬 MCP 조회 오류 ({ex.GetType().Name}, {id})");
            reply = BridgeProtocol.Failure(id, "INTERNAL_ERROR", "The market cache could not be read.");
        }

        using var writeTimeout = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        writeTimeout.CancelAfter(TimeSpan.FromSeconds(1));
        try { await BridgeProtocol.WriteAsync(pipe, reply, BridgeProtocol.ReplyLimit, writeTimeout.Token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException) { }
    }

    private async Task<BridgeReply> DispatchAsync(BridgeRequest request, CancellationToken token)
    {
        var grant = grants.Authenticate(request.ClientId, request.Credential);
        if (grant is null)
        {
            logging.Log($"등록되지 않았거나 폐기된 MCP 자격 요청을 거부했습니다 ({request.TraceId})");
            return BridgeProtocol.Failure(request.TraceId, "FORBIDDEN", "The client has no active grant.");
        }

        var tool = MarketTools.All.SingleOrDefault(tool => tool.Name == request.Tool);
        object data;
        bool Available(MarketTool item) => item.Scope switch
        {
            ReadScope.Research => research is not null,
            ReadScope.Draft or ReadScope.Backtest => commands is not null,
            ReadScope.Paper => operations is not null,
            ReadScope.Execution => execution is not null && grant.Execution is not null,
            ReadScope.BrokerQueries => brokerQueries is not null,
            _ => true
        };
        if (request.Tool == BridgeProtocol.ListTool)
            data = MarketTools.All.Where(item => MarketTools.Allows(grant.Scope, item) && Available(item)).ToArray();
        else if (tool is null || !MarketTools.Allows(grant.Scope, tool) || !Available(tool))
            return BridgeProtocol.Failure(request.TraceId, "FORBIDDEN", "The tool is outside this client's grant.");
        else if (tool.Scope == ReadScope.Research)
            data = research!.Read(tool, request.Arguments);
        else if (tool.Scope is ReadScope.Draft or ReadScope.Backtest)
            data = await commands!.ExecuteAsync(grant.Id, tool, request.Arguments, token).ConfigureAwait(false);
        else if (tool.Scope == ReadScope.Paper)
            data = operations!.Execute(grant.Id, tool, request.Arguments);
        else if (tool.Scope == ReadScope.Execution)
            data = execution!.Read(grant.Execution!, tool, request.Arguments);
        else if (tool.Scope == ReadScope.BrokerQueries)
            data = brokerQueries!.Execute(grant.Id, tool, request.Arguments,
                () => grants.Authenticate(request.ClientId, request.Credential)?.Scope.HasFlag(ReadScope.BrokerQueries) == true);
        else
            data = await market.ExecuteAsync(grant.Id, tool, request.Arguments, token).ConfigureAwait(false);
        return new(request.TraceId, JsonSerializer.SerializeToElement(data, BridgeProtocol.Json), null);
    }
}
