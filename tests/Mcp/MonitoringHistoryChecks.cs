using System.Globalization;
using DumbTrader.Models;
using DumbTrader.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

internal static class MonitoringHistoryChecks
{
    private sealed class Factory(SqliteConnection connection) : IDbContextFactory<DumbTraderDbContext>
    {
        public DumbTraderDbContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<DumbTraderDbContext>().UseSqlite(connection).Options);
    }

    internal static void Run()
    {
        static void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException("Monitoring history: " + message);
        }

        var saturday = new DateTimeOffset(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
        var stock = new SupervisorInstrument("Stock/KOSPI/123456", "Stock", "123456", "가상전자", "KOSPI", null);
        var contract = new OFutureContract { Symbol = "TESTH27", ExchangeCode = "CME", MaturityYear = "2027", MaturityMonth = "03" };
        var future = XingSupervisorBroker.FutureInstrument(contract)!;
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var factory = new Factory(connection);
        using var tape = new MonitoringTape();
        var data = new MonitoringData(tape, factory: factory);
        StoredChart? Load() => data.StoredChartAsync(stock, 1, saturday, CancellationToken.None).GetAwaiter().GetResult();
        using (var db = factory.CreateDbContext())
        {
            db.Database.EnsureCreated();
            db.Stocks.Add(new StockInfo { shcode = stock.Symbol, gubun = "1" });
            db.OFutureContracts.Add(contract);
            db.SaveChanges();
            Check(Read(stock, 1).Length == 0, "empty cache");
            db.StockChartDatas.Add(new() { shcode = stock.Symbol, date = "20261211", open = 100, high = 110, low = 99, close = 109 });
            db.StockChartDatas.Add(new() { shcode = stock.Symbol, date = "20261210", open = 100, high = 101, low = 99, close = 109 });
            db.SaveChanges();
            Check(Load() is { Minutes: 1440, Bars: [{ Close: 109 }] } && data.Capture(stock, saturday) == null,
                "daily fallback for an empty intraday cache is display only");
            foreach (var i in Enumerable.Range(0, 96))
            {
                var time = new TimeOnly(9, 0).AddMinutes(i).ToString("HHmm", CultureInfo.InvariantCulture);
                db.StockMinuteBars.Add(new(stock.Symbol, "20261211", time, 100, 102, 99, 101, 5, true));
            }
            db.OFutureMinuteBars.Add(new() { Symbol = contract.Symbol, IntervalMinutes = 1, TradeDate = "20261211",
                TradeTime = "090000", Open = 40, High = 43, Low = 38, Close = 42, Volume = 9, ReceivedAtUtc = saturday.UtcDateTime });
            db.OFutureDailyBars.Add(new() { Symbol = contract.Symbol, TradeDate = "20261211",
                Open = 41, High = 44, Low = 36, Close = 42, Volume = 90, ReceivedAtUtc = saturday.UtcDateTime });
            db.SaveChanges();
        }

        MonitoringBar[] Read(SupervisorInstrument item, int minutes, DateTimeOffset? at = null) =>
            MonitoringHistory.ReadAsync(factory, item, minutes, at ?? saturday, CancellationToken.None).GetAwaiter().GetResult();

        Check(Load() is { Minutes: 1, Bars.Length: 90 }, "intraday history takes precedence");
        var bars = Read(stock, 1);
        Check(bars.Length == 90 && bars[0].AtUtc < bars[^1].AtUtc &&
            bars[^1].AtUtc == new DateTimeOffset(2026, 12, 11, 1, 36, 0, TimeSpan.Zero),
            "most recent 90 completed minutes in time order");
        var five = Read(stock, 5);
        Check(five.Length == 19 && five[^1].Volume == 25 &&
            Read(stock, 10).Length == 9, "aggregate complete buckets only");
        Check(Read(stock, 1440) is [{ Close: 109 }] && Read(stock, 1440, saturday.AddDays(-1)).Length == 0,
            "prior daily close without legacy receipt, no unconfirmed same-day or malformed bar");
        var minute = Read(future, 1);
        Check(minute is [{ Volume: 9 }] && minute[0].AtUtc == new DateTimeOffset(2026, 12, 11, 15, 1, 0, TimeSpan.Zero) &&
            Read(future, 1440) is [{ Volume: 90 }], "exchange time and daily date");
        Check(Read(future, 1, saturday.AddMinutes(-1)).Length == 0 &&
            Read(future with { ContractMonth = "2027-06", Id = "OFuture/CME/TESTH27@2027-06" }, 1).Length == 0,
            "exclude late receipts and mismatched contracts");
    }
}
