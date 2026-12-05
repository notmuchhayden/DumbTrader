using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using DumbTrader.Services;
using Microsoft.Extensions.DependencyInjection;

namespace DumbTrader.Views;

public partial class MarketSupervisorView : UserControl
{
    private readonly MarketSupervisor _supervisor;
    private readonly DispatcherTimer _timer;
    private string? _error;

    internal MarketSupervisorView(IServiceProvider provider)
    {
        InitializeComponent();
        _supervisor = provider.GetRequiredService<MarketSupervisor>();
        CatalogGrid.ItemsSource = _supervisor.Strategies.Select(row => new
        {
            row.Label, row.Regime, row.IntervalMinutes, row.File,
            Markets = string.Join(", ", row.Markets.Select(market => market == "Stock" ? "국내주식" : "해외선물"))
        }).ToArray();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _timer.Tick += (_, _) => Refresh();
        Loaded += async (_, _) => { _timer.Start(); await ReadAccountsAsync(); };
        Unloaded += (_, _) => _timer.Stop();
    }

    private async Task ReadAccountsAsync()
    {
        try
        {
            var choices = await _supervisor.ListAccountsAsync(CancellationToken.None);
            SetAccounts(StockAccount, choices, "Stock");
            SetAccounts(FutureAccount, choices, "OFuture");
            _error = null;
        }
        catch (Exception ex) { _error = $"계좌 목록 · {ex.Message}"; }
        Refresh();
    }

    private void SetAccounts(ComboBox combo, SupervisorAccount[] choices, string market)
    {
        var none = new SupervisorAccount("", "선택 안 함", market);
        var accounts = new[] { none }.Concat(choices.Where(row => row.Market == market)).ToArray();
        var key = (combo.SelectedItem as SupervisorAccount)?.Key ??
            _supervisor.Accounts.FirstOrDefault(account => account.Market == market)?.Key;
        combo.ItemsSource = accounts;
        combo.SelectedItem = accounts.FirstOrDefault(row => row.Key == key) ?? none;
    }

    private void Apply_Click(object sender, RoutedEventArgs e) => Apply(false);
    private async void Accounts_Click(object sender, RoutedEventArgs e) => await ReadAccountsAsync();

    private void Auto_Click(object sender, RoutedEventArgs e)
    {
        if (_supervisor.Automatic)
        {
            _supervisor.Configure(_supervisor.Accounts, false);
            Refresh();
            return;
        }
        var selected = Selected();
        if (selected.Length == 0) { _error = "자동 매매에 사용할 계좌를 선택하세요."; Refresh(); return; }
        var labels = string.Join("\n", selected.Select(row => row.Label));
        if (MessageBox.Show($"다음 계좌에서 등록 전략의 주문을 자동 전송합니다.\n\n{labels}", "자동 매매 시작",
            MessageBoxButton.OKCancel, MessageBoxImage.Question) == MessageBoxResult.OK)
            Apply(true);
    }

    private SupervisorAccount[] Selected() => new[]
        {
            ReadSelection(StockAccount, StockPassword), ReadSelection(FutureAccount, FuturePassword)
        }.OfType<SupervisorAccount>().ToArray();

    private SupervisorAccount? ReadSelection(ComboBox choice, PasswordBox password)
    {
        if (choice.SelectedItem is not SupervisorAccount { Number.Length: > 0 } account) return null;
        var prior = _supervisor.Accounts.FirstOrDefault(row => row.Key == account.Key);
        return account with { Password = password.Password.Length > 0 ? password.Password : prior?.Password };
    }

    private void Apply(bool auto)
    {
        try
        {
            _supervisor.Configure(Selected(), auto);
            _error = null;
        }
        catch (InvalidOperationException ex) { _error = ex.Message; }
        Refresh();
    }

    private void Refresh()
    {
        Status.Text = _error ?? _supervisor.Message;
        Auto.Content = _supervisor.Automatic ? "자동 매매 중지" : "자동 매매 시작";
    }
}
