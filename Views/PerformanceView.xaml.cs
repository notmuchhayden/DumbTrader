using System.Windows;
using System.Windows.Controls;

namespace DumbTrader.Views;

public partial class PerformanceView : UserControl
{
    private readonly UserControl?[] _panels = new UserControl?[4];
    public PerformanceView()
    {
        InitializeComponent();
        Nav0.IsChecked = true;
    }

    private void ResizePage(object sender, SizeChangedEventArgs e)
    {
        if (PageContent is not null)
            PageContent.Height = Math.Max(PageContent.MinHeight, e.NewSize.Height);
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
