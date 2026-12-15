using System.Windows.Controls;

namespace DumbTrader.Views
{
    public partial class OFutureDashboardView : UserControl
    {
        internal DashboardAutoRoll AutoRoll { get; }

        public OFutureDashboardView()
        {
            InitializeComponent();
            AutoRoll = new DashboardAutoRoll(AutoRollButton, DashboardContracts);
            Loaded += (_, _) =>
            {
                if (DataContext is not DumbTrader.ViewModels.OFutureDashboardViewModel viewModel) return;
                viewModel.Activate();
            };
            Unloaded += (_, _) =>
            {
                (DataContext as DumbTrader.ViewModels.OFutureDashboardViewModel)?.Deactivate();
            };
        }
    }
}
