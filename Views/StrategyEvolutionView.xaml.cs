using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using DumbTrader.Models;
using DumbTrader.Services;
using Microsoft.Extensions.DependencyInjection;

namespace DumbTrader.Views;

public partial class StrategyEvolutionView : UserControl
{
    public static readonly DependencyProperty InstrumentProperty = DependencyProperty.Register(
        nameof(Instrument), typeof(StrategyInstrument), typeof(StrategyEvolutionView),
        new PropertyMetadata(null, (view, _) => ((StrategyEvolutionView)view).ChangeInstrument()));

    private static StrategyAuthoringService Authoring => App.ServiceProvider?.GetRequiredService<StrategyAuthoringService>()
        ?? throw new InvalidOperationException("전략 생성 서비스를 사용할 수 없습니다.");

    private CancellationTokenSource? _work;
    private StrategySourceFile? _file;
    private StrategySourceReview? _review;
    private Window? _owner;
    private (string Market, string Symbol)? _target;

    public StrategyInstrument? Instrument
    {
        get => (StrategyInstrument?)GetValue(InstrumentProperty);
        set => SetValue(InstrumentProperty, value);
    }

    internal event Action<StrategySourceFile>? StrategySaved;

    public StrategyEvolutionView()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            if (Model.ItemsSource is null)
            {
                Model.ItemsSource = CodexStrategyModel.Load();
                Model.SelectedIndex = 0;
            }
            _owner = Window.GetWindow(this);
            if (_owner is not null) _owner.Activated += OnActivated;
            ChangeInstrument();
            RefreshReview();
        };
        Unloaded += (_, _) =>
        {
            if (_owner is not null) _owner.Activated -= OnActivated;
            _owner = null;
        };
    }

    internal void CancelGeneration() => _work?.Cancel();

    private void ChangeInstrument()
    {
        (string Market, string Symbol)? target = Instrument is { } instrument
            ? (instrument.Market, instrument.Symbol) : null;
        if (!IsLoaded)
        {
            if (_target != target) CancelGeneration();
            return;
        }
        InstrumentTitle.Text = Instrument is { } selected
            ? $"{selected.ContractName ?? selected.Symbol} · {selected.Symbol}"
            : "전략을 생성할 계약이나 종목을 선택하세요.";
        if (_target == target)
        {
            UpdateButtons();
            return;
        }

        _target = target;
        CancelGeneration();
        _file = null;
        _review = null;
        Status.Text = string.Empty;
        if (Instrument is { } current)
        {
            try { _file = Authoring.FindLatest(current); }
            catch (Exception ex) { Status.Text = ex.Message; }
        }
        Description.Text = _file?.Details.Description ?? string.Empty;
        ShowSource();
        UpdateButtons();
    }

    private void Description_Changed(object sender, TextChangedEventArgs e) => UpdateButtons();

    private void Model_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (Model.SelectedItem is CodexStrategyModel model)
        {
            Effort.ItemsSource = model.Efforts;
            Effort.SelectedItem = model.DefaultEffort;
        }
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        if (!IsInitialized) return;
        var ready = Instrument is not null && _work is null;
        OpenReplay.IsEnabled = Instrument is not null;
        Generate.IsEnabled = ready && Model.SelectedItem is CodexStrategyModel && !string.IsNullOrWhiteSpace(Description.Text);
        var hasSource = _file is { } file && File.Exists(file.Path);
        Review.IsEnabled = ready && hasSource;
        OpenSource.IsEnabled = ready && hasSource;
    }

    private void OpenReplay_Click(object sender, RoutedEventArgs e)
    {
        if (Instrument is not { } instrument || App.ServiceProvider is null) return;
        new EvolutionReplayWindow(App.ServiceProvider.GetRequiredService<StrategyCandidateRepository>(), instrument)
            { Owner = Window.GetWindow(this) }.ShowDialog();
    }

    private async void Generate_Click(object sender, RoutedEventArgs e)
    {
        if (Instrument is not { } instrument) return;
        var description = Description.Text;
        await RunAsync("전략 생성 중", "전략 생성 실패", async (model, effort, token) =>
        {
            var file = await Authoring.GenerateAsync(instrument, description, model, effort, token);
            StrategySaved?.Invoke(file);
            if (token.IsCancellationRequested) return;
            _file = file;
            _review = null;
            Status.Text = "전략 생성 완료";
            ShowSource();
        });
    }

    private async void Review_Click(object sender, RoutedEventArgs e)
    {
        if (_file is not { } file) return;
        await RunAsync("소스 평가 중", "소스 평가 실패", async (model, effort, token) =>
        {
            var review = await Authoring.ReviewAsync(file, model, effort, token);
            if (token.IsCancellationRequested) return;
            _review = review;
            Status.Text = review.ReviewError is null ? "소스 평가 완료" : $"Codex 평가 실패 · {review.ReviewError}";
            RefreshReview();
        });
    }

    private async Task RunAsync(string progress, string failure, Func<string?, string?, CancellationToken, Task> action)
    {
        if (_work is not null || Model.SelectedItem is not CodexStrategyModel model) return;
        using var work = new CancellationTokenSource();
        _work = work;
        UpdateButtons();
        Status.Text = progress;
        try { await action(model.Id, model.GetEffort(Effort.SelectedItem as string), work.Token); }
        catch (OperationCanceledException) when (work.IsCancellationRequested) { }
        catch (Exception ex) when (work.IsCancellationRequested) { System.Diagnostics.Debug.WriteLine(ex); }
        catch (Exception ex) { Status.Text = $"{failure} · {ex.Message}"; }
        finally
        {
            _work = null;
            UpdateButtons();
        }
    }

    private void OpenSource_Click(object sender, RoutedEventArgs e)
    {
        if (_file is not { } file) return;
        try { StrategySourceEditor.Open(file.Path); }
        catch (Exception ex) { Status.Text = $"소스코드 열기 실패 · {ex.Message}{Environment.NewLine}{file.Path}"; }
    }

    private void ShowSource()
    {
        FileName.Text = _file is null ? string.Empty : Path.GetFileName(_file.Path);
        FileName.ToolTip = _file?.Path;
        Report.Text = _file?.Details.Summary ?? string.Empty;
    }

    private void OnActivated(object? sender, EventArgs e)
    {
        if (_work is null && _file is { } file && !File.Exists(file.Path))
            Status.Text = $"전략 파일을 찾을 수 없습니다. {file.Path}";
        UpdateButtons();
        RefreshReview();
    }

    private void RefreshReview()
    {
        if (_file is not { } file || _review is not { } review) return;
        var report = new StringBuilder();
        if (!StrategyAuthoringService.MatchesReview(file, review))
            report.AppendLine("평가한 소스를 확인할 수 없거나 파일이 변경됐습니다. 다시 평가하세요.").AppendLine();
        if (review.Diagnostics.Count > 0)
        {
            report.AppendLine("컴파일 진단");
            foreach (var diagnostic in review.Diagnostics) report.AppendLine(diagnostic);
            report.AppendLine();
        }
        if (review.ReviewError is null)
        {
            report.AppendLine("Codex 코드 검토");
            if (review.Findings.Length == 0) report.AppendLine("검토 범위에서 발견 사항 없음");
            foreach (var finding in review.Findings)
            {
                var severity = finding.Severity switch { "high" => "높음", "medium" => "보통", _ => "낮음" };
                var location = finding.Line == 0 ? "파일 전체" : $"{finding.Line}행";
                report.AppendLine($"[{severity}] {location} · {finding.Impact}").AppendLine($"수정 제안 · {finding.Suggestion}").AppendLine();
            }
        }
        Report.Text = report.ToString();
    }
}
