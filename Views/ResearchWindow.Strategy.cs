using System.Text;
using System.Windows;
using System.Windows.Controls;
using DumbTrader.Services;
using DumbTrader.Charts;
using DumbTrader.ViewModels;

namespace DumbTrader.Views;

public partial class ResearchWindow
{
    private readonly StrategyLabService _strategyLab;
    private readonly CancellationTokenSource _draftCancellation = new();
    private Guid? _draftDecision;
    private bool _workingOnDraft;
    private string? _draftLoadedSource;
    private sealed record DraftRow(ResearchStrategyDraft Draft, string Label);
    private sealed record ReplayChartRow(string Name, ChartData Chart);
    private DraftRow? SelectedDraft => DraftVersions.SelectedItem as DraftRow;

    private async void OpenStrategy_Click(object sender, RoutedEventArgs e)
    {
        if (Jobs.SelectedItem is not JobRow job) return;
        try
        {
            var decision = await Task.Run(() => _store.DecisionForJob(job.Id), _draftCancellation.Token);
            if (_closed) return;
            if (decision is null)
            {
                Status.Text = "완료된 판단을 선택하세요.";
                return;
            }
            var response = ResearchJson.Read<ResearchAnalysisResult>(decision.Body);
            var targets = response.Judgments.Where(item => item.Action is "select" or "maintain")
                .Select(item => item.InstrumentId).ToArray();
            _draftDecision = decision.DecisionId;
            DraftTargets.ItemsSource = targets;
            DraftTargets.SelectedIndex = targets.Length > 0 ? 0 : -1;
            Sections.SelectedItem = StrategyTab;
            DraftStatus.Text = targets.Length == 0 ? "이 판단에 선택 또는 유지 종목이 없습니다." : $"판단 {decision.DecisionId:D}";
        }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception ex) { if (!_closed) Status.Text = ex.Message; }
    }

    private async void GenerateDraft_Click(object sender, RoutedEventArgs e)
    {
        if (_draftDecision is not { } decision || DraftTargets.SelectedItem is not string instrument)
        {
            DraftStatus.Text = "작업과 판단에서 완료된 판단과 종목을 선택하세요.";
            return;
        }
        await DraftActionAsync("격리 초안 생성 중", async token =>
        {
            var draft = await Task.Run(() => _strategyLab.GenerateAsync(decision, instrument, token), token);
            if (_closed) return;
            await LoadDraftsAsync(draft.Id);
            DraftStatus.Text = "초안을 저장했습니다. 코드 검토를 실행할 수 있습니다.";
        });
    }

    private async void ReloadDrafts_Click(object sender, RoutedEventArgs e) =>
        await LoadDraftsAsync(SelectedDraft?.Draft.Id);

    private async Task LoadDraftsAsync(Guid? selected = null)
    {
        try
        {
            var drafts = await Task.Run(() => _store.Drafts(), _draftCancellation.Token);
            if (_closed) return;
            var rows = drafts.Select(draft => new DraftRow(draft,
                $"{draft.InstrumentId.Split('/')[^1]} · {draft.Interval} · {Korea(draft.CreatedAtUtc)}")).ToArray();
            DraftVersions.ItemsSource = rows;
            DraftVersions.SelectedItem = rows.FirstOrDefault(draft => draft.Draft.Id == selected) ?? rows.FirstOrDefault();
        }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception ex) { if (!_closed) DraftStatus.Text = ex.Message; }
    }

    private async void Draft_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ReplayWindows.ItemsSource = null;
        ReplayChart.Data = null;
        if (SelectedDraft is { Draft: var draft })
            await ShowDraftAsync(draft);
    }

    private void ReplayWindow_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        ReplayChart.Data = (ReplayWindows.SelectedItem as ReplayChartRow)?.Chart;

    private async Task ShowDraftAsync(ResearchStrategyDraft draft)
    {
        try
        {
            var detail = await Task.Run(() =>
            {
                var validation = _store.Validation(draft.Id);
                var charts = validation is not null && _store.Dataset(validation.DatasetId) is { } data &&
                    data.Hash == validation.DatasetHash && validation.SourceHash == draft.SourceHash
                    ? validation.Windows.Select(w => new ReplayChartRow(w.Name, ResearchChartDataAdapter.Validation(draft, data, w))).ToArray()
                    : [];
                return (_strategyLab.ReadSource(draft), _strategyLab.SourceMatches(draft), _store.DraftReview(draft.Id), validation, charts);
            }, _draftCancellation.Token);
            if (_closed || SelectedDraft?.Draft.Id != draft.Id) return;
            ReplayWindows.ItemsSource = detail.charts;
            ReplayWindows.SelectedIndex = detail.charts.Length > 0 ? 0 : -1;
            DraftSource.Text = _draftLoadedSource = detail.Item1;
            var spec = draft.Spec;
            var text = new StringBuilder().AppendLine(draft.Summary)
                .AppendLine($"{draft.InstrumentId} · {draft.Interval} · 정보 기준 {Korea(draft.InformationCutoffUtc)} KST")
                .AppendLine($"전략 소스 SHA-256 {draft.SourceHash}").AppendLine($"결정 {draft.DecisionId?.ToString("D") ?? "직접 입력"}")
                .AppendLine().AppendLine($"진입  {spec.Entry}").AppendLine($"청산  {spec.Exit}").AppendLine($"준비 봉  {spec.WarmupBars}")
                .AppendLine($"보유 규칙  {spec.PositionRule}").AppendLine($"중단 조건  {spec.StopCondition}").AppendLine();
            if (!detail.Item2) text.AppendLine("파일이 바뀌어 이 판본으로 검토·검증할 수 없습니다. 수정본을 새 판본으로 등록하세요.");
            if (detail.Item3 is { } review)
            {
                text.AppendLine(review.Passed ? "코드 검토 통과" : "코드 검토 보류");
                if (review.Error is { } error) text.AppendLine(error);
                foreach (var line in review.Diagnostics) text.AppendLine(line);
                foreach (var issue in review.Findings) text.AppendLine($"{issue.Severity} · {issue.Line}행 · {issue.Impact}\n  {issue.Suggestion}");
                text.AppendLine();
            }
            if (detail.Item4 is { } validation)
            {
                text.AppendLine(validation.Passed ? "시간순 검증 통과" : "검증 기준 미달")
                    .AppendLine($"데이터셋 {validation.DatasetId:D} · SHA-256 {validation.DatasetHash}");
                foreach (var window in validation.Windows)
                    text.AppendLine($"{window.Name} · {Korea(window.FromUtc)} ~ {Korea(window.ThroughUtc)} KST")
                        .AppendLine($"처리 {window.Candidate.ExaminedBars}봉 · 신호 {window.Candidate.Signals}건 · 거래 {window.Candidate.Metrics.Trades}건 · 차단 {window.Candidate.BlockedSignals}건")
                        .AppendLine($"순손익 {window.Candidate.Metrics.NetProfit:N2} {window.Currency} · 낙폭 {window.Candidate.Metrics.MaxDrawdown:P2} · 비용 2배 {window.DoubleCostNetProfit:N2}")
                        .AppendLine($"이동평균 기준 {window.Reference.NetProfit:N2} · 활성 비교 {window.Champion?.NetProfit.ToString("N2") ?? "미설정"} · 현금 0")
                        .AppendLine();
                foreach (var failure in validation.Failures) text.AppendLine(failure);
            }
            DraftReport.Text = text.ToString();
        }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception ex)
        {
            if (_closed || SelectedDraft?.Draft.Id != draft.Id) return;
            DraftSource.Clear();
            _draftLoadedSource = null;
            DraftReport.Text = ex.Message;
        }
    }

    private async void SaveDraftEdit_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedDraft is not { Draft: var draft }) return;
        var source = DraftSource.Text;
        await DraftActionAsync("소스 판본 저장 중", async token =>
        {
            var replacement = await Task.Run(() => _strategyLab.SaveEditedVersion(draft.Id, source), token);
            if (_closed) return;
            await LoadDraftsAsync(replacement.Id);
            DraftStatus.Text = replacement.Id == draft.Id ? "저장된 내용과 같습니다." : "새 판본으로 저장했습니다.";
        });
    }

    private async void ReviewDraft_Click(object sender, RoutedEventArgs e)
    {
        if (!UneditedDraft(out var draft)) return;
        await DraftActionAsync("격리 컴파일과 Codex 코드 검토 중", async token =>
        {
            var review = await Task.Run(() => _strategyLab.ReviewAsync(draft.Id, token), token);
            if (_closed) return;
            await ShowDraftAsync(draft);
            DraftStatus.Text = review.Passed ? "코드 검토 통과" : "코드 검토 보류 · 명세와 검증에서 확인하세요.";
        });
    }

    private async void TestDraft_Click(object sender, RoutedEventArgs e)
    {
        if (!UneditedDraft(out var draft)) return;
        await DraftActionAsync("완성봉 시간순 검증 중", async token =>
        {
            var report = await Task.Run(() => _strategyLab.BacktestAsync(draft.Id, null, token), token);
            if (_closed) return;
            await ShowDraftAsync(draft);
            DraftStatus.Text = report.Passed ? "시간순 검증 통과" : "검증 기준 미달 · 명세와 검증에서 확인하세요.";
        });
    }

    private bool UneditedDraft(out ResearchStrategyDraft draft)
    {
        draft = SelectedDraft?.Draft!;
        if (draft is null) return false;
        if (DraftSource.Text == _draftLoadedSource) return true;
        DraftStatus.Text = "편집한 소스를 새 판본으로 등록하세요.";
        return false;
    }

    private async Task DraftActionAsync(string label, Func<CancellationToken, Task> operation)
    {
        if (_workingOnDraft || _closed) return;
        _workingOnDraft = true;
        DraftStatus.Text = label;
        try { await operation(_draftCancellation.Token); }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception ex) { if (!_closed) DraftStatus.Text = ex.Message; }
        finally { _workingOnDraft = false; }
    }
}
