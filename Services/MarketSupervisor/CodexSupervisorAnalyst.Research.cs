using System.Globalization;
using DumbTrader.Models;

namespace DumbTrader.Services;
internal sealed partial class CodexSupervisorAnalyst
{
    private async Task<ResearchReading> ReadResearchAsync(SupervisorInstrument item, int interval, Func<bool> reserve, Func<bool> current, CancellationToken token, Action<BrokerQueryResult>? count = null)
    {
        var now = clock.GetUtcNow();
        var day = MarketTime.KoreaDay(now);
        var zone = SupervisorResearchData.Zone(item);
        var marketData = _tools.Service;
        var enabled = marketData?.Mode(item,"AI") == MarketMode.Enabled;
        using var trace = enabled ? new MarketRequestTrace(MarketUse.LiveAnalysis) : null;
        var closed = enabled && await marketData!.IsClosedAsync(item,now,token).ConfigureAwait(false);
        var bars = enabled || data is null ? Array.Empty<SupervisorBar>() : await data.BarsAsync(item, interval, day.AddDays(-4), day.AddDays(1), now, token).ConfigureAwait(false);
        var issues = new List<string>();
        async Task<BrokerQueryResult?> Read(string id, string? category = null)
        {
            try
            {
                var result = await _tools.ReadAsync(id, new(item.Id, null, null, category), reserve, token, current).ConfigureAwait(false);
                count?.Invoke(result);
                if (result.Status == "ok")
                    return result;
                if (result.Status == "partial" && result.Rows.Count > 0)
                {
                    issues.Add(id + " 부분 응답");
                    return result;
                }

                issues.Add($"{id} {result.Status} {result.MissingReason}");
            }
            catch (XingQueryException e)
            {
                issues.Add($"{id} {e.Code}");
            }

            return null;
        }

        var stock = item.Market == "Stock";
        if (enabled)
        {
            var result = await marketData!.GetBarsAsync(new(item,interval,90),
                new(MarketUse.LiveAnalysis,now,Reserve:reserve,Authorized:current,Lifetime:token),token).ConfigureAwait(false);
            bars = result.Items.Select(b => b.ToSupervisor()).ToArray();
            if (result.Status != MarketStatus.Complete || result.Items.Length==0 || result.Items.Any(b=>b.ReceivedUtc==null || b.DateOnly))
                issues.Add(result.Reason ?? "봉 수신 시각 미확인");
        }
        else if (zone is not null && (bars.Length == 0 || now - bars[^1].ClosedAt > TimeSpan.FromMinutes(interval + 2)))
        {
            var tr = await Read(stock ? "stock.minute_bars" : "future.minute_bars", interval.ToString(CultureInfo.InvariantCulture));
            if (tr is not null)
            {
                var fresh = new List<SupervisorBar>();
                foreach (var row in tr.Rows)
                    if (row.GetValueOrDefault("tradeDate")is string date && row.GetValueOrDefault("tradeTime")is string time && SupervisorResearchData.CloseAt(date, time, interval, zone)is { } closeAt && closeAt <= clock.GetUtcNow() && row.GetValueOrDefault("open")is decimal o && row.GetValueOrDefault("high")is decimal h && row.GetValueOrDefault("low")is decimal l && row.GetValueOrDefault("close")is decimal c && row.GetValueOrDefault("volume")is decimal v && v >= 0 && v <= long.MaxValue && c > 0 && h >= l)
                        fresh.Add(new(closeAt, o, h, l, c, (long)v));
                bars = fresh.Concat(bars).DistinctBy(b => b.ClosedAt).OrderBy(b => b.ClosedAt).ToArray();
            }
        }

        decimal? bid = null, ask = null;
        DateTimeOffset? at = null, received = null;
        string source = "missing";
        string? raw = null;
        var localBook = enabled ? await marketData!.GetOrderBookAsync(item,
            new(MarketUse.LiveAnalysis,now,Authorized:current,Lifetime:token),token).ConfigureAwait(false) : null;
        if (closed)
        {
            issues.Add("세션 외 · 과거 봉 참고 전용");
            source="closed";
        }
        else if (localBook?.Freshness==MarketFreshness.Live && localBook.Items is [var snapshot])
        {
            bid=snapshot.BidPrices.FirstOrDefault();
            ask=snapshot.AskPrices.FirstOrDefault();
            at=snapshot.AtUtc;
            received=snapshot.ReceivedAtUtc;
            source="feed";
        }
        else if (feed?.LatestBook(item.Market, item.Symbol)is { } live && live.At <= clock.GetUtcNow() && clock.GetUtcNow() - live.At <= TimeSpan.FromSeconds(5))
        {
            bid = live.Bid;
            ask = live.Ask;
            at = received = live.At;
            source = "feed";
        }
        else if ((!enabled || marketData!.BackfillEnabled) && await Read(stock ? "stock.order_book" : "future.order_book")is { } book && book.Rows.FirstOrDefault()is { } r)
        {
            bid = r.GetValueOrDefault("bestBid") as decimal? ;
            ask = r.GetValueOrDefault("bestAsk") as decimal? ;
            received = book.ReceivedAtUtc;
            raw = r.GetValueOrDefault(stock ? "quoteTimeKorea" : "quoteTime") as string;
            source = book.Source;
            // Overseas hotime has no date/zone in o3106. Preserve raw time and leave exchange instant unknown.
            if (!enabled && stock && received is { } seen && raw is not null && MarketTime.TryTime(MarketTime.KoreaDay(seen).ToString("yyyyMMdd"), raw, out var local) && MarketTime.TryUtc(local, MarketTime.Seoul, out var time) && time <= seen)
                at = time;
        }

        if (at is null)
            issues.Add("호가 관측 시각 미확인");
        if (bid is not > 0 || ask is null || ask < bid)
            issues.Add("양방향 호가 부족");
        var price = bars.LastOrDefault()?.Close ?? bid ?? 0;
        return new(item, bars, bid, ask, stock ? SupervisorOrderRules.StockTick(price, item.IsEtf) : item.MasterTick, at, received, source, raw, issues.Count == 0 ? null : string.Join(" · ", issues));
    }
}
