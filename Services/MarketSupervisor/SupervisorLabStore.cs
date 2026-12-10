using System.Text.Json;
using DumbTrader.Models;

namespace DumbTrader.Services;
internal sealed record LabRequest(string Strategy, string Filter, decimal Threshold, int MinTrades, decimal MaxDrawdown, string? Parent, string? PeerId, int WaitBars);
internal sealed record LabSpec(string Id, string Account, string Session, string Hypothesis, string Evidence, string? Parent, SupervisorInstrument Instrument, SupervisorInstrument? Peer, SupervisorAssignment Strategy, string Filter, decimal Threshold, int Interval, int WaitBars, DateOnly From, DateOnly To, int MinTrades, decimal MaxDrawdown, decimal Capital, StrategyCosts Costs, FeeTerm[] Fees);
internal sealed record LabBar(SupervisorBar Bar, decimal? Bid, decimal? Ask, decimal? PeerReturn);
internal sealed record LabTrade(int Split, DateTimeOffset Signal, string Arm, int Direction, DateTimeOffset? EntryAt, decimal? Entry, DateTimeOffset? ExitAt, decimal? Exit, decimal Net, decimal Stress, string Outcome);
internal sealed record LabMetrics(int Signals, int Trades, int Missing, decimal Wins, decimal Net, decimal PerSignal, decimal Stress, decimal Drawdown);
internal sealed record LabWindow(string Name, LabMetrics Baseline, LabMetrics Candidate);
internal sealed record LabReport(string State, string Reason, string DataHash, LabWindow[] Windows, LabTrade[] Trades);
internal sealed record LabWork(LabSpec Spec, string Claim, string State, string? Frozen, LabReport? Report);
internal sealed partial class SupervisorStore
{
    internal void RegisterLab(LabSpec s, DateTimeOffset now)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        using var exists = Sql(db, "SELECT 1 FROM SupervisorLabs WHERE Id=$id", ("$id", s.Id));
        exists.Transaction = tx;
        if (exists.ExecuteScalar()is not null)
            return;
        if (s.Parent is not null)
        {
            using var parent = Sql(db, "SELECT 1 FROM SupervisorLabs WHERE Id=$id AND Account=$a", ("$id", s.Parent), ("$a", s.Account));
            parent.Transaction = tx;
            if (parent.ExecuteScalar()is null)
                throw new InvalidOperationException("현재 계좌의 부모 실험 ID가 필요합니다.");
        }

        using var count = Sql(db, "SELECT COUNT(*) FROM SupervisorLabs WHERE Account=$a AND Created >= $d", ("$a", s.Account), ("$d", now.AddDays(-1).UtcTicks));
        count.Transaction = tx;
        if (Convert.ToInt32(count.ExecuteScalar()) >= 12)
            throw new InvalidOperationException("24시간 연구 예산 12건 소진");
        using var add = Sql(db, "INSERT INTO SupervisorLabs(Id,Account,Created,Spec,State,Next) VALUES($id,$a,$t,$s,'queued',0)", ("$id", s.Id), ("$a", s.Account), ("$t", now.UtcTicks), ("$s", JsonSerializer.Serialize(s)));
        add.Transaction = tx;
        add.ExecuteNonQuery();
        tx.Commit();
    }

    internal LabWork? ClaimLab(string account, DateTimeOffset now)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        using var get = Sql(db, "SELECT Spec,State,Frozen,Report FROM SupervisorLabs WHERE Account=$a AND State IN ('queued','waiting','interpret','paper','needs_data') AND Next <= $t ORDER BY Next,Created LIMIT 1", ("$a", account), ("$t", now.UtcTicks));
        get.Transaction = tx;
        LabWork job;
        using (var r = get.ExecuteReader())
        {
            if (!r.Read())
                return null;
            job = new(JsonSerializer.Deserialize<LabSpec>(r.GetString(0))!, Guid.NewGuid().ToString("N"), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.IsDBNull(3) ? null : JsonSerializer.Deserialize<LabReport>(r.GetString(3)));
        }

        using var lease = Sql(db, "UPDATE SupervisorLabs SET Claim=$c,Next=$n WHERE Id=$id", ("$c", job.Claim), ("$n", now.AddMinutes(10).UtcTicks), ("$id", job.Spec.Id));
        lease.Transaction = tx;
        lease.ExecuteNonQuery();
        tx.Commit();
        return job;
    }

    internal bool FreezeLab(LabWork job, LabBar[] bars, DateTimeOffset finalAt)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        var s = job.Spec;
        // One family per instrument, irrespective of renamed hypotheses or threshold variants.
        using var claim = Sql(db, "SELECT COUNT(*) FROM SupervisorLabWindows WHERE Instrument=$i AND Id<>$id AND Start<=$e AND End>=$s", ("$i", s.Instrument.Id), ("$id", s.Id), ("$s", s.From.DayNumber), ("$e", s.To.DayNumber));
        claim.Transaction = tx;
        if (Convert.ToInt32(claim.ExecuteScalar()) != 0)
            return false;
        using var put = Sql(db, "UPDATE SupervisorLabs SET Frozen=$f WHERE Id=$id AND Claim=$c", ("$f", JsonSerializer.Serialize(bars)), ("$id", s.Id), ("$c", job.Claim));
        put.Transaction = tx;
        if (put.ExecuteNonQuery() != 1)
            return false;
        var zone = SupervisorResearchData.Zone(s.Instrument)!;
        using var book = Sql(db, "INSERT OR IGNORE INTO SupervisorLabWindows VALUES($id,$i,$s,$e)", ("$id", s.Id), ("$i", s.Instrument.Id), ("$s", DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(finalAt, zone).Date).DayNumber), ("$e", s.To.DayNumber));
        book.Transaction = tx;
        book.ExecuteNonQuery();
        tx.Commit();
        return true;
    }

    internal void FinishLab(LabWork job, string state, string reason, DateTimeOffset next, LabReport? report = null)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var cmd = Sql(db, "UPDATE SupervisorLabs SET State=$s,Reason=$r,Next=$t,Claim=NULL,Report=COALESCE($b,Report) WHERE Id=$id AND Claim=$c", ("$s", state), ("$r", reason), ("$t", next.UtcTicks), ("$b", report is null ? (object)DBNull.Value : JsonSerializer.Serialize(report)), ("$id", job.Spec.Id), ("$c", job.Claim));
        cmd.Transaction = tx;
        if (cmd.ExecuteNonQuery() == 1 && state == "paper" && job.State == "interpret")
        {
            using var enroll = Sql(db, "INSERT OR IGNORE INTO SupervisorLabForward VALUES($id,$t,$t,NULL)", ("$id", job.Spec.Id), ("$t", next.UtcTicks));
            enroll.Transaction = tx;
            enroll.ExecuteNonQuery();
        }

        tx.Commit();
    }

    internal LabSpec[] ForwardLabs(string account)
    {
        using var db = Open();
        using var cmd = Sql(db, "SELECT Spec FROM SupervisorLabs WHERE Account=$a AND State='paper' ORDER BY Created", ("$a", account));
        using var r = cmd.ExecuteReader();
        var specs = new List<LabSpec>();
        while (r.Read())
            specs.Add(JsonSerializer.Deserialize<LabSpec>(r.GetString(0))!);
        return specs.ToArray();
    }

    internal string[] LabStatus(string account)
    {
        using var db = Open();
        using var cmd = Sql(db, """
            SELECT Id,State,Reason,json_extract(Spec,'$.Hypothesis'),json_extract(Report,'$.Windows'),
                json_extract(Report,'$.Trades[#-1]') FROM SupervisorLabs WHERE Account=$a ORDER BY Created DESC LIMIT 20
            """, ("$a", account));
        using var r = cmd.ExecuteReader();
        var lines = new List<string>();
        while (r.Read())
        {
            var windows = r.IsDBNull(4) ? [] : JsonSerializer.Deserialize<LabWindow[]>(r.GetString(4)) ?? [];
            var trade = r.IsDBNull(5) ? null : JsonSerializer.Deserialize<LabTrade>(r.GetString(5));
            var parts = new List<string>
            {
                $"{r.GetString(0)} · {r.GetString(1)} · {r.GetString(3)} · {(r.IsDBNull(2) ? "" : r.GetString(2))}"};
            foreach (var w in windows)
                parts.Add($"{w.Name} · 완료 {w.Candidate.Trades}/{w.Candidate.Signals} · 승률 {w.Candidate.Wins:P1} · 기준/후보 순손익 {w.Baseline.Net:N2}/{w.Candidate.Net:N2} · 비용 2배 {w.Candidate.Stress:N2} · 최대낙폭 {w.Candidate.Drawdown:P1} · 누락 {w.Candidate.Missing}");
            if (trade is not null)
                parts.Add($"최근 원신호 {trade.Signal:O} · {trade.Arm} {trade.Outcome} · 손익 {trade.Net:N2}");
            lines.Add(string.Join("\n", parts));
        }

        return lines.ToArray();
    }
}
