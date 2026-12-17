namespace DumbTrader.Services;

internal sealed partial class MonitoringResearch
{
    // One job per exchange and interval. Its lifetime belongs to the page, not to a
    // five-second preview. Dated index samples are shared by every symbol on that board.
    internal async Task CollectIndicesAsync(SupervisorInstrument[] instruments,int interval,CancellationToken token)
    {
        if (marketData is not { CollectionEnabled:true, BackfillEnabled:true } || catalog.SessionEpoch is not { } epoch ||
            interval is not (1 or 5 or 10)) return;
        var now = clock.GetUtcNow();
        var context = new MarketReadContext(MarketUse.LocalOnly,now);
        foreach (var item in instruments.Where(i=>i.Market=="Stock" && i.Exchange is ("KOSPI" or "KOSDAQ"))
                     .DistinctBy(i=>i.Exchange))
        {
            if (marketData.Mode(item)!=MarketMode.Enabled || _budget.Remaining<=12) continue;
            var latest = await marketData.GetSeriesAsync(new(item,"시장 지수",interval,1),context,token).ConfigureAwait(false);
            var expected = await marketData.LastCloseAsync(new(item,interval),now,token).ConfigureAwait(false);
            if (latest.LastEventUtc >= expected) continue;
            var refresh = new Refresh(item,interval,epoch,token,null,catalog,_budget,MarketTime.KoreaDay(now));
            await ReadIndexAsync(refresh,item,interval).ConfigureAwait(false);
            if (refresh.Current() && refresh.Frame.Index.Length>0)
                await marketData.RecordResearchAsync(item,refresh.Snapshot(),null,refresh.Current,token).ConfigureAwait(false);
        }
    }

    private static async Task ReadIndexAsync(Refresh refresh,SupervisorInstrument item,int minutes)
    {
        var master = await refresh.Read("t8424","KRX").ConfigureAwait(false);
        var codes = master?.Rows.Where(r=>IsMarket(Text(r,"hname"),item.Exchange))
            .Select(r=>Text(r,"upcode")).Where(BrokerQueryCatalog.MonitorRequest.IndexCode).Distinct().ToArray();
        if (codes is [var code])
        {
            var history = await refresh.Read("t8409",code).ConfigureAwait(false);
            refresh.Frame=refresh.Frame with { Index=Points(history,"close",intervalMinutes:minutes) };
        }
    }

    // Closed-session repair is intentionally separate from current-day status,
    // undated trades and quotes. Only dated provider results can be backfilled.
    private async Task<MonitoringResearchSnapshot> ClosedStockAsync(Refresh refresh, SupervisorInstrument item,
        int minutes, DateTimeOffset now, string[]? metrics, CancellationToken token)
    {
        var context = new MarketReadContext(MarketUse.Chart,now,Reserve:_budget.ReservePage,Authorized:refresh.Current,Lifetime:token);
        var q = new BarQuery(item,minutes);
        var target = await marketData!.LastCloseAsync(q,now,token).ConfigureAwait(false);
        var bars = await marketData!.GetBarsAsync(q,context,token).ConfigureAwait(false);
        refresh.Notes.Add($"저장 봉 {bars.Items.Length}개 · {bars.Status} · {bars.Reason}");
        if (bars.Items.Length == 0 && minutes != 1440)
            await marketData.GetBarsAsync(new(item,1440,20),context,token).ConfigureAwait(false);
        async Task<bool> Missing(string metric)
        {
            if (metrics != null && !metrics.Contains(metric)) return false;
            var points = await marketData.GetSeriesAsync(new(item,metric,minutes,1),context,token).ConfigureAwait(false);
            return points.LastEventUtc is not { } last || target == null || MarketTime.KoreaDay(last) < MarketTime.KoreaDay(target.Value);
        }
        if (minutes != 1440 && await Missing("시장 지수").ConfigureAwait(false))
            await ReadIndexAsync(refresh,item,minutes).ConfigureAwait(false);
        if (minutes != 1440 && await Missing("프로그램").ConfigureAwait(false))
            refresh.Frame=refresh.Frame with { Program=Points(await refresh.Read("t1637").ConfigureAwait(false),"svalue") };
        refresh.Notes.Add("날짜 없는 수급·체결은 저장 이력만 표시합니다.");
        var snapshot = refresh.Snapshot();
        return snapshot with { Status = _budget.Exhausted ? MonitoringBudget.ExhaustedMessage + " · 저장 이력" :
            bars.Reason=="StorageError" || !bars.Persisted ? "저장 실패" :
            bars.Status==MarketStatus.Complete ? "정규장 외 · 저장 자료" : "정규장 외 · 일부 이력 부족",
            MarketSummary = "KRX 정규장 외" };
    }
}
