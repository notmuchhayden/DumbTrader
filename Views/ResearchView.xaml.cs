using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using DumbTrader.Services;
using Microsoft.Extensions.DependencyInjection;

namespace DumbTrader.Views;

public partial class ResearchView : UserControl
{
    private readonly IServiceProvider _services;
    private readonly ResearchOptionsStore _options;
    private readonly ResearchStore _store;
    private readonly DailyResearchMemory _memory;
    private readonly ResearchRuntime _runtime;
    private readonly DispatcherTimer _refresh;
    private bool _busy;
    private bool _closed;

    private sealed record JobRow(Guid Id, string Kind, string Subject, string AsOf, string State, int Attempts, string? Error, bool CanRetry);
    private sealed record SourceRow(string Id, string State, int Calls, string LastSuccess, string NextAttempt);
    private static readonly string[] Efforts = ["기본값", "minimal", "low", "medium", "high", "xhigh", "max", "ultra"];

    internal ResearchView(IServiceProvider service)
    {
        _services = service;
        InitializeComponent();
        _options = service.GetRequiredService<ResearchOptionsStore>();
        _store = service.GetRequiredService<ResearchStore>();
        _memory = service.GetRequiredService<DailyResearchMemory>();
        _runtime = service.GetRequiredService<ResearchRuntime>();
        _strategyLab = service.GetRequiredService<StrategyLabService>();
        _operations = service.GetRequiredService<StrategyOperationsService>();
        _operationRuntime = service.GetRequiredService<StrategyOperationRuntime>();
        _liveReview = service.GetRequiredService<LiveOrderReviewService>();
        _liveOrderPlanner = service.GetRequiredService<LiveOrderPlanner>();
        _stockReviewBroker = service.GetRequiredService<XingStockReviewBroker>();
        _futureReviewBroker = service.GetRequiredService<XingFutureReviewBroker>();
        MemoryDate.SelectedDate = DailyResearchMemory.KoreaDay(DateTimeOffset.UtcNow).ToDateTime(TimeOnly.MinValue);
        Effort.ItemsSource = Efforts;
        ShowOptions();
        _refresh = new DispatcherTimer { Interval = TimeSpan.FromSeconds(12) };
        _refresh.Tick += Refresh_Click;
        _refresh.Tick += async (_, _) =>
        {
            if (Sections.SelectedItem == OperationTab) await RefreshOperationsAsync();
            else if (Sections.SelectedItem == MonitorTab) await RefreshMonitorAsync();
        };
        Sections.SelectionChanged += async (sender, args) =>
        {
            if (ReferenceEquals(args.OriginalSource, sender) && Sections.SelectedItem == OperationTab)
                await RefreshOperationsAsync();
            else if (ReferenceEquals(args.OriginalSource, sender) && Sections.SelectedItem == LiveOrderTab)
                await RefreshLiveReviewAsync(includeAccounts: true);
            else if (ReferenceEquals(args.OriginalSource, sender) && Sections.SelectedItem == MonitorTab)
                await RefreshMonitorAsync();
        };
        Loaded += (_, _) =>
        {
            if (_closed) return;
            _refresh.Start();
            _ = RefreshAsync();
            _ = LoadDraftsAsync(SelectedDraft?.Draft.Id);
            _ = RefreshMonitorAsync();
        };
        Unloaded += (_, _) => _refresh.Stop();
    }

    internal void EndSession()
    {
        if (_closed) return;
        _closed = true;
        _refresh.Stop();
        EnableReviewSend.IsChecked = false;
        ReviewPassword.Clear();
        Volatile.Write(ref _reviewArmedSession, null);
        _draftCancellation.Cancel();
        try { ReleaseReviewQuotes(); }
        catch (Exception ex) { _services.GetRequiredService<LoggingService>().Log($"주문 검토 시세 구독 해제 실패 ({ex.GetType().Name})"); }
    }

    private void ShowOptions()
    {
        try
        {
            var options = _options.Load();
            CollectEnabled.IsChecked = options.Collect;
            AnalyzeEnabled.IsChecked = options.Analyze;
            AutomatePaper.IsChecked = options.AutomatePaper;
            BrokerQueriesEnabled.IsChecked = options.BrokerQueries;
            ShareExternalEvidence.IsChecked = options.IncludeExternalEvidence;
            BriefHour.Text = options.KoreaBriefingHour.ToString(CultureInfo.InvariantCulture);
            CallBudget.Text = options.DailyAnalysisCalls.ToString(CultureInfo.InvariantCulture);
            ModelName.Text = options.Model ?? "";
            Effort.SelectedItem = options.Effort ?? Efforts[0];
            var keys = new[] { ("ECOS", options.EcosKey), ("OpenDART", options.DartKey), ("FRED", options.FredKey) }
                .Where(pair => pair.Item2.Length > 0).Select(pair => pair.Item1).ToArray();
            KeysStatus.Text = keys.Length == 0 ? "등록된 키 없음" : "등록된 키  " + string.Join(", ", keys) + " · 빈 입력은 기존 값 유지";
        }
        catch (Exception ex) { Status.Text = $"설정 읽기 실패 ({ex.GetType().Name})"; }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var prior = _options.Load();
            var model = ModelName.Text.Trim();
            if (!int.TryParse(BriefHour.Text, out var hour) || !int.TryParse(CallBudget.Text, out var budget))
                throw new ArgumentException("브리핑 시작 시각과 하루 호출 수를 입력하세요.");
            var clear = ClearKeys.IsChecked == true;
            string Key(PasswordBox box, string existing) => clear ? "" :
                string.IsNullOrWhiteSpace(box.Password) ? existing : box.Password.Trim();
            _options.Save(prior with
            {
                Collect = CollectEnabled.IsChecked == true, Analyze = AnalyzeEnabled.IsChecked == true,
                AutomatePaper = AutomatePaper.IsChecked == true,
                BrokerQueries = BrokerQueriesEnabled.IsChecked == true,
                IncludeExternalEvidence = ShareExternalEvidence.IsChecked == true, KoreaBriefingHour = hour,
                DailyAnalysisCalls = budget, Model = model.Length == 0 ? null : model,
                Effort = Effort.SelectedIndex <= 0 ? null : Effort.SelectedItem as string,
                EcosKey = Key(EcosKey, prior.EcosKey), DartKey = Key(DartKey, prior.DartKey), FredKey = Key(FredKey, prior.FredKey)
            });
            _runtime.SetAnalysisEnabled(AnalyzeEnabled.IsChecked == true);
            EcosKey.Clear();
            DartKey.Clear();
            FredKey.Clear();
            ClearKeys.IsChecked = false;
            ShowOptions();
            Status.Text = "저장했습니다. 다음 작업 주기부터 적용됩니다.";
        }
        catch (ArgumentException ex) { Status.Text = ex.Message; }
        catch (Exception ex) { Status.Text = $"설정 저장 실패 ({ex.GetType().Name})"; }
    }

    private async void Refresh_Click(object? sender, EventArgs e) => await RefreshAsync();

    private async Task RefreshAsync()
    {
        if (_busy || _closed) return;
        _busy = true;
        try
        {
            var result = await Task.Run(() => (_store.Jobs(), _store.Sources()));
            if (_closed) return;
            var id = (Jobs.SelectedItem as JobRow)?.Id;
            var now = _services.GetRequiredService<TimeProvider>().GetUtcNow();
            var rows = result.Item1.Select(row => new JobRow(row.Id, row.Request.Kind switch
                { "briefing" => "일일 브리핑", "backtest" or "auto_backtest" => "과거 재생",
                    "auto_draft" => "전략 초안", "auto_review" => "코드 검토", _ => "전략 신호" },
                row.Request.Subject, Korea(row.Request.AsOfUtc), JobState(row.State), row.Attempts, row.Error,
                row.State == "failed" && row.Attempts < ResearchStore.MaximumAttempts &&
                    row.Request.ExpiresAtUtc > now && row.Request.Kind is "briefing" or "signal")).ToArray();
            Jobs.ItemsSource = rows;
            Jobs.SelectedItem = rows.FirstOrDefault(row => row.Id == id) ?? rows.FirstOrDefault();
            var options = _options.Load();
            Sources.ItemsSource = new[] { "ECOS", "DART", "FRED" }.Select(id =>
            {
                var row = result.Item2.SingleOrDefault(source => source.Id == id);
                return new SourceRow(id, options.KeyFor(id).Length == 0 ? "API 키 미등록" :
                    !options.Collect ? "수집 중지" : (row?.State ?? "첫 수집 대기"), row?.CallsToday ?? 0,
                    Korea(row?.LastSuccessUtc), Korea(row?.NextAttemptUtc));
            }).ToArray();
            Status.Text = $"최근 작업 {rows.Length}건 · 대기 {rows.Count(row => row.State == "대기")}건 · 신호 누락 {_runtime.DroppedSignals}건 · 페이퍼 기록 누락 {_runtime.DroppedPaperFills}건";
        }
        catch (Exception ex) { if (!_closed) Status.Text = $"조회 실패 ({ex.GetType().Name})"; }
        finally { _busy = false; }
    }

    private async void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (Jobs.SelectedItem is not JobRow row) return;
        try
        {
            var changed = await Task.Run(() => _runtime.Cancel(row.Id));
            if (_closed) return;
            Status.Text = changed ? "작업 취소 요청을 반영했습니다." : "이미 종료된 작업입니다.";
            await RefreshAsync();
        }
        catch (Exception ex) { if (!_closed) Status.Text = $"취소 실패 ({ex.GetType().Name})"; }
    }

    private async void RetryAnalysis_Click(object sender, RoutedEventArgs e)
    {
        if (Jobs.SelectedItem is not JobRow { CanRetry: true } row) return;
        try
        {
            var options = _options.Load();
            if (!options.Analyze)
            {
                Status.Text = "공급원과 실행 설정에서 예약 브리핑과 신호 분석을 켜고 저장하세요.";
                return;
            }
            var now = _services.GetRequiredService<TimeProvider>().GetUtcNow();
            var queued = await Task.Run(() => _store.RetryAnalysis(row.Id, now, options.DailyAnalysisCalls, options.BrokerQueries));
            if (_closed) return;
            await RefreshAsync();
            if (!_closed) Status.Text = queued ? "분석을 대기열에 넣었습니다."
                : "분석을 다시 예약할 수 없습니다. 입력 기한, 호출 한도와 작업 상태를 확인하세요.";
        }
        catch (Exception ex) { if (!_closed) Status.Text = $"재실행 요청 실패 ({ex.GetType().Name})"; }
    }

    private async void Job_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        RetryAnalysisButton.IsEnabled = Jobs.SelectedItem is JobRow { CanRetry: true };
        if (Jobs.SelectedItem is not JobRow row) { DecisionText.Clear(); return; }
        try
        {
            var (decision, progress) = await Task.Run(() => (_store.DecisionForJob(row.Id), _store.AnalysisProgress(row.Id)));
            if (_closed || !ReferenceEquals(Jobs.SelectedItem, row)) return;
            var text = new StringBuilder();
            if (progress is { } analysis)
            {
                text.AppendLine($"{row.Kind} · {row.State} · 관측 {row.AsOf} KST")
                    .AppendLine($"후보 {analysis.Candidates}개 · 시세 자료 준비 {analysis.Ready}개 · Codex 호출 {analysis.ModelCalls}회 · 증권사 TR 전송 예약 {analysis.BrokerSends}회")
                    .AppendLine();
                if (decision is null)
                {
                    text.AppendLine(row.State switch
                    {
                        "대기" => "호출 한도와 작업 순서에 따라 분석이 시작됩니다.",
                        "실행 중" => "앱이 Codex 분석 또는 증권사 조회를 처리 중입니다. 검증한 판단은 완료 후 표시됩니다.",
                        _ => "이 작업에서 저장된 판단이 없습니다."
                    });
                }
            }
            if (decision is null)
            {
                if (row.Error is { } error) text.AppendLine($"{(row.State is "대기" or "실행 중" ? "이전 시도" : "사유")} · {error}");
                if (text.Length == 0) text.AppendLine($"작업 {row.Id:D}");
                DecisionText.Text = text.ToString();
                return;
            }
            var result = ResearchJson.Read<ResearchAnalysisResult>(decision.Body);
            text.AppendLine(result.Title).AppendLine(result.Summary)
                .AppendLine($"결정 {decision.DecisionId:D}").AppendLine();
            foreach (var item in result.Judgments)
                text.AppendLine($"{item.InstrumentId} · {item.Action} · {item.Thesis}\n무효 조건  {item.Invalidation}\n다음 점검  {item.NextTrigger}")
                    .AppendLine($"유효 기한  {Korea(item.ValidUntilUtc)} KST")
                    .AppendLine($"근거  {string.Join(", ", item.EvidenceIds)}")
                    .AppendLine($"반대 근거  {string.Join(", ", item.CounterEvidenceIds)}")
                    .AppendLine($"누락 자료  {string.Join(", ", item.MissingInputs)}");
            foreach (var item in result.Reviews)
                text.AppendLine($"전일 {item.PriorDecisionId:D} · {item.Outcome} · {item.Rationale}");
            DecisionText.Text = text.ToString();
        }
        catch (Exception ex) { if (!_closed) Status.Text = $"판단 조회 실패 ({ex.GetType().Name})"; }
    }

    private async void Memory_Click(object sender, RoutedEventArgs e)
    {
        if (MemoryDate.SelectedDate is not { } selected) return;
        try
        {
            var day = DateOnly.FromDateTime(selected);
            var entries = await Task.Run(() => (_memory.Read(day.AddDays(-1)), _memory.Read(day)));
            if (_closed || MemoryDate.SelectedDate != selected) return;
            PriorMemory.Text = entries.Item1?.Body ?? "전일 인계가 없습니다.";
            CurrentMemory.Text = entries.Item2?.Body ?? "이 날짜의 기록이 없습니다.";
            MemoryStatus.Text = entries.Item2 is { } current
                ? $"판본 {current.Revision} · {current.Status} · 기준 {Korea(current.AsOfUtc)}" : "";
            if (_memory.LastRestored == day) MemoryStatus.Text += " · 파일 복원됨";
        }
        catch (Exception ex) { if (!_closed) MemoryStatus.Text = $"메모리 조회 실패 ({ex.GetType().Name})"; }
    }

    private static string Korea(DateTimeOffset? value) => value is { } time
        ? TimeZoneInfo.ConvertTime(time, MarketTime.Seoul).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : "—";

    private static string JobState(string value) => value switch
    {
        "queued" => "대기", "running" => "실행 중", "completed" => "완료", "expired" => "만료",
        "cancelled" => "취소", "failed" => "실패", _ => value
    };
}
