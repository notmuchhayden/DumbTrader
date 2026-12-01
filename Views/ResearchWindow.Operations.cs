using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using DumbTrader.Services;
using DumbTrader.ViewModels;

namespace DumbTrader.Views;

public partial class ResearchWindow
{
    private readonly StrategyOperationsService _operations;
    private readonly StrategyOperationRuntime _operationRuntime;
    private bool _operationBusy;
    private bool _loadingOperations;
    private sealed record OperationChoice(Guid Id, string Label);
    private sealed record AutomaticRow(string Target, string Phase, string Detail, string Created, Guid DecisionId);

    private async void RefreshOperations_Click(object sender, RoutedEventArgs e) => await RefreshOperationsAsync();

    private async Task RefreshOperationsAsync(Guid? selectedRun = null)
    {
        if (_closed || _loadingOperations || (_operationBusy && selectedRun is null)) return;
        _loadingOperations = true;
        try
        {
            var selectedValidation = (OperationValidations.SelectedItem as OperationChoice)?.Id;
            var priorRun = selectedRun ?? (OperationRuns.SelectedItem as OperationChoice)?.Id;
            var (validations, runs, report, plans) = await Task.Run(() =>
            {
                var options = _store.Drafts().Select(draft => (Draft: draft, Result: _store.Validation(draft.Id)))
                    .Where(item => item.Result is { Passed: true })
                    .Select(item => new OperationChoice(item.Result!.Id,
                        $"{item.Draft.Instrument.Symbol} · {item.Draft.Interval} · {Korea(item.Draft.CreatedAtUtc)}")).ToArray();
                var records = _store.Runs();
                var id = records.FirstOrDefault(run => run.Definition.Id == priorRun)?.Definition.Id ?? records.FirstOrDefault()?.Definition.Id;
                return (options, records, id is { } detail ? _store.RunReport(detail) : null, _store.StrategyPlans());
            }, _draftCancellation.Token);
            if (_closed) return;
            OperationValidations.ItemsSource = validations;
            OperationValidations.SelectedItem = validations.FirstOrDefault(row => row.Id == selectedValidation) ?? validations.FirstOrDefault();
            var choices = runs.Select(run => new OperationChoice(run.Definition.Id,
                $"{Mode(run.Definition.Mode)} · {run.Definition.Account} · {run.Definition.Target.Instrument.Symbol} · {State(run.Checkpoint.State)} · {Korea(run.Definition.StartedAtUtc)}")).ToArray();
            OperationRuns.ItemsSource = choices;
            OperationRuns.SelectedItem = choices.FirstOrDefault(row => row.Id == report?.Run.Definition.Id);
            AutomationPlans.ItemsSource = plans.Select(plan => new AutomaticRow($"{plan.InstrumentId} · {plan.Interval}",
                plan.State switch
                {
                    "draft" => "초안", "review" => "코드 검토", "samples" => "자료 대기", "validation" => "시간순 검증",
                    "shadow" => "그림자", "replacement" => "교체 대기", "paper" => "모의", "failed" => "보류", _ => "종료"
                }, plan.Detail, Korea(plan.CreatedAtUtc), plan.DecisionId)).ToArray();
            ShowOperation(report);
            if (!_operationBusy)
                OperationStatus.Text = (_operationRuntime.Connected ? "시세 연결됨" : "시세 연결 대기") +
                    (validations.Length == 0 ? " · 시간순 검증을 통과한 판본이 필요합니다." : "");
        }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception ex) { if (!_closed) OperationStatus.Text = ex.Message; }
        finally { _loadingOperations = false; }
    }

    private async void OperationRun_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingOperations || OperationRuns.SelectedItem is not OperationChoice row) return;
        try
        {
            var report = await Task.Run(() => _store.RunReport(row.Id), _draftCancellation.Token);
            if (!_closed && (OperationRuns.SelectedItem as OperationChoice)?.Id == row.Id) ShowOperation(report);
        }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception ex) { if (!_closed) OperationStatus.Text = ex.Message; }
    }

    private async void StartShadow_Click(object sender, RoutedEventArgs e) => await StartOperationAsync("shadow");

    private async void StartPaper_Click(object sender, RoutedEventArgs e) => await StartOperationAsync("paper");

    private Task StartOperationAsync(string mode)
    {
        if (OperationValidations.SelectedItem is not OperationChoice validation)
        {
            OperationStatus.Text = "검증을 통과한 판본을 선택하세요.";
            return Task.CompletedTask;
        }
        var alias = OperationAccount.Text;
        return ChangeOperationAsync(() => _operations.Start(validation.Id, alias, mode));
    }

    private async void StopOperation_Click(object sender, RoutedEventArgs e)
    {
        if (OperationRuns.SelectedItem is OperationChoice row)
            await ChangeOperationAsync(() => _operations.Stop(row.Id));
    }

    private async void ReplaceOperation_Click(object sender, RoutedEventArgs e)
    {
        if (OperationRuns.SelectedItem is OperationChoice row && OperationValidations.SelectedItem is OperationChoice validation)
            await ChangeOperationAsync(() => _operations.ScheduleReplacement(row.Id, validation.Id));
    }

    private async Task ChangeOperationAsync(Func<StrategyRun> change)
    {
        if (_operationBusy || _loadingOperations) return;
        _operationBusy = true;
        try
        {
            var run = await Task.Run(change, _draftCancellation.Token);
            if (_closed) return;
            await RefreshOperationsAsync(run.Definition.Id);
            OperationStatus.Text = run.Checkpoint.Detail;
        }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception ex) { if (!_closed) OperationStatus.Text = ex.Message; }
        finally { _operationBusy = false; }
    }

    private void ShowOperation(StrategyRunReport? report)
    {
        OperationChart.Data = report is null ? null : ResearchChartDataAdapter.Operation(report);
        if (report is null) { OperationReport.Clear(); return; }
        var run = report.Run;
        var cp = run.Checkpoint;
        var definition = run.Definition;
        var text = new StringBuilder();
        text.AppendLine($"{definition.Target.InstrumentId} · {definition.Target.Interval} · {Mode(definition.Mode)} · {State(cp.State)}");
        text.AppendLine($"운용 {definition.Id:D} · 검증 {definition.ValidationId:D}").AppendLine(cp.Detail);
        text.AppendLine($"평가 봉 {cp.Bars:N0} · 신호 {cp.Signals:N0} · 재평가 일치 {cp.Agreement:N0} · 불일치 {cp.Differences:N0} · 공백 {cp.Gaps:N0}");
        if (definition.Mode == "shadow")
            text.AppendLine(report.ShadowQualified ? "그림자 운용 조건 충족" : "그림자 통과 조건 · 24시간, 완성봉 10개, 신호 2개, 재평가 전부 일치, 공백 없음");
        if (report.Account is { } account)
            text.AppendLine(CultureInfo.InvariantCulture,
                $"계정 {account.Alias} · 가용 {account.Available:N2} · 예약 {account.Reserved:N2} · 자산 {account.Equity:N2} {account.Currency}");
        if (cp.Position is { } position && definition.Mode == "paper")
        {
            var equity = PaperExecution.Equity(definition.Target.Instrument, definition.Policy, position, position.MarkPrice ?? 0);
            text.AppendLine(CultureInfo.InvariantCulture, $"모의 잔고 {position.Quantity:N0} · 평단 {position.AveragePrice:G10} · 자산 {equity:N2} {definition.Target.Instrument.Currency}");
            text.AppendLine(CultureInfo.InvariantCulture, $"누적 실현손익과 진입 비용 {position.RealizedNet:N2} · 총비용 {position.PaidCosts:N2} · 최대낙폭 {position.Drawdown:P2} · 체결 {report.Fills:N0}건");
        }
        if (cp.Order is { } order) text.AppendLine($"대기 {order.Action} {order.Remaining:N0} · 만료 {Korea(order.DeadlineUtc)}");
        if (cp.Next is { } next) text.AppendLine($"보유분 청산 후 교체할 검증 판본 {next.ValidationId:D}");
        foreach (var entry in report.Events)
            text.AppendLine(CultureInfo.InvariantCulture,
                $"{Korea(entry.ObservedAtUtc ?? entry.AtUtc)}   {entry.Kind}/{entry.Status} {entry.Action} {entry.Quantity}  {entry.Price:G10}   {entry.Detail}");
        OperationReport.Text = text.ToString();
    }

    private static string Mode(string mode) => mode == "shadow" ? "그림자" : "모의";
    private static string State(string state) => state switch { "running" => "운용 중", "stopping" => "청산 대기", _ => "종료" };
}
