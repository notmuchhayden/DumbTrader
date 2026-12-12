using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using DumbTrader.Services;
using Microsoft.Extensions.DependencyInjection;

namespace DumbTrader.Views;

public partial class MarketSupervisorView : UserControl
{
    private readonly MarketSupervisor _supervisor;
    private readonly SupervisorStore _store;
    private readonly AccountService? _accountService;
    private readonly IReadOnlyDictionary<string, string[]> _codexModels;
    private readonly DispatcherTimer _timer;
    private string? _error;
    private long _lastReasoningVersion = -1;
    private Guid? _selectedReasoningSessionId;
    private sealed record EffortChoice(string Label, string Value);
    private sealed record CatalogRow(string Id, string Label, string Regime, int IntervalMinutes, string File,
        string Markets, string Directions, string EntryRule, string ExitRule, string BestFor, string AvoidWhen);
    private sealed record ReasoningSessionRow(Guid SessionId, string StartedText, string AccountText,
        string ModelText, string Status, int CandidateCount, string DurationText, string SummaryText,
        AiReasoningSessionLog Raw);
    private sealed record ReasoningStepRow(string RoundText, string TimeText, string Action, long ElapsedMs,
        string Summary, string? Detail);

    internal MarketSupervisorView(IServiceProvider provider)
    {
        InitializeComponent();
        _supervisor = provider.GetRequiredService<MarketSupervisor>();
        _store = provider.GetRequiredService<SupervisorStore>();
        _accountService = provider.GetService<AccountService>();
        _codexModels = SupervisorCodexSettings.CachedModels();
        CodexModel.ItemsSource = _codexModels.Keys.ToArray();
        try
        {
            var preferences = _store.LoadCodexSettings() ??
                new SupervisorCodexSettings(provider.GetRequiredService<StrategyCandidateRepository>().LoadOptions().Model, null);
            CodexModel.Text = preferences.Model ?? "";
            SetEfforts(preferences.Effort);
        }
        catch (Exception ex)
        {
            SetEfforts(null);
            CodexSettingsStatus.Text = $"설정을 읽는 중 오류가 발생했습니다. {ex.Message}";
        }

        LoadRiskInputs(_supervisor.RiskSettings);

        CodexModel.AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler((_, _) =>
            Dispatcher.InvokeAsync(() => SetEfforts(CodexEffort.SelectedValue as string))), handledEventsToo: true);
        CatalogGrid.ItemsSource = _supervisor.Strategies.Select(row => new CatalogRow(
            row.Id,
            row.Label,
            row.Regime,
            row.IntervalMinutes,
            row.File,
            string.Join(", ", row.Markets.Select(market => market == "Stock" ? "국내주식" : "해외선물")),
            string.Join(", ", row.Directions),
            row.EntryRule ?? "—",
            row.ExitRule ?? "—",
            row.BestFor ?? "—",
            row.AvoidWhen ?? "—"
        )).ToArray();
        if (CatalogGrid.Items.Count > 0) CatalogGrid.SelectedIndex = 0;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _timer.Tick += (_, _) => Refresh();
        Loaded += async (_, _) => { _timer.Start(); await ReadAccountsAsync(); };
        Unloaded += (_, _) => _timer.Stop();
    }

    private void CatalogGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CatalogGrid.SelectedItem is not CatalogRow selected)
        {
            CatalogEntryRuleText.Text = "전략을 선택하면 상세 규칙을 확인할 수 있습니다.";
            CatalogExitRuleText.Text = string.Empty;
            CatalogBestForText.Text = string.Empty;
            CatalogAvoidWhenText.Text = string.Empty;
            return;
        }

        CatalogEntryRuleText.Text = selected.EntryRule;
        CatalogExitRuleText.Text = selected.ExitRule;
        CatalogBestForText.Text = selected.BestFor;
        CatalogAvoidWhenText.Text = selected.AvoidWhen;
    }

    private void LoadRiskInputs(SupervisorRiskSettings risk)
    {
        MaxPositionPctInput.Text = (risk.MaxPositionPercent * 100m).ToString("0.##", CultureInfo.InvariantCulture);
        MaxConcurrentInput.Text = risk.MaxConcurrentPositions.ToString(CultureInfo.InvariantCulture);
        MaxRiskPctInput.Text = (risk.MaxRiskPerTradePercent * 100m).ToString("0.##", CultureInfo.InvariantCulture);
        DailyLossPctInput.Text = (risk.DailyLossLimitPercent * 100m).ToString("0.##", CultureInfo.InvariantCulture);
        CancelEntrySecInput.Text = risk.UnfilledEntryCancelSeconds.ToString(CultureInfo.InvariantCulture);
        ReplaceExitSecInput.Text = risk.UnfilledExitReplaceSeconds.ToString(CultureInfo.InvariantCulture);
    }

    private void SetEfforts(string? selected)
    {
        var values = SupervisorCodexSettings.EffortsFor(CodexModel.Text.Trim(), _codexModels);
        if (CodexEffort.ItemsSource is EffortChoice[] current &&
            current.Skip(1).Select(row => row.Value).SequenceEqual(values))
            return;
        CodexEffort.ItemsSource = new[] { new EffortChoice("모델 기본값", "") }
            .Concat(values.Select(value => new EffortChoice(value switch
            {
                "none" => "사용 안 함 (none)", "minimal" => "최소 (minimal)", "low" => "낮음 (low)",
                "medium" => "보통 (medium)", "high" => "높음 (high)", "xhigh" => "매우 높음 (xhigh)",
                "max" => "최대 (max)", "ultra" => "울트라 (ultra)", _ => value
            }, value))).ToArray();
        CodexEffort.SelectedValue = values.Contains(selected, StringComparer.Ordinal) ? selected : "";
    }

    private void SaveCodexSettings_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var preferences = SupervisorCodexSettings.FromInput(CodexModel.Text, CodexEffort.SelectedValue as string);
            if (preferences is { Model: { } model, Effort: { } effort } && _codexModels.TryGetValue(model, out var valid) &&
                !valid.Contains(effort, StringComparer.Ordinal))
                throw new ArgumentException("선택한 모델이 지원하는 추론 강도를 선택하세요.");
            _store.SaveCodexSettings(preferences);
            CodexSettingsStatus.Text = "저장했습니다. 다음 AI 분석부터 적용됩니다.";
        }
        catch (Exception ex) { CodexSettingsStatus.Text = ex.Message; }
    }

    private void SaveRiskSettings_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            static decimal ParsePct(string text, string label) =>
                decimal.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v > 0 && v <= 100
                    ? v / 100m
                    : throw new ArgumentException($"{label}에 0~100 사이의 숫자를 입력하세요.");

            static int ParseInt(string text, string label, int min, int max) =>
                int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) && v >= min && v <= max
                    ? v
                    : throw new ArgumentException($"{label}에 {min}~{max} 사이의 정수를 입력하세요.");

            var updated = new SupervisorRiskSettings(
                MaxPositionPercent: ParsePct(MaxPositionPctInput.Text, "종목당 최대 투자 비중"),
                MaxConcurrentPositions: ParseInt(MaxConcurrentInput.Text, "최대 동시 보유 종목 수", 1, 30),
                MaxRiskPerTradePercent: ParsePct(MaxRiskPctInput.Text, "1회 최대 손실 한도"),
                DailyLossLimitPercent: ParsePct(DailyLossPctInput.Text, "일일 손실 킬 스위치 한도"),
                UnfilledEntryCancelSeconds: ParseInt(CancelEntrySecInput.Text, "미체결 진입 취소 시간", 15, 600),
                UnfilledExitReplaceSeconds: ParseInt(ReplaceExitSecInput.Text, "미체결 청산 정정 시간", 10, 300));

            _supervisor.UpdateRiskSettings(updated);
            LoadRiskInputs(_supervisor.RiskSettings);
            RiskSettingsStatus.Text = "리스크 및 포지션 사이징 설정을 저장했습니다. 즉시 반영됩니다.";
            Refresh();
        }
        catch (Exception ex)
        {
            RiskSettingsStatus.Text = ex.Message;
        }
    }

    private async Task ReadAccountsAsync()
    {
        try
        {
            var choices = await _supervisor.ListAccountsAsync(CancellationToken.None);
            var saved = _store.LoadSelectedAccounts();
            SetAccounts(StockAccount, choices, "Stock", saved);
            SetAccounts(FutureAccount, choices, "OFuture", saved);
            _error = null;
        }
        catch (Exception ex) { _error = $"계좌 목록 · {ex.Message}"; }
        Refresh();
    }

    private void SetAccounts(ComboBox combo, SupervisorAccount[] choices, string market, SupervisorSavedAccountSelection[] saved)
    {
        var none = new SupervisorAccount("", "선택 안 함", market);
        var accounts = new[] { none }.Concat(choices.Where(row => row.Market == market)).ToArray();
        var activeKey = (combo.SelectedItem as SupervisorAccount is { Number.Length: > 0 } current ? current.Key : null) ??
            _supervisor.Accounts.FirstOrDefault(account => account.Market == market)?.Key;

        SupervisorAccount? selected = activeKey is not null
            ? accounts.FirstOrDefault(row => row.Key == activeKey)
            : null;

        if (selected is null)
        {
            var savedNumber = saved.FirstOrDefault(s => s.Market == market)?.AccountNumber
                ?? (_accountService?.CurrentAccount?.AccountNumber);
            if (!string.IsNullOrWhiteSpace(savedNumber))
            {
                selected = accounts.FirstOrDefault(row =>
                    row.Number.Length > 0 && XingAccountAccess.Matches(row.Number, savedNumber));
            }
        }

        // 해당 시장에 계좌가 정확히 1개뿐이면 편의상 기본 선택으로 제공
        if (selected is null)
        {
            var marketChoices = choices.Where(row => row.Market == market).ToArray();
            if (marketChoices.Length == 1)
                selected = marketChoices[0];
        }

        combo.ItemsSource = accounts;
        combo.SelectedItem = selected ?? none;
    }

    private void Apply_Click(object sender, RoutedEventArgs e) => Apply(Selected(), auto: false, analyze: false);
    private async void Accounts_Click(object sender, RoutedEventArgs e) => await ReadAccountsAsync();

    private void Reanalyze_Click(object sender, RoutedEventArgs e)
    {
        _supervisor.TriggerImmediateAnalysis();
        Refresh();
    }

    private void ResetKillSwitch_Click(object sender, RoutedEventArgs e)
    {
        _supervisor.ResetKillSwitch();
        Refresh();
    }

    private void Analysis_Click(object sender, RoutedEventArgs e)
    {
        if (_supervisor.AnalysisEnabled)
        {
            _supervisor.StopAnalysis();
            _error = null;
            Refresh();
            return;
        }
        var selected = Selected();
        if (selected.Length == 0)
        {
            _error = "AI 운용에 사용할 계좌를 선택하세요.";
            Refresh();
            return;
        }
        Apply(selected, auto: false, analyze: true);
    }

    private void Auto_Click(object sender, RoutedEventArgs e)
    {
        if (_supervisor.Automatic)
        {
            Apply(_supervisor.Accounts, auto: false, analyze: true);
            return;
        }
        if (!_supervisor.AnalysisEnabled) return;
        var selected = _supervisor.Accounts;
        var risk = _supervisor.RiskSettings;
        var labels = string.Join("\n", selected.Select(row => row.Label));
        var confirmMessage =
            $"다음 계좌에서 AI 선정 종목 및 카탈로그 전략의 주문을 자동 전송합니다.\n\n{labels}\n\n" +
            $"· 종목당 최대 비중: {risk.MaxPositionPercent:P0} / 최대 보유: {risk.MaxConcurrentPositions}종목\n" +
            $"· 일일 손실 한도(킬스위치): {risk.DailyLossLimitPercent:P1}";
        if (MessageBox.Show(confirmMessage, "자동 매매 시작",
            MessageBoxButton.OKCancel, MessageBoxImage.Question) == MessageBoxResult.OK)
            if (_supervisor.AnalysisEnabled) Apply(selected, auto: true, analyze: true);
    }

    private SupervisorAccount[] Selected() => new[]
        {
            ReadSelection(StockAccount, StockPassword), ReadSelection(FutureAccount, FuturePassword)
        }.OfType<SupervisorAccount>().ToArray();

    private SupervisorAccount? ReadSelection(ComboBox choice, PasswordBox password)
    {
        if (choice.SelectedItem is not SupervisorAccount { Number.Length: > 0 } account) return null;
        var prior = _supervisor.Accounts.FirstOrDefault(row => row.Key == account.Key);
        return account with { Password = password.Password.Length > 0 ? password.Password : prior?.Password };
    }

    private void Apply(SupervisorAccount[] accounts, bool auto, bool analyze)
    {
        try
        {
            _supervisor.Configure(accounts, auto, analyze);
            _error = null;
        }
        catch (InvalidOperationException ex) { _error = ex.Message; }
        Refresh();
    }

    private void Refresh()
    {
        var running = _supervisor.AnalysisEnabled;
        var auto = _supervisor.Automatic;
        var summary = _supervisor.GetPipelineSummary();

        Analysis.Tag = running ? "Running" : null;
        AnalysisState.Text = running
            ? (auto ? "● AI 운용 중 · 자동 매매 활성" : "● AI 운용 중 · 분석 전용 (수동 확인 대기)")
            : "○ AI 운용 정지";

        var nextText = summary.NextAnalysisUtc is { } next
            ? $"다음 정기 분석 {TimeZoneInfo.ConvertTime(next, MarketTime.Seoul):HH:mm:ss}"
            : "정기 분석 대기";
        var killText = summary.KillSwitchActive ? "  |  ⚠ 일일 손실 한도 도달(신규 진입 차단)" : "";
        PipelineSummaryText.Text =
            $"스캔 {summary.ScannedCandidates}건 → 유동성 통과 {summary.TradableCandidates}건 → " +
            $"AI 선정 {summary.PlannedInstruments}건 → 전략 배정 {summary.AssignedStrategies}건  |  " +
            $"보유 {summary.OpenPositions}건 · 미체결 {summary.PendingOrders}건  |  {nextText}{killText}";

        Status.Text = _error ?? _supervisor.Message;
        Auto.Content = auto ? "자동 매매 중지" : "자동 매매 시작";
        Auto.IsEnabled = running;
        ReanalyzeButton.IsEnabled = running;
        ResetKillSwitchButton.Visibility = summary.KillSwitchActive ? Visibility.Visible : Visibility.Collapsed;
        if (ResearchTab.IsSelected)
        {
            var items=_supervisor.Accounts.SelectMany(a=>_store.ResearchStatus(a.Key,DateTimeOffset.UtcNow).Concat(_store.LabStatus(a.Key))).ToArray();
            ResearchResult.Text=items.Length==0?"재확인 조건 및 조사 결과 대기":string.Join("\n",items);
        }
        if (ShadowTab.IsSelected)
        {
            var results = _supervisor.Accounts.SelectMany(a => _store.ShadowSummary(a.Key).Concat(_store.OpportunityStatus(a.Key))).ToArray();
            var bars = _supervisor.BarChecks;
            ShadowResult.Text = (results.Length == 0 ? "선택한 계좌의 비교 신호를 기다리는 중입니다." : string.Join("\n\n", results)) +
                $"\n\n이번 실행의 서버 봉 대조 {bars.Checked}건 · OHLCV 수정 {bars.Corrected}건";
        }
        RefreshReasoningLogs();
    }

    internal void ShowReasoningLog(string? analysisSessionId)
    {
        ReasoningLogTab.IsSelected = true;
        if (Guid.TryParse(analysisSessionId, out var id))
        {
            ReasoningAutoSelectCheck.IsChecked = false;
            _selectedReasoningSessionId = id;
        }
        RefreshReasoningLogs(force: true);
        if (Guid.TryParse(analysisSessionId, out var requested) && _selectedReasoningSessionId != requested)
        {
            ReasoningSessionGrid.SelectedItem = null;
            RenderSelectedReasoningSession(null);
            ReasoningWarningsText.Text = "해당 발표의 AI 추론 로그가 남아 있지 않습니다.";
        }
    }

    private void RefreshReasoningLogs(bool force = false)
    {
        var (version, sessions) = _supervisor.GetReasoningLogsSnapshot();
        if (!force && version == _lastReasoningVersion) return;
        _lastReasoningVersion = version;

        var filter = (ReasoningMarketFilter.SelectedItem as ComboBoxItem)?.Tag as string ?? "ALL";
        var filtered = filter == "ALL"
            ? sessions
            : sessions.Where(s => string.Equals(s.Market, filter, StringComparison.Ordinal)).ToArray();

        var rows = filtered.Select(s =>
        {
            var localStart = TimeZoneInfo.ConvertTime(s.StartedAtUtc, MarketTime.Seoul);
            var marketLabel = s.Market == "Stock" ? "주식" : "해외선물";
            var model = string.IsNullOrWhiteSpace(s.Model) ? "기본" : s.Model;
            var effort = string.IsNullOrWhiteSpace(s.Effort) ? "default" : s.Effort;
            var duration = s.CompletedAtUtc is { } end
                ? (end - s.StartedAtUtc).TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)
                : "…";
            var summary = s.FinalSummary ?? (s.Steps.Count > 0 ? s.Steps[^1].Summary : "분석 준비 중");
            return new ReasoningSessionRow(
                s.SessionId,
                localStart.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                $"{marketLabel} · {s.AccountLabel}",
                $"{model} / {effort}",
                s.Status,
                s.CandidateCount,
                duration,
                summary,
                s);
        }).ToArray();

        ReasoningSessionGrid.ItemsSource = rows;
        if (rows.Length == 0)
        {
            _selectedReasoningSessionId = null;
            ReasoningWarningsText.Text = "아직 기록된 AI 추론 로그가 없습니다.";
            ReasoningStepsGrid.ItemsSource = Array.Empty<ReasoningStepRow>();
            ReasoningDetailText.Text = string.Empty;
            return;
        }

        var autoSelect = ReasoningAutoSelectCheck.IsChecked == true;
        var target = (!autoSelect && _selectedReasoningSessionId is { } id
            ? rows.FirstOrDefault(r => r.SessionId == id)
            : null) ?? rows[0];
        ReasoningSessionGrid.SelectedItem = target;
        RenderSelectedReasoningSession(target.Raw);
    }

    private void RenderSelectedReasoningSession(AiReasoningSessionLog? session)
    {
        if (session is null)
        {
            ReasoningWarningsText.Text = string.Empty;
            ReasoningStepsGrid.ItemsSource = Array.Empty<ReasoningStepRow>();
            ReasoningDetailText.Text = string.Empty;
            return;
        }

        _selectedReasoningSessionId = session.SessionId;
        ReasoningWarningsText.Text = session.Warnings.Count > 0
            ? $"경고: {string.Join(" | ", session.Warnings)}"
            : "경고 없음";

        var stepRows = session.Steps.Select(step =>
        {
            var localTime = TimeZoneInfo.ConvertTime(step.TimestampUtc, MarketTime.Seoul);
            return new ReasoningStepRow(
                step.Round > 0 ? step.Round.ToString(CultureInfo.InvariantCulture) : "—",
                localTime.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                step.Action,
                step.ElapsedMs,
                step.Summary,
                step.Detail);
        }).ToArray();
        ReasoningStepsGrid.ItemsSource = stepRows;
        if (stepRows.Length > 0)
        {
            var last = stepRows[^1];
            ReasoningStepsGrid.SelectedItem = last;
            ReasoningDetailText.Text = last.Detail ?? last.Summary;
        }
        else
        {
            ReasoningDetailText.Text = session.FinalSummary ?? "라운드 진행 중입니다.";
        }
    }

    private void ReasoningMarketFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        RefreshReasoningLogs(force: true);
    }

    private void ClearReasoningLogs_Click(object sender, RoutedEventArgs e)
    {
        _supervisor.ClearReasoningLogs();
        _selectedReasoningSessionId = null;
        RefreshReasoningLogs(force: true);
    }

    private void ReasoningSessionGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ReasoningSessionGrid.SelectedItem is ReasoningSessionRow row)
            RenderSelectedReasoningSession(row.Raw);
    }

    private void ReasoningStepsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ReasoningStepsGrid.SelectedItem is ReasoningStepRow row)
            ReasoningDetailText.Text = row.Detail ?? row.Summary;
    }
}
