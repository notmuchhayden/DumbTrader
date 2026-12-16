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

    public sealed class OFutureHoldingRowViewModel : ViewModelBase
    {
        private double _currentPrice;
        private double _profitLoss;

        public OFutureHoldingRowViewModel(OFutureHoldingItem item)
        {
            Symbol = item.Symbol;
            Name = item.Name;
            CurrencyCode = item.CurrencyCode;
            SideCode = item.SideCode;
            SideLabel = item.SideLabel;
            Quantity = item.Quantity;
            AveragePrice = item.AveragePrice;
            Commission = item.Commission;
            MaturityDate = item.MaturityDate;
            _currentPrice = item.CurrentPrice;
            _profitLoss = item.ProfitLoss;
        }

        public string Symbol { get; }
        public string Name { get; }
        public string CurrencyCode { get; }
        public string SideCode { get; }
        public string SideLabel { get; }
        public long Quantity { get; }
        public double AveragePrice { get; }
        public double Commission { get; }
        public string MaturityDate { get; }

        public int SideSign => SideCode == "2" ? 1 : SideCode == "1" ? -1 : 0;

        public string MaturityDateText =>
            MaturityDate.Length == 8
                ? $"{MaturityDate[..4]}-{MaturityDate.Substring(4, 2)}-{MaturityDate.Substring(6, 2)}"
                : MaturityDate;

        public string AveragePriceText => AveragePrice.ToString("G10", CultureInfo.InvariantCulture);

        public double CurrentPrice
        {
            get => _currentPrice;
            private set
            {
                if (SetProperty(ref _currentPrice, value))
                    OnPropertyChanged(nameof(CurrentPriceText));
            }
        }

        public string CurrentPriceText => CurrentPrice.ToString("G10", CultureInfo.InvariantCulture);

        public double ProfitLoss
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

        public int ProfitSign => ProfitLoss > 0 ? 1 : ProfitLoss < 0 ? -1 : 0;
        public string ProfitLossText => ProfitLoss > 0
            ? $"+{ProfitLoss.ToString("N2", CultureInfo.InvariantCulture)}"
            : ProfitLoss.ToString("N2", CultureInfo.InvariantCulture);
        public string CommissionText => Commission.ToString("N2", CultureInfo.InvariantCulture);

        internal void ApplyLivePrice(double price, double tickSize, double tickValue)
        {
            if (price <= 0 || !double.IsFinite(price)) return;
            CurrentPrice = price;
            if (tickSize > 0 && tickValue > 0 && Quantity > 0 && SideSign != 0)
            {
                var ticks = (price - AveragePrice) / tickSize;
                ProfitLoss = ticks * tickValue * Quantity * SideSign;
            }
        }
    }

    public class AccountViewModel : ViewModelBase
    {
        private readonly AccountService _accountService;
        private readonly AccountBalanceService? _balanceService;
        private readonly AccountQuerySession? _login;
        private readonly StockRealDataService? _realDataService;
        private readonly OFutureRealDataService? _oFutureRealDataService;
        private readonly OFutureDataService? _oFutureDataService;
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
                {
                    UpdatePasswordStatus();
                    _ = RefreshHoldingsAsync();
                }
            }
        }

        private string _passwordStatus = "계좌를 선택하세요.";
        public string PasswordStatus
        {
            get => _passwordStatus;
            private set => SetProperty(ref _passwordStatus, value);
        }

        public bool CanEditPassword => SelectedAccount is not null && _login?.IsAuthenticated == true;

        private void UpdatePasswordStatus()
        {
            OnPropertyChanged(nameof(CanEditPassword));
            if (_login is null || SelectedAccount is null)
            {
                PasswordStatus = "계좌를 선택하세요.";
                return;
            }
            try
            {
                _login.RequirePassword(SelectedAccount.AccountNumber);
                PasswordStatus = "저장됨 · 로그인 후 자동 적용";
            }
            catch (XingQueryException error)
            {
                PasswordStatus = error.Code == "credential_missing" ? "미등록 · 조회와 AI 운용에 필요합니다." : error.Message;
            }
        }

        internal bool SetAccountPassword(string? password)
        {
            if (_login is null || SelectedAccount is null) return false;
            try
            {
                _login.SetPassword(SelectedAccount.AccountNumber, password);
                PasswordStatus = password is null ? "저장된 비밀번호를 삭제했습니다." : "저장됨 · 로그인 후 자동 적용";
                _ = RefreshHoldingsAsync();
                return true;
            }
            catch (XingQueryException error)
            {
                PasswordStatus = error.Message;
                return false;
            }
        }

        public ObservableCollection<StockHoldingRowViewModel> Holdings { get; } = new();
        public ObservableCollection<OFutureHoldingRowViewModel> OFutureHoldings { get; } = new();

        private string _stockHoldingsHeader = "보유 주식 및 손익 현황";
        public string StockHoldingsHeader
        {
            get => _stockHoldingsHeader;
            private set => SetProperty(ref _stockHoldingsHeader, value);
        }

        private string _oFutureHoldingsHeader = "보유 해외선물 및 손익 현황";
        public string OFutureHoldingsHeader
        {
            get => _oFutureHoldingsHeader;
            private set => SetProperty(ref _oFutureHoldingsHeader, value);
        }

        private string _holdingsStatus = "계좌를 선택하면 보유 주식과 손익 현황을 조회합니다.";
        public string HoldingsStatus
        {
            get => _holdingsStatus;
            private set => SetProperty(ref _holdingsStatus, value);
        }

        private string _oFutureHoldingsStatus = "해외선물 계좌가 등록되어 있으면 보유 미결제 계약을 조회합니다.";
        public string OFutureHoldingsStatus
        {
            get => _oFutureHoldingsStatus;
            private set => SetProperty(ref _oFutureHoldingsStatus, value);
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

        private long _totalOFutureContracts;
        private double _totalOFutureProfitLoss;
        private double _totalOFutureCommission;
        private string _oFutureCurrencySummary = string.Empty;

        public string TotalOFutureContractsText => $"{_totalOFutureContracts:N0}계약";
        public string TotalOFutureProfitLossText
        {
            get
            {
                if (_oFutureCurrencySummary.Contains('·', StringComparison.Ordinal))
                    return _oFutureCurrencySummary;
                var sign = _totalOFutureProfitLoss > 0 ? "+" : "";
                var unit = string.IsNullOrWhiteSpace(_oFutureCurrencySummary) ? "" : $" {_oFutureCurrencySummary}";
                return $"{sign}{_totalOFutureProfitLoss.ToString("N2", CultureInfo.InvariantCulture)}{unit}";
            }
        }
        public string TotalOFutureCommissionText
        {
            get
            {
                var unit = string.IsNullOrWhiteSpace(_oFutureCurrencySummary) || _oFutureCurrencySummary.Contains('·', StringComparison.Ordinal)
                    ? ""
                    : $" {_oFutureCurrencySummary}";
                return $"{_totalOFutureCommission.ToString("N2", CultureInfo.InvariantCulture)}{unit}";
            }
        }
        public int TotalOFutureProfitSign => _totalOFutureProfitLoss > 0 ? 1 : _totalOFutureProfitLoss < 0 ? -1 : 0;

        public ICommand QueryAccountsCommand { get; }
        public ICommand SelectAccountsCommand { get; }
        public ICommand RefreshHoldingsCommand { get; }

        public AccountViewModel(AccountService accountService)
            : this(accountService, null, null, null, null)
        {
        }

        internal AccountViewModel(AccountService accountService, AccountBalanceService? balanceService,
            StockRealDataService? realDataService = null,
            OFutureRealDataService? oFutureRealDataService = null,
            OFutureDataService? oFutureDataService = null, AccountQuerySession? login = null)
        {
            _accountService = accountService;
            _balanceService = balanceService;
            _login = login;
            _realDataService = realDataService;
            _oFutureRealDataService = oFutureRealDataService;
            _oFutureDataService = oFutureDataService;
            _accounts = new ObservableCollection<AccountInfo>(_accountService.GetAccounts());
            QueryAccountsCommand = new RelayCommand(QueryAccounts);
            SelectAccountsCommand = new RelayCommand(SelectAccount);
            RefreshHoldingsCommand = new AsyncRelayCommand(_ => RefreshHoldingsAsync());

            _accountService.StockBalanceRefreshRequested += OnStockBalanceRefreshRequested;
            _accountService.AccountListRefreshed += OnAccountListRefreshed;
            if (_realDataService is not null)
                _realDataService.RealDataUpdated += OnStockRealDataUpdated;
            if (_oFutureRealDataService is not null)
                _oFutureRealDataService.RealDataUpdated += OnOFutureRealDataUpdated;

            var initial = _accountService.CurrentAccount is { } current
                ? _accounts.FirstOrDefault(a => a.AccountNumber == current.AccountNumber)
                : _accounts.FirstOrDefault(AccountBalanceService.IsStock) ?? _accounts.FirstOrDefault();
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
            if (_balanceService is null)
            {
                Interlocked.Exchange(ref _holdingsCts, null)?.Dispose();
                ClearHoldings("잔고 조회 서비스가 연결되지 않았습니다.");
                ClearOFutureHoldings("잔고 조회 서비스가 연결되지 않았습니다.");
                return;
            }

            var selected = SelectedAccount;
            var stockAccount = selected is not null && AccountBalanceService.IsStock(selected)
                ? selected
                : _accounts.FirstOrDefault(AccountBalanceService.IsStock);
            var futureAccount = selected is not null && AccountBalanceService.IsOFuture(selected)
                ? selected
                : _accounts.FirstOrDefault(AccountBalanceService.IsOFuture);

            if (stockAccount is null && futureAccount is null)
            {
                Interlocked.Exchange(ref _holdingsCts, null)?.Dispose();
                ClearHoldings("국내주식 계좌를 선택하면 보유 주식과 손익 현황을 조회합니다.");
                ClearOFutureHoldings("해외선물 계좌를 선택하면 보유 해외선물과 손익 현황을 조회합니다.");
                return;
            }

            var cts = ReplaceHoldingsCts(new CancellationTokenSource());
            IsHoldingsLoading = true;
            try
            {
                // 1. 국내주식 보유 현황 조회
                if (stockAccount is not null)
                {
                    StockHoldingsHeader = $"보유 주식 및 손익 현황 · {stockAccount.AccountNumber}";
                    HoldingsStatus = $"{stockAccount.AccountNumber} 보유 주식 조회 중...";
                    try
                    {
                        var result = await _balanceService.QueryStockHoldingsAsync(stockAccount, cts.Token).ConfigureAwait(true);
                        if (cts.IsCancellationRequested) return;

                        Holdings.Clear();
                        foreach (var item in result.Holdings)
                            Holdings.Add(new StockHoldingRowViewModel(item));
                        UpdateTotals(result.Summary.TotalPurchaseAmount, result.Summary.TotalEvaluationAmount,
                            result.Summary.TotalProfitLoss, result.Summary.TotalReturnPercent);
                        HoldingsStatus = result.Status;
                    }
                    catch (OperationCanceledException) when (cts.IsCancellationRequested) { return; }
                    catch (ObjectDisposedException) { return; }
                    catch (Exception ex) { ClearHoldings($"보유 주식 조회 오류: {ex.Message}"); }
                }
                else
                {
                    StockHoldingsHeader = "보유 주식 및 손익 현황";
                    ClearHoldings("등록된 국내주식 계좌가 없습니다.");
                }

                // 2. 해외선물 보유 미결제 현황 조회
                if (futureAccount is not null)
                {
                    OFutureHoldingsHeader = $"보유 해외선물 및 손익 현황 · {futureAccount.AccountNumber}";
                    OFutureHoldingsStatus = $"{futureAccount.AccountNumber} 해외선물 미결제 계약 조회 중...";
                    try
                    {
                        var fResult = await _balanceService.QueryOFutureHoldingsAsync(futureAccount, cts.Token).ConfigureAwait(true);
                        if (cts.IsCancellationRequested) return;

                        OFutureHoldings.Clear();
                        foreach (var item in fResult.Holdings)
                            OFutureHoldings.Add(new OFutureHoldingRowViewModel(item));
                        UpdateOFutureTotals(fResult.Summary.TotalContracts, fResult.Summary.TotalProfitLoss,
                            fResult.Summary.TotalCommission, fResult.Summary.CurrencySummary);
                        OFutureHoldingsStatus = fResult.Status;
                    }
                    catch (OperationCanceledException) when (cts.IsCancellationRequested) { return; }
                    catch (ObjectDisposedException) { return; }
                    catch (Exception ex) { ClearOFutureHoldings($"해외선물 보유 조회 오류: {ex.Message}"); }
                }
                else
                {
                    OFutureHoldingsHeader = "보유 해외선물 및 손익 현황";
                    ClearOFutureHoldings("등록된 해외선물 계좌가 없습니다.");
                }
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

        private void ClearOFutureHoldings(string status)
        {
            OFutureHoldings.Clear();
            UpdateOFutureTotals(0, 0, 0, string.Empty);
            OFutureHoldingsStatus = status;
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

        private void UpdateOFutureTotals(long contracts, double pnl, double commission, string currencySummary)
        {
            _totalOFutureContracts = contracts;
            _totalOFutureProfitLoss = pnl;
            _totalOFutureCommission = commission;
            _oFutureCurrencySummary = currencySummary;
            OnPropertyChanged(nameof(TotalOFutureContractsText));
            OnPropertyChanged(nameof(TotalOFutureProfitLossText));
            OnPropertyChanged(nameof(TotalOFutureCommissionText));
            OnPropertyChanged(nameof(TotalOFutureProfitSign));
        }

        private void OnStockBalanceRefreshRequested(object? sender, AccountInfo account)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is not null && !dispatcher.CheckAccess())
            {
                _ = dispatcher.InvokeAsync(() => OnStockBalanceRefreshRequested(sender, account));
                return;
            }
            var displayed = SelectedAccount is { } selected && AccountBalanceService.IsStock(selected)
                ? selected : _accounts.FirstOrDefault(AccountBalanceService.IsStock);
            if (displayed?.AccountNumber == account.AccountNumber ||
                SelectedAccount?.AccountNumber == account.AccountNumber)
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

        private void OnOFutureRealDataUpdated(object? sender, OFutureRealData data)
        {
            if (OFutureHoldings.Count == 0 || string.IsNullOrWhiteSpace(data.Symbol) || data.Price <= 0) return;
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is not null && !dispatcher.CheckAccess())
            {
                _ = dispatcher.InvokeAsync(() => ApplyOFutureLiveTick(data.Symbol, data.Price));
                return;
            }
            ApplyOFutureLiveTick(data.Symbol, data.Price);
        }

        private void ApplyOFutureLiveTick(string symbol, double price)
        {
            var matched = false;
            var contract = _oFutureDataService?.FindMasterOrWatchlistContract(symbol);
            var tickSize = contract?.TickSize ?? 0.0;
            var tickValue = contract?.TickValue ?? 0.0;

            foreach (var row in OFutureHoldings)
            {
                if (!string.Equals(row.Symbol, symbol, StringComparison.OrdinalIgnoreCase)) continue;
                row.ApplyLivePrice(price, tickSize, tickValue);
                matched = true;
            }
            if (!matched) return;

            var totalContracts = OFutureHoldings.Sum(h => h.Quantity);
            var totalPnl = OFutureHoldings.Sum(h => h.ProfitLoss);
            var totalCommission = OFutureHoldings.Sum(h => h.Commission);
            var currencies = OFutureHoldings.Select(h => h.CurrencyCode).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var currencySummary = currencies.Length switch
            {
                0 => string.Empty,
                1 => currencies[0],
                _ => string.Join(" · ", OFutureHoldings.GroupBy(h => h.CurrencyCode, StringComparer.OrdinalIgnoreCase)
                    .Select(g =>
                    {
                        var sum = g.Sum(x => x.ProfitLoss);
                        var sign = sum > 0 ? "+" : "";
                        return $"{g.Key} {sign}{sum:N2}";
                    }))
            };
            UpdateOFutureTotals(totalContracts, totalPnl, totalCommission, currencySummary);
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
            if (_oFutureRealDataService is not null)
                _oFutureRealDataService.RealDataUpdated -= OnOFutureRealDataUpdated;
        }
    }
}
