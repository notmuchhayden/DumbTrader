using System.Collections.ObjectModel;
using System.Windows.Input;
using DumbTrader.Core;
using DumbTrader.Models;
using DumbTrader.Services;

namespace DumbTrader.ViewModels
{
    public class AccountViewModel : ViewModelBase
    {
        private readonly AccountService _accountService;

        // 계좌 목록
        private ObservableCollection<AccountInfo> _accounts;
        public ObservableCollection<AccountInfo> Accounts
        {
            get => _accounts;
            set => SetProperty(ref _accounts, value);
        }

        // 현재 선택된 계좌 정보
        private AccountInfo? _selectedAccount;
        public AccountInfo? SelectedAccount
        {
            get => _selectedAccount;
            set => SetProperty(ref _selectedAccount, value);
        }

        public ICommand QueryAccountsCommand { get; }
        public ICommand SelectAccountsCommand { get; }

        public AccountViewModel(AccountService accountService)
        {
            _accountService = accountService;
            _accounts = new ObservableCollection<AccountInfo>(_accountService.GetAccounts());
            QueryAccountsCommand = new RelayCommand(QueryAccounts);
            SelectAccountsCommand = new RelayCommand(SelectAccount);
        }

        private void QueryAccounts(object? parameter) => Accounts = new(_accountService.RefreshAccounts());

        // 계좌 선택 처리
        private void SelectAccount(object? parameter)
        {
            if (parameter is AccountInfo account)
            {
                _accountService.CurrentAccount = account;
                _accountService.SaveConfig(); // 선택한 계좌 정보를 저장
            }
        }
    }
}
