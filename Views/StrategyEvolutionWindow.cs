using System.Windows;
using DumbTrader.Models;

namespace DumbTrader.Views;

internal static class StrategyEvolutionWindow
{
    internal static void Open(Window? owner, StrategyInstrument instrument, Action<Services.StrategySourceFile> strategySaved)
    {
        try
        {
            var view = new StrategyEvolutionView { Instrument = instrument };
            view.StrategySaved += strategySaved;
            var window = new Window
            {
                Owner = owner,
                Title = "전략 후보 관리",
                Width = 980,
                Height = 690,
                MinWidth = 720,
                MinHeight = 500,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Content = view
            };
            window.SetResourceReference(Window.BackgroundProperty, "Brush.Background");
            window.SetResourceReference(Window.ForegroundProperty, "Brush.TextPrimary");
            window.SetResourceReference(Window.FontFamilyProperty, "AppFont");
            window.Closed += (_, _) => view.CancelGeneration();
            window.ShowDialog();
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "전략 후보 관리", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
