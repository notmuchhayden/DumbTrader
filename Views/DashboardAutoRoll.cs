using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;

namespace DumbTrader.Views;

internal sealed class DashboardAutoRoll
{
    private readonly Selector _list;
    private readonly ToggleButton _button;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(5) };
    private object? _manualItem;
    private bool _rollingSelection;

    internal DashboardAutoRoll(ToggleButton button, Selector list)
    {
        _list = list;
        _button = button;
        _timer.Tick += (_, _) => Advance();
        button.Checked += (_, _) =>
        {
            _manualItem = list.SelectedItem;
            UpdateTimer();
        };
        button.Unchecked += (_, _) =>
        {
            _timer.Stop();
            if (_manualItem != null && list.Items.Contains(_manualItem))
                Select(_manualItem);
            _manualItem = null;
        };
        list.Loaded += (_, _) => UpdateTimer();
        list.Unloaded += (_, _) => _timer.Stop();
        list.IsVisibleChanged += (_, _) => UpdateTimer();
        list.SelectionChanged += (_, e) =>
        {
            if (e.OriginalSource == list && !_rollingSelection && list.SelectedItem != null)
                StopAtCurrentItem();
        };
        // Clicking the current preview does not raise SelectionChanged.
        list.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject source &&
                ItemsControl.ContainerFromElement(list, source) != null)
                StopAtCurrentItem();
        };
    }

    private void UpdateTimer() =>
        _timer.IsEnabled = _button.IsChecked == true && _list.IsLoaded && _list.IsVisible;

    private void StopAtCurrentItem()
    {
        if (_button.IsChecked != true) return;
        _manualItem = null;
        _button.IsChecked = false;
    }

    internal void Advance()
    {
        if (_button.IsChecked != true || _list.Items.Count == 0) return;
        Select(_list.Items[(_list.SelectedIndex + 1) % _list.Items.Count]);
    }

    private void Select(object item)
    {
        if (_list.SelectedItem == item) return;
        _rollingSelection = true;
        try
        {
            _list.SetCurrentValue(Selector.SelectedItemProperty, item);
            if (_list is ListBox stocks) stocks.ScrollIntoView(item);
            else if (_list is DataGrid contracts) contracts.ScrollIntoView(item);
        }
        finally { _rollingSelection = false; }
    }
}
