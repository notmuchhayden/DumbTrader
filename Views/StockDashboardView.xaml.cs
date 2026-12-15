using System;
using System.Windows;
using System.Windows.Controls;

namespace DumbTrader.Views
{
    public partial class StockDashboardView : UserControl
    {
        internal DashboardAutoRoll AutoRoll { get; }

        public StockDashboardView()
        {
            InitializeComponent();
            AutoRoll = new DashboardAutoRoll(AutoRollButton, DashboardStocks);
            DashboardChart.HeaderStateChanged += OnChartHeaderStateChanged;
            SyncChartHeader();
        }

        private void OnChartHeaderStateChanged(object? sender, EventArgs e) => SyncChartHeader();

        private void SyncChartHeader()
        {
            ChartTitleText.Text = DashboardChart.HeaderTitle;
            ChartSummaryText.Text = DashboardChart.HeaderSummary;
            ChartSummaryText.ToolTip = DashboardChart.HeaderSummary;
            LatestButton.IsEnabled = DashboardChart.CanGoToLatest;
        }

        private void LatestButton_Click(object sender, RoutedEventArgs e) => DashboardChart.GoToLatest();
    }
}
