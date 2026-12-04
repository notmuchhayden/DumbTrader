using System.Text.Json;
using DumbTrader.Mcp;

namespace DumbTrader.Services;

internal sealed class BrokerQueryMcpService(BrokerQueryCatalog catalog, TimeProvider clock) : IDisposable
{
    private const int MaxRetained = 64;
    private const int ReplyRows = 50;
    private static readonly TimeSpan Retention = TimeSpan.FromMinutes(5);
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Request> _requests = [];
    private readonly Dictionary<string, (Request Request, int Offset)> _cursors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Request> _continuations = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stopping = new();
    private bool _disposed;

    private sealed record Query(string Id, string Version, BrokerQueryInput Input, string Reason);

    private sealed class Request(Guid client, string? key, Query query, DateTimeOffset expires, long? session)
    {
        internal Guid Id { get; } = Guid.NewGuid();
        internal Guid Client { get; } = client;
        internal string? Key { get; } = key;
        internal Query Query { get; } = query;
        internal DateTimeOffset Expires { get; } = expires;
        internal long? Session { get; } = session;
        internal BrokerQueryResult? Result { get; set; }
        internal McpError? Error { get; set; }
        internal bool Done => Result is not null || Error is not null;
        internal Dictionary<int, string> PageTokens { get; } = [];
        internal TaskCompletionSource<bool>? Resume { get; set; }
        internal string? Continuation { get; set; }
        internal CancellationToken ContinuationDeadline { get; set; }
        internal BrokerQueryResult? Intermediate { get; set; }
    }

    internal object Execute(Guid client, MarketTool tool, JsonElement json, Func<bool> allowed)
    {
        var args = new MarketReadArguments(tool, json);
        args.Validate();
        try
        {
            if (!allowed()) throw new XingQueryException("not_entitled", "The broker query grant was revoked.");
            return tool.Name switch
            {
                "search_broker_queries" => catalog.Search(args.Text("query") ?? throw MarketReadArguments.Invalid("Missing query."),
                    args.Text("market"), args.Text("instrumentId")),
                "describe_broker_query" => catalog.Describe(args.Required("queryId")),
                "run_broker_query" => Run(client, args, json, allowed),
                "get_broker_query" => Read(client, args.Required("requestId")),
                _ => throw MarketReadArguments.Invalid("Unknown broker query tool.")
            };
        }
        catch (XingQueryException error)
        {
            throw new MarketReadException(error.Code.ToUpperInvariant(), error.Message);
        }
    }

    private object Run(Guid client, MarketReadArguments args, JsonElement json, Func<bool> allowed)
    {
        if (!json.TryGetProperty("arguments", out var arguments)) throw MarketReadArguments.Invalid("Missing arguments.");
        string? Arg(string name) => arguments.TryGetProperty(name, out var value) ? value.GetString() : null;
        var instrumentId = Arg("instrumentId");
        var reason = args.Required("reason").Trim();
        var key = args.Text("requestKey");
        if (instrumentId is not { Length: > 0 and <= 128 } || reason.Length is < 1 or > 240 || key is { Length: 0 or > 80 })
            throw MarketReadArguments.Invalid("Expected a standard instrument ID, a reason and a valid request key.");
        var query = new Query(args.Required("queryId"), args.Required("catalogVersion"),
            new(instrumentId, Arg("startDate"), Arg("endDate"), Arg("category")), reason);
        Request request;
        CancellationToken stop;
        lock (_gate)
        {
            if (_disposed) throw new MarketReadException("OFFLINE", "The broker query service stopped.");
            Sweep();
            if (args.Text("cursor") is { } cursor)
            {
                if (_continuations.TryGetValue(cursor, out var continuation) && IsOwner(continuation, client) &&
                    continuation.Query == query && !continuation.ContinuationDeadline.IsCancellationRequested &&
                    continuation.Resume is { } resume)
                {
                    continuation.Intermediate = null;
                    resume.TrySetResult(true);
                    return Accepted(continuation);
                }
                if (!_cursors.TryGetValue(cursor, out var page) || !IsOwner(page.Request, client) || page.Request.Query != query)
                    throw new MarketReadException("NOT_FOUND", "No matching broker result page exists for this client and query.");
                return ResultPage(page.Request, page.Offset);
            }
            if (key is not null && _requests.Values.FirstOrDefault(row => IsOwner(row, client) && row.Key == key) is { } prior)
            {
                if (prior.Query != query) throw new MarketReadException("CONFLICT", "This request key belongs to different arguments.");
                return Accepted(prior);
            }
            if (_requests.Count >= MaxRetained || _requests.Values.Count(row => !row.Done) >= 8
                || _requests.Values.Count(row => !row.Done && row.Client == client) >= 2)
                throw new MarketReadException("BUSY", "The asynchronous broker query queue is full.");
            stop = _stopping.Token;
            request = new(client, key, query, clock.GetUtcNow() + Retention, catalog.SessionEpoch);
            _requests.Add(request.Id, request);
        }
        _ = Task.Run(() => ExecuteAsync(request, allowed, stop), CancellationToken.None);
        return Accepted(request);
    }

    private async Task ExecuteAsync(Request request, Func<bool> allowed, CancellationToken stop)
    {
        BrokerQueryResult? result = null;
        McpError? error = null;
        var remaining = 2;
        try
        {
            if (!allowed()) throw new XingQueryException("not_entitled", "The broker query grant was revoked.");
            var query = request.Query;
            bool CanSend() => request.Session == catalog.SessionEpoch && allowed();
            result = await catalog.RunAsync(query.Id, query.Version, query.Input, () =>
            {
                if (remaining == 0) return false;
                remaining--;
                return true;
            }, stop, canSend: CanSend,
                beforeNextPage: (page, session, deadline) => WaitForContinuationAsync(request, page, session, deadline)).ConfigureAwait(false);
        }
        catch (XingQueryException failure)
        {
            error = new(failure.Code.ToUpperInvariant(), failure.Message,
                failure.Code is "rate_limited" or "busy" or "timeout" or "broker_offline", request.Id.ToString("N"));
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            error = new("CANCELLED", "The broker query service stopped.", false, request.Id.ToString("N"));
        }
        catch (Exception)
        {
            error = new("BROKER_ERROR", "The broker query could not be completed.", false, request.Id.ToString("N"));
        }
        lock (_gate)
        {
            if (request.Continuation is { } cursor) _continuations.Remove(cursor);
            request.Resume = null;
            request.Intermediate = null;
            request.Result = result;
            request.Error = error;
        }
    }

    private async Task<bool> WaitForContinuationAsync(Request request, BrokerQueryResult page, long session,
        CancellationToken deadline)
    {
        var resume = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (_disposed || request.Session != session || deadline.IsCancellationRequested) return false;
            request.Intermediate = page;
            request.Resume = resume;
            request.ContinuationDeadline = deadline;
            request.Continuation = Guid.NewGuid().ToString("N");
            _continuations.Add(request.Continuation, request);
        }
        return await resume.Task.WaitAsync(deadline).ConfigureAwait(false);
    }

    private object Read(Guid client, string requestId)
    {
        lock (_gate)
        {
            Sweep();
            if (!Guid.TryParse(requestId, out var id) || !_requests.TryGetValue(id, out var request) || request.Client != client)
                throw new MarketReadException("NOT_FOUND", "No matching broker query exists for this client.");
            if (!IsOwner(request, client))
                throw new MarketReadException("BROKER_OFFLINE", "The Xing session for this broker query ended.");
            if (request.Intermediate is { } page)
                return new { requestId = request.Id, state = "awaiting_continuation", result = page, nextCursor = request.Continuation };
            return !request.Done ? Accepted(request) : ResultPage(request, 0);
        }
    }

    private bool IsOwner(Request request, Guid client) => request.Client == client && request.Session == catalog.SessionEpoch;

    private static object Accepted(Request request) => new { requestId = request.Id, state = "accepted", pollAfterMs = 1000 };

    private object ResultPage(Request request, int offset)
    {
        if (request.Result is not { } result)
            return new { requestId = request.Id, state = "failed", error = request.Error };
        string? nextCursor = null;
        var nextOffset = offset + ReplyRows;
        if (nextOffset < result.Rows.Count && !request.PageTokens.TryGetValue(nextOffset, out nextCursor))
        {
            nextCursor = Guid.NewGuid().ToString("N");
            _cursors.Add(nextCursor, (request, nextOffset));
            request.PageTokens.Add(nextOffset, nextCursor);
        }
        return new { requestId = request.Id, state = "completed", result = result with { Rows = result.Rows.Skip(offset).Take(ReplyRows).ToArray() }, nextCursor };
    }

    private void Sweep()
    {
        var now = clock.GetUtcNow();
        foreach (var request in _requests.Values.Where(request => request.Expires <= now).ToArray())
        {
            _requests.Remove(request.Id);
            foreach (var cursor in request.PageTokens.Values) _cursors.Remove(cursor);
            if (request.Continuation is { } continuation) _continuations.Remove(continuation);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _stopping.Cancel();
            _stopping.Dispose();
        }
    }
}
