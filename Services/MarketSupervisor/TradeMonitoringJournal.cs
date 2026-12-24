using System.Text.Json;

namespace DumbTrader.Services;

internal sealed record TradeOrderRow(SupervisorSubmission Order, string Horizon, DateTimeOffset ReservedAt)
{
    private static string SeoulTime(DateTimeOffset at) => TimeZoneInfo.ConvertTime(at, MarketTime.Seoul).ToString("MM/dd HH:mm:ss");
    public string When => SeoulTime(ReservedAt);
    public string Period => Order.AutoSessions is >1 ? $"자동 · 스윙 {Order.AutoSessions}거래일" :
        Order.AutoSessions==1 ? "자동 · 당일" : Horizon switch { "Day" => "데이트레이딩", "Swing" => "스윙", _ => "미분류" };
    public string Target => $"{Order.StrategyId ?? "전략 미상"} · {Order.InstrumentId}";
    public string Result => $"{(Order.Opening ? "진입" : "청산")} · {Order.Order.Side} {Order.Order.Quantity} @ {Order.Order.LimitPrice} · {Order.State} · 체결 {Order.KnownFilled}";
    public string Details => $"최초 주문 예약 {When} KST · {Period}\n{Target}\n{Result}\n주문번호 {Order.BrokerNumber ?? "미확인"}" +
        (Order.ReplaceAttempts > 0 ? $"\n마지막 정정 시도 {SeoulTime(Order.At)} KST · 총 {Order.ReplaceAttempts}회" : "") +
        (Order.FirstFill is { } first ? $"\n첫 체결 {SeoulTime(first)} KST" : "") +
        (Order.ExitAt is { } exit && exit != Order.FirstFill ? $"\n최근 청산 체결 {SeoulTime(exit)} KST" : "") +
        (Order.AutoSessions!=null && Order.PlannedExit is { } by ? $"\n청산 기한 {TimeZoneInfo.ConvertTime(by,MarketTime.Seoul):MM/dd HH:mm} KST" : "") +
        (Order.ProfitTarget is { } target ? $" · 목표가 {target:G10}" : "");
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
                SELECT Body, At FROM SupervisorOrders WHERE Account=$a
                  AND json_extract(Body,'$.ScalpTradeId') IS NULL
                ORDER BY At DESC LIMIT 500
                """, ("$a", account.Key));
            using var reader = query.ExecuteReader();
            while (reader.Read())
            {
                var order = JsonSerializer.Deserialize<SupervisorSubmission>(reader.GetString(0));
                // 정정 시 Body.At은 갱신되지만 원장의 At은 최초 예약 시각(UTC ticks)을 유지한다.
                if (order != null) rows.Add(new(order, order.Horizon ?? "Unknown", new DateTimeOffset(reader.GetInt64(1), TimeSpan.Zero)));
            }
        }
        return rows.OrderByDescending(r => r.ReservedAt).ToArray();
    }
}
