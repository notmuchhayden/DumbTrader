using DumbTrader.Models;
using DumbTrader.Services;

namespace DumbTrader.ViewModels;

internal sealed class ScalpMonitorRow
{
    internal ScalpSignal Signal { get; }
    internal bool Unsent => Category == "미전송";
    internal string Category { get; }
    internal bool Candidate => Category != "방향 불일치";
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
    public string Result => Exit == "—" ? (Reason == Entry ? "—" : Reason) : $"{Reason}\n{Exit}";
    public string Entry { get; }
    public string Fill { get; }
    public string Exit { get; }
    public string Reason { get; }
    public string Profit => Realized is decimal value ? Money(value,Signal.Currency) : Closed ? "금액 미확인" : "—";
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
        _ when order.KnownFilled == order.Order.Quantity => "전량 체결",
        _ when order.KnownFilled > 0 => "부분 체결",
        "reconciled" => "대사 완료 · 체결 미확인",
        "accepted" => "접수",
        _ => "확인 대기"
    };

    private static string Filled(long quantity, decimal? amount) => quantity == 0 ? "—" :
        amount.HasValue ? $"{quantity:N0} @ {Price(amount.Value / quantity)}" : $"{quantity:N0} · 금액 미확인";

    private static decimal? Amount(SupervisorSubmission order)
    {
        var qty = order.KnownFilled;
        if (qty == 0) return 0;
        if (qty > order.Order.Quantity || order.ScalpFills.Any(f=>f.Price<=0 || f.Quantity<=0)) return null;
        var recorded = order.ScalpFills.Sum(f=>f.Quantity);
        var cost = order.ScalpFills.Sum(f=>f.Quantity*f.Price);
        if (recorded == qty) return cost;
        return recorded < qty && order.JournalAmount > cost && qty == order.ReportedFilled
            ? order.JournalAmount : null;
    }

    private static string Classify(ScalpSignal signal, SupervisorSubmission? order) => order?.State switch
    {
        "unsent" => "미전송",
        "rejected" => "증권사 거부",
        "pending" or "unknown" => "확인 대기",
        null => signal.Outcome switch
        {
            "AI 배정 방향과 신호 불일치" => "방향 불일치",
            "응답 불명" or "접수" or "주문 검사 결과 대기" => "확인 대기",
            var s when s.Contains("만료") || s.Contains("유효시간 경과") => "신호 만료",
            var s when s.StartsWith("Xing 계좌 조회 실패") || s.Contains("검사 오류") => "조회·검사 오류",
            _ => "조건 미충족"
        },
        _ => "전송 확인"
    };

    internal ScalpMonitorRow(ScalpTrade trade)
    {
        Signal = trade.Signal;
        var orders = trade.Orders;
        var entry = orders.FirstOrDefault(o=>o.Opening);
        var exits = orders.Where(o=>!o.Opening).ToArray();
        var last = exits.LastOrDefault();
        // Broker quantities are cumulative, not extra executions on top of the notices.
        var entryQty = entry?.KnownFilled ?? 0;
        var exitQty = exits.Sum(o=>o.KnownFilled);
        var entryCost = entry == null ? null : Amount(entry);
        decimal? proceeds = 0;
        foreach (var exit in exits) proceeds += Amount(exit);
        HasEntryFill = entryQty > 0;
        Closed = HasEntryFill && entryQty == exitQty;
        Category = Classify(Signal, entry);
        Sent = Category == "전송 확인";
        Entry = entry == null ? Category : State(entry);
        Fill = Filled(entryQty, entryCost);
        Exit = last == null ? "—" : (Closed ? "전량 청산" : State(last)) +
            (exitQty > 0 ? " · " + Filled(exitQty,proceeds) : "");
        Reason = (last ?? entry) is { State: "unsent" or "unknown" or "rejected" or "accepted", LastOrderIssue: { } issue }
            ? issue : last != null ? ExitReason(last.Order.Tag) : entry == null || Unsent ? Signal.Outcome :
            entry?.State == "cancelled" ? (HasEntryFill ? "부분 체결 후 잔량 취소" : "진입 주문 취소") :
            entry?.State == "rejected" ? "증권사 주문 거부" :
            entry?.State == "unknown" ? "응답 불명 · 재전송 보류" :
            HasEntryFill ? "청산 기록 없음" : entry == null ? Signal.Outcome : "체결 통보 대기";

        var points = Signal.Market == "Stock" ? 1m :
            Signal.Tick > 0 && Signal.TickValue > 0 ? Signal.TickValue / Signal.Tick : 0m;
        if (exitQty > 0 && exitQty <= entryQty && entryCost.HasValue && proceeds.HasValue &&
            points > 0 && !string.IsNullOrWhiteSpace(Signal.Currency))
        {
            var cost = entryCost.Value * exitQty / entryQty;
            Realized = (proceeds.Value-cost) * Signal.Direction * points;
        }

        var lines = new List<string>
        {
            $"{Time}   {Market} · {Label} · {Strategy}   |   {Direction} 신호   매수호가 {Price(Signal.Bid)} / 매도호가 {Price(Signal.Ask)}",
            entry == null || Unsent
                ? (Category == Reason ? Reason : $"{Category}   {Reason}")
                : $"진입 주문   {Entry}    |    {Reason}    |    실현손익 {Profit}"
        };
        if (Signal.AccountCheckMs is { } accountMs)
        {
            var kind = Signal.ReusedBalance switch { true => "주문 내역 재조회", false => "잔고·주문 전체 조회", _ => "계좌 검사 중단" };
            lines.Add($"주문 전 계좌 검사   {kind} · {accountMs:N1}ms");
        }
        if (Signal.BookWaitMs is { } waitMs)
            lines.Add($"호가 회복 대기   {waitMs:N1}ms");
        foreach (var order in orders)
        {
            var side = order.Order.Side == SupervisorOrderSide.Buy ? "매수" : "매도";
            var kind = order.Opening ? "진입" : $"청산 · {ExitReason(order.Order.Tag)}";
            var number = order.BrokerNumber == null ? "" : $"   #{order.BrokerNumber}";
            lines.Add($"{Local(order.At)}   {kind}   {side} {order.Order.Quantity:N0} @ {Price(order.Order.LimitPrice)}   {State(order)}{number}");
            if (order.LastOrderIssue is { } detail && detail != Reason)
                lines.Add($"    최근 주문 문제 · {detail}");
            if (order.ReportedFilled > order.Filled)
                lines.Add($"    증권사 누적 체결 {order.ReportedFilled:N0} · 실시간 통보 {order.Filled:N0} · " +
                    (order.JournalAmount is long amount ? $"조회 체결금액 {amount:N0}원" : "체결금액 미확인"));
            foreach (var fill in order.ScalpFills)
                lines.Add($"    {Local(fill.At)}   {side} 체결 {fill.Quantity:N0} @ {Price(fill.Price)}   주문 #{fill.Number} · 체결 #{fill.Execution}");
        }
        if (exitQty > 0 && Realized == null) lines.Add("체결 정보 또는 틱 가치·통화 정보가 부족해 손익을 계산할 수 없습니다.");
        Details = string.Join(Environment.NewLine,lines);
    }
}
