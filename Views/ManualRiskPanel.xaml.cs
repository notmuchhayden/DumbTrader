using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using DumbTrader.Services;
using DumbTrader.Models;

namespace DumbTrader.Views;

public partial class ManualRiskPanel : UserControl
{
    public string Market { get; set; } = "Stock";
    private bool Future => Market == "OFuture";
    private ManualRiskStore? _store;
    internal ManualRiskStore Store
    {
        get => _store ?? (Future ? ManualRiskStore.Future : ManualRiskStore.Stock);
        set => _store = value;
    }
    private bool _initialized;
    private const int PageSize = 50;
    private int _page;

    public ManualRiskPanel() => InitializeComponent();

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Reload();
        if (_initialized) return;
        _initialized = true;
        Heading.Text = (Future ? "해외선물" : "국내주식") + " 사용자 전략 · 위험 설정";
        Scope.Text = Future
            ? "페이퍼 자본금은 관심계약별로 해당 계약 통화 기준입니다. 저장 후 다음 틱 또는 완성봉부터 기존 보유량과 실현손익을 유지해 반영합니다. 최대 계약 수는 신규 진입에 적용됩니다. 새 시뮬레이션은 실행 화면의 초기 자본금을 사용하고 두 계약 상한 중 작은 값을 적용합니다."
            : "관심종목마다 별도 원장을 사용합니다. 저장 후 다음 틱부터 보유량과 실현손익을 유지해 반영합니다. 시뮬레이션은 별도 초기 자본금을 사용합니다.";
        AllocationLabel.Content = Future ? "계약별 증거금 비중 (%)" : "종목별 투자 비중 (%)";
        Contracts.Visibility = ContractsLabel.Visibility = Future ? Visibility.Visible : Visibility.Collapsed;
        if (!Future)
        {
            CapitalLabel.Content = "페이퍼 초기 자본금 (원)";
            ExecutionNote.Text = "매 틱 손절을 확인하고 다음 유효 틱에서 가상 체결합니다. 추가 매수와 청산한 1분봉 안의 재진입은 금지됩니다. 반대 신호 또는 손절 시 전량 청산하며 체결가에 따라 예상 손실을 초과할 수 있습니다.";
            ScopeNote.Text = "재시작 전 대기 신호는 체결하지 않습니다. 실제 계좌 주문과 AI 자율 운용에는 적용되지 않습니다.";
        }
        var saved = Store.Current;
        Display(saved.Valid ? saved : new());
        Status.Text = saved.Valid ? "변경한 값은 저장 후 적용됩니다." : "설정 파일 오류로 신규 진입이 중지됐습니다. 값을 확인하고 저장하세요.";
    }

    private void RefreshAccounts(object sender, RoutedEventArgs e) => Reload();

    private void Reload()
    {
        var key = (Accounts.SelectedItem as PaperAccount)?.Key;
        JournalStatus.Text = "";
        try
        {
            var rows = Store.Journal.Accounts();
            Accounts.ItemsSource = rows;
            Accounts.SelectedItem = rows.FirstOrDefault(x => x.Key == key) ?? rows.FirstOrDefault();
            if (rows.Count == 0) ShowPage();
        }
        catch (Exception ex)
        {
            Accounts.ItemsSource = null;
            ResetBook.IsEnabled = false;
            JournalStatus.Text = "원장 조회 실패 · " + ex.Message;
        }
    }

    private void SelectAccount(object sender, SelectionChangedEventArgs e)
    {
        JournalStatus.Text = "";
        _page = 0;
        ShowPage();
    }

    private void PreviousPage(object sender, RoutedEventArgs e) { _page--; ShowPage(); }
    private void NextPage(object sender, RoutedEventArgs e) { _page++; ShowPage(); }

    private void ShowPage()
    {
        History.ItemsSource = null;
        ResetBook.IsEnabled = Newer.IsEnabled = Older.IsEnabled = false;
        PageNumber.Text = "";
        Balance.Text = "저장된 페이퍼 원장이 없습니다.";
        if (Accounts.SelectedItem is not PaperAccount account) return;
        var ledger = account.Snapshot?.Ledger;
        var position = ledger?.Position ?? 0;
        var holding = position == 0 ? "미보유" :
            $"{(position > 0 ? "매수" : "매도")} {Math.Abs(position):N0}{(Future ? "계약" : "주")} · 진입가 {ledger!.Entry:#,0.########}";
        Balance.Text = $"{holding} · 실현손익 {ledger?.Realized ?? 0:N2} {account.Currency} · 청산 {ledger?.Trades ?? 0:N0}회";
        try
        {
            var entries = Store.Journal.History(account.Key, PageSize + 1, _page * PageSize);
            History.ItemsSource = entries.Take(PageSize).Select(item => new
            {
                Time = item.Timestamp.ToString("yyyy-MM-dd HH:mm:ss"),
                Kind = item.Kind switch { OFutureChartEventKind.Entry => "진입", OFutureChartEventKind.Exit => "청산", _ => "신호" },
                Side = LoggingService.TradeActionLabel(item.Action),
                Quantity = item.Quantity.ToString("N0"),
                Price = item.Price.ToString("#,0.########"),
                item.Detail
            }).ToArray();
            Newer.IsEnabled = _page > 0;
            Older.IsEnabled = entries.Length > PageSize;
            PageNumber.Text = $"{_page + 1}쪽";
            ResetBook.IsEnabled = true;
        }
        catch (Exception ex) { JournalStatus.Text = "거래 내역 조회 실패 · " + ex.Message; }
    }

    private void ResetAccount(object sender, RoutedEventArgs e)
    {
        if (Accounts.SelectedItem is not PaperAccount account) return;
        if (MessageBox.Show(Window.GetWindow(this),
            $"{account.Label}\n{Balance.Text}\n\n이 페이퍼 원장의 보유 포지션, 실현손익, 신호와 거래 내역을 모두 삭제할까요? 복구할 수 없습니다.\n설정과 실제 계좌는 유지됩니다. 수신 중에는 새 거래가 시작될 수 있습니다.",
            "페이퍼 원장 초기화", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
            != MessageBoxResult.Yes) return;
        try
        {
            Store.Journal.Reset(account);
            Reload();
            JournalStatus.Text = $"{account.Label} 원장을 초기화했습니다.";
        }
        catch (Exception ex) { JournalStatus.Text = "초기화 실패 · " + ex.Message; }
    }

    private void Display(ManualRiskPolicy policy)
    {
        Allocation.Text = policy.Allocation.ToString(CultureInfo.InvariantCulture);
        Risk.Text = policy.Risk.ToString(CultureInfo.InvariantCulture);
        Stop.Text = policy.Stop.ToString(CultureInfo.InvariantCulture);
        Contracts.Text = policy.Contracts.ToString(CultureInfo.InvariantCulture);
        Capital.Text = (Future ? policy.PaperCapital : policy.StockPaperCapital).ToString(CultureInfo.InvariantCulture);
    }

    private void Defaults(object sender, RoutedEventArgs e)
    {
        Display(new());
        Status.Text = "기본값을 불러왔습니다. 적용하려면 저장하세요.";
    }

    private void Save(object sender, RoutedEventArgs e)
    {
        static double Number(TextBox field) => double.TryParse(field.Text.Trim(), NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent,
            CultureInfo.InvariantCulture, out var value) ? value : 0;
        var policy = new ManualRiskPolicy(Number(Allocation), Number(Risk), Number(Stop),
            int.TryParse(Contracts.Text, out var count) ? count : 0);
        policy = Future ? policy with { PaperCapital = Number(Capital) }
            : policy with { StockPaperCapital = int.TryParse(Capital.Text, out var won) ? won : 0 };
        if (!policy.Valid)
        {
            Status.Text = "비율은 0 초과 100 이하, 손절 폭은 100 미만입니다. 소수점은 점으로 입력하세요."
                + (Future ? " 계약 수는 1~1000의 정수, 페이퍼 자본금은 0보다 큰 숫자입니다."
                    : " 페이퍼 자본금은 1~2,147,483,647원입니다.") + " 천 단위 구분 기호는 생략하세요.";
            return;
        }
        try
        {
            Store.Save(policy);
            Status.Text = "위험 설정을 저장했습니다.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status.Text = "저장 실패 · " + ex.Message;
        }
    }
}
