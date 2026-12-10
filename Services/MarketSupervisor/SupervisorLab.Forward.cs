using System.Text.Json;

namespace DumbTrader.Services;
internal sealed partial class SupervisorLab
{
    private async Task RunForwardAsync(LabWork work, DateTimeOffset now, CancellationToken token)
    {
        var s = work.Spec;
        var after = store.ForwardCursor(s.Id);
        if (after is null)
            throw new InvalidOperationException("전진 모의 등록 시점 누락");
        feed?.ObserveResearch(s.Peer is null ? [s.Instrument] : [s.Instrument, s.Peer], now.AddMinutes(15));
        var zone = SupervisorResearchData.Zone(s.Instrument) ?? throw new InvalidOperationException("거래소 시간대 미확인");
        DateOnly Day(DateTimeOffset t) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(t, zone).Date);
        var from = Day(after.Value);
        var to = Day(now);
        // Only bars whose opening time follows registration or the end of the previous batch.
        var bars = (await data.HistoricalBarsAsync(s.Instrument, s.Interval, from, to, now, token)).Where(b => b.ClosedAt.AddMinutes(-s.Interval) >= after.Value).Take(150).ToArray();
        if (bars.Length < 150)
        {
            store.FinishLab(work, "paper", $"전진 모의 완성봉 {bars.Length}/150 · {after:O} 이후", now.AddMinutes(5));
            return;
        }

        var rows = await MapAsync(s, bars, from, to, now, token);
        var report = await SupervisorLabReplay.RunAsync(s, rows, catalog, token, forward: true);
        token.ThrowIfCancellationRequested();
        store.SaveForward(work, after.Value, bars[^1].ClosedAt, report, now);
    }
}

internal sealed partial class SupervisorStore
{
    internal DateTimeOffset? ForwardCursor(string id)
    {
        using var db = Open();
        using var cmd = Sql(db, "SELECT MAX(End) FROM SupervisorLabForward WHERE Id=$id", ("$id", id));
        return cmd.ExecuteScalar()is long ticks ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;
    }

    internal void SaveForward(LabWork work, DateTimeOffset from, DateTimeOffset to, LabReport report, DateTimeOffset now)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var done = Sql(db, "UPDATE SupervisorLabs SET Next=$t,Claim=NULL,Reason=$r WHERE Id=$id AND Claim=$c AND State='paper'", ("$id", work.Spec.Id), ("$t", now.AddMinutes(5).UtcTicks), ("$c", work.Claim), ("$r", $"전진 모의 {to:O} · 기준 {report.Windows[0].Baseline.Net:N2} · 후보 {report.Windows[0].Candidate.Net:N2}"));
        done.Transaction = tx;
        if (done.ExecuteNonQuery() != 1)
            return;
        using var add = Sql(db, "INSERT INTO SupervisorLabForward VALUES($id,$s,$e,$r) ON CONFLICT(Id,Start) DO UPDATE SET End=excluded.End,Report=excluded.Report WHERE Report IS NULL", ("$id", work.Spec.Id), ("$s", from.UtcTicks), ("$e", to.UtcTicks), ("$r", JsonSerializer.Serialize(report)));
        add.Transaction = tx;
        add.ExecuteNonQuery();
        tx.Commit();
    }
}
