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
                AccountPassword.Clear();
                if (DataContext is AccountViewModel vm)
                    vm.Detach();
            };
        }

        private void AccountGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) => AccountPassword?.Clear();

        private void AccountPassword_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            SavePassword_Click(sender, e);
        }

        private void SavePassword_Click(object sender, RoutedEventArgs e)
        {
            if (DataContext is AccountViewModel vm && vm.SetAccountPassword(AccountPassword.Password))
                AccountPassword.Clear();
        }

        private void DeletePassword_Click(object sender, RoutedEventArgs e)
        {
            if (DataContext is not AccountViewModel { SelectedAccount: { } account } vm) return;
            if (MessageBox.Show($"선택한 계좌({account.AccountNumber})의 저장된 비밀번호를 삭제할까요?\n다시 저장할 때까지 계좌 조회와 AI 운용에 사용할 수 없습니다.",
                "계좌 비밀번호 삭제", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes
                && vm.SelectedAccount == account && vm.SetAccountPassword(null))
                AccountPassword.Clear();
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
