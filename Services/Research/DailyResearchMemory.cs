using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace DumbTrader.Services;

internal sealed class DailyResearchMemory(ResearchStore store, string folder)
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private int _restoredDay = -1;
    internal DateOnly? LastRestored => Volatile.Read(ref _restoredDay) is var day && day >= 0
        ? DateOnly.FromDayNumber(day) : null;

    internal static DateOnly KoreaDay(DateTimeOffset instant) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, MarketTime.Seoul).Date);
    internal static DateTimeOffset Start(DateOnly day)
    {
        if (!MarketTime.TryUtc(day.ToDateTime(TimeOnly.MinValue), MarketTime.Seoul, out var utc))
            throw new InvalidOperationException("한국 날짜를 UTC로 변환할 수 없습니다.");
        return utc;
    }

    internal DailyMemoryRevision Synchronize(DateTimeOffset now)
    {
        var today = KoreaDay(now);
        var first = store.LastMemoryDay() ?? today;
        if (first > today) first = today;
        // Old files are projections. Repair the previous handoff even on a same-day restart.
        if (store.Memory(first.AddDays(-1)) is { } previous)
            Project(Commit(previous.Day, Start(first).AddTicks(-1), current: false));
        DailyMemoryRevision? memory = null;
        for (var day = first; day <= today; day = day.AddDays(1))
        {
            var end = Start(day.AddDays(1));
            var asOf = now < end ? now : end.AddTicks(-1);
            memory = Commit(day, asOf, day == today);
            Project(memory);
        }
        return memory!;
    }

    internal DailyMemoryRevision? Read(DateOnly day) => store.Memory(day);

    internal ResearchHandoff? Handoff(DateOnly day, bool includeContent = true)
    {
        var previousDay = day.AddDays(-1);
        if (store.Memory(previousDay) is not { } prior) return null;
        Project(prior);
        var bytes = File.ReadAllBytes(Path.Combine(folder, FileName(previousDay)));
        if (Convert.ToHexString(SHA256.HashData(bytes)) != prior.Hash)
            throw new InvalidDataException("전일 인계 파일의 해시가 일치하지 않습니다.");
        var data = includeContent ? Utf8.GetString(bytes) : "";
        var open = OpenHypotheses(Start(day).AddTicks(-1), Start(previousDay).AddTicks(-1), !includeContent).Take(12).ToArray();
        var decisions = open.Select(row => row.DecisionId).Distinct().Take(6).ToArray();
        return new(previousDay, prior.Revision, prior.Hash, data.Length <= 7000 ? data : data[..7000] + "\n[인계 본문 일부]",
            decisions, open.Where(row => decisions.Contains(row.DecisionId)).ToArray());
    }

    private DailyMemoryRevision Commit(DateOnly day, DateTimeOffset asOf, bool current)
    {
        var prior = store.Memory(day.AddDays(-1));
        var evidence = store.EvidenceAsOf(asOf, Start(day), requireExactPublication: false, limit: 40);
        var decisions = store.Decisions(Start(day), asOf.AddTicks(1), 30);
        var open = OpenHypotheses(asOf, asOf).Take(20).ToArray();
        var fills = store.PaperChanges(Start(day), asOf);
        var paperPositions = store.PaperPositions(asOf);
        var operationFills = store.OperationPaperFills(Start(day), asOf);
        var operationPositions = store.OperationPaperPositions(asOf);
        var status = current ? "작성 중" : decisions.Count == 0 ? "분석 미실행" : "확정";
        var evidenceIds = evidence.Select(item => item.EvidenceId).ToArray();
        var decisionIds = decisions.Select(item => item.DecisionId).ToArray();
        var digest = RoslynScriptRunner.ComputeHash(ResearchJson.Write(new { format = 2, status, prior?.Hash, evidenceIds, decisionIds,
            open = open.Select(row => $"{row.DecisionId:N}/{row.InstrumentId}"),
            paperFills = fills.Select(row => row.EventId).Concat(operationFills.Select(row => row.Fill.Id)),
            paperPositions = paperPositions.Select(row => row.EventId).Concat(operationPositions.Select(row => row.Fill.Id)) }));
        if (store.Memory(day) is { } existing && existing.InputHash == digest) return existing;

        var text = new StringBuilder();
        text.AppendLine(CultureInfo.InvariantCulture, $"# AI 운용 메모리 {day:yyyy-MM-dd} (KST)");
        text.AppendLine().AppendLine(CultureInfo.InvariantCulture, $"- 상태 {status}");
        text.AppendLine(CultureInfo.InvariantCulture, $"- 기준 시각 {asOf:O}");
        text.AppendLine(prior is null ? "- 인계 기록 없음" : $"- 전일 파일 {FileName(prior.Day)} · 판본 {prior.Revision} · SHA-256 {prior.Hash}");
        text.AppendLine().AppendLine("## 시장 자료").AppendLine();
        if (evidence.Count == 0) text.AppendLine("저장된 외부 관측값이 없습니다.");
        foreach (var row in evidence.Reverse())
            text.AppendLine(CultureInfo.InvariantCulture,
                $"- {Plain(row.Title)} · {Plain(row.Period)} · {Plain(row.Value)} {Plain(row.Unit)} · 근거 {row.EvidenceId} · 수신 {row.ReceivedAtUtc:O}");
        text.AppendLine().AppendLine("## 판단과 회고").AppendLine();
        if (decisions.Count == 0) text.AppendLine(current ? "분석 대기" : "이 날짜에 기록된 분석 결과가 없습니다.");
        foreach (var decision in decisions.Reverse())
        {
            var data = ResearchJson.Read<ResearchAnalysisResult>(decision.Body);
            text.AppendLine(CultureInfo.InvariantCulture, $"- 결정 {decision.DecisionId:D} · {Plain(data.Title)} · {Plain(data.Summary, 500)}");
            foreach (var judgment in data.Judgments.Take(4))
            {
                text.AppendLine($"  - {Plain(judgment.InstrumentId)} · {Plain(judgment.Action)} · {Plain(judgment.Thesis, 220)} · 무효 조건 {Plain(judgment.Invalidation, 120)} · 다음 점검 {Plain(judgment.NextTrigger, 120)}");
                var sources = judgment.EvidenceIds.Concat(judgment.CounterEvidenceIds).Take(6).Select(id => Plain(id, 64)).ToArray();
                if (sources.Length > 0) text.AppendLine($"    - 근거 ID {string.Join(", ", sources)}");
            }
            if (data.Judgments.Length > 4) text.AppendLine($"  - 추가 판단 {data.Judgments.Length - 4}개는 결정 기록에 있습니다.");
            foreach (var review in data.Reviews.Take(4))
                text.AppendLine($"  - 전일 결정 {review.PriorDecisionId:D} · {Plain(review.Outcome)} · {Plain(review.Rationale, 220)} · {Plain(review.NextCheck, 120)}");
        }
        text.AppendLine().AppendLine("## 미결 가설").AppendLine();
        if (open.Length == 0) text.AppendLine("기한이 남은 미결 가설이 없습니다.");
        foreach (var hypothesis in open)
        {
            text.AppendLine(CultureInfo.InvariantCulture,
                $"- {hypothesis.DecisionId:D} · {Plain(hypothesis.InstrumentId)} · {Plain(hypothesis.Thesis, 220)} · 유효 {hypothesis.ValidUntilUtc:O}");
        }
        text.AppendLine().AppendLine("## 포지션과 주문 대사").AppendLine();
        if (fills.Length == 0 && operationFills.Length == 0) text.AppendLine("선택일에 관측된 페이퍼 체결이 없습니다.");
        foreach (var fill in fills)
            text.AppendLine(CultureInfo.InvariantCulture,
                $"- 페이퍼 {fill.Market}/{fill.Symbol} · {fill.Before} → {fill.After} · 체결가 {fill.Price:G10} · 현지 {fill.MarketLocalTime:yyyy-MM-dd HH:mm:ss} · 기록 {fill.ObservedAtUtc:O} · 사건 {fill.EventId:D}");
        foreach (var (run, fill) in operationFills)
            text.AppendLine(CultureInfo.InvariantCulture,
                $"- 모의 {run.Target.InstrumentId} · {fill.Action} {fill.Quantity} · 체결가 {fill.Price:G10} · 잔고 {fill.PositionAfter} · 비용 {fill.Cost:G10} {run.Target.Instrument.Currency} · 기록 {fill.ObservedAtUtc ?? fill.AtUtc:O} · 사건 {fill.Id:D}");
        if (paperPositions.Length > 0 || operationPositions.Length > 0) text.AppendLine().AppendLine("기준 시각까지 관측된 페이퍼 포지션");
        foreach (var position in paperPositions)
            text.AppendLine(CultureInfo.InvariantCulture,
                $"- {position.Market}/{position.Symbol} · {position.After} · 전략 {Plain(position.Strategy, 100)} · 마지막 사건 {position.EventId:D}");
        foreach (var (run, fill) in operationPositions)
            text.AppendLine(CultureInfo.InvariantCulture,
                $"- {run.Target.InstrumentId} · {fill.PositionAfter} · 운용 {run.Id:D} · 마지막 사건 {fill.Id:D}");
        text.AppendLine("실계좌 및 미체결 원장 대사 대기");
        return store.SaveMemory(day, status, prior?.Hash, digest, text.ToString(), asOf);
    }

    private IEnumerable<ResearchHypothesis> OpenHypotheses(DateTimeOffset asOf, DateTimeOffset validAfter,
        bool localInputsOnly = false)
    {
        var recent = store.Decisions(asOf.AddDays(-4), asOf.AddTicks(1), 200)
            .Select(row => (row.DecisionId, Result: ResearchJson.Read<ResearchAnalysisResult>(row.Body))).ToArray();
        var safeIds = localInputsOnly ? store.Decisions(asOf.AddDays(-4), asOf.AddTicks(1), 200, localInputsOnly: true)
            .Select(row => row.DecisionId).ToHashSet() : [];
        var closed = recent.SelectMany(row => row.Result.Reviews)
            .Where(review => review.Outcome is "supported" or "refuted").Select(review => review.PriorDecisionId).ToHashSet();
        return recent.Where(row => !closed.Contains(row.DecisionId))
            .Where(row => !localInputsOnly || safeIds.Contains(row.DecisionId))
            .SelectMany(row => row.Result.Judgments
                .Where(judgment => judgment.ValidUntilUtc > validAfter && judgment.Action is "select" or "maintain")
                .Select(judgment => new ResearchHypothesis(row.DecisionId, judgment.InstrumentId,
                    Clip(judgment.Thesis, 300), Clip(judgment.Invalidation, 200), judgment.ValidUntilUtc, Clip(judgment.NextTrigger, 200))));
    }

    private void Project(DailyMemoryRevision memory)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, FileName(memory.Day));
        var existed = File.Exists(path);
        if (existed)
        {
            using var input = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var hash = Convert.ToHexString(SHA256.HashData(input));
            if (hash == memory.Hash) return;
            // A matching previous revision is a normal refresh. Other bytes were edited or damaged.
            if (!store.MemoryHasHash(memory.Day, hash)) Volatile.Write(ref _restoredDay, memory.Day.DayNumber);
        }
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                output.Write(Utf8.GetBytes(memory.Body));
                output.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private static string FileName(DateOnly day) => $"MEMORY_{day.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}.md";
    private static string Clip(string text, int max) => text.Length <= max ? text : text[..max] + "…";
    private static string Plain(string text, int limit = 500) => Clip(text, limit).Replace("\r", " ").Replace("\n", " ")
        .Replace("<", "&lt;").Replace(">", "&gt;").Replace("[", "\\[").Replace("]", "\\]");
}
