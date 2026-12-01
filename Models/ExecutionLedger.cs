namespace DumbTrader.Models;

public sealed record FeeTerm(string Market, string Symbol, DateOnly Effective, StrategyCosts Fees)
{
    public string Scope => Symbol.Length == 0 ? "시장 전체" : Symbol;
    public static FeeTerm? At(IEnumerable<FeeTerm> terms, StrategyInstrument instrument, DateTimeOffset at)
    {
        var day = DateOnly.FromDateTime(at.ToOffset(TimeSpan.FromHours(9)).Date);
        return terms.Where(t => t.Market == instrument.Market && t.Effective <= day && (t.Symbol.Length == 0 ||
                string.Equals(t.Symbol, instrument.Symbol, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(t => t.Symbol.Length != 0).ThenByDescending(t => t.Effective).FirstOrDefault();
    }
}

public sealed record ExecutionBar(DateTimeOffset OpenAt, DateTimeOffset CloseAt, double Open, double High,
    double Low, double Close, long Volume);

public sealed record ExecutionOrder(Guid SignalId, DateTimeOffset BarOpen, DateTimeOffset Available,
    DateTimeOffset SignalAt, string Action, double? Reference, long Requested)
{
    public DateTimeOffset? Eligible { get; init; }
    public DateTimeOffset? FillAt { get; init; }
    public long Approved { get; init; }
    public long Filled { get; init; }
    public long Remaining { get; init; }
    public long Cancelled { get; init; }
    public long? Volume { get; init; }
    public double? Expected { get; init; }
    public string PriceModel { get; init; } = "거래봉 시가 추정";
    public FeeTerm? AppliedTerm { get; init; }
    public double? Observed { get; init; }
    public double? Bid { get; init; }
    public double? Ask { get; init; }
    public DateTimeOffset? BookAt { get; init; }
    public double? Commission { get; init; }
    public double? Tax { get; init; }
    public double? Slippage { get; init; }
    public double? Costs { get; init; }
    public double? ClosedProfit { get; init; }
    public long? Before { get; init; }
    public long? After { get; init; }
    public string State { get; init; } = "no_next_bar";
    public string Label => State switch
    {
        "filled" => "체결", "partial" => "부분 체결", "no_next_bar" => "다음 거래봉 없음",
        "insufficient_funds" => "현금·증거금 부족", "same_side" => "동일 방향 보유",
        "stock_short" => "주식 공매도 제한", "invalid_quantity" => "요청 수량 없음",
        "strategy_rejected" => "보조 전략 거절", "queued" => "대기", "blocked" => "한도·포지션 제한",
        "expired" => "만료", "risk_cancelled" => "위험 한도로 취소", "no_order" => "미승인",
        "ai_denied" => "AI 거절", "ai_missing" => "AI 응답 없음", "ai_expired" => "AI 만료",
        "ai_waiting" or "ai_wait_expired" => "AI 응답 대기", "ai_delayed" => "AI 지연 후 허용",
        "ai_preapproved" => "AI 사전 허용", "portfolio_rejected" => "통합 한도 거절",
        "portfolio_reduced" => "통합 한도 축소", "account_limit" => "공유 계정 한도",
        "position_or_margin" => "포지션·증거금 제한", _ => State
    };
    public string Direction => Action == "BUY" ? "매수" : "매도";
    public double? ExecutionDifference => Observed.HasValue && Expected.HasValue
        ? (Observed - Expected) * (Action == "BUY" ? 1 : -1) : null;
}

public sealed record ExecutionReport(Guid Id, DateTimeOffset Created, string Origin, string Strategy,
    string SourceHash, string DatasetHash, string Policy, StrategyInstrument Instrument, StrategyCosts Fees,
    int MaxQuantity, double Initial, double Final, string Clock, ExecutionBar[] Bars, ExecutionOrder[] Orders)
{
    public FeeTerm[] FeeTerms { get; init; } = [];
    public string Display => $"{Created.ToLocalTime():MM-dd HH:mm}   {Instrument.Symbol}   ·   {Origin}";
    public DateTimeOffset EffectiveFrom => Bars.Length == 0 ? Created : Bars[0].OpenAt;
}
