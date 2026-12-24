using DumbTrader.Models;

namespace DumbTrader.Services;

internal static class AutoHorizon
{
    internal const string Guide = """
        자동 모드에서는 종목별 신규 buy/short마다 Horizon과 HoldingSessions(진입 거래일 포함 최대 거래일 수)를 직접 선택한다.
        신규 진입 전 AutoChoices[StrategyId]에서 Horizon을 정확히 고른다. AllowedHorizons의 Auto는 설정값이며 답변에는 쓸 수 없다.
        빈 목록은 진입 금지, 단일 값은 해당 기간 전용이다. Swing만 허용된 전략을 Day로 단축하거나 실시간 전략을 Day로 배정하지 않는다.
        지수·업종 국면, 종목 추세와 변동성, 거래량·스프레드, 남은 세션,
        뉴스·만기와 이월 위험을 대조한다. Reason에는 관측값과 선택 기간의 근거, 무효화 조건을 한국어로 쓴다.
        Scalp=0: 모의 실시간 전략만 허용. 순간 체결 가속·호가 동조 등 단기 기회만 감시하며 최종 진입은 실시간 평가기가 결정한다.
        3틱 보호선과 최대 5분을 적용한다. FeedContext는 참고 전용이며 배율 미확인 원자료로 수치를 계산하지 않는다.
        Day=1: 장중 돌파·VWAP·박스권 등 현 세션에서 끝낼 기회. 세션 종료 5분 전까지 청산한다.
        Swing=2~10: 여러 주기와 일봉이 뒷받침하는 지속 추세만 선택한다. 2~3거래일과 4~10거래일을 구분하고 이월 위험이 크면 피한다.
        후보의 MaxSwingSessions가 2 미만이면 Swing을 제외한다. Swing의 HoldingSessions는 MaxSwingSessions를 넘지 않는다.
        기간과 근거가 모두 맞는 전략이 없으면 watch로 둔다. 단순히 목표 기간을 채우려고 보유하지 않는다.
        TargetR은 Day/Swing에서 명확한 저항·지지까지의 목표가 있는 경우에만 최초 지정가와 전략 손절가 간 거리의 1~5배로 제시한다.
        그 외 TargetR은 null이고 전략 청산을 따른다. 손절·추적 보호와 전략 종료가 우선하며 분할 진입으로 기한을 연장하지 않는다.
        허용된 추가 분할 매수의 buy는 ExistingPolicy의 StrategyId, Horizon, HoldingSessions, TargetR을 유지한다.
        sell/hold/watch는 Horizon, HoldingSessions, TargetR 모두 null이다.
        """;

    internal static int Available(IEnumerable<TradingSession> sessions,DateTimeOffset at) =>
        Math.Min(10,sessions.Where(s=>s.Source.StartsWith("calendar/open/") && s.ReceivedUtc<=at &&
            s.EndUtc>at && s.StartUtc<s.EndUtc).Select(s=>s.TradingDay).Distinct().Count());

    internal static string[] Choices(SupervisorStrategy s)
    {
        if (s.Trigger=="Realtime") return ["Scalp"];
        if (!s.AllowedHorizons.Contains("Auto")) return [];
        var explicitChoices=s.AllowedHorizons.Where(h=>h is "Day" or "Swing").ToArray();
        if (explicitChoices.Length!=0) return explicitChoices;
        // Auto-only scripts do not acquire overnight authority by default.
        return s.Id switch
        {
            "drift-breadth" or "regression-trend" or "volatility-budget" or "directional-strength"
                or "aroon-transition" or "scaled-macd" or "quiet-advance" or "path-efficiency" => ["Day","Swing"],
            "defensive" or "profit-lock" => [],
            _ => ["Day"]
        };
    }

    internal static bool Valid(string? horizon,int? sessions,decimal? target) =>
        (target==null || target is >=1 and <=5) && horizon switch
        {
            "Scalp"=>sessions==0 && target==null,
            "Day"=>sessions==1,
            "Swing"=>sessions is >=2 and <=10,
            _=>false
        };

    internal static TradingProfile Resolve(TradingProfile requested,SupervisorSelection selection) =>
        requested.Horizon=="Auto" && selection.Direction is "buy" or "short" &&
        Valid(selection.Horizon,selection.HoldingSessions,selection.TargetR)
            ? requested with { Horizon=selection.Horizon!, HoldingSessions=selection.HoldingSessions,TargetR=selection.TargetR }
            : requested;

    internal static bool Reached(decimal? target,SupervisorPosition position,SupervisorQuote quote,DateTimeOffset now) =>
        target is >0 && quote.BookObservedAt is { } at && at<=now && now-at<=TimeSpan.FromSeconds(5) &&
        quote.BestBid>0 && quote.BestAsk>=quote.BestBid &&
        (position.LongQuantity>0 ? quote.BestBid>=target : position.ShortQuantity>0 && quote.BestAsk<=target);

    internal static decimal? Target(TradingProfile profile, SupervisorScriptOrder order, decimal tick)
    {
        if (profile.TargetR is not { } r || order.StopLossPrice is not >0 || tick<=0) return null;
        var delta=order.LimitPrice-order.StopLossPrice.Value;
        bool buy=order.Side==SupervisorOrderSide.Buy;
        if (buy ? delta<=0 : delta>=0) return null;
        var units=(order.LimitPrice+r*delta)/tick;
        var price=(buy ? decimal.Ceiling(units) : decimal.Floor(units))*tick;
        return price>0 ? price : null;
    }
}
