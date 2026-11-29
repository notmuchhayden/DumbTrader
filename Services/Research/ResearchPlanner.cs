using System.Globalization;
using System.Text.Json;
using DumbTrader.Mcp;

namespace DumbTrader.Services;

internal sealed class ResearchPlanner(ResearchStore store, DailyResearchMemory memory, MarketReadService market,
    ReadSnapshots snapshots, TimeProvider clock)
{
    private static readonly MarketTool InstrumentsTool = MarketTools.All.Single(tool => tool.Name == "list_instruments");
    private static readonly MarketTool SnapshotTool = MarketTools.All.Single(tool => tool.Name == "get_market_snapshot");
    private const int MarketLimit = 8;

    internal async Task ScheduleBriefingAsync(ResearchOptions options, DateTimeOffset now, CancellationToken token)
    {
        var today = DailyResearchMemory.KoreaDay(now);
        var key = $"briefing/{today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";
        if (now < DailyResearchMemory.Start(today).AddHours(options.KoreaBriefingHour) || store.HasJob(key)) return;
        var stocks = await WatchlistAsync("Stock", token).ConfigureAwait(false);
        var futures = await WatchlistAsync("OFuture", token).ConfigureAwait(false);
        var candidates = new List<ResearchCandidate>();
        foreach (var entry in stocks.Take(MarketLimit).Concat(futures.Take(MarketLimit)))
        {
            token.ThrowIfCancellationRequested();
            candidates.Add(await CaptureAsync(entry, now, token).ConfigureAwait(false));
        }
        candidates = candidates.OrderBy(row => row.Quality != "ready")
            .ThenByDescending(row => row.RangePercent).ThenByDescending(row => row.LastVolume)
            .ThenBy(row => row.InstrumentId, StringComparer.Ordinal).ToList();
        var expiry = DailyResearchMemory.Start(today.AddDays(1));
        var handoff = memory.Handoff(today, options.IncludeExternalEvidence);
        var evidence = options.IncludeExternalEvidence
            ? SelectObservations(now, candidates, intraday: false) : [];
        var input = new ResearchAnalysisInput(candidates.ToArray(), evidence, handoff, null, stocks.Length + futures.Length);
        store.Enqueue(new(key, "briefing", "Watchlist", now, expiry, ResearchJson.Write(input), 20), clock.GetUtcNow());
    }

    internal async Task ScheduleSignalAsync(ObservedSignal signal, ResearchOptions options, CancellationToken token)
    {
        var now = clock.GetUtcNow();
        var expiry = signal.ObservedAtUtc.AddMinutes(4);
        if (expiry <= now || signal.ObservedAtUtc > now) return;
        var period = SignalPeriod(signal);
        var cause = $"signal/{signal.Market}/{signal.Symbol}/{signal.StrategyVersion}/{signal.Mode}/{period}";
        if (store.HasJob(cause)) return;
        var instruments = await WatchlistAsync(signal.Market, token).ConfigureAwait(false);
        var entry = instruments.FirstOrDefault(row => row.Symbol == signal.Symbol);
        if (entry is null) return;
        var snapshot = await CaptureAsync(entry, signal.ObservedAtUtc, token).ConfigureAwait(false);
        var evidence = options.IncludeExternalEvidence
            ? SelectObservations(signal.ObservedAtUtc, [snapshot], intraday: true) : [];
        var input = new ResearchAnalysisInput([snapshot], evidence, null, signal, instruments.Length);
        store.Enqueue(new(cause, "signal", snapshot.InstrumentId, signal.ObservedAtUtc, expiry, ResearchJson.Write(input), 10), clock.GetUtcNow());
    }

    internal static long SignalPeriod(ObservedSignal signal) =>
        signal.ObservedAtUtc.UtcTicks / TimeSpan.FromMinutes(signal.Market == "Stock" ? 1 : 10).Ticks;

    private ResearchObservation[] SelectObservations(DateTimeOffset asOf, IReadOnlyCollection<ResearchCandidate> candidates, bool intraday)
    {
        var symbols = candidates.Where(row => row.InstrumentId.StartsWith("Stock/", StringComparison.Ordinal))
            .Select(row => "Stock/" + row.InstrumentId.Split('/')[^1]).ToHashSet(StringComparer.Ordinal);
        return store.EvidenceAsOf(asOf, asOf.AddDays(intraday ? -2 : -14), intraday, limit: 300)
            .Where(row => row.Subject.StartsWith("Macro/", StringComparison.Ordinal) || symbols.Contains(row.Subject))
            .GroupBy(row => row.Subject, StringComparer.Ordinal)
            .SelectMany(group => group.OrderByDescending(row => row.Period, StringComparer.Ordinal).ThenByDescending(row => row.ReceivedAtUtc).Take(3))
            .Take(25).ToArray();
    }

    private sealed record WatchInstrument(string Id, string Symbol, string Market);

    private async Task<WatchInstrument[]> WatchlistAsync(string marketName, CancellationToken token)
    {
        var payload = JsonSerializer.SerializeToElement(new { market = marketName, watchlistOnly = true, limit = 1000 }, BridgeProtocol.Json);
        var response = await market.ExecuteAsync(Guid.Empty, InstrumentsTool, payload, token).ConfigureAwait(false);
        return JsonSerializer.SerializeToElement(response, BridgeProtocol.Json).GetProperty("instruments")
            .EnumerateArray().Select(row => new WatchInstrument(row.GetProperty("instrumentId").GetString()!,
                row.GetProperty("symbol").GetString()!, marketName)).ToArray();
    }

    private async Task<ResearchCandidate> CaptureAsync(WatchInstrument instrument, DateTimeOffset asOf, CancellationToken token)
    {
        var interval = instrument.Market == "Stock" ? "1d" : "10m";
        var empty = new ResearchCandidate(instrument.Id, "", interval, "missing_bars", null, null, null, null, null, null);
        try
        {
            var payload = JsonSerializer.SerializeToElement(new { instrumentId = instrument.Id, interval, asOfUtc = asOf }, BridgeProtocol.Json);
            var result = await market.ExecuteAsync(Guid.Empty, SnapshotTool, payload, token).ConfigureAwait(false);
            var id = JsonSerializer.SerializeToElement(result, BridgeProtocol.Json).GetProperty("snapshotId").GetGuid();
            if (snapshots.FindEvidence(id) is not { } captured) return empty;
            var bars = captured.Evidence.GetProperty("bars").EnumerateArray().TakeLast(6).ToArray();
            if (bars.Length == 0) return empty;
            var latest = bars[^1];
            var close = latest.GetProperty("close").GetDouble();
            var basis = bars[0].GetProperty("close").GetDouble();
            var lastClose = latest.GetProperty("closeUtc").GetDateTimeOffset();
            var evidence = JsonSerializer.SerializeToElement(new
            {
                bars, quality = captured.Evidence.GetProperty("quality").GetProperty("status"),
                priceCurrency = captured.Evidence.GetProperty("priceCurrency"),
                exchangeTimeZone = captured.Evidence.GetProperty("exchangeTimeZone")
            }, BridgeProtocol.Json);
            var freshness = instrument.Market == "Stock" ? TimeSpan.FromDays(4) : TimeSpan.FromHours(18);
            return new(instrument.Id, id.ToString("N"), interval,
                asOf - lastClose > freshness ? "stale" : bars.Length < 3 ? "insufficient_bars" : "ready",
                close, Percent(latest.GetProperty("high").GetDouble() - latest.GetProperty("low").GetDouble(), close),
                Percent(close - basis, basis), latest.GetProperty("volume").GetInt64(), lastClose, evidence);
        }
        catch (MarketReadException ex) { return empty with { Quality = ex.Code }; }
    }

    private static double? Percent(double change, double basis)
    {
        if (basis == 0) return null;
        var percent = change / Math.Abs(basis) * 100;
        return double.IsFinite(percent) ? Math.Round(percent, 6) : null;
    }
}
