using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace DumbTrader.Services;

internal sealed record StoredChart(int Minutes, MonitoringBar[] Bars);
internal sealed record MonitoringFrame(int Minutes, MonitoringSnapshot Tape, MonitoringResearchSnapshot? Research);

// The analysis thread only sees immutable, already received data. Never start a TR or
// reach into a view while the supervisor is committing a plan.
internal sealed class MonitoringData(MonitoringTape tape, MonitoringResearch? research = null,
    IDbContextFactory<DumbTraderDbContext>? factory = null)
{
    private readonly ConcurrentDictionary<string, MonitoringResearchSnapshot> _latest = new();
    private readonly ConcurrentDictionary<string, MonitoringResearchSnapshot> _previous = new();

    // Display history is never returned to Capture or to the analyst.
    private readonly ConcurrentDictionary<(string Id, int Minutes), (long? Epoch, MonitoringResearchSnapshot Snapshot)> _charts = new();

    internal MonitoringTape Tape => tape;

    internal async Task<StoredChart?> StoredChartAsync(SupervisorInstrument item, int minutes, DateTimeOffset now,
        CancellationToken token)
    {
        if (factory == null) return null;
        var bars = await MonitoringHistory.ReadAsync(factory, item, minutes, now, token).ConfigureAwait(false);
        if (bars.Length > 0) return new(minutes, bars);
        if (minutes == 1440) return null;
        var daily = await MonitoringHistory.ReadAsync(factory, item, 1440, now, token).ConfigureAwait(false);
        return daily.Length == 0 ? null : new(1440, daily);
    }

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
        var epoch = research.SessionEpoch;
        var key = (item.Id, minutes);
        var previous = _charts.TryGetValue(key, out var cached) && epoch == cached.Epoch ? cached.Snapshot : null;
        void Apply(MonitoringResearchSnapshot snapshot)
        {
            if (token.IsCancellationRequested || research.SessionEpoch != epoch || snapshot.InstrumentId != item.Id || snapshot.IntervalMinutes != minutes)
                return;
            _charts[key] = (epoch, PreserveSeries(snapshot, previous));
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

    // A new refresh reports progressively. A quote or a quota warning must not erase
    // already received chart series. Keep each source's original receipt time.
    internal static MonitoringResearchSnapshot PreserveSeries(MonitoringResearchSnapshot next,
        MonitoringResearchSnapshot? prior)
    {
        if (prior?.ReceivedAtUtc is not { } received || prior.InstrumentId != next.InstrumentId ||
            prior.IntervalMinutes != next.IntervalMinutes || next.ReceivedAtUtc is { } at &&
            MarketTime.KoreaDay(at) != MarketTime.KoreaDay(received)) return next;

        var retained = new HashSet<string>();
        T[] Keep<T>(T[] current, T[] previous, string code)
        {
            if (current.Length != 0 || previous.Length == 0) return current;
            retained.Add(code);
            return previous;
        }
        var barsCode = (next.InstrumentId.StartsWith("Stock/", StringComparison.Ordinal), next.IntervalMinutes) switch
        {
            (true, 1440) => "t8410", (true, _) => "t8412", (false, 1440) => "o3108", _ => "o3103"
        };
        var merged = next with
        {
            Bars = Keep(next.Bars, prior.Bars, barsCode),
            Index = Keep(next.Index, prior.Index, "t8409"),
            Program = Keep(next.Program, prior.Program, "t1637"),
            TradeFlow = Keep(next.TradeFlow, prior.TradeFlow, "t1302"),
            TradeStrength = Keep(next.TradeStrength, prior.TradeStrength, "t1302")
        };
        if (retained.Count == 0) return next;
        var sources = prior.Sources.Where(s => retained.Contains(s.TrCode) && s.ReceivedAtUtc != null)
            .GroupBy(s => s.TrCode).Select(g => g.Last() with { Reason = "이전 조회" });
        return merged with
        {
            Status = next.Status + " · 이전 조회값 유지",
            ReceivedAtUtc = next.ReceivedAtUtc ?? received,
            Sources = [.. next.Sources, .. sources]
        };
    }

    internal MonitoringFrame Read(SupervisorInstrument item, int minutes, DateTimeOffset? cutoff = null)
    {
        if (cutoff == null)
        {
            var chart = _charts.TryGetValue((item.Id, minutes), out var cached) && cached.Epoch == research?.SessionEpoch
                ? cached.Snapshot : null;
            return new(minutes, tape.Read(item, minutes), chart);
        }
        _latest.TryGetValue(item.Id, out var snapshot);
        if (snapshot?.ReceivedAtUtc > cutoff)
            _previous.TryGetValue(item.Id, out snapshot);
        if (snapshot?.IntervalMinutes != minutes || !Known(snapshot, item.Id, cutoff.Value))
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
