using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DumbTrader.ViewModels;

namespace DumbTrader.Views
{
    public partial class AccountView : UserControl
    {
        public AccountView()
        {
            InitializeComponent();
            Unloaded += (_, _) =>
            {
                if (DataContext is AccountViewModel vm)
                    vm.Detach();
            };
        }

        private void HoldingsGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (HoldingsGrid.SelectedItem is not StockHoldingRowViewModel row) return;
            if (Window.GetWindow(this)?.DataContext is MainViewModel main)
                main.NavigateToInstrumentMonitor($"Stock/KRX/{row.Symbol}");
        }

        private void OFutureHoldingsGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (OFutureHoldingsGrid.SelectedItem is not OFutureHoldingRowViewModel row) return;
            if (Window.GetWindow(this)?.DataContext is MainViewModel main)
                main.NavigateToInstrumentMonitor($"OFuture/GLOBAL/{row.Symbol}");
        }
    }
}
