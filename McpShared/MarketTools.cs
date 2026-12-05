using System.Text.Json;

namespace DumbTrader.Mcp;

public sealed record MarketTool(string Name, string Description, JsonElement InputSchema,
    [property: System.Text.Json.Serialization.JsonIgnore] ReadScope Scope)
{
    public object Annotations => new
    {
        readOnlyHint = true,
        destructiveHint = false, idempotentHint = true, openWorldHint = false
    };
}

public static class MarketTools
{
    private static readonly object Text = new { type = "string" };
    private static readonly object Utc = new { type = "string", format = "date-time", description = "RFC 3339 timestamp with an explicit offset." };
    private static readonly object Limit = new { type = "integer", minimum = 1, maximum = 1000 };
    private static readonly object Interval = new { type = "string", @enum = new[] { "1d", "1m", "10m" } };

    public static IReadOnlyList<MarketTool> All { get; } =
    [
        Create("get_status", ReadScope.Status, "Read the app's broker connection and latest observed feed times. No network or broker request is made.", []),
        Create("list_instruments", ReadScope.Market, "Read the cached stock master and overseas futures watchlist. Changes may lag the broker.",
            new() { ["market"] = new { type = "string", @enum = new[] { "Stock", "OFuture" } },
                ["watchlistOnly"] = new { type = "boolean" }, ["search"] = Text, ["limit"] = Limit, ["cursor"] = Text }),
        Create("get_bars", ReadScope.Market, "Read completed OHLCV from local cache, without requesting backfill. The UTC range filters bar opens. Without a range, returns the latest page. Follow nextCursor alone for an immutable page sequence.",
            new() { ["instrumentId"] = Text, ["interval"] = Interval, ["fromUtc"] = Utc, ["toUtc"] = Utc,
                ["asOfUtc"] = Utc, ["limit"] = Limit, ["cursor"] = Text }),
        Create("get_market_snapshot", ReadScope.Market, "Read the latest completed cached bar, its source and quality, and the last known trade time. asOfUtc bounds visibility.",
            new() { ["instrumentId"] = Text, ["interval"] = Interval, ["asOfUtc"] = Utc }, "instrumentId", "interval"),
        Create("search_broker_queries", ReadScope.BrokerQueries, "Search installed, approved read-only Xing market query definitions. The broker is not contacted.",
            new() { ["query"] = Text, ["market"] = Text, ["instrumentId"] = Text }, "query"),
        Create("describe_broker_query", ReadScope.BrokerQueries, "Read a broker query's version, input contract, output units and availability.",
            new() { ["queryId"] = Text }, "queryId"),
        Create("run_broker_query", ReadScope.BrokerQueries, "Queue a read-only Xing market query, or pass nextCursor with the original input to continue it. Poll get_broker_query with the returned ID. Reuse requestKey for an idempotent first call.",
            new() { ["queryId"] = Text, ["catalogVersion"] = Text, ["reason"] = Text, ["cursor"] = Text, ["requestKey"] = Text,
                ["arguments"] = new { type = "object", additionalProperties = false,
                    properties = new { instrumentId = Text, startDate = Text, endDate = Text, category = Text }, required = new[] { "instrumentId" } } },
            "queryId", "catalogVersion", "reason", "arguments"),
        Create("get_broker_query", ReadScope.BrokerQueries, "Read this client's request state and result. An awaiting_continuation result has a short-lived nextCursor for the next Xing page.",
            new() { ["requestId"] = Text }, "requestId"),
        Create("get_signals", ReadScope.Signals, "Read actual strategy signals observed by this app session. Coverage is limited and volatile. No historical signals are synthesized.",
            new() { ["instrumentId"] = Text, ["fromUtc"] = Utc, ["toUtc"] = Utc,
                ["mode"] = new { type = "string", @enum = new[] { "live", "paper", "shadow", "simulation" } }, ["limit"] = Limit },
            "instrumentId"),
    ];

    private static MarketTool Create(string name, ReadScope scope, string description,
        Dictionary<string, object> properties, params string[] required) =>
        new(name, description, JsonSerializer.SerializeToElement(new
        {
            type = "object", properties, required, additionalProperties = false
        }, BridgeProtocol.Json), scope);

    public static bool Allows(ReadScope scope, MarketTool tool) => (scope & tool.Scope) == tool.Scope;
}
