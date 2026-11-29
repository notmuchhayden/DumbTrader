using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace DumbTrader.Charts;

public sealed class StockChart : UserControl
{
    public static readonly DependencyProperty DataProperty = DependencyProperty.Register(
        nameof(Data), typeof(ChartData), typeof(StockChart),
        new FrameworkPropertyMetadata(null, (sender, args) => ((StockChart)sender).SetData((ChartData?)args.NewValue)));

    public static readonly DependencyProperty InitialVisibleBarsProperty = DependencyProperty.Register(
        nameof(InitialVisibleBars), typeof(int), typeof(StockChart),
        new FrameworkPropertyMetadata(120), value => value is int count && count > 0);

    private readonly TextBlock _title = new() { FontSize = 18, FontWeight = FontWeights.Bold, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _summary = new()
    {
        FontSize = 12, TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis,
        Height = 36, LineHeight = 18, LineStackingStrategy = LineStackingStrategy.BlockLineHeight
    };
    private readonly TextBlock _metadata = new() { FontSize = 11, TextWrapping = TextWrapping.Wrap };
    private readonly Button _latest = new() { Content = "최신으로", Padding = new Thickness(12, 4, 12, 4) };
    private readonly ChartSurface _surface;

    static StockChart() => FontFamilyProperty.OverrideMetadata(typeof(StockChart),
        new FrameworkPropertyMetadata(new FontFamily("맑은 고딕")));

    public StockChart()
    {
        _surface = new ChartSurface(this);
        _title.Foreground = ChartSurface.Ink;
        _summary.Foreground = ChartSurface.Ink;
        _metadata.Foreground = ChartSurface.Muted;
        _latest.Click += (_, _) => GoToLatest();
        _latest.VerticalAlignment = VerticalAlignment.Top;
        DockPanel.SetDock(_latest, Dock.Right);
        var titleRow = new DockPanel();
        titleRow.Children.Add(_latest);
        titleRow.Children.Add(_title);
        var header = new StackPanel { Margin = new Thickness(12, 8, 12, 5) };
        header.Children.Add(titleRow);
        header.Children.Add(_summary);
        header.Children.Add(_metadata);
        header.SizeChanged += (_, e) => _summary.Height = e.NewSize.Width >= 820 ? 18 : 36;
        DockPanel.SetDock(header, Dock.Top);
        var body = new DockPanel { Background = Brushes.White, ClipToBounds = true };
        body.Children.Add(header);
        body.Children.Add(_surface);
        Content = body;
        AutomationProperties.SetName(_surface, "주식 차트");
        SetData(null);
    }

    public ChartData? Data
    {
        get => (ChartData?)GetValue(DataProperty);
        set => SetValue(DataProperty, value);
    }

    public int InitialVisibleBars
    {
        get => (int)GetValue(InitialVisibleBarsProperty);
        set => SetValue(InitialVisibleBarsProperty, value);
    }

    /// <summary>Queue a bar for the current data snapshot on the control's dispatcher.</summary>
    public void UpsertBar(ChartData source, ChartBar bar)
    {
        VerifyAccess();
        if (ReferenceEquals(source, Data)) _surface.QueueBar(bar);
    }

    public void GoToLatest()
    {
        VerifyAccess();
        _surface.GoToLatest();
    }

    internal ChartSurface Surface => _surface;
    internal string SummaryText => _summary.Text;

    private void SetData(ChartData? data)
    {
        _surface.Replace(data);
        var instrument = data?.Instrument;
        _title.Text = instrument is null ? "일봉 차트" : string.Join(" · ",
            new[] { instrument.Name, instrument.Symbol, instrument.Market, instrument.Period }
                .Where(part => !string.IsNullOrWhiteSpace(part)));
        _metadata.Text = data is null ? "" : string.Join("   ", data.Metadata.Select(item =>
            $"{item.Label} {item.Value} ({item.AsOf:yyyy-MM-dd} 기준)"));
        _metadata.Visibility = _metadata.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void UpdateSummary(int index, bool atLatest)
    {
        _latest.IsEnabled = index >= 0 && !atLatest;
        if (index < 0 || Data is null)
        {
            _summary.Text = Data is null ? "종목을 선택하세요." : "표시할 거래 데이터가 없습니다.";
            return;
        }
        var bars = _surface.Series.Bars;
        var bar = bars[index];
        var instrument = Data.Instrument;
        var date = ChartSurface.FormatDay(bar.Key, instrument.ShowTime);
        var format = $"N{Math.Clamp(instrument.PriceDecimals, 0, 8)}";
        string Price(double value) => value.ToString(format, ChartSurface.Korean);
        var change = "—";
        if (index > 0)
        {
            var previous = bars[index - 1].Close;
            var difference = bar.Close - previous;
            change = (difference > 0 ? "+" : "") + Price(difference);
            if (previous != 0)
                change += $" ({ChartSurface.Signed(100 * difference / previous, 2)}%)";
        }
        _summary.Text = $"{date}   시가 {Price(bar.Open)}   고가 {Price(bar.High)}   저가 {Price(bar.Low)}   " +
            $"종가 {Price(bar.Close)}{instrument.PriceUnit}   전일\u00A0대비 {change}   거래량 {bar.Volume.ToString("N0", ChartSurface.Korean)}";
    }
}

internal sealed partial class ChartSurface : FrameworkElement
{
    private readonly StockChart _owner;
    private readonly VisualCollection _visuals;
    private readonly DrawingVisual _grid = new();
    private readonly DrawingVisual _prices = new();
    private readonly DrawingVisual _selection = new();
    private readonly Dictionary<BarKey, ChartBar> _pendingBars = [];
    private readonly ChartViewport _view = new();
    private ChartData? _data;
    private ILookup<BarKey, ChartMarker> _markers = Array.Empty<ChartMarker>().ToLookup(marker => marker.Key);
    private readonly List<(Point Point, string Detail)> _shownMarkers = [];
    private DispatcherOperation? _frame;
    private Point? _pointer;
    private Point? _pressed;
    private bool _dragging;
    private double _dragLeft;
    private double _dragBarWidth;
    private int _summaryIndex = -2;
    private bool _summaryAtLatest;
    private BarKey? _selectedKey;

    public ChartSurface(StockChart owner)
    {
        _owner = owner;
        _visuals = new VisualCollection(this) { _grid, _prices, _selection };
        ClipToBounds = true;
        UseLayoutRounding = true;
    }

    internal ChartSeries Series { get; } = new();
    internal ChartViewport Viewport => _view;
    internal int PriceRenderCount { get; private set; }
    protected override int VisualChildrenCount => _visuals.Count;
    protected override Visual GetVisualChild(int index) => _visuals[index];

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        ScheduleFrame();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        ScheduleFrame();
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == TextElementFontFamily) ScheduleFrame();
    }

    private static readonly DependencyProperty TextElementFontFamily =
        System.Windows.Documents.TextElement.FontFamilyProperty;

    internal void Replace(ChartData? data)
    {
        _pendingBars.Clear();
        var previous = _data;
        var same = data is not null && previous is not null &&
            data.Instrument.Symbol == previous.Instrument.Symbol &&
            data.Instrument.Market == previous.Instrument.Market &&
            data.Instrument.Period == previous.Instrument.Period;
        _data = data;
        _markers = (data?.Markers ?? []).ToLookup(marker => marker.Key);
        ChangeSeries(() => Series.Replace(data?.Bars ?? [], data?.Benchmark), same);
        ScheduleFrame();
    }

    internal void QueueBar(ChartBar bar)
    {
        _pendingBars[bar.Key] = bar;
        ScheduleFrame();
    }

    private void ChangeSeries(Action change, bool preserve)
    {
        var count = Series.Bars.Count;
        var left = _view.Left;
        var first = count == 0 ? 0 : _view.Visible(count).First;
        var anchor = count == 0 ? (BarKey?)null : Series.Bars[first].Key;
        var follow = _view.AtLatest;
        change();
        var newCount = Series.Bars.Count;
        if (!preserve || anchor is null || newCount == 0)
        {
            _view.Reset(newCount, _owner.InitialVisibleBars);
            _pointer = null;
            _selectedKey = null;
            if (IsMouseCaptured) ReleaseMouseCapture();
        }
        else if (follow && _view.Span >= count && count < _owner.InitialVisibleBars)
            _view.Reset(newCount, _owner.InitialVisibleBars);
        else
            _view.Restore(newCount, Series.LowerBound(anchor.Value) + left - first, follow);
        _summaryIndex = -2;
    }

    internal void GoToLatest()
    {
        _view.Latest(Series.Bars.Count);
        _pointer = null;
        _selectedKey = null;
        ScheduleFrame();
    }

    private void ScheduleFrame()
    {
        if (_frame is { Status: DispatcherOperationStatus.Pending }) return;
        _frame = Dispatcher.InvokeAsync(RenderFrame, DispatcherPriority.Render);
    }

    internal void RenderFrame()
    {
        if (_frame is { Status: DispatcherOperationStatus.Pending }) _frame.Abort();
        _frame = null;
        if (_pendingBars.Count != 0)
        {
            ChangeSeries(() => Series.Upsert(_pendingBars.Values.OrderBy(bar => bar.Key).ToArray()), true);
            _pendingBars.Clear();
        }
        PaintChart();
        PriceRenderCount++;
        PaintSelection();
    }

    internal void ZoomAt(double fraction, double factor)
    {
        _view.Zoom(Series.Bars.Count, fraction, factor);
        ScheduleFrame();
    }

    internal void PanTo(double left)
    {
        _view.Pan(Series.Bars.Count, left);
        ScheduleFrame();
    }

    internal void PointAt(Point? point)
    {
        _pointer = point;
        var count = Series.Bars.Count;
        _selectedKey = point is Point mouse && _layout is { } layout && layout.PlotArea.Contains(mouse) && count > 0
            ? Series.Bars[_view.Nearest((mouse.X - layout.Left) / layout.Width, count)].Key
            : null;
        PaintSelection();
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        var point = e.GetPosition(this);
        if (_layout is not { } layout || !layout.PlotArea.Contains(point)) return;
        ZoomAt((point.X - layout.Left) / layout.Width, Math.Pow(0.8, e.Delta / 120.0));
        _pointer = point;
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        var point = e.GetPosition(this);
        if (_layout is not { } layout || !layout.PlotArea.Contains(point) || !CaptureMouse()) return;
        _pressed = point;
        _dragging = false;
        _dragLeft = _view.Left;
        _dragBarWidth = layout.Width / _view.Span;
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_pressed is null) return;
        var point = e.GetPosition(this);
        var detail = _dragging ? null : MarkerDetail(point);
        ReleaseMouseCapture();
        if (detail is not null)
        {
            var menu = new ContextMenu();
            menu.Items.Add(new MenuItem
            {
                StaysOpenOnClick = true,
                Header = new ScrollViewer
                {
                    MaxHeight = 300, MaxWidth = 560,
                    Content = new TextBlock { Text = detail, TextWrapping = TextWrapping.Wrap }
                }
            });
            menu.PlacementTarget = this;
            menu.IsOpen = true;
        }
        PointAt(point);
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var point = e.GetPosition(this);
        if (_pressed is Point start)
        {
            _dragging |= (point - start).Length > SystemParameters.MinimumHorizontalDragDistance;
            if (_dragging)
            {
                PanTo(_dragLeft + (start.X - point.X) / _dragBarWidth);
                _pointer = point;
                _selectedKey = null;
                return;
            }
        }
        var detail = MarkerDetail(point);
        if (!Equals(ToolTip, detail)) ToolTip = detail;
        PointAt(point);
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        ToolTip = null;
        PointAt(null);
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        _pressed = null;
        _dragging = false;
    }

    private string? MarkerDetail(Point point)
    {
        if (_layout is not { } layout || !layout.Price.Bounds.Contains(point)) return null;
        var best = 100d;
        string? detail = null;
        foreach (var marker in _shownMarkers)
        {
            var distance = (marker.Point - point).LengthSquared;
            if (distance > best) continue;
            best = distance;
            detail = marker.Detail;
        }
        return detail;
    }

    internal static readonly CultureInfo Korean = CultureInfo.GetCultureInfo("ko-KR");
    internal static string FormatDay(BarKey key, bool time) => time
        ? $"{key.TradingDay:yyyy-MM-dd} {key.StartTime:HH:mm:ss}" : $"{key.TradingDay:yyyy-MM-dd}";
    internal static string Signed(double value, int precision)
    {
        var rounded = Math.Round(value, precision);
        return (rounded > 0 ? "+" : "") + (rounded == 0 ? 0 : rounded).ToString($"N{precision}", Korean);
    }
}
