using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using DumbTrader.Models;
using DumbTrader.Services;
using DumbTrader.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace DumbTrader.Views;

public partial class SupervisorStatusPanel : UserControl
{
    public static readonly DependencyProperty InstrumentProperty = DependencyProperty.Register(
        nameof(Instrument), typeof(object), typeof(SupervisorStatusPanel),
        new PropertyMetadata(null, (obj, _) => ((SupervisorStatusPanel)obj).Refresh()));

    public static readonly DependencyProperty AllInstrumentsProperty = DependencyProperty.Register(
        nameof(AllInstruments), typeof(bool), typeof(SupervisorStatusPanel),
        new PropertyMetadata(false, (obj, _) => ((SupervisorStatusPanel)obj).Refresh()));

    public object? Instrument { get => GetValue(InstrumentProperty); set => SetValue(InstrumentProperty, value); }
    public bool AllInstruments { get => (bool)GetValue(AllInstrumentsProperty); set => SetValue(AllInstrumentsProperty, value); }

    private readonly DispatcherTimer _timer;
    private SupervisorStatus[] _items = [];

    public SupervisorStatusPanel()
    {
        InitializeComponent();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _timer.Tick += (_, _) => Refresh();
        Loaded += (_, _) => { Refresh(); _timer.Start(); };
        Unloaded += (_, _) => _timer.Stop();
    }

    private void Refresh()
    {
        if (!IsLoaded || App.ServiceProvider?.GetService<MarketSupervisor>() is not { } supervisor) return;
        var id = Instrument switch
        {
            StockInfo stock => MarketReadService.InstrumentId(stock),
            OFutureContract future => MarketReadService.InstrumentId(future),
            _ => null
        };
        var items = AllInstruments || id is not null ? supervisor.GetStatus(id) : [];
        if (_items.SequenceEqual(items)) return;
        var selected = Rows.SelectedItem as SupervisorStatus;
        _items = items;
        Rows.ItemsSource = items;
        Rows.SelectedItem = items.FirstOrDefault(row => row.InstrumentId == selected?.InstrumentId &&
            row.AccountLabel == selected.AccountLabel) ?? items.FirstOrDefault();
        ShowDetails();
    }

    private void Selection_Changed(object sender, SelectionChangedEventArgs e) => ShowDetails();

    private void Rows_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (!AllInstruments || Rows.SelectedItem is not SupervisorStatus row)
            return;
        App.ServiceProvider?.GetService<MainViewModel>()?.NavigateToInstrumentMonitor(row.InstrumentId);
    }

    private void ShowDetails()
    {
        if (Details is null) return;
        if (Rows.SelectedItem is not SupervisorStatus row)
        {
            Details.Text = "표시할 운용안이 없습니다.";
            return;
        }
        var expires = row.ExpiresAt is { } time ? TimeZoneInfo.ConvertTime(time, MarketTime.Seoul).ToString("yyyy-MM-dd HH:mm:ss") : "대기";
        var sources = row.Evidence.Select(item =>
            $"{item.Title} · {(item.PublishedAt is { } published ? TimeZoneInfo.ConvertTime(published, MarketTime.Seoul).ToString("g") : "발표 시각 미확인")}\n{item.Url}".TrimEnd());
        Details.Text = $"[판단 사유] {row.Reason}\n[방어 기준] {row.ProtectionSummary}   |   [유효 시각 (한국)] {expires}\n\n[인용 근거]\n{string.Join("\n", sources)}";
    }
}
