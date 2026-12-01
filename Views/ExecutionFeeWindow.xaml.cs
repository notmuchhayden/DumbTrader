using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using DumbTrader.Models;
using DumbTrader.Services;

namespace DumbTrader.Views;

public partial class ExecutionFeeWindow : Window
{
    private readonly ExecutionLedgerArchive _archive;
    internal ExecutionFeeWindow(ExecutionLedgerArchive archive, StrategyInstrument? instrument)
    {
        InitializeComponent();
        _archive = archive;
        Market.SelectedIndex = instrument?.Market == "OFuture" ? 1 : 0;
        Symbol.Text = instrument?.Symbol ?? "";
        Day.SelectedDate = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(9)).Date;
        Schedule.ItemsSource = archive.Terms();
    }

    private void Picked(object sender, SelectionChangedEventArgs e)
    {
        if (Schedule.SelectedItem is not FeeTerm term) return;
        Market.SelectedIndex = term.Market == "Stock" ? 0 : 1;
        Symbol.Text = term.Symbol;
        Day.SelectedDate = term.Effective.ToDateTime(TimeOnly.MinValue);
        FixedFee.Text = term.Fees.Commission.ToString("G");
        Rate.Text = (term.Fees.CommissionRate * 100).ToString("G");
        Tax.Text = (term.Fees.SellTaxRate * 100).ToString("G");
        Slippage.Text = term.Fees.SlippageTicks.ToString("G");
    }

    private void Save(object sender, RoutedEventArgs e)
    {
        static double Number(TextBox input) => double.TryParse(input.Text, NumberStyles.Float,
            CultureInfo.CurrentCulture, out var number) && double.IsFinite(number) && number >= 0
                ? number : throw new InvalidOperationException("비용을 0 이상의 숫자로 입력하세요.");
        try
        {
            if (Day.SelectedDate is not { } date) throw new InvalidOperationException("적용일을 선택하세요.");
            var term = new FeeTerm(Market.SelectedIndex == 0 ? "Stock" : "OFuture", Symbol.Text,
                DateOnly.FromDateTime(date), new(Number(FixedFee), Number(Slippage), Number(Rate)/100, Number(Tax)/100));
            _archive.SaveTerm(term);
            Schedule.ItemsSource = _archive.Terms();
            Status.Text = "일정을 저장했습니다. 새 실행부터 적용됩니다.";
        }
        catch (Exception ex) { Status.Text = ex.Message; }
    }

    private void Remove(object sender, RoutedEventArgs e)
    {
        if (Schedule.SelectedItem is not FeeTerm term) { Status.Text = "삭제할 일정을 선택하세요."; return; }
        try
        {
            _archive.RemoveTerm(term);
            Schedule.ItemsSource = _archive.Terms();
            Status.Text = "일정을 삭제했습니다.";
        }
        catch (Exception ex) { Status.Text = ex.Message; }
    }
}
