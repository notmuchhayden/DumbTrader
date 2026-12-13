using DumbTrader.Models;
using System.Globalization;

namespace DumbTrader.Services;
internal sealed partial class SupervisorResearchData
{
    internal async Task<SupervisorBar[]> HistoricalBarsAsync(SupervisorInstrument item, int interval, DateOnly from, DateOnly to, DateTimeOffset asOf, CancellationToken token)
    {
        if (MarketSessionResolver.Dates(item,from,to) is not { } range) return [];
        if (marketData?.Mode(item,"LAB") == MarketMode.Enabled)
        {
            var result = await marketData.GetBarsAsync(new(item,interval,250000,range),
                new(MarketUse.Prepare,asOf,Lifetime:token),token).ConfigureAwait(false);
            return result.Items.Select(b=>b.ToSupervisor()).ToArray();
        }
        var local = await BarsAsync(item,interval,from,to,asOf,token).ConfigureAwait(false);
        if (archive?.SessionEpoch is not { } epoch || Zone(item) is not { } zone) return local;
        DateOnly LocalDate(DateTimeOffset instant) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, zone).Date);
        if (local.Length >= StrategyEvaluationService.MinimumBars && LocalDate(local[0].ClosedAt) <= from &&
            LocalDate(local[^1].ClosedAt) >= to) return local;
        var remote = await new BackfillCoordinator(archive,TimeProvider.System).ReadAsync(item,interval,from,to,epoch,
            () => archive.SessionEpoch == epoch,()=>true,token).ConfigureAwait(false);
        return local.Concat(remote.Where(b=>b.ClosedUtc<=asOf).Select(b=>b.ToSupervisor()))
            .DistinctBy(b=>b.ClosedAt).OrderBy(b=>b.ClosedAt).ToArray();
    }
}
