using System.Windows.Controls;
using DumbTrader.ViewModels;

namespace DumbTrader.Views;

public partial class SummaryView : UserControl
{
    public SummaryView()
    {
        InitializeComponent();
        DataContext = App.ServiceProvider?.GetService(typeof(SummaryViewModel));
        Loaded += OnLoaded;
    }

    private async void OnLoaded(object sender, System.Windows.RoutedEventArgs e)
    {
        if (DataContext is SummaryViewModel viewModel) await viewModel.InitializeAsync();
    }
}
