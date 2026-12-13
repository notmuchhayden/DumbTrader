using System.Globalization;
using DumbTrader.Models;
using Microsoft.EntityFrameworkCore;

namespace DumbTrader.Services;

internal sealed record CandidateRegimeSummary(
    string Regime,
    string Summary,
    string[] RecommendedStrategies,
    string MaAlignment,
    decimal? Ma5,
    decimal? Ma20,
    decimal? Slope20Percent,
    decimal? PositionInRange20,
    decimal? RangeWidthPercent,
    decimal? AtrPercent,
    decimal? RelativeVolume,
    decimal? SpreadPercent,
    int BarCount,
    string SourceInterval);

internal sealed class MarketRegimeAnalyzer(IDbContextFactory<DumbTraderDbContext>? dbFactory = null,
    TimeProvider? clock = null, MarketDataService? marketData = null)
{
    public async Task<IReadOnlyDictionary<string, CandidateRegimeSummary>> AnalyzeCandidatesAsync(
        string market,
        IReadOnlyCollection<SupervisorInstrument> instruments,
        IReadOnlyDictionary<string, SupervisorCandidate> movers,
        SupervisorCatalog catalog,
        CancellationToken token)
    {
        var result = new Dictionary<string, CandidateRegimeSummary>(StringComparer.Ordinal);
        if (instruments.Count == 0)
            return result;

        var now = (clock ?? TimeProvider.System).GetUtcNow();
        var barsBySymbol = marketData != null
            ? await marketData.RegimeAsync(market,instruments,now,token).ConfigureAwait(false)
            : dbFactory is not null
            ? await new LocalMarketReader(dbFactory).LoadCachedBarsAsync(market, instruments,now,token).ConfigureAwait(false)
            : new Dictionary<string, (string Interval, SupervisorBar[] Bars)>(StringComparer.OrdinalIgnoreCase);

        foreach (var inst in instruments)
        {
            movers.TryGetValue(inst.Id, out var candidate);
            if (barsBySymbol.TryGetValue(inst.Symbol, out var cached) && cached.Bars.Length >= 5)
            {
                result[inst.Id] = EvaluateFromBars(inst.Market, cached.Bars, cached.Interval, candidate, catalog);
            }
            else
            {
                result[inst.Id] = EvaluateFromQuoteOnly(inst.Market, candidate, catalog);
            }
        }

        return result;
    }

    internal static CandidateRegimeSummary EvaluateFromBars(
        string market,
        IReadOnlyList<SupervisorBar> bars,
        string sourceInterval,
        SupervisorCandidate? candidate,
        SupervisorCatalog? catalog = null)
    {
        if (bars.Count < 5)
            return EvaluateFromQuoteOnly(market, candidate, catalog);

        var recent = bars.TakeLast(60).ToArray();
        var latest = recent[^1];
        var close = candidate?.LastPrice is > 0 and var livePrice ? livePrice : latest.Close;
        if (close <= 0)
            return EvaluateFromQuoteOnly(market, candidate, catalog);

        var ma5 = recent.TakeLast(5).Average(b => b.Close);
        var ma20 = recent.Length >= 20 ? recent.TakeLast(20).Average(b => b.Close) : recent.Average(b => b.Close);
        var ma60 = recent.Length >= 60 ? recent.TakeLast(60).Average(b => b.Close) : (decimal?)null;

        var alignment = ma60.HasValue
            ? close > ma5 && ma5 > ma20 && ma20 > ma60.Value ? "정배열(강세)"
                : close < ma5 && ma5 < ma20 && ma20 < ma60.Value ? "역배열(약세)"
                : ma5 >= ma20 ? "단기우위" : "단기약세"
            : close > ma5 && ma5 > ma20 ? "정배열(상승)"
                : close < ma5 && ma5 < ma20 ? "역배열(하락)"
                : "혼조";

        var lookbackWindow = recent.Length >= 21 ? recent.Skip(recent.Length - 21).Take(20).ToArray() : recent[..^1];
        if (lookbackWindow.Length == 0) lookbackWindow = recent;
        var high20 = lookbackWindow.Max(b => b.High);
        var low20 = lookbackWindow.Min(b => b.Low);
        var width = Math.Max(0m, high20 - low20);
        var rangeWidthPct = low20 > 0 ? Math.Round(width / low20 * 100m, 2) : 0m;
        var posInRange = width > 0 ? Math.Round((close - low20) / width, 3) : 0.5m;

        var anchorClose = lookbackWindow[0].Close;
        var slope20Pct = anchorClose > 0 ? Math.Round((close - anchorClose) / anchorClose * 100m, 2) : 0m;

        // 14봉 ATR%
        var trList = new List<decimal>(14);
        var startIdx = Math.Max(1, recent.Length - 14);
        for (var i = startIdx; i < recent.Length; i++)
        {
            var prevClose = recent[i - 1].Close;
            var cur = recent[i];
            var tr = Math.Max(cur.High - cur.Low, Math.Max(Math.Abs(cur.High - prevClose), Math.Abs(cur.Low - prevClose)));
            trList.Add(tr);
        }
        var atr = trList.Count > 0 ? trList.Average() : latest.High - latest.Low;
        var atrPct = Math.Round(atr / close * 100m, 2);

        var avgVol = lookbackWindow.Average(b => (decimal)b.Volume);
        var relVol = avgVol > 0 ? Math.Round(latest.Volume / avgVol, 2) : (candidate?.VolumeSurgePercent is { } surge ? Math.Round(surge / 100m, 2) : (decimal?)null);
        var spreadPct = SpreadPercent(candidate);

        string regime;
        string summary;
        if (close > high20 && (relVol is null or >= 1.1m || candidate?.ChangePercent is >= 2.0m))
        {
            regime = "Breakout";
            summary = $"20봉 고가({high20:G8}) 상향 돌파 · 이평 {alignment} · 변동폭 {rangeWidthPct}%";
        }
        else if (close < low20 && ma5 < ma20)
        {
            regime = "TrendDown";
            summary = $"20봉 저가({low20:G8}) 하향 이탈 · 하락 추세({slope20Pct}%)";
        }
        else if (close > ma5 && ma5 > ma20 && slope20Pct >= 1.0m)
        {
            regime = "TrendUp";
            summary = $"상승 추세 지속(20봉 {slope20Pct:+#.##;-#.##;0}%) · 이평 {alignment}";
        }
        else if (ma5 >= ma20 && slope20Pct > 0m && close <= ma5 && close >= ma20 * 0.992m)
        {
            regime = "Pullback";
            summary = $"상승 추세 중 20이평 지지 눌림목 구간(위치 {posInRange:P0})";
        }
        else if (close < ma5 && ma5 < ma20 && slope20Pct <= -1.0m)
        {
            regime = market == "OFuture" ? "TrendDown" : "Weakness";
            summary = $"단기·중기 이평 하회 약세({slope20Pct:+#.##;-#.##;0}%)";
        }
        else
        {
            regime = "Range";
            summary = $"박스권 등락(폭 {rangeWidthPct}%, 구간 내 위치 {posInRange:P0})";
        }

        return new CandidateRegimeSummary(
            regime,
            summary,
            RecommendStrategies(market, regime, catalog),
            alignment,
            Math.Round(ma5, 4),
            Math.Round(ma20, 4),
            slope20Pct,
            posInRange,
            rangeWidthPct,
            atrPct,
            relVol,
            spreadPct,
            recent.Length,
            sourceInterval);
    }

    internal static CandidateRegimeSummary EvaluateFromQuoteOnly(
        string market,
        SupervisorCandidate? candidate,
        SupervisorCatalog? catalog = null)
    {
        if (candidate?.LastPrice is not > 0)
        {
            return new CandidateRegimeSummary(
                "Unknown",
                "저장 봉 및 당일 시세 부족 (필요 시 분봉/일봉 TR 추가 조회 권장)",
                RecommendStrategies(market, "Unknown", catalog),
                "미확인",
                null, null, null, null, null, null, null, null, 0, "none");
        }

        var price = candidate.LastPrice.Value;
        var change = candidate.ChangePercent ?? 0m;
        var high = candidate.DayHigh ?? price;
        var low = candidate.DayLow ?? price;
        var width = Math.Max(0m, high - low);
        var widthPct = low > 0 && width > 0 ? Math.Round(width / low * 100m, 2) : (decimal?)null;
        var pos = width > 0 ? Math.Round((price - low) / width, 3) : (decimal?)null;
        var rvol = candidate.VolumeSurgePercent is > 0 and var surge ? Math.Round(surge / 100m, 2) : (decimal?)null;
        var spreadPct = SpreadPercent(candidate);

        string regime;
        string summary;
        if (change >= 4.0m && (pos is null or >= 0.82m))
        {
            regime = "Breakout";
            summary = $"당일 강세 돌파({change:+#.##;-#.##;0}%) · 고점권({pos?.ToString("P0", CultureInfo.InvariantCulture) ?? "상단"})";
        }
        else if (change >= 1.5m && (pos is null or >= 0.6m))
        {
            regime = "TrendUp";
            summary = $"당일 상승 추세({change:+#.##;-#.##;0}%) · {string.Join("/", candidate.Sources)}";
        }
        else if (change > 0.5m && pos is >= 0.35m and < 0.65m)
        {
            regime = "Pullback";
            summary = $"당일 상승 후 장중 눌림목({change:+#.##;-#.##;0}%, 고저 위치 {pos:P0})";
        }
        else if (change <= -2.0m && (pos is null or <= 0.3m))
        {
            regime = market == "OFuture" ? "TrendDown" : "Weakness";
            summary = $"당일 약세/하락 흐름({change:+#.##;-#.##;0}%)";
        }
        else
        {
            regime = "Range";
            summary = $"장중 등락률 {change:+#.##;-#.##;0}% · 박스/관찰 구간";
        }

        return new CandidateRegimeSummary(
            regime,
            summary,
            RecommendStrategies(market, regime, catalog),
            "당일시세기준",
            null, null, change, pos, widthPct, null, rvol, spreadPct, 0, "intraday_quote");
    }

    internal static string[] RecommendStrategies(string market, string regime, SupervisorCatalog? catalog)
    {
        // The first choice also serves as the rule baseline for comparing analyst selections.
        bool futures = market == "OFuture";
        string[] preferred = regime switch
        {
            "Breakout" => ["breakout", "squeeze-breakout", "opening-breakout", "trend-long",
                "double-bottom", "volume-node", "path-efficiency", "directional-strength"],
            "TrendUp" => ["trend-long", "vwap-reclaim", "pullback-long", "breakout", "profit-lock",
                "regression-trend", "drift-breadth", "quiet-advance", "directional-strength", "path-efficiency",
                "volatility-budget", "chaikin-pressure", "force-recovery", .. futures ? Array.Empty<string>() : ["inventory-overhang"]],
            "Pullback" => ["pullback-long", "vwap-reclaim", "mean-reversion-long", "trend-long", "range",
                "force-recovery", "obv-disagreement", "spring-test", "engulfing-turn", "volatility-budget",
                futures ? "downside-skew" : "inventory-overhang"],
            "Range" => ["range", .. futures ? new[] { "range-short" } : Array.Empty<string>(),
                "mean-reversion-long", "squeeze-breakout", "pullback-long", "chaikin-pressure",
                "obv-disagreement", "spring-test", "engulfing-turn", "volume-node",
                .. futures ? new[] { "variance-fade", "failed-auction", "downside-skew", "gap-exhaustion" } : Array.Empty<string>()],
            "TrendDown" when futures => ["trend-short", "pullback-short", "breakout-short", "defensive",
                "profit-lock", "aroon-transition", "scaled-macd", "gap-exhaustion"],
            "TrendDown" or "Weakness" => ["defensive", "profit-lock"],
            _ => []
        };

        if (catalog is null)
            return preferred;

        return preferred
            .Where(id => catalog.Strategies.TryGetValue(id, out var s) && s.Markets.Contains(market, StringComparer.Ordinal))
            .ToArray();
    }

    private static decimal? SpreadPercent(SupervisorCandidate? candidate) =>
        candidate is { BestBid: > 0 and var bid, BestAsk: > 0 and var ask } && ask >= bid
            ? Math.Round((ask - bid) / bid * 100m, 3)
            : null;

}
