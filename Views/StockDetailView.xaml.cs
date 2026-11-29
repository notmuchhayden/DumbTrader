using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using DumbTrader.Services;
using DumbTrader.ViewModels;

namespace DumbTrader.Views
{
    public partial class StockDetailView : UserControl
    {
        public StockDetailView()
        {
            InitializeComponent();
            ResearchDetails.SetBinding(InstrumentResearchPanel.InstrumentProperty,
                new Binding($"DataContext.{nameof(StockDetailViewModel.SelectedWatchlist)}.Stock") { Source = this });
        }

        private void OpenEvolution_Click(object sender, RoutedEventArgs e)
        {
            if (DataContext is StockDetailViewModel { SelectedWatchlist.Stock: { } stock } detail)
                StrategyEvolutionWindow.Open(Window.GetWindow(this), MarketSnapshotBuilder.Stock(stock),
                    file => detail.AddMainStrategyFile(System.IO.Path.GetFileName(file.Path)));
        }
    }
}
