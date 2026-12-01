using System.Windows;
using System.Windows.Controls;

namespace DumbTrader.Views;

public partial class PerformanceWindow : Window
{
    private readonly UserControl?[] _panels = new UserControl?[4];
    public PerformanceWindow()
    {
        InitializeComponent();
        Nav0.IsChecked = true;
    }

    private void Navigate(object sender, RoutedEventArgs e)
    {
        var index = int.Parse((string)((RadioButton)sender).Tag);
        Pane.Content = _panels[index] ??= index switch
        {
            0 => new PerformanceLedgerPanel(),
            1 => new PerformancePairPanel(),
            2 => new PerformanceFilterPanel(),
            _ => new PerformanceRiskPanel()
        };
    }
}
