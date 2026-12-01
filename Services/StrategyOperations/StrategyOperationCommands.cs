using System.Text.Json;
using DumbTrader.Mcp;

namespace DumbTrader.Services;

internal sealed class StrategyOperationCommands(ResearchStore store, StrategyOperationsService operations)
{
    internal object Execute(Guid client, MarketTool tool, JsonElement input)
    {
        var args = new MarketReadArguments(tool, input);
        args.Validate();
        if (tool.Name == "start_paper_run")
        {
            var key = args.Required("requestKey");
            if (key.Length > 64 || !key.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.'))
                throw MarketReadArguments.Invalid("Invalid requestKey.");
            return View(operations.Start(Id(args.Required("validationId")), args.Required("accountAlias"),
                args.Required("mode"), args.Required("instrumentId"), client, key));
        }
        var id = Id(args.Required("runId"));
        var run = operations.Require(id);
        if (run.Definition.Owner != client)
            throw new MarketReadException("NOT_FOUND", "이 클라이언트의 운용 기록이 없습니다.");
        if (tool.Name == "stop_paper_run") return View(operations.Stop(id));
        var limit = args.Limit();
        if (limit > 200) throw MarketReadArguments.Invalid("limit must be between 1 and 200.");
        var report = store.RunReport(id, limit)!;
        return new { run = View(report.Run), report.ShadowQualified, fillCount = report.Fills, report.Account,
            Events = report.Events.Select(e => e with { Candle = null, Traces = null }) };
    }

    private static Guid Id(string value) => Guid.TryParse(value, out var id) && id != Guid.Empty
        ? id : throw MarketReadArguments.Invalid("Expected an ID.");

    private static object View(StrategyRun run)
    {
        var def = run.Definition;
        var cp = run.Checkpoint;
        return new
        {
            schemaVersion = 1, runId = def.Id, draftId = def.DraftId, def.ValidationId, accountAlias = def.Account,
            def.Mode, def.Target.InstrumentId, def.Target.Interval, def.Target.Instrument.Currency, def.SourceHash,
            def.StartedAtUtc, cp.State, cp.UpdatedAtUtc, cp.Detail, cp.Bars, cp.Signals, cp.Agreement, cp.Differences, cp.Gaps,
            lastBar = cp.LastBar?.ClosesAtUtc, cp.Position, order = cp.Order, replacementValidationId = cp.Next?.ValidationId,
            equity = cp.Position is { MarkPrice: { } price } position
                ? PaperExecution.Equity(def.Target.Instrument, def.Policy, position, price) : def.Policy.Capital
        };
    }
}
