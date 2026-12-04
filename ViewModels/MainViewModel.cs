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
        private PerformanceView? _performanceView;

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
                1 => new StockDashboardView { DataContext = _serviceProvider.GetRequiredService<StockDashboardViewModel>() },
                2 => new StockWatchlistView { DataContext = _serviceProvider.GetRequiredService<StockWatchlistViewModel>() },
                3 => new StockDetailView { DataContext = _serviceProvider.GetRequiredService<StockDetailViewModel>() },
                4 => new OFutureDashboardView { DataContext = _serviceProvider.GetRequiredService<OFutureDashboardViewModel>() },
                5 => new OFutureWatchlistView { DataContext = _serviceProvider.GetRequiredService<OFutureWatchlistViewModel>() },
                6 => new OFutureDetailView { DataContext = _serviceProvider.GetRequiredService<OFutureDetailViewModel>() },
                7 => new ResearchView(_serviceProvider),
                8 => _performanceView ??= new PerformanceView(),
                _ => null
            };
            CloseActiveResearch();
            CurrentView = view;
        }

        internal void CloseActiveResearch()
        {
            (CurrentView as ResearchView)?.EndSession();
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
