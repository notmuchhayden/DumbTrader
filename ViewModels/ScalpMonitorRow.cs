using DumbTrader.Models;
using DumbTrader.Services;

namespace DumbTrader.ViewModels;

internal sealed class ScalpMonitorRow
{
    internal ScalpSignal Signal { get; }
    internal bool Unsent { get; }
    internal bool HasEntryFill { get; }
    internal bool Closed { get; }
    internal bool Sent { get; }
    internal decimal? Realized { get; }
    public string Time => Local(Signal.At);
    public string Market => Signal.Market == "Stock" ? "국내주식" : "해외선물";
    public string Label => Signal.Label;
    public string Strategy => RealtimeStrategies.Find(Signal.Strategy)?.Label ?? Signal.Strategy;
    public string Direction => (Signal.Direction > 0 ? "매수 " : "매도 ") + Price(Signal.Price);
    public string When => $"{TimeZoneInfo.ConvertTime(Signal.At,MarketTime.Seoul):MM/dd HH:mm:ss}\n{Market}";
    public string Target => $"{Strategy}\n{Label}";
    public string EntrySummary => Fill == "—" ? Entry : $"{Entry}\n{Fill}";
    public string Result => Exit == "—" ? Reason : $"{Reason}\n{Exit}";
    public string Entry { get; }
    public string Fill { get; }
    public string Exit { get; }
    public string Reason { get; }
    public string Profit => Realized is decimal value ? Money(value,Signal.Currency) : "—";
    public string Details { get; }

    private static string Local(DateTimeOffset at) => TimeZoneInfo.ConvertTime(at,MarketTime.Seoul).ToString("MM/dd HH:mm:ss.fff");
    private static string Price(decimal price) => price.ToString("#,0.########");
    internal static string Money(decimal value,string currency) =>
        $"{value:+#,0.##;-#,0.##;0} {currency}";

    private static string ExitReason(string? tag) => tag switch
    {
        "hard-stop-loss" => "손절가 도달",
        "trailing-stop" => "추적 손절",
        "no-progress" => "45초간 수익 방향 진전 없음",
        "strategy-invalidated" => "전략 무효화 · 반대 신호",
        "holding-deadline" => "보유·세션 종료 기한",
        "session-risk" => "세션 위험",
        _ => "청산 사유 미확인"
    };

    private static string State(SupervisorSubmission order) => order.State switch
    {
        "unsent" => "미전송",
        "rejected" => "거부",
        "cancelled" => "취소",
        "unknown" => "응답 불명",
        "pending" => "전송 확인 중",
        _ when order.Filled == order.Order.Quantity => "전량 체결",
        _ when order.Filled > 0 => "부분 체결",
        "reconciled" => "대사 완료 · 체결 미확인",
        "accepted" => "접수",
        _ => "확인 대기"
    };

    private static string Filled(ScalpFill[] fills) => fills.Length == 0 ? "—" :
        $"{fills.Sum(f=>f.Quantity):N0} @ {Price(fills.Sum(f=>f.Price*f.Quantity)/fills.Sum(f=>f.Quantity))}";

    internal ScalpMonitorRow(ScalpTrade trade)
    {
        Signal = trade.Signal;
        var orders = trade.Orders;
        var entry = orders.FirstOrDefault(o=>o.Opening);
        var exits = orders.Where(o=>!o.Opening).ToArray();
        var last = exits.LastOrDefault();
        var entered = entry?.ScalpFills ?? [];
        var exited = exits.SelectMany(o=>o.ScalpFills).ToArray();
        var entryQty = entered.Sum(f=>f.Quantity);
        var exitQty = exited.Sum(f=>f.Quantity);
        HasEntryFill = entryQty > 0;
        Closed = HasEntryFill && entryQty == exitQty;
        Unsent = entry == null ? Signal.Outcome is not ("주문 검사 결과 대기" or "응답 불명" or "접수") : entry.State == "unsent";
        Sent = entry != null && entry.State is not ("unsent" or "pending" or "unknown");
        Entry = entry == null ? (Unsent ? "미전송" : "확인 대기") : State(entry);
        Fill = Filled(entered);
        Exit = last == null ? "—" : State(last) + (exitQty > 0 ? " · " + Filled(exited) : "");
        Reason = last != null ? ExitReason(last.Order.Tag) : Unsent ? Signal.Outcome :
            entry?.State == "cancelled" ? (HasEntryFill ? "부분 체결 후 잔량 취소" : "진입 주문 취소") :
            entry?.State == "rejected" ? "증권사 주문 거부" :
            entry?.State == "unknown" ? "응답 불명 · 재전송 보류" :
            HasEntryFill ? "청산 기록 없음" : entry == null ? Signal.Outcome : "체결 통보 대기";

        var points = Signal.Market == "Stock" ? 1m :
            Signal.Tick > 0 && Signal.TickValue > 0 ? Signal.TickValue / Signal.Tick : 0m;
        if (exitQty > 0 && exitQty <= entryQty && entry?.Filled == entryQty && exits.Sum(o=>o.Filled) == exitQty &&
            points > 0 && !string.IsNullOrWhiteSpace(Signal.Currency))
        {
            var cost = entered.Sum(f=>f.Quantity*f.Price) * exitQty / entryQty;
            Realized = (exited.Sum(f=>f.Quantity*f.Price)-cost) * Signal.Direction * points;
        }

        var lines = new List<string>
        {
            $"{Time}   {Market} · {Label} · {Strategy}   |   {Direction} 신호   매수호가 {Price(Signal.Bid)} / 매도호가 {Price(Signal.Ask)}",
            Unsent ? $"미전송   {Reason}" : $"진입 주문   {Entry}    |    {Reason}    |    실현손익 {Profit}"
        };
        foreach (var order in orders)
        {
            var side = order.Order.Side == SupervisorOrderSide.Buy ? "매수" : "매도";
            var kind = order.Opening ? "진입" : $"청산 · {ExitReason(order.Order.Tag)}";
            var number = order.BrokerNumber == null ? "" : $"   #{order.BrokerNumber}";
            lines.Add($"{Local(order.At)}   {kind}   {side} {order.Order.Quantity:N0} @ {Price(order.Order.LimitPrice)}   {State(order)}{number}");
            foreach (var fill in order.ScalpFills)
                lines.Add($"    {Local(fill.At)}   {side} 체결 {fill.Quantity:N0} @ {Price(fill.Price)}   주문 #{fill.Number} · 체결 #{fill.Execution}");
        }
        if (exitQty > 0 && Realized == null) lines.Add("체결 정보 또는 틱 가치·통화 정보가 부족해 손익을 계산할 수 없습니다.");
        Details = string.Join(Environment.NewLine,lines);
    }
}
