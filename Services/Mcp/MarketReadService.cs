using DumbTrader.Mcp;
using DumbTrader.Models;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using System.Globalization;
using System.Text.Json;

namespace DumbTrader.Services;

public sealed partial class MarketReadService(IDbContextFactory<DumbTraderDbContext> factory,
    MarketReadState state, ReadSnapshots snapshots, TimeProvider clock)
{
    private sealed record Instrument(string InstrumentId, string Market, string Exchange, string Symbol,
        string Name, string? Currency, string? MaturityYearMonth, bool Watchlisted,
        string[] StoredIntervals, string[] ReadableIntervals, string[] AuthorableStrategyIntervals);
    private sealed record Bar(string TradingDate, string LocalOpenTime, DateTimeOffset OpenUtc,
        DateTimeOffset CloseUtc, double Open, double High, double Low, double Close, long Volume,
        DateTimeOffset? ReceivedAtUtc, string Source);
    private sealed record Gap(DateTimeOffset FromUtc, DateTimeOffset ToUtc);
    private sealed record BarQuality(string Status, Gap[] Gaps, int MissingIntervalCount, int ExcludedUnconfirmed,
        int ExcludedInvalid, string Availability, string CalendarBasis);
    private sealed record RawBar(string Date, string Time, double Open, double High, double Low, double Close,
        long Volume, DateTime? ReceivedAtUtc, string Source);
    private sealed record BarsResult(Bar[] Bars, BarQuality Quality, string ExchangeTimeZone,
        DateTimeOffset FromUtc, DateTimeOffset ToUtc, DateTimeOffset AsOfUtc, string Source);

    public async Task<object> ExecuteAsync(Guid client, MarketTool tool, JsonElement json, CancellationToken token)
    {
        var args = new MarketReadArguments(tool, json);
        args.Validate();
        if (args.Text("cursor") is { } cursor) return snapshots.Continue(client, tool.Name, cursor);
        var now = clock.GetUtcNow();
        if (tool.Name == "get_status")
        {
            var stock = state.LatestTrade("Stock");
            var future = state.LatestTrade("OFuture");
            return new
            {
                schemaVersion = 1, asOfUtc = now, appOnline = true, brokerConnected = state.Connected,
                stock = new { lastFeedReceivedAtUtc = stock, ageSeconds = Age(now, stock), readableIntervals = new[] { "1d" } },
                overseasFutures = new { lastFeedReceivedAtUtc = future, ageSeconds = Age(now, future),
                    readableIntervals = new[] { "1m", "10m" } },
                source = "local_cache"
            };
        }

        await using var db = await factory.CreateDbContextAsync(token).ConfigureAwait(false);
        db.Database.SetCommandTimeout(3);
        await db.Database.OpenConnectionAsync(token).ConfigureAwait(false);
        await using var readTransaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
        await db.Database.UseTransactionAsync(readTransaction, token).ConfigureAwait(false);
        if (tool.Name == "list_instruments") return await ListAsync(db, client, args, token).ConfigureAwait(false);
        var instrument = await ResolveAsync(db, args.Required("instrumentId"), token).ConfigureAwait(false);
        if (tool.Name == "get_signals") return ReadSignals(instrument, args, now);

        var snapshotOnly = tool.Name == "get_market_snapshot";
        var interval = args.Required("interval");
        if (!instrument.ReadableIntervals.Contains(interval))
            throw new MarketReadException("UNSUPPORTED_INTERVAL", "This interval is unavailable for the instrument's market.");
        var asOf = args.Time("asOfUtc") ?? now;
        if (asOf > now) throw MarketReadArguments.Invalid("asOfUtc cannot be in the future.");
        var maxDays = instrument.Market == "Stock" ? 3660 : 31;
        var end = args.Time("toUtc") ?? asOf;
        var start = args.Time("fromUtc") ?? (end < asOf ? end : asOf).AddDays(-maxDays);
        if (start >= end || start > asOf || end - start > TimeSpan.FromDays(maxDays))
            throw MarketReadArguments.Invalid($"The range must be ordered and cannot exceed {maxDays} days.");
        var limit = snapshotOnly ? 1 : args.Limit();
        var result = await ReadBarsAsync(db, instrument, interval, start, end, asOf, token).ConfigureAwait(false);
        var id = Guid.NewGuid();
        var summary = Summarize(instrument, interval, result);
        var unit = instrument.Market == "Stock" ? "shares" : "contracts";
        var captured = result.Bars.Length == 0 ? null : new CapturedMarketSnapshot(id, instrument.InstrumentId, interval, asOf,
            JsonSerializer.SerializeToElement(new
            {
                result.ExchangeTimeZone, priceCurrency = instrument.Currency, volumeUnit = unit, result.Source,
                bars = result.Bars.TakeLast(12), result.Quality,
                observedLiveSignals = state.ReadSignals(instrument.Market, instrument.Symbol, "live",
                    asOf.AddHours(-2), asOf, 24).Signals.Take(24),
                observedPaperSignals = state.ReadSignals(instrument.Market, instrument.Symbol, "paper",
                    asOf.AddHours(-2), asOf, 24).Signals.Take(24)
            }, BridgeProtocol.Json));

        if (snapshotOnly)
        {
            var cacheTrade = instrument.Market == "OFuture"
                ? await db.OFutureLatestTradeSnapshots.AsNoTracking().Where(row => row.Symbol == instrument.Symbol)
                    .Select(row => new { row.KoreaDate, row.KoreaTradeTime, row.ReceivedAtUtc })
                    .SingleOrDefaultAsync(token).ConfigureAwait(false)
                : null;
            var observation = state.LastTrade(instrument.Market, instrument.Symbol);
            if (observation?.ReceivedAtUtc > asOf) observation = null;
            if (cacheTrade is not null)
            {
                var cachedReceived = MarketReadState.AsUtc(cacheTrade.ReceivedAtUtc);
                if (cachedReceived <= asOf && (observation is null || cachedReceived > observation.ReceivedAtUtc))
                    observation = new(cachedReceived, MarketReadState.KoreaTradeTime(cacheTrade.KoreaDate, cacheTrade.KoreaTradeTime));
            }
            var tradeAt = observation?.TradeAtUtc;
            var received = observation?.ReceivedAtUtc;
            var brokerConnected = state.Connected;
            return snapshots.Add(client, tool.Name, id, 1, 1, (_, _) => new
            {
                schemaVersion = 1, snapshotId = id, instrumentId = instrument.InstrumentId, interval, asOfUtc = asOf,
                result.ExchangeTimeZone, priceCurrency = instrument.Currency, volumeUnit = unit, result.Source,
                latestCompletedBar = result.Bars.LastOrDefault(), lastTradeAtUtc = tradeAt <= asOf ? tradeAt : null,
                lastFeedReceivedAtUtc = received, brokerConnected, feedAgeSeconds = Age(asOf, received),
                result.Quality, result.FromUtc, result.ToUtc
            }, summary, captured);
        }

        // Within a result, return ascending bars. With an implicit start, emit the latest page
        // first and use the cursor to walk earlier pages of the same immutable snapshot.
        var newestFirst = args.Time("fromUtc") is null;
        return snapshots.Add(client, tool.Name, id, result.Bars.Length, limit, (offset, nextCursor) =>
        {
            var count = Math.Min(limit, result.Bars.Length - offset);
            var index = newestFirst ? result.Bars.Length - offset - count : offset;
            return new
            {
                schemaVersion = 1, snapshotId = id, instrumentId = instrument.InstrumentId, interval,
                asOfUtc = asOf, result.FromUtc, result.ToUtc, result.ExchangeTimeZone, priceCurrency = instrument.Currency,
                volumeUnit = unit, result.Source, bars = result.Bars.AsSpan(index, count).ToArray(),
                result.Quality, nextCursor, pageOrder = newestFirst ? "newest_page_first" : "oldest_page_first",
                totalBars = result.Bars.Length
            };
        }, summary, captured);
    }

    private async Task<object> ListAsync(DumbTraderDbContext db, Guid client, MarketReadArguments args, CancellationToken token)
    {
        var market = args.Text("market");
        if (market is not (null or "Stock" or "OFuture")) throw MarketReadArguments.Invalid("Unknown market.");
        var query = args.Text("search")?.Trim() ?? "";
        var watchlistOnly = args.Flag("watchlistOnly");
        var limit = args.Limit();
        var watched = state.StockWatchlist;
        var instruments = new List<Instrument>();
        if (market is null or "Stock")
        {
            var stocks = await db.Stocks.AsNoTracking().Select(row => new { row.shcode, row.hname, row.gubun })
                .ToListAsync(token).ConfigureAwait(false);
            instruments.AddRange(stocks.Where(row => (!watchlistOnly || watched.Contains(row.shcode)) &&
                    Matches(row.shcode, row.hname, query))
                .Select(row => Stock(row.shcode, row.hname, row.gubun, watched.Contains(row.shcode))));
        }
        if (market is null or "OFuture")
        {
            var futures = await db.OFutureContracts.AsNoTracking().Select(row =>
                new { row.Symbol, row.Name, row.ExchangeCode, row.CurrencyCode, row.MaturityYear, row.MaturityMonth })
                .ToListAsync(token).ConfigureAwait(false);
            instruments.AddRange(futures.Where(row => Matches(row.Symbol, row.Name, query))
                .Select(row => Future(row.Symbol, row.Name, row.ExchangeCode, row.CurrencyCode, row.MaturityYear, row.MaturityMonth)));
        }
        var ordered = instruments.OrderBy(item => item.InstrumentId, StringComparer.Ordinal).ToArray();
        var id = Guid.NewGuid();
        return snapshots.Add(client, "list_instruments", id, ordered.Length, limit, (offset, nextCursor) => new
        {
            schemaVersion = 1, snapshotId = id, instruments = ordered.Skip(offset).Take(limit), nextCursor
        });
    }

    private async Task<Instrument> ResolveAsync(DumbTraderDbContext db, string key, CancellationToken token)
    {
        var parts = key.Split('/');
        if (parts.Length == 3 && parts[2].Length is > 0 and <= 40)
        {
            var symbol = parts[0] == "OFuture" ? parts[2].Split('@', 2)[0] : parts[2];
            if (parts[0] == "Stock")
            {
                var row = await db.Stocks.AsNoTracking().Where(row => row.shcode == symbol)
                    .Select(row => new { row.shcode, row.hname, row.gubun }).SingleOrDefaultAsync(token).ConfigureAwait(false);
                if (row is not null && Stock(row.shcode, row.hname, row.gubun, state.StockWatchlist.Contains(symbol)) is { } instrument
                    && instrument.InstrumentId == key) return instrument;
            }
            if (parts[0] == "OFuture")
            {
                var row = await db.OFutureContracts.AsNoTracking().Where(row => row.Symbol == symbol).Select(row =>
                    new { row.Symbol, row.Name, row.ExchangeCode, row.CurrencyCode, row.MaturityYear, row.MaturityMonth })
                    .SingleOrDefaultAsync(token).ConfigureAwait(false);
                if (row is not null && Future(row.Symbol, row.Name, row.ExchangeCode, row.CurrencyCode,
                        row.MaturityYear, row.MaturityMonth) is { } instrument && instrument.InstrumentId == key) return instrument;
            }
        }
        throw new MarketReadException("UNKNOWN_INSTRUMENT", "Use the canonical instrumentId from list_instruments.");
    }

    internal async Task<StrategyInstrument> ResolveStrategyInstrumentAsync(string key, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token).ConfigureAwait(false);
        var instrument = await ResolveAsync(db, key, token).ConfigureAwait(false);
        if (instrument.Market == "Stock")
            return MarketSnapshotBuilder.Stock(await db.Stocks.AsNoTracking().SingleAsync(row => row.shcode == instrument.Symbol, token)
                .ConfigureAwait(false));
        var contract = await db.OFutureContracts.AsNoTracking().SingleAsync(row => row.Symbol == instrument.Symbol, token)
            .ConfigureAwait(false);
        var target = MarketSnapshotBuilder.Instrument(contract);
        if (!double.IsFinite(target.Margin) || target.Margin <= 0 || !double.IsFinite(target.TickSize) ||
            target.TickSize <= 0 || !double.IsFinite(target.TickValue) || target.TickValue <= 0 ||
            string.IsNullOrWhiteSpace(target.Currency))
            throw new MarketReadException("INSTRUMENT_SPEC_MISSING", "선물 계약의 틱 가치·증거금·통화를 확인하세요.");
        return target;
    }

    private static Instrument Stock(string symbol, string name, string group, bool watched)
    {
        var exchange = group == "2" ? "KOSDAQ" : group == "1" ? "KOSPI" : "KRX";
        return new($"Stock/{exchange}/{symbol}", "Stock", exchange, symbol, name, "KRW", null, watched,
            ["1d", "1m"], ["1d"], ["1d"]);
    }

    internal static string InstrumentId(StockInfo stock) =>
        Stock(stock.shcode, stock.hname, stock.gubun, watched: true).InstrumentId;

    internal static string InstrumentId(OFutureContract contract) => Future(contract.Symbol, contract.Name,
        contract.ExchangeCode, contract.CurrencyCode, contract.MaturityYear, contract.MaturityMonth).InstrumentId;

    internal static string? FormatContractMonth(string year, string month) =>
        int.TryParse(year.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var y) &&
        y is >= 1990 and <= 2099 && TryParseContractMonthNumber(month, out var m)
            ? FormattableString.Invariant($"{y:D4}-{m:D2}")
            : null;

    internal static bool TryParseContractMonthNumber(string month, out int number)
    {
        var normalized = month.Trim().ToUpperInvariant();
        if (int.TryParse(normalized, NumberStyles.Integer, CultureInfo.InvariantCulture, out number) && number is >= 1 and <= 12)
            return true;
        number = normalized switch
        {
            "F" => 1,
            "G" => 2,
            "H" => 3,
            "J" => 4,
            "K" => 5,
            "M" => 6,
            "N" => 7,
            "Q" => 8,
            "U" => 9,
            "V" => 10,
            "X" => 11,
            "Z" => 12,
            _ => 0
        };
        return number != 0;
    }

    private static Instrument Future(string symbol, string name, string exchange, string currency, string year, string month)
    {
        exchange = string.IsNullOrWhiteSpace(exchange) ? "UNKNOWN" : exchange.Trim().ToUpperInvariant();
        var maturity = FormatContractMonth(year, month);
        var contractId = maturity is null ? symbol : $"{symbol}@{maturity}";
        return new($"OFuture/{exchange}/{contractId}", "OFuture", exchange, symbol, name,
            string.IsNullOrWhiteSpace(currency) ? null : currency, maturity, true, ["1d", "1m", "10m"], ["1m", "10m"], ["1d", "1m", "10m"]);
    }

    private object ReadSignals(Instrument instrument, MarketReadArguments args, DateTimeOffset now)
    {
        var mode = args.Text("mode") ?? "live";
        if (mode is not ("live" or "paper" or "shadow" or "simulation"))
            throw MarketReadArguments.Invalid("Unknown execution mode.");
        var from = args.Time("fromUtc") ?? now.AddDays(-1);
        var to = args.Time("toUtc") ?? now;
        if (from >= to) throw MarketReadArguments.Invalid("fromUtc must precede toUtc.");
        var limit = args.Limit();
        var supported = mode == "live" || (mode == "paper" && instrument.Market == "OFuture");
        var coverage = state.ReadSignals(instrument.Market, instrument.Symbol, mode, from, to > now ? now : to, limit);
        return new
        {
            schemaVersion = 1, instrument.InstrumentId, mode, fromUtc = from, toUtc = to, asOfUtc = now,
            recording = supported ? "observed_app_session_only" : "not_collected",
            recordedFromUtc = supported ? coverage.CoverageStart : (DateTimeOffset?)null,
            coveredThroughUtc = supported ? now : (DateTimeOffset?)null,
            partial = !supported || from < coverage.CoverageStart || to > now,
            truncated = coverage.Signals.Length > limit,
            signals = coverage.Signals.Take(limit).OrderBy(row => row.ObservedAtUtc)
        };
    }

    private static bool Matches(string symbol, string name, string query) =>
        symbol.Contains(query, StringComparison.OrdinalIgnoreCase) || name.Contains(query, StringComparison.OrdinalIgnoreCase);

    private static long? Age(DateTimeOffset now, DateTimeOffset? received) =>
        received.HasValue ? (long)Math.Max(0, (now - received.Value).TotalSeconds) : null;

    private static string Summarize(Instrument instrument, string interval, BarsResult result)
    {
        var latest = result.Bars.LastOrDefault();
        return latest is null
            ? $"{instrument.Symbol} · {interval} · 완성봉 0건 · {result.AsOfUtc:u}"
            : string.Create(CultureInfo.InvariantCulture,
                $"{instrument.Symbol} · {interval} · {latest.TradingDate} {latest.LocalOpenTime} ({result.ExchangeTimeZone}) · 시가 {latest.Open} · 고가 {latest.High} · 저가 {latest.Low} · 종가 {latest.Close} · 거래량 {latest.Volume} · 기준 {result.AsOfUtc:u}");
    }
}
