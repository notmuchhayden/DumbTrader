using System.Windows;
using System.Windows.Controls;

namespace DumbTrader.Charts.Demo;

public partial class MainWindow : Window
{
    private ChartBar? _last;
    private int _revisions;

    public MainWindow()
    {
        InitializeComponent();
        LoadScenario();
    }

    private void ScenarioChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Chart is not null) LoadScenario();
    }

    private void LoadScenario()
    {
        var (count, visible) = Scenario.SelectedIndex switch
        {
            1 => (70, 70),
            3 => (1, 1),
            4 => (0, 160),
            5 => (100_000, 500),
            _ => (420, 160)
        };
        Chart.Data = null;
        Chart.InitialVisibleBars = visible;
        var data = SampleData.Create(count, Scenario.SelectedIndex != 2, Scenario.SelectedIndex == 1);
        Chart.Data = Scenario.SelectedIndex == 6 ? SampleData.WithStrategyTraces(data, data.Bars) : data;
        _last = count > 0 ? Chart.Data.Bars[^1] : null;
        ReviseButton.IsEnabled = _last.HasValue;
        AppendButton.IsEnabled = _last.HasValue;
        _revisions = 0;
    }

    private void Revise(object sender, RoutedEventArgs e)
    {
        if (_last is not ChartBar bar || Chart.Data is not { } source) return;
        _last = SampleData.Revise(bar, ++_revisions);
        if (Scenario.SelectedIndex == 6)
        {
            var bars = source.Bars.ToArray();
            bars[^1] = _last.Value;
            Chart.Data = SampleData.WithStrategyTraces(source, bars);
        }
        else Chart.UpsertBar(source, _last.Value);
    }

    private void Append(object sender, RoutedEventArgs e)
    {
        if (_last is not ChartBar bar || Chart.Data is not { } source) return;
        _last = SampleData.Append(bar);
        if (Scenario.SelectedIndex == 6)
            Chart.Data = SampleData.WithStrategyTraces(source, [.. source.Bars, _last.Value]);
        else Chart.UpsertBar(source, _last.Value);
    }
}
