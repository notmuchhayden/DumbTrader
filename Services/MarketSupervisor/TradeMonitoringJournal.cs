using System.Text.Json;

namespace DumbTrader.Services;

internal sealed record TradeOrderRow(SupervisorSubmission Order, string Horizon)
{
    public string When => TimeZoneInfo.ConvertTime(Order.At, MarketTime.Seoul).ToString("MM/dd HH:mm:ss");
    public string Period => Horizon switch { "Day" => "데이트레이딩", "Swing" => "스윙", _ => "미분류" };
    public string Target => $"{Order.StrategyId ?? "전략 미상"} · {Order.InstrumentId}";
    public string Result => $"{(Order.Opening ? "진입" : "청산")} · {Order.Order.Side} {Order.Order.Quantity} @ {Order.Order.LimitPrice} · {Order.State} · 체결 {Order.KnownFilled}";
    public string Details => $"{When} · {Period}\n{Target}\n{Result}\n주문번호 {Order.BrokerNumber ?? "미확인"}";
}

internal sealed partial class SupervisorStore
{
    internal TradeOrderRow[] ReadTradeOrders(IEnumerable<SupervisorAccount> accounts)
    {
        using var db = Open();
        var rows = new List<TradeOrderRow>();
        foreach (var account in accounts)
        {
            using var query = Sql(db, """
                SELECT Body FROM SupervisorOrders WHERE Account=$a
                  AND json_extract(Body,'$.ScalpTradeId') IS NULL
                ORDER BY At DESC LIMIT 500
                """, ("$a", account.Key));
            using var reader = query.ExecuteReader();
            while (reader.Read())
            {
                var order = JsonSerializer.Deserialize<SupervisorSubmission>(reader.GetString(0));
                if (order != null) rows.Add(new(order, order.Horizon ?? "Unknown"));
            }
        }
        return rows.OrderByDescending(r => r.Order.At).ToArray();
    }
}
