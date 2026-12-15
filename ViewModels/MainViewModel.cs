using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DumbTrader.Core;
using DumbTrader.Views;
using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;

namespace DumbTrader.ViewModels
{
    public class MainViewModel : ViewModelBase
    {
        private readonly IServiceProvider _serviceProvider;
        // DashboardAutoRoll keeps the toggle and manual selection on the view.
        // Unloading pauses its timer until the same dashboard is visible again.
        private StockDashboardView? _stockDashboard;
        private OFutureDashboardView? _futureDashboard;

        public ICommand ExitCommand { get; }

        public object? CurrentView
        {
            get => _currentView;
            private set => SetProperty(ref _currentView, value);
        }
        private object? _currentView;

        public SidebarViewModel SidebarViewModel { get; }

        private string _title = "Dumb Trader - Main";
        public string Title
        {
            get => _title;
            set => SetProperty(ref _title, value);
        }

        public MainViewModel(IServiceProvider serviceProvider) : this(serviceProvider, 1)
        {
        }

        internal MainViewModel(IServiceProvider serviceProvider, int initialPage)
        {
            _serviceProvider = serviceProvider;

            SidebarViewModel = new SidebarViewModel { SelectedIndex = initialPage };
            SidebarViewModel.PropertyChanged += SidebarViewModel_PropertyChanged;

            ExitCommand = new RelayCommand(ExecuteExit);
            NavigateTo(initialPage);
        }

        private void SidebarViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(SidebarViewModel.SelectedIndex))
                NavigateTo(SidebarViewModel.SelectedIndex);
        }

        private void NavigateTo(int index)
        {
            UserControl? view = index switch
            {
                0 => new AccountView { DataContext = _serviceProvider.GetRequiredService<AccountViewModel>() },
                1 => _stockDashboard ??= new StockDashboardView { DataContext = _serviceProvider.GetRequiredService<StockDashboardViewModel>() },
                2 => new StockWatchlistView { DataContext = _serviceProvider.GetRequiredService<StockWatchlistViewModel>() },
                3 => new StockDetailView { DataContext = _serviceProvider.GetRequiredService<StockDetailViewModel>() },
                4 => _futureDashboard ??= new OFutureDashboardView { DataContext = _serviceProvider.GetRequiredService<OFutureDashboardViewModel>() },
                5 => new OFutureWatchlistView { DataContext = _serviceProvider.GetRequiredService<OFutureWatchlistViewModel>() },
                6 => new OFutureDetailView { DataContext = _serviceProvider.GetRequiredService<OFutureDetailViewModel>() },
                7 => new MarketSupervisorView(_serviceProvider),
                8 => new AiMonitoringView { DataContext = _serviceProvider.GetRequiredService<AiMonitoringViewModel>() },
                _ => null
            };
            CurrentView = view;
        }

        public void NavigateToInstrumentMonitor(string instrumentId)
        {
            if (string.IsNullOrWhiteSpace(instrumentId)) return;
            var parts = instrumentId.Split('/');
            if (parts.Length < 3) return;
            var market = parts[0];
            var symbol = parts[2].Split('@')[0];

            if (market == "Stock")
            {
                SidebarViewModel.SelectedIndex = 1;
                _serviceProvider.GetRequiredService<StockDashboardViewModel>().SelectBySymbol(symbol);
            }
            else if (market == "OFuture")
            {
                SidebarViewModel.SelectedIndex = 4;
                _serviceProvider.GetRequiredService<OFutureDashboardViewModel>().SelectBySymbol(symbol);
            }
        }

        private void ExecuteExit(object? parameter)
        {
            if (parameter is Window win)
                win.Close();
            else
                Application.Current?.Shutdown();
        }
    }
}
