using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace DumbTrader.Services;

internal sealed partial class SupervisorStore
{
    // A delayed entry fill can arrive after the exit has already been reserved.
    internal SupervisorSubmission? NoticeOrder(string account, string instrument, ExecutionNotice notice)
    {
        var incoming = notice.Number.TrimStart('0');
        var prior = notice.Original.TrimStart('0');
        if (incoming.Length == 0) return null;
        using var db = Open();
        using var command = Sql(db, """
            SELECT Body FROM SupervisorOrders WHERE Account=$a AND Instrument=$i
            AND (json_extract(Body,'$.TradingDay')=$d OR json_extract(Body,'$.TradingDay') IS NULL)
            ORDER BY Bar DESC
            """, ("$a",account),("$i",instrument),("$d",notice.Date));
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            var order = JsonSerializer.Deserialize<SupervisorSubmission>(rows.GetString(0))!;
            var number = order.BrokerNumber?.TrimStart('0');
            if (string.IsNullOrEmpty(number)) continue;
            if (order.TradingDay == null && notice.Market == "Stock" &&
                order.At.ToOffset(TimeSpan.FromHours(9)).ToString("yyyyMMdd") != notice.Date) continue;
            if ((notice.Market == "Stock" || notice.Code == "TC3") && notice.Side is "1" or "2" &&
                (notice.Side == "2") != (order.Order.Side == DumbTrader.Models.SupervisorOrderSide.Buy)) continue;
            if (number == incoming || number == prior || order.PriorNumbers.Contains(incoming)) return order;
        }
        return null;
    }

    internal bool ApplyNotice(SupervisorSubmission original, ExecutionNotice notice)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var read = Sql(db, "SELECT Body FROM SupervisorOrders WHERE Account=$a AND Instrument=$i AND Bar=$b",
            ("$a",original.AccountKey),("$i",original.InstrumentId),("$b",original.Bar));
        read.Transaction = tx;
        if (read.ExecuteScalar() is not string body) return false;
        var order = JsonSerializer.Deserialize<SupervisorSubmission>(body)!;
        static string Canonical(string? n) => n?.TrimStart('0') ?? "";
        var number = Canonical(order.BrokerNumber);
        var incoming = Canonical(notice.Number);
        if (notice.Date.Length != 8 || !notice.Date.All(char.IsAsciiDigit) || incoming.Length == 0 ||
            order.TradingDay is { Length: 8 } day && day != notice.Date) return false;
        var prior = Canonical(notice.Original);
        if (number.Length == 0 || number != incoming && number != prior &&
            !order.PriorNumbers.Contains(incoming)) return false;
        var fill = notice.Code is "SC1" or "TC3";
        if (fill && (notice.Quantity <= 0 || notice.Price <= 0 || Canonical(notice.Execution).Length == 0))
            return false;
        var id = string.Join("/",notice.Date, notice.Code, incoming, Canonical(notice.Execution),notice.Rejected);
        using var mark = Sql(db, "INSERT OR IGNORE INTO SupervisorExecutions VALUES($a,$i,$x)",
            ("$a",original.AccountKey),("$i",original.InstrumentId),("$x",id));
        mark.Transaction = tx;
        if (mark.ExecuteNonQuery() == 0) return false;
        var total = checked(order.Filled + (fill ? notice.Quantity : 0));
        if (total > order.Order.Quantity) return false;
        var replace = notice.Code == "SC2" && !notice.Rejected && number == prior && number != incoming;
        var state = total == order.Order.Quantity ? "reconciled" :
            order.State is "cancelled" or "reconciled" ? order.State :
            notice.Code == "SC3" ? "cancelled" :
            notice.Rejected && prior.Length == 0 && number == incoming && total == 0 ? "rejected" : order.State;
        var next = order with
        {
            ExitAmount = fill && !order.Opening && notice.Code=="SC1"
                ? order.ExitAmount+notice.Quantity*notice.Price : order.ExitAmount,
            ExitAt = fill && !order.Opening && notice.Code=="SC1" && (order.ExitAt==null || notice.At>order.ExitAt)
                ? notice.At : order.ExitAt,
            ScalpFills = fill && order.ScalpTradeId != null
                ? [..order.ScalpFills, new(notice.At, notice.Price, notice.Quantity, incoming, notice.Execution)]
                : order.ScalpFills,
            LastOrderIssue = notice.Rejected ? notice.RejectionReason ?? $"{notice.Code} 주문 거부" : order.LastOrderIssue,
            Filled = total, State = state, FirstFill = order.FirstFill ?? (fill ? notice.At : null),
            TradingDay = order.TradingDay ?? notice.Date,
            PriorNumbers = replace ? [..order.PriorNumbers,number] : order.PriorNumbers,
            BrokerNumber = replace ? notice.Number : order.BrokerNumber
        };
        using var save = Sql(db,"UPDATE SupervisorOrders SET Body=$body WHERE Account=$a AND Instrument=$i AND Bar=$b",
            ("$body",JsonSerializer.Serialize(next)),("$a",order.AccountKey),("$i",order.InstrumentId),("$b",order.Bar));
        save.Transaction = tx;
        save.ExecuteNonQuery();
        tx.Commit();
        if (order.ScalpTradeId != null) Interlocked.Increment(ref _scalpVersion);
        return true;
    }

    internal void SaveSamples(IReadOnlyList<RecordedTick> rows)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        foreach (var rule in rows.DistinctBy(r=>r.RuleHash))
        {
            if (rule.RuleHash == null || rule.RuleSource == null) continue;
            using var save = Sql(db,"INSERT OR IGNORE INTO SupervisorTapeRules VALUES($hash,$source)",
                ("$hash",rule.RuleHash),("$source",rule.RuleSource));
            save.Transaction = tx;
            save.ExecuteNonQuery();
        }
        using var insert = Sql(db, "INSERT INTO SupervisorTape(Instrument,Body) VALUES($i,$b)");
        insert.Transaction = tx;
        var item = insert.Parameters.Add("$i",SqliteType.Text);
        var body = insert.Parameters.Add("$b",SqliteType.Text);
        foreach (var row in rows)
        {
            if (row.Entry is { } entry) WriteScalp(db,tx,entry,final:false);
            item.Value = row.Instrument;
            body.Value = JsonSerializer.Serialize(row);
            insert.ExecuteNonQuery();
        }
        using var trim = Sql(db,"DELETE FROM SupervisorTape WHERE Seq <= (SELECT MAX(Seq) - 20000 FROM SupervisorTape)");
        trim.Transaction = tx;
        trim.ExecuteNonQuery();
        tx.Commit();
        if (rows.Any(r=>r.Entry != null)) Interlocked.Increment(ref _scalpVersion);
    }

    internal void SaveSignalCheck(SignalCheck check, ScalpSignal? entry = null)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var command = Sql(db, """
            INSERT INTO SupervisorSignalChecks(Body) VALUES($body);
            DELETE FROM SupervisorSignalChecks WHERE Seq <= (SELECT MAX(Seq)-4096 FROM SupervisorSignalChecks);
            """, ("$body",JsonSerializer.Serialize(check)));
        command.Transaction = tx;
        command.ExecuteNonQuery();
        if (entry != null) WriteScalp(db,tx,entry,final:true);
        tx.Commit();
        if (entry != null) Interlocked.Increment(ref _scalpVersion);
    }

    internal SignalCheck[] ReadSignalChecks()
    {
        using var db = Open();
        using var cmd = Sql(db,"SELECT Body FROM SupervisorSignalChecks ORDER BY Seq");
        using var reader = cmd.ExecuteReader();
        var rows = new List<SignalCheck>();
        while (reader.Read()) rows.Add(JsonSerializer.Deserialize<SignalCheck>(reader.GetString(0))!);
        return rows.ToArray();
    }

    internal RecordedTick[] ReadSamples(string? instrument = null)
    {
        using var db = Open();
        var rules = new Dictionary<string,string>();
        using (var catalog = Sql(db,"SELECT Hash,Source FROM SupervisorTapeRules"))
        using (var sources = catalog.ExecuteReader())
            while (sources.Read()) rules[sources.GetString(0)] = sources.GetString(1);
        using var cmd = instrument == null ? Sql(db,"SELECT Body FROM SupervisorTape ORDER BY Seq") :
            Sql(db,"SELECT Body FROM SupervisorTape WHERE Instrument=$id ORDER BY Seq",("$id",instrument));
        using var reader = cmd.ExecuteReader();
        var result = new List<RecordedTick>();
        while (reader.Read())
        {
            var row = JsonSerializer.Deserialize<RecordedTick>(reader.GetString(0))!;
            result.Add(row with { RuleSource = rules.GetValueOrDefault(row.RuleHash ?? "") });
        }
        return result.ToArray();
    }
}
