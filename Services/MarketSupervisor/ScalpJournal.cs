using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace DumbTrader.Services;

internal sealed record ScalpFill(DateTimeOffset At, decimal Price, long Quantity, string Number, string Execution);

internal sealed record ScalpSignal(string Id, string Account, string Market, string Instrument, string Label,
    string Strategy, DateTimeOffset At, int Direction, decimal Price, decimal Bid, decimal Ask,
    string Currency, decimal Tick, decimal TickValue, string Outcome)
{
    public double? AccountCheckMs { get; init; }
    public bool? ReusedBalance { get; init; }
    public double? BookWaitMs { get; init; }
}

internal sealed record ScalpTrade(ScalpSignal Signal, SupervisorSubmission[] Orders);

internal sealed partial class SupervisorStore
{
    private long _scalpVersion;
    internal long ScalpVersion => Interlocked.Read(ref _scalpVersion);

    // The tape writer can finish after the order worker. Never overwrite a completed check.
    private static void WriteScalp(SqliteConnection db, SqliteTransaction tx, ScalpSignal entry, bool final)
    {
        using var command = Sql(db, """
            INSERT INTO SupervisorScalpSignals(Account,Id,At,Body) VALUES($a,$id,$at,$b)
            ON CONFLICT(Account,Id) DO UPDATE SET Body=excluded.Body WHERE $final=1
            """, ("$a",entry.Account),("$id",entry.Id),("$at",entry.At.UtcTicks),
            ("$b",JsonSerializer.Serialize(entry)),("$final",final ? 1 : 0));
        command.Transaction = tx;
        command.ExecuteNonQuery();
    }

    // Persist reporting evidence separately. It must never replace SC1 or change trading state.
    internal void SaveScalpAmounts(SupervisorAccountState state)
    {
        if (state.Account.Market != "Stock" || state.Incomplete || state.TradeDay == default ||
            !state.Orders.Any(o=>o.ExecutionAmount > 0)) return;
        using var db = Open();
        foreach (var row in state.Orders.Where(o=>o.ExecutionAmount > 0))
        {
            if (row.Symbol.Length != 6 || !row.Symbol.All(char.IsAsciiLetterOrDigit)) continue;
            using var command = Sql(db, """
                INSERT OR IGNORE INTO SupervisorScalpAmounts(Account,Instrument,Bar,Number,Quantity,Amount)
                SELECT Account,Instrument,Bar,$number,$qty,$amount FROM SupervisorOrders
                WHERE Account=$a AND Instrument LIKE 'Stock/%' AND substr(Instrument,-7)='/' || $symbol
                  AND json_extract(Body,'$.ScalpTradeId') IS NOT NULL
                  AND json_extract(Body,'$.TradingDay')=$day
                  AND json_extract(Body,'$.State')='reconciled'
                  AND ltrim(json_extract(Body,'$.BrokerNumber'),'0')=$number
                  AND json_extract(Body,'$.Order.Side')=$side
                  AND json_extract(Body,'$.Order.Quantity')=$qty
                  AND json_extract(Body,'$.ReportedFilled')=$qty
                  AND json_extract(Body,'$.Filled')<$qty
                  AND json_array_length(Body,'$.PriorNumbers')=0
                """, ("$a",state.Account.Key),("$symbol",row.Symbol),("$number",row.Number),
                ("$day",state.TradeDay.ToString("yyyyMMdd",System.Globalization.CultureInfo.InvariantCulture)),
                ("$side",(int)row.Side),("$qty",row.Executed),("$amount",row.ExecutionAmount!.Value));
            if (command.ExecuteNonQuery()>0) Interlocked.Increment(ref _scalpVersion);
        }
    }

    // Only read the selected accounts. No raw market tape, account credentials or broker requests.
    internal ScalpTrade[] ReadScalps(IEnumerable<SupervisorAccount> accounts)
    {
        using var db = Open();
        var trades = new List<ScalpTrade>();
        foreach (var account in accounts)
        {
            using var query = Sql(db, """
                WITH recent AS (
                    SELECT Id,At,Body FROM SupervisorScalpSignals WHERE Account=$a ORDER BY At DESC LIMIT 500
                )
                SELECT s.Body,o.Body,m.Amount FROM recent s LEFT JOIN SupervisorOrders o
                  ON o.Account=$a AND json_extract(o.Body,'$.ScalpTradeId')=s.Id
                    AND o.Instrument=json_extract(s.Body,'$.Instrument')
                LEFT JOIN SupervisorScalpAmounts m ON m.Account=o.Account AND m.Instrument=o.Instrument AND m.Bar=o.Bar
                    AND m.Number=ltrim(json_extract(o.Body,'$.BrokerNumber'),'0')
                    AND m.Quantity=json_extract(o.Body,'$.ReportedFilled')
                ORDER BY s.At DESC,s.Id,o.Bar
                """, ("$a",account.Key));
            using var reader = query.ExecuteReader();
            ScalpSignal? signal = null;
            var orders = new List<SupervisorSubmission>();
            while (reader.Read())
            {
                var next = JsonSerializer.Deserialize<ScalpSignal>(reader.GetString(0))!;
                if (signal != null && signal.Id != next.Id)
                {
                    trades.Add(new(signal, orders.ToArray()));
                    orders.Clear();
                }
                signal = next;
                if (!reader.IsDBNull(1)) orders.Add(JsonSerializer.Deserialize<SupervisorSubmission>(reader.GetString(1))!
                    with { JournalAmount = reader.IsDBNull(2) ? null : reader.GetInt64(2) });
            }
            if (signal != null) trades.Add(new(signal,orders.ToArray()));
        }
        return trades.OrderByDescending(t=>t.Signal.At).ToArray();
    }
}

internal sealed partial class MarketSupervisor
{
    internal (SupervisorAccount[] Accounts,long Version) ScalpScope
    {
        get
        {
            var config = Volatile.Read(ref _settings);
            return (IsCurrent(config) ? config.Accounts : Array.Empty<SupervisorAccount>(), _store.ScalpVersion);
        }
    }
}
