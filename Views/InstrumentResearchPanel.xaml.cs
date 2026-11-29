using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using DumbTrader.Models;
using DumbTrader.Services;
using Microsoft.Extensions.DependencyInjection;

namespace DumbTrader.Views;

public partial class InstrumentResearchPanel : UserControl
{
    public static readonly DependencyProperty InstrumentProperty = DependencyProperty.Register(nameof(Instrument), typeof(object),
        typeof(InstrumentResearchPanel), new PropertyMetadata(null, OnInstrumentChanged));

    private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromSeconds(12) };
    private CancellationTokenSource? _load;
    private string? _instrument;
    private sealed record DecisionChoice(Guid Id, string Label, string Detail);

    public object? Instrument { get => GetValue(InstrumentProperty); set => SetValue(InstrumentProperty, value); }

    public InstrumentResearchPanel()
    {
        InitializeComponent();
        _refresh.Tick += Reload_Click;
        IsVisibleChanged += (_, _) => UpdateVisibility();
        Loaded += (_, _) => UpdateVisibility();
        Unloaded += (_, _) => { _refresh.Stop(); _load?.Cancel(); };
    }

    private static void OnInstrumentChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        var panel = (InstrumentResearchPanel)sender;
        panel._instrument = e.NewValue switch
        {
            StockInfo stock => MarketReadService.InstrumentId(stock),
            OFutureContract future => MarketReadService.InstrumentId(future),
            _ => null
        };
        panel._load?.Cancel();
        if (!panel.IsLoaded) return;
        panel.Decisions.ItemsSource = null;
        panel.Thesis.Clear();
        panel.Audit.Clear();
        if (panel.IsVisible) _ = panel.LoadAsync();
    }

    private void UpdateVisibility()
    {
        if (IsLoaded && IsVisible)
        {
            _refresh.Start();
            _ = LoadAsync();
        }
        else
        {
            _refresh.Stop();
            _load?.Cancel();
        }
    }

    private async void Reload_Click(object? sender, EventArgs e) => await LoadAsync();

    private async Task LoadAsync()
    {
        if (_instrument is not { } instrument)
        {
            PanelStatus.Text = "관심 종목 또는 계약을 선택하세요.";
            return;
        }
        if (App.ServiceProvider?.GetService<ResearchStore>() is not { } store) return;
        var clock = App.ServiceProvider.GetRequiredService<TimeProvider>();
        var current = _load;
        if (current is { IsCancellationRequested: false }) return;
        using var load = new CancellationTokenSource();
        _load = load;
        try
        {
            var before = (Decisions.SelectedItem as DecisionChoice)?.Id;
            var (choices, report) = await Task.Run(() => Read(store, instrument, clock.GetUtcNow()), load.Token);
            if (load.IsCancellationRequested || _instrument != instrument || !IsVisible) return;
            Decisions.ItemsSource = choices;
            Decisions.SelectedItem = choices.FirstOrDefault(row => row.Id == before) ?? choices.FirstOrDefault();
            PanelStatus.Text = choices.Length == 0 ? $"{instrument} · 기록된 판단 없음" : instrument;
            Audit.Text = report;
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested) { }
        catch (Exception ex) { if (!load.IsCancellationRequested) PanelStatus.Text = ex.Message; }
        finally { if (ReferenceEquals(_load, load)) _load = null; }
    }

    private void Selection_Changed(object sender, SelectionChangedEventArgs e) =>
        Thesis.Text = (Decisions.SelectedItem as DecisionChoice)?.Detail ?? "";

    private static (DecisionChoice[] Choices, string Audit) Read(ResearchStore store, string instrument, DateTimeOffset now)
    {
        var choices = store.DecisionsForInstrument(instrument, now).Select(decision =>
        {
            var result = ResearchJson.Read<ResearchAnalysisResult>(decision.Body);
            var item = result.Judgments.First(judgment => judgment.InstrumentId == instrument);
            var at = store.FindJob(decision.JobId)?.Request.AsOfUtc ?? decision.CompletedAtUtc;
            var content = string.Join(Environment.NewLine,
                $"{result.Title} · {Action(item.Action)}{(item.ValidUntilUtc <= now ? " · 만료" : "")}", result.Summary, "",
                item.Thesis, $"무효 조건 · {item.Invalidation}", $"다음 점검 · {item.NextTrigger}",
                $"자료 기준 {Korea(at)} · 유효 {Korea(item.ValidUntilUtc)}",
                $"근거 · {Ids(item.EvidenceIds)}", $"반대 근거 · {Ids(item.CounterEvidenceIds)}",
                $"부족한 자료 · {Ids(item.MissingInputs)}", $"판단 ID {decision.DecisionId:D}");
            return new DecisionChoice(decision.DecisionId, $"{Korea(decision.CompletedAtUtc)} · {Action(item.Action)}", content);
        }).ToArray();
        var audit = new StringBuilder();
        foreach (var run in store.Runs(instrumentId: instrument).Take(4))
        {
            var cp = run.Checkpoint;
            var definition = run.Definition;
            audit.AppendLine(FormattableString.Invariant($"{(definition.Mode == "paper" ? "모의" : "그림자")} · {definition.Target.Interval} · {definition.Account} · {cp.State}"));
            audit.AppendLine(FormattableString.Invariant($"완성봉 {cp.Bars} · 신호 {cp.Signals} · 자료 공백 {cp.Gaps} · 준비 봉 {definition.WarmupBars}개"));
            audit.AppendLine(cp.Detail);
            if (cp.Bars > 0 && cp.Signals == 0) audit.AppendLine("실행한 완성봉에서 매수·매도 조건 충족 0회");
            if (cp.LastBar is { } last) audit.AppendLine($"마지막 완성봉 {Korea(last.ClosesAtUtc)}");
            audit.AppendLine($"검증 {definition.ValidationId:D} · 전략 SHA-256 {definition.SourceHash}");
            foreach (var item in store.RunReport(definition.Id, 8)?.Events ?? [])
                audit.AppendLine(FormattableString.Invariant($"{Korea(item.AtUtc)} · {item.Kind}/{item.Status} {item.Action} {item.Detail}"));
            audit.AppendLine();
        }
        if (audit.Length == 0) audit.AppendLine("이 종목의 그림자·모의 운용 기록이 없습니다.");
        return (choices, audit.ToString());
    }

    private static string Ids(string[] items) => items.Length == 0 ? "없음" : string.Join(", ", items);
    private static string Korea(DateTimeOffset value) =>
        TimeZoneInfo.ConvertTime(value, MarketTime.Seoul).ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " KST";
    private static string Action(string value) => value switch { "select" => "선정", "maintain" => "유지", "exclude" => "제외", _ => "보류" };
}
