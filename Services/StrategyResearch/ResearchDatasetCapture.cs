using System.Text.Json;
using DumbTrader.Mcp;
using DumbTrader.StrategyWorker;

namespace DumbTrader.Services;

internal sealed class ResearchDatasetCapture(MarketReadService market, StrategyCandidateRepository strategies, ExecutionLedgerArchive? archive = null)
{
    private static readonly MarketTool Tool = MarketTools.All.Single(item => item.Name == "get_bars");

    internal async Task<ResearchDataset> CaptureAsync(ResearchStrategyDraft draft, DateTimeOffset asOf, CancellationToken token)
    {
        var horizon = draft.Interval == "1d" ? 3650 : 29;
        var desired = draft.InformationCutoffUtc.AddDays(draft.Interval == "1d" ? -160 : -3);
        var start = asOf.AddDays(-horizon);
        if (desired > start) start = desired;
        var response = await QueryAsync(new
        {
            instrumentId = draft.InstrumentId, interval = draft.Interval, fromUtc = start, toUtc = asOf, asOfUtc = asOf,
            limit = 400
        }, token).ConfigureAwait(false);
        var prior = new Queue<WorkerBar>();
        var tests = new List<WorkerBar>();
        while (true)
        {
            foreach (var item in response.GetProperty("bars").EnumerateArray())
            {
                var openAt = item.GetProperty("openUtc").GetDateTimeOffset();
                var closeAt = item.GetProperty("closeUtc").GetDateTimeOffset();
                var bar = new WorkerBar(openAt, closeAt, item.GetProperty("open").GetDouble(),
                    item.GetProperty("high").GetDouble(), item.GetProperty("low").GetDouble(),
                    item.GetProperty("close").GetDouble(), item.GetProperty("volume").GetInt64());
                if (bar.OpensAtUtc >= draft.InformationCutoffUtc)
                {
                    // Legacy rows with no timestamp can supply warm-up, but cannot be the holdout.
                    if (item.GetProperty("receivedAtUtc").ValueKind != JsonValueKind.Null) tests.Add(bar);
                }
                else if (bar.ClosesAtUtc <= draft.InformationCutoffUtc)
                {
                    prior.Enqueue(bar);
                    if (prior.Count > WorkerProtocol.MaximumHistory) prior.Dequeue();
                }
                if (tests.Count >= 360) break;
            }
            if (tests.Count >= 360 || response.GetProperty("nextCursor").ValueKind == JsonValueKind.Null) break;
            response = await QueryAsync(new { cursor = response.GetProperty("nextCursor").GetString() }, token).ConfigureAwait(false);
        }

        var options = strategies.LoadOptions();
        var policy = new ResearchReplayPolicy(options.CapitalFor(draft.Instrument),
            draft.Instrument.Market == "Stock" ? options.StockCosts : options.Costs,
            options.MaxQuantity, options.MinTradesPerWindow, options.MaxDrawdown)
            { FeeTerms = archive?.Terms(draft.Instrument) ?? [] };
        var active = strategies.Active(draft.Instrument.Market, draft.Instrument.Symbol);
        string? champion = null;
        if (active is not null && strategies.ReadSnapshot(active.Id).IntervalMinutes == IntervalMinutes(draft.Interval))
            champion = strategies.ReadCode(active);
        var bars = prior.Concat(tests).ToArray();
        var digest = Hash(draft, bars, policy, champion, champion is null ? null : active?.Id);
        return new(Guid.NewGuid(), digest, draft.Id, asOf, bars, policy, champion, champion is null ? null : active?.Id);
    }

    internal static string Hash(ResearchStrategyDraft draft, WorkerBar[] bars, ResearchReplayPolicy policy,
        string? championCode, Guid? championId) =>
        RoslynScriptRunner.ComputeHash(ResearchJson.Write(new { draft.Id, draft.SourceHash, draft.Instrument,
            draft.InstrumentId, draft.Interval, draft.InformationCutoffUtc, bars, policy, championCode, championId,
            executionPolicy = ResearchReplay.PolicyVersion }));

    internal static bool Matches(ResearchStrategyDraft draft, ResearchDataset data)
    {
        if (Hash(draft, data.Bars, data.Policy, data.ChampionCode, data.ChampionId) == data.Hash) return true;
        if (data.Policy.FeeTerms.Length != 0) return false;
        // Snapshots saved before dated fees serialized the five original policy members only.
        var p = data.Policy;
        var policy = new { p.Capital, p.Costs, p.MaxQuantity, p.MinimumTrades, p.MaximumDrawdown };
        return RoslynScriptRunner.ComputeHash(ResearchJson.Write(new { draft.Id, draft.SourceHash, draft.Instrument,
            draft.InstrumentId, draft.Interval, draft.InformationCutoffUtc, bars = data.Bars, policy,
            championCode = data.ChampionCode, championId = data.ChampionId })) == data.Hash;
    }

    private static int IntervalMinutes(string interval) => interval switch { "1d" => 0, "1m" => 1, "10m" => 10, _ => -1 };

    private async Task<JsonElement> QueryAsync(object args, CancellationToken token)
    {
        var response = await market.ExecuteAsync(Guid.Empty, Tool, JsonSerializer.SerializeToElement(args, BridgeProtocol.Json), token)
            .ConfigureAwait(false);
        return JsonSerializer.SerializeToElement(response, BridgeProtocol.Json);
    }
}
