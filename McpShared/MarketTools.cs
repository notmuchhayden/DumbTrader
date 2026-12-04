using System.Text.Json;

namespace DumbTrader.Mcp;

public sealed record MarketTool(string Name, string Description, JsonElement InputSchema,
    [property: System.Text.Json.Serialization.JsonIgnore] ReadScope Scope)
{
    public object Annotations => new
    {
        readOnlyHint = Name is not ("submit_strategy_draft" or "start_backtest" or "cancel_job" or "start_paper_run" or "stop_paper_run"),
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
        Create("get_evidence", ReadScope.Research, "Read one frozen market snapshot, provider observation or autonomous broker query by evidence ID.",
            new() { ["evidenceId"] = Text }, "evidenceId"),
        Create("get_decision", ReadScope.Research, "Read one persisted research decision by ID.",
            new() { ["decisionId"] = Text }, "decisionId"),
        Create("get_daily_memory", ReadScope.Research, "Read a research-only daily handoff by Korea date (YYYY-MM-DD).",
            new() { ["date"] = Text }, "date"),
        Create("submit_strategy_draft", ReadScope.Draft,
            "Save a C# method body in quarantined research. A matching requestKey returns the earlier draft. Manual code review is required before replay.",
            new() { ["requestKey"] = Text, ["instrumentId"] = Text, ["interval"] = Interval, ["source"] = new { type = "string", maxLength = 16000 },
                ["spec"] = new { type = "object", additionalProperties = false,
                    properties = new { entry = Text, exit = Text, warmupBars = new { type = "integer", minimum = 0, maximum = 64 },
                        positionRule = Text, stopCondition = Text },
                    required = new[] { "entry", "exit", "warmupBars", "positionRule", "stopCondition" } },
                ["summary"] = Text }, "requestKey", "instrumentId", "interval", "source", "spec", "summary"),
        Create("start_backtest", ReadScope.Backtest, "Enqueue a historical replay of a reviewed draft and source hash. Returns a job ID; it cannot place an order.",
            new() { ["requestKey"] = Text, ["draftId"] = Text, ["sourceHash"] = Text, ["datasetId"] = Text },
            "requestKey", "draftId", "sourceHash"),
        Create("get_job", ReadScope.Backtest, "Read the state and result ID of a backtest created by this client.",
            new() { ["jobId"] = Text }, "jobId"),
        Create("cancel_job", ReadScope.Backtest, "Cancel a queued or in-progress backtest created by this client.",
            new() { ["jobId"] = Text }, "jobId"),
        Create("start_paper_run", ReadScope.Paper, "Start shadow evaluation or simulated execution of a validated draft. Paper requires a qualified shadow run.",
            new() { ["validationId"] = Text, ["instrumentId"] = Text, ["accountAlias"] = Text, ["requestKey"] = Text,
                ["mode"] = new { type = "string", @enum = new[] { "shadow", "paper" } } },
            "validationId", "instrumentId", "accountAlias", "requestKey", "mode"),
        Create("stop_paper_run", ReadScope.Paper, "Stop adding simulated exposure. The original strategy still handles any open virtual position.",
            new() { ["runId"] = Text }, "runId"),
        Create("get_paper_report", ReadScope.Paper, "Read the client's shadow or simulated execution records, virtual position, and performance.",
            new() { ["runId"] = Text, ["limit"] = new { type = "integer", minimum = 1, maximum = 200 } }, "runId"),
        Create("get_execution_status", ReadScope.Execution,
            "Read a reviewed order's recorded status using the account alias on this grant. The broker is not contacted.",
            new() { ["intentId"] = Text, ["accountAlias"] = Text }, "intentId", "accountAlias")
    ];

    private static MarketTool Create(string name, ReadScope scope, string description,
        Dictionary<string, object> properties, params string[] required) =>
        new(name, description, JsonSerializer.SerializeToElement(new
        {
            type = "object", properties, required, additionalProperties = false
        }, BridgeProtocol.Json), scope);

    public static bool Allows(ReadScope scope, MarketTool tool) => (scope & tool.Scope) == tool.Scope;
}
