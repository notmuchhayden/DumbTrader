using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using DumbTrader.Services;
using DumbTrader.ViewModels;

namespace DumbTrader.Views;

public partial class AiMonitoringView : UserControl
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private AiMonitoringViewModel Model => (AiMonitoringViewModel)DataContext;
    private const string Hint = "한국 시각 · 최신순    |    AI 발표를 선택하면 당시 자료가 열립니다.";

    private long _lastReasoningVersion = -1;
    private Guid? _selectedReasoningSessionId;
    private sealed record ReasoningSessionRow(Guid SessionId, string StartedText, string AccountText,
        string ModelText, string Status, int CandidateCount, string DurationText, string SummaryText,
        AiReasoningSessionLog Raw)
    {
        public string AnalysisKind => Raw.AnalysisKind;
        public string WaitText => (Raw.WaitMs / 1000d).ToString("0.0", CultureInfo.InvariantCulture);
    }
    private sealed record ReasoningStepRow(string RoundText, string TimeText, string Action, long ElapsedMs,
        string Summary, string? Detail);

    private async void ShowMarketData(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        button.IsEnabled = false;
        try
        {
            var report = await Model.DataReportAsync();
            if (IsLoaded)
                new Window
                {
                    Title = "시장 데이터 현황", Owner = Window.GetWindow(this),
                    WindowStartupLocation = WindowStartupLocation.CenterOwner,
                    Width = Math.Min(820,SystemParameters.WorkArea.Width),
                    Height = Math.Min(650,SystemParameters.WorkArea.Height),
                    Content = new TextBox
                    {
                        Text = report, IsReadOnly = true, Padding = new Thickness(16),
                        TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
                    }
                }.ShowDialog();
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { MessageBox.Show($"저장소 조회 실패 · {error.GetType().Name}", "시장 데이터 현황"); }
        finally { button.IsEnabled = true; }
    }

    public AiMonitoringView()
    {
        InitializeComponent();
        ScalpStrategy.Items.Add("전체 전략");
        foreach (var strategy in RealtimeStrategies.All) ScalpStrategy.Items.Add(strategy.Label);
        ScalpStrategy.SelectedIndex = 0;
        ScalpStrategy.SelectionChanged += (_,_) => FilterScalps();
        ScalpMarket.SelectionChanged += (_,_) => FilterScalps();
        ScalpResult.SelectionChanged += (_,_) => FilterScalps();
        TradeDate.SelectionChanged += (_,_) => FilterScalps();
        TradeHorizon.SelectionChanged += (_,_) => FilterScalps();
        ScalpGrid.SelectionChanged += (_,_) => ShowTradeDetails();
        OtherTradeGrid.SelectionChanged += (_,_) => ShowTradeDetails();
        _timer.Tick += (_, _) => RefreshSelectedTab();
        MonitoringTabs.SelectionChanged += (_, e) =>
        {
            if (e.OriginalSource != MonitoringTabs) return;
            _timer.Interval = MarketTab.IsSelected ? TimeSpan.FromMilliseconds(250) : TimeSpan.FromSeconds(2);
            RefreshSelectedTab();
        };
        Chart.PinClicked += d => Model.Freeze(d);
        DetailHost.DataContextChanged += (_, _) => Inspector.Text = Hint;
        Chart.Inspected += (row, text) =>
        {
            Model.Detail?.Highlight(row);
            Inspector.Text = string.IsNullOrEmpty(text) ? Hint : text +
                (row == null ? "   ·   참고 지표" : $"   ·   {row.Caption}   {Model.Detail?.Published} 발표");
        };
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        _timer.Start();
        Model.Refresh(MarketTab.IsSelected);
        await Model.ActivateAsync();
        if (IsLoaded && !MarketTab.IsSelected) RefreshSelectedTab();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _timer.Stop();
        ClearScalps();
        Model.Deactivate();
    }

    private void OpenEvent(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).DataContext is not MonitoringEvent row) return;
        if (row.Decision != null) Model.Freeze(row.Decision);
        else Inspector.Text = $"{row.Time}  {row.Kind}  {row.Text}";
    }

    private void InspectEvidence(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).DataContext is not EvidenceRow row || Model.Detail?.Decision is not { } d) return;
        if (!Model.IsReplay) Model.Freeze(d);
        var evidence = Model.Detail!.Evidence.FirstOrDefault(x => x.Source.EvidenceId == row.Source.EvidenceId);
        Model.Detail.Highlight(evidence);
        Inspector.Text = row.Caption + "    " + row.Detail.Replace('\n', ' ');
    }

    private async void ReadIndicatorDetails(object sender, RoutedEventArgs e)
    {
        if (Model.Detail is { } detail) await detail.RequestDetailsAsync();
    }

    private async void ReadAuction(object sender, RoutedEventArgs e)
    {
        if (Model.Detail is { } detail) await detail.LoadAuctionAsync();
    }

    private async void ValidateHistory(object sender, RoutedEventArgs e)
    {
        if (Model.Detail is { } detail) await detail.EvaluateAsync();
    }

    private void RefreshSelectedTab()
    {
        if (DataContext is not AiMonitoringViewModel model) return;
        // Keep the market timeline current while another monitoring tab is open.
        var previous = model.Detail?.Item?.Id;
        model.Refresh(MarketTab.IsSelected);
        if (previous != model.Detail?.Item?.Id) Inspector.Text = Hint;
        if (StatusTab.IsSelected)
            (AnalysisState.Text, PipelineSummaryText.Text, Status.Text) = model.OperationStatus();
        else if (ScalpTab.IsSelected)
            RefreshScalps();
        else if (ResearchTab.IsSelected)
            ResearchResult.Text = model.ResearchStatus();
        else if (ShadowTab.IsSelected)
            ShadowResult.Text = model.ShadowStatus();
        else if (ReasoningLogTab.IsSelected)
            RefreshReasoningLogs();
    }

    private ScalpMonitorRow[] _scalps = [];
    private SupervisorAccount[]? _scalpAccounts;
    private long _scalpVersion = -1;
    private bool _loadingScalps;
    private bool _loadingOther;
    private TradeOrderRow[] _otherTrades = [];
    private DateTimeOffset _tradeNow;
    private bool _ordersFailed;
    private DateTimeOffset _nextOrderRead;

    private void ShowTradeDetails()
    {
        ScalpDetails.Text = OtherTradeGrid.Visibility == Visibility.Visible && OtherTradeGrid.SelectedItem is TradeOrderRow other ? other.Details :
            ScalpGrid.Visibility == Visibility.Visible && ScalpGrid.SelectedItem is ScalpMonitorRow scalp ? scalp.Details : "";
    }

    private async void RefreshOtherTrades(SupervisorAccount[] accounts)
    {
        if (_loadingOther) return;
        _loadingOther = true;
        try
        {
            var model = Model;
            var rows = await Task.Run(() => model.ReadTradeOrders(accounts));
            if (DataContext == model && ReferenceEquals(accounts, _scalpAccounts) &&
                ReferenceEquals(accounts, model.ScalpScope.Accounts))
            {
                if (!_ordersFailed && rows.Length == 0 && _otherTrades.Length == 0) return;
                _ordersFailed = false;
                _otherTrades = rows;
                FilterScalps();
            }
        }
        catch (Exception)
        {
            if (!ReferenceEquals(accounts, _scalpAccounts)) return;
            _ordersFailed = true;
            _otherTrades = [];
            FilterScalps();
        }
        finally { _loadingOther = false; }
    }

    private void ClearScalps()
    {
        _scalpAccounts = null;
        _scalpVersion = -1;
        _scalps = [];
        _otherTrades = [];
        _ordersFailed = false;
        _nextOrderRead = default;
        OtherTradeGrid.ItemsSource = null;
        ScalpGrid.ItemsSource = null;
        ScalpDetails.Text = "";
        ScalpSummary.Text = ScalpProfit.Text = "";
    }

    private async void RefreshScalps()
    {
        var model = Model;
        ScalpCapacity.Text = model.CapacityText;
        var (accounts,version) = model.ScalpScope;
        var now = model.TradeNow;
        var newDay = now.Date != _tradeNow.Date;
        _tradeNow = now;
        TradeClock.Text = $"현재 한국 시각 {now:yyyy-MM-dd HH:mm:ss} KST";
        if (!ReferenceEquals(accounts,_scalpAccounts))
        {
            ClearScalps();
            _scalpAccounts = accounts;
            ScalpSummary.Text = accounts.Length == 0 ? "AI 운용에서 계좌를 적용하세요." : "단타 기록 조회 중…";
        }
        if (accounts.Length == 0) return;
        if (newDay) FilterScalps();
        if (!_loadingOther && (newDay || now >= _nextOrderRead))
        {
            _nextOrderRead = now.AddSeconds(2);
            RefreshOtherTrades(accounts);
        }
        if (_loadingScalps || _scalpVersion == version) return;
        _loadingScalps = true;
        try
        {
            var rows = await model.ScalpRowsAsync(accounts);
            if (DataContext != model || !ReferenceEquals(accounts,_scalpAccounts) ||
                !ReferenceEquals(accounts,model.ScalpScope.Accounts)) return;
            _scalps = rows;
            _scalpVersion = version;
            FilterScalps();
        }
        catch (Exception)
        {
            ClearScalps();
            ScalpSummary.Text = "단타 기록을 읽을 수 없습니다. 잠시 후 다시 조회합니다.";
        }
        finally { _loadingScalps = false; }
    }

    private void FilterScalps()
    {
        var horizon = TradeHorizon.SelectedIndex;
        ScalpGrid.Visibility = horizon is 0 or 1 ? Visibility.Visible : Visibility.Collapsed;
        OtherTradeGrid.Visibility = horizon != 1 ? Visibility.Visible : Visibility.Collapsed;
        var period = horizon == 2 ? "Day" : horizon == 3 ? "Swing" : null;
        var today = TradeDate.SelectedIndex == 0;
        bool Include(DateTimeOffset at) => !today || TimeZoneInfo.ConvertTime(at, MarketTime.Seoul).Date == _tradeNow.Date;
        var orders = _otherTrades.Where(r => Include(r.ReservedAt) && (period == null || r.Horizon == period)).ToArray();
        OtherTradeGrid.ItemsSource = orders;
        ShowTradeDetails();
        if (_scalpAccounts is not { Length: > 0 } || _scalpVersion < 0) return;
        var strategy = ScalpStrategy.SelectedIndex > 0 ? RealtimeStrategies.All[ScalpStrategy.SelectedIndex-1].Id : null;
        var market = (ScalpMarket.SelectedItem as ComboBoxItem)?.Tag as string;
        var category = (ScalpResult.SelectedItem as ComboBoxItem)?.Content as string;
        var rows = _scalps.Where(r => Include(r.Signal.At) && (strategy == null || r.Signal.Strategy == strategy) &&
            (market == null || r.Signal.Market == market) && (category switch
            {
                null or "전체 결과" => true,
                "주문 후보" => r.Candidate,
                _ => r.Category == category
            })).ToArray();
        var selected = (ScalpGrid.SelectedItem as ScalpMonitorRow)?.Signal.Id;
        ScalpGrid.ItemsSource = rows;
        ScalpGrid.SelectedItem = rows.FirstOrDefault(r=>r.Signal.Id == selected) ?? rows.FirstOrDefault();
        var scope = today ? "오늘" : "최근 기록";
        var orderSummary = _ordersFailed ? "주문 기록 조회 실패" : $"일반 주문 {orders.Length:N0}건";
        var previous = today && rows.Length == 0 && _scalps.Length > 0 && !Include(_scalps[0].Signal.At)
            ? $" · 마지막 단타 신호 {TimeZoneInfo.ConvertTime(_scalps[0].Signal.At, MarketTime.Seoul):MM-dd HH:mm:ss}" : "";
        ScalpSummary.Text = $"{scope} · " + (horizon is 2 or 3 ? orderSummary :
            (horizon == 0 ? orderSummary + " · " : "") +
            (rows.Length == 0 ? $"조건에 맞는 단타 신호 없음{previous}" :
            $"신호 {rows.Length:N0}건   주문 후보 {rows.Count(r=>r.Candidate):N0}건   진입 체결 {rows.Count(r=>r.HasEntryFill):N0}건   전량 청산 {rows.Count(r=>r.Closed):N0}건" +
            Environment.NewLine + string.Join("   ",rows.GroupBy(r=>r.Category).OrderByDescending(g=>g.Count())
                .Select(g=>$"{g.Key} {g.Count():N0}건"))));
        ScalpProfit.Visibility = horizon is 2 or 3 ? Visibility.Collapsed : Visibility.Visible;
        var totals = rows.Where(r=>r.Realized.HasValue).GroupBy(r=>r.Signal.Currency)
            .Select(g=>ScalpMonitorRow.Money(g.Sum(r=>r.Realized!.Value),g.Key)).ToArray();
        var missing = rows.Count(r=>r.Closed && r.Realized == null);
        ScalpProfit.Text = "단타 실현손익    " + (totals.Length == 0 ? "—" : string.Join("    ·    ",totals)) +
            (missing > 0 ? $"    ·    금액 미확인 {missing}건 제외" : "");
    }

    private void OpenLog(object sender, RoutedEventArgs e) => ShowReasoningLog(Model.Detail?.Decision?.AnalysisSessionId);

    internal void ShowReasoningLog(string? analysisSessionId)
    {
        // A previous market filter must not hide the session linked to the selected announcement.
        ReasoningMarketFilter.SelectedIndex = 0;
        ReasoningAutoSelectCheck.IsChecked = false;
        _selectedReasoningSessionId = Guid.TryParse(analysisSessionId, out var id) ? id : Guid.Empty;
        ReasoningLogTab.IsSelected = true;
        RefreshReasoningLogs(force: true);
    }

    private void RefreshReasoningLogs(bool force = false)
    {
        var (version, sessions) = Model.ReasoningLogs();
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

        var requested = ReasoningAutoSelectCheck.IsChecked == true ? null : _selectedReasoningSessionId;
        var target = requested is { } id ? rows.FirstOrDefault(row => row.SessionId == id) : rows.FirstOrDefault();
        ReasoningSessionGrid.ItemsSource = rows;
        ReasoningSessionGrid.SelectedItem = target;
        if (target is null)
        {
            ReasoningStepsGrid.ItemsSource = Array.Empty<ReasoningStepRow>();
            ReasoningDetailText.Text = string.Empty;
            ReasoningWarningsText.Text = requested.HasValue
                ? "해당 발표의 AI 추론 로그가 남아 있지 않습니다."
                : "아직 기록된 AI 추론 로그가 없습니다.";
        }
        else
        {
            ReasoningSessionGrid.ScrollIntoView(target);
        }
    }

    private void RenderSelectedReasoningSession(AiReasoningSessionLog session)
    {
        _selectedReasoningSessionId = session.SessionId;
        ReasoningWarningsText.Text = $"매매 성향 {session.TradingStyle} · 투자 기간 {session.InvestmentHorizon} · " + (session.Warnings.Count > 0
            ? $"경고: {string.Join(" | ", session.Warnings)}"
            : "경고 없음");

        var stepRows = session.Steps.Select(step =>
        {
            var localTime = TimeZoneInfo.ConvertTime(step.TimestampUtc, MarketTime.Seoul);
            return new ReasoningStepRow(
                step.Round > 0 ? step.Round.ToString(CultureInfo.InvariantCulture) : "—",
                localTime.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                step.Action,
                step.ElapsedMs,
                Model.DisplayStocks(step.Summary),
                step.Detail is null || step.Detail.StartsWith("분할 ", StringComparison.Ordinal)
                    ? step.Detail : Model.DisplayStocks(step.Detail));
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
        if (ReasoningLogTab?.IsSelected != true) return;
        _selectedReasoningSessionId = null;
        RefreshReasoningLogs(force: true);
    }

    private void ReasoningAutoSelectCheck_Checked(object sender, RoutedEventArgs e)
    {
        if (ReasoningLogTab?.IsSelected == true) RefreshReasoningLogs(force: true);
    }

    private void ClearReasoningLogs_Click(object sender, RoutedEventArgs e)
    {
        Model.ClearReasoningLogs();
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
