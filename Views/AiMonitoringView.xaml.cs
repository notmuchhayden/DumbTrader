using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using DumbTrader.ViewModels;

namespace DumbTrader.Views;

public partial class AiMonitoringView : UserControl
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private AiMonitoringViewModel Model => (AiMonitoringViewModel)DataContext;
    private const string Hint = "한국 시각 · 최신순    |    AI 발표를 선택하면 당시 자료가 열립니다.";

    public AiMonitoringView()
    {
        InitializeComponent();
        _timer.Tick += (_, _) => Model.Refresh();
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
        await Model.ActivateAsync();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _timer.Stop();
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

    private async void ReadAuction(object sender, RoutedEventArgs e)
    {
        if (Model.Detail is { } detail) await detail.LoadAuctionAsync();
    }

    private async void ValidateHistory(object sender, RoutedEventArgs e)
    {
        if (Model.Detail is { } detail) await detail.EvaluateAsync();
    }

    private void OpenLog(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this)?.DataContext is not MainViewModel main) return;
        var session = Model.Detail?.Decision?.AnalysisSessionId;
        main.SidebarViewModel.SelectedIndex = 7;
        if (main.CurrentView is MarketSupervisorView operation) operation.ShowReasoningLog(session);
    }
}
