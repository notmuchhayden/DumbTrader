using System.IO;
using System.Text.Json;

namespace DumbTrader.Services;

internal sealed record TradingProfile(string Style, string Horizon, Guid Revision)
{
    public static readonly TradingProfile Default = new("균형형", "Auto", Guid.Empty);
    // A null session count identifies an explicit user setting (including unresolved Auto).
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? HoldingSessions { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public decimal? TargetR { get; init; }
    internal TradingProfile Requested => HoldingSessions==null ? this :
        this with { Horizon="Auto",HoldingSessions=null,TargetR=null };
    internal bool Valid => SupervisorCodexSettings.Styles.Contains(Style) &&
        (HoldingSessions==null ? TargetR==null : AutoHorizon.Valid(Horizon,HoldingSessions,TargetR)) &&
        Horizon != null && SupervisorCodexSettings.Horizons.ContainsKey(Horizon);
    internal string Label => !Valid ? "설정 오류" : HoldingSessions==null ? SupervisorCodexSettings.Horizons[Horizon] :
        "자동 → " + (Horizon switch { "Scalp"=>"단타 최대 5분", "Day"=>"당일 세션", _=>$"스윙 최대 {HoldingSessions}거래일" }) +
        (TargetR is { } r ? $" · 목표 {r:G4}R" : "");
    internal string Description => $"{Style} · {Label}";

    internal string Instructions => $"투자 기간은 {Label}이다. Strategies 목록에 있는 전략만 선택한다. " +
        "기존 보유 전략의 보호·종료 규칙을 변경하지 않는다. 적합한 전략이 없으면 watch 또는 보유분 hold로 둔다. " +
        (Horizon switch
        {
            "Scalp" => "단타에서는 실시간 감시 대상을 선정한다. 국면·유동성·가격·수급과 BestFor, AvoidWhen을 대조해 종목별 전략 하나와 감시 이유, 무효화 조건을 제시한다. " +
                "진입 근거와 필수 필터를 충족하고 전략이 적합하면 최종 돌파·체결 가속·잔량 동조가 아직 발생하지 않아도 감시를 배정한다. 이 조건들의 실시간 충족 여부는 배정 후 로컬 평가기가 판정한다. " +
                "고점·저점 이탈과 체결 가속은 돌파, 추세 내 되돌림과 회복은 눌림목, 좁은 호가와 체결·잔량 동조는 호가 불균형을 검토한다. " +
                "적합한 전략이 없으면 watch, 기존 보유는 hold로 둔다. 국내주식 short는 금지한다. 최종 신호·청산은 로컬 평가기에 맡긴다.  FeedContext는 배율 미확인 참고 원자료이므로 수치 계산·진입 근거로 사용하지 않는다.",
            "Day" => "해당 세션 내 청산 가능한 완성봉 전략만 고른다.",
            "Swing" => "만기와 이월 가능성을 확인한 추세 전략만 고른다.",
            _ => AutoHorizon.Guide
        });

    internal bool Allows(SupervisorStrategy strategy) => Valid &&
        (HoldingSessions!=null ? AutoHorizon.Choices(strategy).Contains(Horizon) : strategy.AllowedHorizons.Contains(Horizon))
        && (strategy.Trigger == "Realtime") == (Horizon == "Scalp");
}

internal sealed record ScalpingPolicy(TimeSpan Warmup, TimeSpan MaxTradeAge, TimeSpan MaxBookAge,
    TimeSpan MaxSkew, TimeSpan SignalTtl, TimeSpan MaxHold, TimeSpan EntryCutoff,
    TimeSpan FlattenBeforeClose, TimeSpan Cooldown, int MinTrades, int MaxSpreadTicks)
{
    // Observation and demo parameters only. Real-money scalp orders are disabled.
    internal static readonly ScalpingPolicy Observation = new(TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(3),
        TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2), TimeSpan.FromMinutes(5),
        TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(30), 8, 2);

    public int BookRecoveryMs { get; init; }
    public bool Aggressive { get; init; }
    internal static ScalpingPolicy For(TradingProfile? profile, string? strategy) =>
        profile is { Style: "공격적", Horizon: "Scalp" } ? Observation with
        {
            Aggressive = true,
            BookRecoveryMs = RealtimeStrategies.Find(strategy) != null ? 300 : 0,
            // Three sequential account reads plus the order share the same 1.1 s scheduler.
            SignalTtl = TimeSpan.FromSeconds(6),
            Warmup = TimeSpan.FromSeconds(strategy == RealtimeStrategies.PullbackId ? 60 : 30),
            MinTrades = 6
        } : Observation;

    internal void Validate()
    {
        if (Warmup < TimeSpan.FromSeconds(Aggressive ? 30 : 60) || MinTrades < 2 || MaxSpreadTicks < 1 ||
            new[] { MaxTradeAge, MaxBookAge, MaxSkew, SignalTtl, MaxHold, FlattenBeforeClose, Cooldown }
                .Any(t => t <= TimeSpan.Zero) || EntryCutoff <= FlattenBeforeClose)
            throw new InvalidDataException("단타 정책의 관측·유효 시간과 종료 순서를 확인하세요.");
    }
}

internal static class RealtimeStrategies
{
    internal const string Id = "realtime-breakout-v1";
    internal static readonly SupervisorStrategy Breakout = new(Id, "realtime/Breakout.cs", "실시간 돌파", "Breakout",
        ["Stock","OFuture"], 1, ["buy","short","hold"], ["long","short"],
        "직전 고점·저점 돌파와 체결 속도 증가, 방향과 호가 잔량 확인",
        "돌파선 재이탈·수급 반전·시간 종료", "유동성이 충분한 장중 돌파", "VI·비정상 호가·수신 공백")
    {
        AllowedHorizons = ["Scalp"], Trigger = "Realtime", EvaluatorId = Id,
        RequiredFeeds = ["trade","depth","session","orders"], OptionalFeeds = ["program","index"]
    };

    internal const string PullbackId = "realtime-pullback-v1", ImbalanceId = "realtime-imbalance-v1";
    internal static readonly SupervisorStrategy Pullback = Breakout with
    {
        Id = PullbackId, EvaluatorId = PullbackId, File = "realtime/Pullback.cs", Label = "실시간 눌림목", Regime = "Pullback",
        EntryRule = "60초 추세 내 10초 되돌림 후 1초 반등과 수급 확인", ExitRule = "눌림 구간 이탈·추세 상실·시간 종료",
        BestFor = "추세가 유지되는 조정과 반등", AvoidWhen = "추세 불명·호가 1틱 초과"
    };
    internal static readonly SupervisorStrategy Imbalance = Breakout with
    {
        Id = ImbalanceId, EvaluatorId = ImbalanceId, File = "realtime/Imbalance.cs", Label = "실시간 호가 불균형", Regime = "Range",
        EntryRule = "1틱 호가에서 잔량과 체결 방향 동조·단기 가격 변화", ExitRule = "잔량 우위 소멸·체결 방향 반전·시간 종료",
        BestFor = "호가가 촘촘하고 체결이 활발한 구간", AvoidWhen = "저유동성·호가 1틱 초과·체결 미확인"
    };
    internal static readonly SupervisorStrategy[] All = [Breakout,Pullback,Imbalance];
    internal static SupervisorStrategy? Find(string? id) => All.FirstOrDefault(s=>s.Id==id);
    internal static string[] Recommend(string regime) => regime switch
    {
        "Breakout" => [Id],
        "TrendUp" or "TrendDown" => [Id,PullbackId],
        "Pullback" => [PullbackId],
        "Range" => [ImbalanceId],
        _ => []
    };
    internal static readonly string Hash = RoslynScriptRunner.ComputeHash(
        JsonSerializer.Serialize(new { Version = 5, Policy = ScalpingPolicy.Observation, Fast = ScalpingPolicy.For(new("공격적","Scalp",Guid.Empty),Id) }));
}
