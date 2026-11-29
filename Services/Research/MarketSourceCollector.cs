using System.Net.Http;
using System.Text.Json;

namespace DumbTrader.Services;

internal sealed class MarketSourceCollector(ResearchStore store, OfficialMarketSources sources,
    MarketReadState market, TimeProvider clock)
{
    internal Task PollAsync(ResearchOptions options, CancellationToken token)
    {
        if (!options.Collect) return Task.CompletedTask;
        var previous = store.Sources().ToDictionary(row => row.Id, StringComparer.Ordinal);
        return Task.WhenAll(sources.All.Where(source => options.KeyFor(source.Id).Length > 0)
            .Select(source => PollSourceAsync(source, options.KeyFor(source.Id), previous.GetValueOrDefault(source.Id), token)));
    }

    private async Task PollSourceAsync(IOfficialMarketSource source, string key, SourceHealth? previous, CancellationToken token)
    {
        var started = clock.GetUtcNow();
        var day = DailyResearchMemory.KoreaDay(started);
        if (source.Id == "DART" && market.StockWatchlist.Count == 0) return;
        if (previous?.NextAttemptUtc > started) return;
        if (store.ClaimSource(source.Id, day, started, TimeSpan.FromMinutes(2), source.DailyBudget,
                source.RequestsPerPoll) is not { } lease) return;
        using var timeLimit = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeLimit.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            var batch = await source.FetchAsync(key, day, market.StockWatchlist, timeLimit.Token).ConfigureAwait(false);
            var now = clock.GetUtcNow();
            store.FinishSource(source.Id, lease, now, now + source.Interval, batch.Complete ? "ok" : "partial", batch.Observations);
        }
        catch (Exception ex) when (ex is SourceFailure or HttpRequestException or JsonException or OperationCanceledException)
        {
            var now = clock.GetUtcNow();
            var code = token.IsCancellationRequested ? "stopped" : ex switch
            {
                SourceFailure failure => failure.Code,
                HttpRequestException => "network_error",
                JsonException => "invalid_response",
                _ => "timeout"
            };
            var wait = code switch
            {
                "authentication_failed" => TimeSpan.FromHours(6),
                "stopped" => TimeSpan.FromSeconds(1),
                _ => TimeSpan.FromMinutes(1 << Math.Min((previous?.Failures ?? 0) + 1, 6))
            };
            if (ex is SourceFailure { RetryAfter: { } hint } && hint > wait) wait = hint;
            if (wait > TimeSpan.FromDays(1)) wait = TimeSpan.FromDays(1);
            store.FinishSource(source.Id, lease, now, now + wait, code, []);
        }
    }
}
