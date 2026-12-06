using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using DumbTrader.Core;
using DumbTrader.Models;
using DumbTrader.Services;

namespace DumbTrader.ViewModels
{
    public sealed class StockHoldingRowViewModel : ViewModelBase
    {
        private double _currentPrice;
        private long _evaluationAmount;
        private long _profitLoss;
        private double _returnPercent;

        public StockHoldingRowViewModel(StockHoldingItem item)
        {
            Symbol = item.Symbol;
            Name = item.Name;
            Quantity = item.Quantity;
            SellableQuantity = item.SellableQuantity;
            AveragePrice = item.AveragePrice;
            PurchaseAmount = item.PurchaseAmount;
            _currentPrice = item.CurrentPrice;
            _evaluationAmount = item.EvaluationAmount;
            _profitLoss = item.ProfitLoss;
            _returnPercent = item.ReturnPercent;
        }

        public string Symbol { get; }
        public string Name { get; }
        public long Quantity { get; }
        public long SellableQuantity { get; }
        public double AveragePrice { get; }
        public long PurchaseAmount { get; }

        public double CurrentPrice
        {
            get => _currentPrice;
            private set => SetProperty(ref _currentPrice, value);
        }

        public long EvaluationAmount
        {
            get => _evaluationAmount;
            private set => SetProperty(ref _evaluationAmount, value);
        }

        public long ProfitLoss
        {
            get => _profitLoss;
            private set
            {
                if (SetProperty(ref _profitLoss, value))
                {
                    OnPropertyChanged(nameof(ProfitSign));
                    OnPropertyChanged(nameof(ProfitLossText));
                }
            }
        }

        public double ReturnPercent
        {
            get => _returnPercent;
            private set
            {
                if (SetProperty(ref _returnPercent, value))
                    OnPropertyChanged(nameof(ReturnPercentText));
            }
        }

        public int ProfitSign => ProfitLoss > 0 ? 1 : ProfitLoss < 0 ? -1 : 0;
        public string ProfitLossText => ProfitLoss > 0 ? $"+{ProfitLoss:N0}" : $"{ProfitLoss:N0}";
        public string ReturnPercentText => ReturnPercent > 0
            ? $"+{ReturnPercent.ToString("0.00", CultureInfo.InvariantCulture)}%"
            : $"{ReturnPercent.ToString("0.00", CultureInfo.InvariantCulture)}%";

        internal void ApplyLivePrice(double price)
        {
            if (price <= 0 || Quantity <= 0) return;
            CurrentPrice = price;
            var eval = (long)Math.Round(price * Quantity, MidpointRounding.AwayFromZero);
            EvaluationAmount = eval;
            var pnl = eval - PurchaseAmount;
            ProfitLoss = pnl;
            ReturnPercent = PurchaseAmount > 0 ? (double)pnl / PurchaseAmount * 100.0 : 0.0;
        }
    }

    public class AccountViewModel : ViewModelBase
    {
        private readonly AccountService _accountService;
        private readonly AccountBalanceService? _balanceService;
        private readonly StockRealDataService? _realDataService;
        private CancellationTokenSource? _holdingsCts;

        private ObservableCollection<AccountInfo> _accounts;
        public ObservableCollection<AccountInfo> Accounts
        {
            get => _accounts;
            set => SetProperty(ref _accounts, value);
        }

        private AccountInfo? _selectedAccount;
        public AccountInfo? SelectedAccount
        {
            get => _selectedAccount;
            set
            {
                if (SetProperty(ref _selectedAccount, value))
                    _ = RefreshHoldingsAsync();
            }
        }

        public ObservableCollection<StockHoldingRowViewModel> Holdings { get; } = new();

        private string _holdingsStatus = "계좌를 선택하면 보유 주식과 손익 현황을 조회합니다.";
        public string HoldingsStatus
        {
            get => _holdingsStatus;
            private set => SetProperty(ref _holdingsStatus, value);
        }

        private bool _isHoldingsLoading;
        public bool IsHoldingsLoading
        {
            get => _isHoldingsLoading;
            private set => SetProperty(ref _isHoldingsLoading, value);
        }

        private long _totalPurchaseAmount;
        private long _totalEvaluationAmount;
        private long _totalProfitLoss;
        private double _totalReturnPercent;

        public string TotalPurchaseText => $"{_totalPurchaseAmount:N0}원";
        public string TotalEvaluationText => $"{_totalEvaluationAmount:N0}원";
        public string TotalProfitLossText => _totalProfitLoss > 0 ? $"+{_totalProfitLoss:N0}원" : $"{_totalProfitLoss:N0}원";
        public string TotalReturnText => _totalReturnPercent > 0
            ? $"+{_totalReturnPercent.ToString("0.00", CultureInfo.InvariantCulture)}%"
            : $"{_totalReturnPercent.ToString("0.00", CultureInfo.InvariantCulture)}%";
        public int TotalProfitSign => _totalProfitLoss > 0 ? 1 : _totalProfitLoss < 0 ? -1 : 0;

        public ICommand QueryAccountsCommand { get; }
        public ICommand SelectAccountsCommand { get; }
        public ICommand RefreshHoldingsCommand { get; }

        public AccountViewModel(AccountService accountService)
            : this(accountService, null, null)
        {
        }

        internal AccountViewModel(AccountService accountService, AccountBalanceService? balanceService,
            StockRealDataService? realDataService = null)
        {
            _accountService = accountService;
            _balanceService = balanceService;
            _realDataService = realDataService;
            _accounts = new ObservableCollection<AccountInfo>(_accountService.GetAccounts());
            QueryAccountsCommand = new RelayCommand(QueryAccounts);
            SelectAccountsCommand = new RelayCommand(SelectAccount);
            RefreshHoldingsCommand = new AsyncRelayCommand(_ => RefreshHoldingsAsync());

            _accountService.StockBalanceRefreshRequested += OnStockBalanceRefreshRequested;
            _accountService.AccountListRefreshed += OnAccountListRefreshed;
            if (_realDataService is not null)
                _realDataService.RealDataUpdated += OnStockRealDataUpdated;

            var initial = _accountService.CurrentAccount is { } current
                ? _accounts.FirstOrDefault(a => a.AccountNumber == current.AccountNumber)
                : _accounts.FirstOrDefault(AccountBalanceService.IsStock);
            if (initial is not null)
                SelectedAccount = initial;
        }

        private void QueryAccounts(object? parameter)
        {
            var previousNumber = SelectedAccount?.AccountNumber;
            Accounts = new(_accountService.RefreshAccounts());
            if (previousNumber is not null &&
                Accounts.FirstOrDefault(a => a.AccountNumber == previousNumber) is { } matched)
            {
                SelectedAccount = matched;
            }
        }

        private void SelectAccount(object? parameter)
        {
            if (parameter is AccountInfo account)
            {
                _accountService.CurrentAccount = account;
                _accountService.SaveConfig();
                SelectedAccount = account;
            }
        }

        private CancellationTokenSource ReplaceHoldingsCts(CancellationTokenSource? next)
        {
            var previous = Interlocked.Exchange(ref _holdingsCts, next);
            if (previous is not null)
            {
                try { previous.Cancel(); } catch (ObjectDisposedException) { }
                previous.Dispose();
            }
            return next!;
        }

        internal async Task RefreshHoldingsAsync()
        {
            var account = SelectedAccount;
            if (account is null)
            {
                Interlocked.Exchange(ref _holdingsCts, null)?.Dispose();
                ClearHoldings("계좌를 선택하면 보유 주식과 손익 현황을 조회합니다.");
                return;
            }

            if (_balanceService is null)
            {
                Interlocked.Exchange(ref _holdingsCts, null)?.Dispose();
                ClearHoldings("잔고 조회 서비스가 연결되지 않았습니다.");
                return;
            }

            var cts = ReplaceHoldingsCts(new CancellationTokenSource());
            IsHoldingsLoading = true;
            HoldingsStatus = $"{account.AccountNumber} 보유 주식 조회 중...";
            try
            {
                var result = await _balanceService.QueryStockHoldingsAsync(account, cts.Token).ConfigureAwait(true);
                if (cts.IsCancellationRequested) return;

                Holdings.Clear();
                foreach (var item in result.Holdings)
                    Holdings.Add(new StockHoldingRowViewModel(item));
                UpdateTotals(result.Summary.TotalPurchaseAmount, result.Summary.TotalEvaluationAmount,
                    result.Summary.TotalProfitLoss, result.Summary.TotalReturnPercent);
                HoldingsStatus = result.Status;
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                ClearHoldings($"보유 주식 조회 오류: {ex.Message}");
            }
            finally
            {
                if (ReferenceEquals(Interlocked.CompareExchange(ref _holdingsCts, null, cts), cts))
                {
                    IsHoldingsLoading = false;
                    cts.Dispose();
                }
            }
        }

        private void ClearHoldings(string status)
        {
            Holdings.Clear();
            UpdateTotals(0, 0, 0, 0);
            HoldingsStatus = status;
        }

        private void UpdateTotals(long purchase, long evaluation, long pnl, double returnPct)
        {
            _totalPurchaseAmount = purchase;
            _totalEvaluationAmount = evaluation;
            _totalProfitLoss = pnl;
            _totalReturnPercent = returnPct;
            OnPropertyChanged(nameof(TotalPurchaseText));
            OnPropertyChanged(nameof(TotalEvaluationText));
            OnPropertyChanged(nameof(TotalProfitLossText));
            OnPropertyChanged(nameof(TotalReturnText));
            OnPropertyChanged(nameof(TotalProfitSign));
        }

        private void OnStockBalanceRefreshRequested(object? sender, AccountInfo account)
        {
            if (SelectedAccount is not { } selected ||
                !string.Equals(selected.AccountNumber, account.AccountNumber, StringComparison.Ordinal))
                return;
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is not null && !dispatcher.CheckAccess())
                _ = dispatcher.InvokeAsync(() => _ = RefreshHoldingsAsync());
            else
                _ = RefreshHoldingsAsync();
        }

        private void OnStockRealDataUpdated(object? sender, RealS3_K3_Data data)
        {
            if (Holdings.Count == 0 || string.IsNullOrWhiteSpace(data.shcode) || data.price <= 0) return;
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is not null && !dispatcher.CheckAccess())
            {
                _ = dispatcher.InvokeAsync(() => ApplyLiveTick(data.shcode, data.price));
                return;
            }
            ApplyLiveTick(data.shcode, data.price);
        }

        private void ApplyLiveTick(string symbol, double price)
        {
            var matched = false;
            foreach (var row in Holdings)
            {
                if (!string.Equals(row.Symbol, symbol, StringComparison.OrdinalIgnoreCase)) continue;
                row.ApplyLivePrice(price);
                matched = true;
            }
            if (!matched) return;

            var totalPurchase = Holdings.Sum(h => h.PurchaseAmount);
            var totalEval = Holdings.Sum(h => h.EvaluationAmount);
            var totalPnl = Holdings.Sum(h => h.ProfitLoss);
            var totalRet = totalPurchase > 0 ? (double)totalPnl / totalPurchase * 100.0 : 0.0;
            UpdateTotals(totalPurchase, totalEval, totalPnl, totalRet);
        }

        private void OnAccountListRefreshed(object? sender, System.Collections.Generic.IReadOnlyList<AccountInfo> accounts)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is not null && !dispatcher.CheckAccess())
            {
                _ = dispatcher.InvokeAsync(() => ApplyRefreshedAccounts(accounts));
                return;
            }
            ApplyRefreshedAccounts(accounts);
        }

        private void ApplyRefreshedAccounts(System.Collections.Generic.IReadOnlyList<AccountInfo> accounts)
        {
            var previousNumber = SelectedAccount?.AccountNumber;
            Accounts = new ObservableCollection<AccountInfo>(accounts);
            if (previousNumber is not null &&
                Accounts.FirstOrDefault(a => a.AccountNumber == previousNumber) is { } matched)
                SelectedAccount = matched;
        }

        internal void Detach()
        {
            var current = Interlocked.Exchange(ref _holdingsCts, null);
            if (current is not null)
            {
                try { current.Cancel(); } catch (ObjectDisposedException) { }
                current.Dispose();
            }
            _accountService.StockBalanceRefreshRequested -= OnStockBalanceRefreshRequested;
            _accountService.AccountListRefreshed -= OnAccountListRefreshed;
            if (_realDataService is not null)
                _realDataService.RealDataUpdated -= OnStockRealDataUpdated;
        }
    }
}
