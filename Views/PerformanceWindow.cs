using System.Windows;
using System.Windows.Controls;
using DumbTrader.Services;
using Microsoft.Extensions.DependencyInjection;

namespace DumbTrader.Views;

internal sealed class PerformanceWindow : Window
{
    internal PerformanceWindow()
    {
        Title = "DumbTrader · 성과 검증";
        Icon = App.AppIcon;
        Width = 1280;
        Height = 870;
        MinWidth = 880;
        MinHeight = 620;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        var page = new PerformanceView();
        SetResourceReference(BackgroundProperty, "Brush.Background");
        SetResourceReference(ForegroundProperty, "Brush.TextPrimary");
        if (App.ServiceProvider?.GetService<ApplicationTheme>() is not { } theme)
        {
            Content = page;
            return;
        }
        var dock = new DockPanel();
        var menu = new Menu();
        menu.Items.Add(theme.CreateMenu());
        DockPanel.SetDock(menu, Dock.Top);
        dock.Children.Add(menu);
        dock.Children.Add(page);
        Content = dock;
    }
}
