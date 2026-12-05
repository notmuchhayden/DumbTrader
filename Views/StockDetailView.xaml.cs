using System.Windows.Controls;
using System.Windows.Data;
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
    }
}
