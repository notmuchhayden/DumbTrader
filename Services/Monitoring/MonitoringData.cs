using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace DumbTrader.Services;

internal sealed record MonitoringFrame(int Minutes, MonitoringSnapshot Tape, MonitoringResearchSnapshot? Research);

// The analysis thread only sees immutable, already received data. Never start a TR or
// reach into a view while the supervisor is committing a plan.
internal sealed class MonitoringData(MonitoringTape tape, MonitoringResearch? research = null,
    IDbContextFactory<DumbTraderDbContext>? factory = null)
{
    private readonly ConcurrentDictionary<string, MonitoringResearchSnapshot> _latest = new();
    private readonly ConcurrentDictionary<string, MonitoringResearchSnapshot> _previous = new();

    internal MonitoringTape Tape => tape;

    internal Task<string> AuctionAsync(SupervisorInstrument item, CancellationToken token) =>
        research?.AuctionAsync(item, token) ?? Task.FromResult("Xing 미연결");

    internal async Task<SupervisorInstrument[]> CatalogAsync(CancellationToken token)
    {
        if (factory is null) return [];
        await using var db = await factory.CreateDbContextAsync(token).ConfigureAwait(false);
        var stocks = await db.Stocks.AsNoTracking().ToArrayAsync(token).ConfigureAwait(false);
        var watch = await db.OFutureContracts.AsNoTracking().ToArrayAsync(token).ConfigureAwait(false);
        var master = await db.OFutureMasterContracts.AsNoTracking().ToArrayAsync(token).ConfigureAwait(false);
        return stocks.Where(x => x.shcode is { Length: 6 }).Select(x =>
        {
            var id = MarketReadService.InstrumentId(x);
            return new SupervisorInstrument(id, "Stock", x.shcode, x.hname, id.Split('/')[1], null)
                { Currency = "KRW", IsEtf = x.etfgubun == "1" };
        }).Concat(watch.Concat(master.Select(x => x.ToContract()))
            .Select(x => XingSupervisorBroker.FutureInstrument(x)).OfType<SupervisorInstrument>())
            .DistinctBy(x => x.Id).OrderBy(x => x.Name).ThenBy(x => x.ContractMonth).ToArray();
    }

    private sealed class ProgressSink(Action<MonitoringResearchSnapshot> report) : IProgress<MonitoringResearchSnapshot>
    {
        public void Report(MonitoringResearchSnapshot value) => report(value);
    }

    internal async Task QueryAsync(SupervisorInstrument item, int minutes, CancellationToken token, string? sectorCode = null)
    {
        if (research is null) return;
        void Apply(MonitoringResearchSnapshot snapshot)
        {
            if (token.IsCancellationRequested || snapshot.InstrumentId != item.Id || snapshot.IntervalMinutes != minutes)
                return;
            if (snapshot.SessionOpenedUtc is { } start && snapshot.SessionClosedUtc is { } end && end > start)
                tape.SetSession(item, start, end);
            if (_latest.TryGetValue(item.Id, out var prior) && prior.IntervalMinutes == minutes &&
                prior.ReceivedAtUtc.HasValue)
            {
                if (snapshot.ReceivedAtUtc == null)
                    snapshot = prior with { Status = $"{snapshot.Status} · 이전 조회값 유지" };
                else if (prior.ReceivedAtUtc < snapshot.ReceivedAtUtc)
                    _previous[item.Id] = prior;
            }
            if (!token.IsCancellationRequested) _latest[item.Id] = snapshot;
        }
        var result = await research.ReadAsync(item, minutes, token, new ProgressSink(Apply), sectorCode);
        Apply(result);
    }

    internal MonitoringFrame Read(SupervisorInstrument item, int minutes, DateTimeOffset? cutoff = null)
    {
        _latest.TryGetValue(item.Id, out var snapshot);
        if (cutoff.HasValue && snapshot?.ReceivedAtUtc > cutoff)
            _previous.TryGetValue(item.Id, out snapshot);
        if (snapshot?.IntervalMinutes != minutes || cutoff.HasValue && !Known(snapshot, item.Id, cutoff.Value))
            snapshot = null;
        return new(minutes, tape.Read(item, minutes, cutoff), snapshot);
    }

    internal string? Capture(SupervisorInstrument item, DateTimeOffset cutoff)
    {
        var minutes = _latest.TryGetValue(item.Id, out var current) ? current.IntervalMinutes : 1;
        var frame = Read(item, minutes, cutoff);
        return frame.Research is null && frame.Tape.Latest is null && frame.Tape.Book is null
            ? null : JsonSerializer.Serialize(frame);
    }

    private static bool Known(MonitoringResearchSnapshot r, string id, DateTimeOffset cutoff) =>
        r.InstrumentId == id && r.ReceivedAtUtc <= cutoff && !(r.BookReceivedAtUtc > cutoff) &&
        !(r.BookAsOfUtc > cutoff) && r.Sources.All(s => !(s.ReceivedAtUtc > cutoff)) &&
        r.Sectors.All(s => !(s.ReceivedAtUtc > cutoff)) && r.Bars.All(b => b.AtUtc <= cutoff) &&
        new[] { r.Program, r.InvestorForeign, r.InvestorInstitution, r.Index, r.Breadth,
            r.RelativeStrength, r.TradeFlow, r.TradeStrength, r.InvestorIndividual, r.Arbitrage, r.NonArbitrage }
            .All(series => series.All(p => p.AtUtc <= cutoff && !(p.ReceivedAtUtc > cutoff)));

    internal static MonitoringFrame Replay(MonitoringDecision decision, string? json)
    {
        if (json is not null)
        {
            try
            {
                if (JsonSerializer.Deserialize<MonitoringFrame>(json) is { Tape: not null } frame &&
                    frame.Minutes is 1 or 5 or 10 or 1440 &&
                    frame.Tape.Candles.All(c => c.ReceivedAtUtc <= decision.DataCutoffUtc && c.AtUtc <= decision.DataCutoffUtc) &&
                    frame.Tape.Books.All(b => b.ReceivedAtUtc <= decision.DataCutoffUtc && !(b.AtUtc > decision.DataCutoffUtc)))
                    return frame.Research is { } r && !Known(r, decision.InstrumentId, decision.DataCutoffUtc)
                        ? frame with { Research = null } : frame;
            }
            catch (JsonException) { }
        }
        // An analyst can publish a watch on an item that was never on screen.
        var interval = decision.Evidence.Where(e => e.InstrumentId == decision.Instrument.Id)
            .SelectMany(e => e.Observations).FirstOrDefault(o => o.Field == "close")?.IntervalMinutes;
        return new(interval is 1 or 5 or 10 or 1440 ? interval.Value : 1, new(), null);
    }
}
