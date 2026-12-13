using System.Windows.Input;
using DumbTrader.Core;
using DumbTrader.Models;
using DumbTrader.Services;

namespace DumbTrader.ViewModels;

public sealed class SummaryViewModel : ViewModelBase, IDisposable
{
    private readonly AccountService _accounts;
    private readonly AccountBalanceService _balances;
    private readonly AccountQuerySession _login;
    private CancellationTokenSource _sessionLifetime = new();
    private Task? _refresh;
    private IReadOnlyList<AccountSummaryRow> _rows = [];
    private string _status = "";

    public IReadOnlyList<AccountSummaryRow> Rows
    {
        get => _rows;
        private set => SetProperty(ref _rows, value);
    }

    public string Status
    {
        get => _status;
        private set => SetProperty(ref _status, value);
    }

    public ICommand RefreshCommand { get; }

    internal SummaryViewModel(AccountService accounts, AccountBalanceService balances, AccountQuerySession login)
    {
        _accounts = accounts;
        _balances = balances;
        _login = login;
        RefreshCommand = new AsyncRelayCommand(_ => RefreshAsync());
        _login.Ended += OnSessionEnded;
        _login.PasswordChanged += OnPasswordChanged;
        _accounts.StockBalanceRefreshRequested += RefreshTradedAccount;
        _accounts.CurrentAccountUpdated += RefreshAccount;
        _accounts.AccountListRefreshed += OnAccountListRefreshed;
    }

    internal Task InitializeAsync() => _refresh ?? RefreshAsync();

    private Task RefreshAsync() => _refresh is { IsCompleted: false } ? _refresh : _refresh = LoadAccountsAsync();

    private async Task LoadAccountsAsync(IReadOnlyList<AccountInfo>? accounts = null)
    {
        var token = _sessionLifetime.Token;
        if (!_login.IsAuthenticated)
        {
            Status = "DumbTrader 로그인 후 계좌 정보가 표시됩니다.";
            return;
        }

        try
        {
            accounts ??= _accounts.GetAccounts();
            Rows = accounts.Select(account => Rows.FirstOrDefault(row => row.Matches(account))
                ?? new AccountSummaryRow(account, _balances, token)).ToArray();
            Status = Rows.Count == 0 ? "현재 세션에서 조회된 계좌가 없습니다." : "";
            foreach (var row in Rows)
            {
                token.ThrowIfCancellationRequested();
                await row.RefreshAsync();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception)
        {
            if (!token.IsCancellationRequested) Status = "계좌 목록을 읽지 못했습니다.";
        }
    }

    private async void OnPasswordChanged(object? sender, string number)
    {
        var row = Rows.FirstOrDefault(item => XingAccountAccess.Matches(item.Account.AccountNumber, number));
        if (row is not null) await row.ReloadAsync();
    }

    private async void RefreshAccount(object? sender, AccountInfo account)
    {
        var row = Rows.FirstOrDefault(item => XingAccountAccess.Matches(item.Account.AccountNumber, account.AccountNumber));
        if (row is not null) await row.RefreshAsync();
    }

    private async void RefreshTradedAccount(object? sender, AccountInfo account)
    {
        var row = Rows.FirstOrDefault(item => XingAccountAccess.Matches(item.Account.AccountNumber, account.AccountNumber));
        if (row is null) return;
        await row.RefreshAsync();
        await row.RefreshConfiguredReturnAsync();
    }

    private async void OnAccountListRefreshed(object? sender, IReadOnlyList<AccountInfo> accounts)
    {
        if (_refresh is { IsCompleted: false } pending)
        {
            await pending;
            await RefreshAsync();
        }
        else await (_refresh = LoadAccountsAsync(accounts));
    }

    private void OnSessionEnded(object? sender, EventArgs args)
    {
        _sessionLifetime.Cancel();
        _sessionLifetime.Dispose();
        _sessionLifetime = new CancellationTokenSource();
        _refresh = null;
        Rows = [];
        Status = "DumbTrader 세션 연결이 종료되었습니다.";
    }

    public void Dispose()
    {
        _login.Ended -= OnSessionEnded;
        _login.PasswordChanged -= OnPasswordChanged;
        _accounts.StockBalanceRefreshRequested -= RefreshTradedAccount;
        _accounts.CurrentAccountUpdated -= RefreshAccount;
        _accounts.AccountListRefreshed -= OnAccountListRefreshed;
        _sessionLifetime.Cancel();
        _sessionLifetime.Dispose();
    }
}

public sealed class AccountSummaryRow : ViewModelBase
{
    private readonly AccountBalanceService _balances;
    private readonly CancellationToken _session;
    private Task? _refresh;
    private Task? _returnQuery;
    private (DateTime Start, DateTime End)? _configuredPeriod;
    private IReadOnlyList<AccountBalanceSection> _sections = [];
    private string _status = "조회 대기 중";
    private string _returnStatus = "";
    private DateTime? _lastUpdate;
    private DateTime? _returnEnd;
    private DateTime? _returnStart;

    public AccountInfo Account { get; }
    public string Title => string.IsNullOrWhiteSpace(Account.AccountNickname) ? Account.AccountName : Account.AccountNickname;
    public bool IsStock => AccountBalanceService.IsStock(Account);
    public ICommand QueryReturnCommand { get; }

    public IReadOnlyList<AccountBalanceSection> Sections
    {
        get => _sections;
        private set => SetProperty(ref _sections, value);
    }

    public string Status
    {
        get => _status;
        private set => SetProperty(ref _status, value);
    }

    public DateTime? ReturnStart
    {
        get => _returnStart;
        set => SetProperty(ref _returnStart, value);
    }

    public DateTime? ReturnEnd
    {
        get => _returnEnd;
        set => SetProperty(ref _returnEnd, value);
    }

    public string ReturnStatus
    {
        get => _returnStatus;
        private set => SetProperty(ref _returnStatus, value);
    }

    internal AccountSummaryRow(AccountInfo account, AccountBalanceService balances, CancellationToken session)
    {
        Account = account;
        _balances = balances;
        _session = session;
        var today = StockMinuteBarStore.MarketNow.Date;
        _returnEnd = today;
        _returnStart = today.AddDays(1 - today.Day);
        QueryReturnCommand = new AsyncRelayCommand(_ => QueryReturnAsync());
    }

    internal bool Matches(AccountInfo account) => Account.AccountNumber == account.AccountNumber
        && Account.AccountDetailName == account.AccountDetailName && Account.AccountName == account.AccountName
        && Account.AccountNickname == account.AccountNickname;

    internal Task RefreshAsync() => _refresh is { IsCompleted: false } ? _refresh : _refresh = RefreshBalanceAsync();

    internal async Task ReloadAsync()
    {
        if (_refresh is { IsCompleted: false } pending) await pending;
        if (_returnQuery is { IsCompleted: false } previous) await previous;
        Sections = [];
        _lastUpdate = null;
        await RefreshAsync();
        await RefreshConfiguredReturnAsync();
    }

    private async Task RefreshBalanceAsync()
    {
        if (_session.IsCancellationRequested) return;
        Status = "잔고 조회 중";
        try
        {
            var result = await _balances.QueryAsync(Account, _session);
            _session.ThrowIfCancellationRequested();
            if (result.Sections.Count > 0)
            {
                Sections = result.Sections;
                _lastUpdate = StockMinuteBarStore.MarketNow;
                Status = $"갱신 {_lastUpdate:HH:mm:ss}";
            }
            else SetBalanceStatus(result.Status);
        }
        catch (OperationCanceledException) when (_session.IsCancellationRequested) { }
        catch (Exception)
        {
            if (!_session.IsCancellationRequested) SetBalanceStatus("잔고 응답을 읽지 못했습니다.");
        }
    }

    private void SetBalanceStatus(string status) => Status = _lastUpdate is { } update
        ? $"{status} · 마지막 갱신 {update:HH:mm:ss}" : status;

    private async Task QueryReturnAsync()
    {
        if (!IsStock || _session.IsCancellationRequested) return;
        if (ReturnStart is not { } start || ReturnEnd is not { } end || start.Date > end.Date || end.Date > StockMinuteBarStore.MarketNow.Date)
        {
            ReturnStatus = "조회 기간을 확인하세요.";
            return;
        }

        if (_returnQuery is { IsCompleted: false } pending) await pending;
        _configuredPeriod = (start, end);
        await RefreshConfiguredReturnAsync();
    }

    internal Task RefreshConfiguredReturnAsync()
    {
        if (_session.IsCancellationRequested || _configuredPeriod is not { } period) return Task.CompletedTask;
        return _returnQuery is { IsCompleted: false } ? _returnQuery
            : _returnQuery = LoadStockReturnAsync(period.Start, period.End);
    }

    private async Task LoadStockReturnAsync(DateTime start, DateTime end)
    {
        ReturnStatus = "기간 수익률 조회 중";
        try
        {
            var result = await _balances.QueryStockReturnAsync(Account, start, end, _session);
            if (_session.IsCancellationRequested) return;
            ReturnStatus = result is null ? "조회된 기간 수익률이 없습니다."
                : $"{result.Start:yyyy-MM-dd} ~ {result.End:yyyy-MM-dd}\n수익률 {result.Rate:N2}% · 투자손익 {result.Profit:N0}원";
        }
        catch (OperationCanceledException) when (_session.IsCancellationRequested) { }
        catch (XingQueryException error) { ReturnStatus = AccountBalanceService.FailureStatus(error); }
        catch (Exception) { ReturnStatus = "기간 수익률 응답을 읽지 못했습니다."; }
    }
}
