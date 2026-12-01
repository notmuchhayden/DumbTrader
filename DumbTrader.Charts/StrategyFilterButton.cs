using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace DumbTrader.Charts;

internal sealed class StrategyFilterButton : Button
{
    private readonly ContextMenu _menu = new();
    private readonly Dictionary<string, MenuItem> _choices = new(StringComparer.Ordinal);
    private readonly HashSet<string> _selected = new(StringComparer.Ordinal);
    private bool _all = true;

    public StrategyFilterButton()
    {
        VerticalAlignment = VerticalAlignment.Top;
        Margin = new Thickness(0, 0, 5, 0);
        Padding = new Thickness(7, 1, 7, 1);
        ToolTip = "표시할 전략 선택";
        Visibility = Visibility.Collapsed;
        AutomationProperties.SetName(this, "표시할 전략");
        ContextMenu = _menu;
        _menu.PlacementTarget = this;
        _menu.Placement = PlacementMode.Bottom;
        AddCommand("전체 표시", () => SelectAll(true));
        AddCommand("모두 숨김", () => SelectAll(false));
        Click += (_, _) => _menu.IsOpen = true;
        UpdateChecks();
    }

    internal event Action? FilterChanged;
    internal bool Includes(string? name) => _all || (name is not null && _selected.Contains(name));
    internal string Label(string name) => _choices.TryGetValue(name, out var choice) ? (string)choice.Header : name;

    internal void SetData(ChartData? data)
    {
        var names = data is null ? [] : data.Traces.Select(p => p.Strategy)
            .Concat(data.Markers.Select(m => m.Strategy)).Concat(data.PriceGuides.Select(g => g.Strategy))
            .OfType<string>().Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.Ordinal).OrderBy(name => name, StringComparer.Ordinal).ToArray();
        Visibility = data is not null && (names.Length > 0 || data.Markers.Count > 0 || data.PriceGuides.Count > 0)
            ? Visibility.Visible : Visibility.Collapsed;
        if (names.Length == _choices.Count && names.All(_choices.ContainsKey)) return;
        while (_menu.Items.Count > 2) _menu.Items.RemoveAt(_menu.Items.Count - 1);
        _choices.Clear();
        if (names.Length > 0) _menu.Items.Add(new Separator());
        var byFileName = names.ToLookup(name => name.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
            ? System.IO.Path.GetFileName(name) : name, StringComparer.OrdinalIgnoreCase);
        foreach (var group in byFileName)
        {
            bool ambiguous = group.Count() > 1;
            foreach (var name in group)
            {
                var item = AddCommand(ambiguous ? name : group.Key, () => Toggle(name));
                item.IsCheckable = true;
                item.ToolTip = name;
                _choices.Add(name, item);
            }
        }
        UpdateChecks();
    }

    private MenuItem AddCommand(string label, Action action)
    {
        var item = new MenuItem { Header = label, StaysOpenOnClick = true };
        item.Click += (_, _) => action();
        _menu.Items.Add(item);
        return item;
    }

    private void SelectAll(bool show)
    {
        _all = show;
        _selected.Clear();
        NotifyChanged();
    }

    private void Toggle(string name)
    {
        if (_all)
        {
            _selected.UnionWith(_choices.Keys);
            _all = false;
        }
        if (!_selected.Remove(name)) _selected.Add(name);
        NotifyChanged();
    }

    private void NotifyChanged()
    {
        UpdateChecks();
        FilterChanged?.Invoke();
    }

    private void UpdateChecks()
    {
        foreach (var (name, item) in _choices) item.IsChecked = Includes(name);
        var count = _choices.Keys.Count(Includes);
        Content = _all ? "전략 전체 ▾" : count == 0 ? "전략 숨김 ▾" : $"전략 {count}개 ▾";
    }
}
