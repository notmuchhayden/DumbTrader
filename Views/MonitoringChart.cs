using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using DumbTrader.Services;
using DumbTrader.ViewModels;
using static DumbTrader.ViewModels.MonitoringMarket;

namespace DumbTrader.Views;

// Dated panels share an axis when their observations overlap. An older archived
// panel has its own labelled range and does not share the cursor.
public sealed class MonitoringChart : FrameworkElement
{
    public static readonly DependencyProperty PlotProperty = DependencyProperty.Register(nameof(Plot), typeof(object),
        typeof(MonitoringChart), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty HighlightProperty = DependencyProperty.Register(nameof(Highlight), typeof(object),
        typeof(MonitoringChart), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public object? Plot { get => GetValue(PlotProperty); set => SetValue(PlotProperty, value); }
    public object? Highlight { get => GetValue(HighlightProperty); set => SetValue(HighlightProperty, value); }
    public bool Preview { get; set; }
    internal event Action<MonitoringDecision>? PinClicked;
    internal event Action<EvidenceRow?, string>? Inspected;
    private readonly List<(Point Center, MonitoringDecision Pin)> _pins = [];
    private Point? _cursor;
    private int _lane;
    private string _inspection = "";
    private DateTimeOffset? _observed;
    private static readonly Typeface Font = new("Segoe UI, Malgun Gothic");
    private Brush Color(string name) => TryFindResource(name.Contains('.') ? name : "Brush." + name) as Brush ?? Brushes.Gray;

    private void Label(DrawingContext dc, string text, double x, double y, double width, string color = "TextSecondary", double size = 11)
    {
        if (width < 3 || text.Length == 0) return;
        var ft = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Font, size, Color(color),
            VisualTreeHelper.GetDpi(this).PixelsPerDip) { MaxTextWidth = width, MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis };
        dc.DrawText(ft, new Point(x, y));
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        _pins.Clear();
        if (Plot is not MonitoringPlot plot || ActualWidth < 100 || ActualHeight < 24) return;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        var width = ActualWidth - 6;
        if (Preview)
        {
            if (plot.Price.Length == 0) return;
            var margin = TimeSpan.FromMinutes(plot.DisplayMinutes * .5);
            var preview = plot with { Start = plot.Price[0].At - margin, End = plot.Price[^1].At + margin };
            DrawValues(dc, new(0, 2, width, ActualHeight - 4), preview, new("", "", plot.Price), true);
            return;
        }
        if (ActualHeight < 150) return;
        width -= 74;
        var h = (ActualHeight - 19) / 4;
        var at = _cursor is { } mouse && plot.End > DateTimeOffset.UnixEpoch.AddDays(1)
            ? plot.Start + (plot.End - plot.Start) * Math.Clamp((mouse.X - 3) / width, 0, 1) : (DateTimeOffset?)null;
        _lane = _cursor?.Y < h * 2 ? 0 : _cursor?.Y < h * 3 ? 1 : 2;
        _inspection = "";
        _observed = null;
        var activeAxis=plot.AxisFor(plot.Panels[_lane]);
        var activeAt=at.HasValue && !ReferenceEquals(activeAxis,plot)
            ? activeAxis.Start+(activeAxis.End-activeAxis.Start)*Math.Clamp((_cursor!.Value.X-3)/width,0,1) : at;
        for (var i = 0; i < 3; i++)
        {
            var top = i == 0 ? 0 : (i + 1) * h;
            var rect = new Rect(3, top + 20, width, Math.Max(5, (i == 0 ? h * 2 : h) - 24));
            var panel = plot.Panels[i];
            var letter = "ABC"[i].ToString();
            var selected = Highlight as EvidenceRow;
            var focus = selected?.Source.Panel == letter ? selected.Source : null;
            var stored = panel.Historical || plot.HistoricalDepth != null && panel.Name is ("10단 잔량" or "5단 잔량") ||
                plot.UsesStored && panel.Name is ("가격 · VWAP" or "거래량" or "전봉 대비 등락률");
            var linked = plot.Evidence.Where(e => !stored && e.Source.Panel == letter && Matches(e.Source, panel.Name)).ToArray();
            var mark = linked.Length > 0 ? string.Join(" ", linked.Select(e => letter + e.Number)) : letter + " · 참고";
            if (!stored && focus != null && Matches(focus, panel.Name) &&
                (focus.ToUtc ?? focus.ReceivedAtUtc) >= plot.Start && (focus.FromUtc ?? focus.ToUtc ?? focus.ReceivedAtUtc) <= plot.End)
            {
                var from = X(plot, rect, focus.FromUtc ?? focus.ToUtc ?? focus.ReceivedAtUtc);
                var to = X(plot, rect, focus.ToUtc ?? focus.ReceivedAtUtc);
                dc.DrawRectangle(Color("AccentSoft"), null, new(Math.Max(rect.Left, from - 3), rect.Top,
                    Math.Max(4, to - from + 6), rect.Height));
            }
            if (i > 0) dc.DrawLine(new Pen(Color("Border"), 1), new(0, top), new(ActualWidth, top));
            var price = panel.Name == "가격 · VWAP";
            var axis=plot.AxisFor(panel);
            var shared=ReferenceEquals(axis,plot);
            var follows=shared ? ReferenceEquals(activeAxis,plot) : _lane==i;
            var cursor=follows ? activeAt : null;
            var sample = panel.Points.LastOrDefault(p => p.At >= axis.Start && p.At <= (cursor ?? axis.End));
            var detail = sample == null ? "" : Value(sample.Value) + (sample.Second.HasValue ? " / " + Value(sample.Second) : "");
            if (price && sample?.Candle is { } c)
                detail += (c.Vwap.HasValue ? $"    VWAP {Value(c.Vwap)}" : "") + $"    거래량 {c.Volume:N0} {(c.Complete ? "" : "· 진행 중")}";
            if (_cursor.HasValue && _lane == i && sample != null)
            {
                _observed = sample.At;
                _inspection = $"{letter} · {panel.Name}   {detail} {panel.Unit}   {sample.Source}   기준 {Time(sample.At)}   수신 {Time(sample.Received)}";
                if (sample.Candle is { } bar)
                    _inspection += $"    시 {Value(bar.Open)}  고 {Value(bar.High)}  저 {Value(bar.Low)}  종 {Value(bar.Close)}";
            }
            switch (panel.Name)
            {
                case "10단 잔량" or "5단 잔량":
                    var book = cursor.HasValue ? plot.Frame.Tape.BookAt(cursor.Value) : plot.Frame.Tape.Book;
                    if (book == null && plot.HistoricalDepth is { } depth && (cursor == null || depth.ReceivedAtUtc <= cursor))
                        book = depth;
                    if (book is { BidSizes.Length: > 0 })
                    {
                        detail = $"매수 {book.BidSize:N0} / 매도 {book.AskSize:N0}   5단 {Value(book.ImbalancePercent, "%")}   {Value(book.SpreadTicks, "틱")}";
                        if (_lane == i)
                        {
                            _observed = book.AtUtc;
                            _inspection = $"{(plot.Future ? "OVH" : "H1_ / HA_")}  {detail}  기준 {Time(book.AtUtc)}  수신 {Time(book.ReceivedAtUtc)}" +
                                $"  1단 {Value(book.TopImbalancePercent, "%")} · 전체 {Value(book.DepthImbalancePercent, "%")}";
                        }
                    }
                    DrawBook(dc, rect, book);
                    break;
                case "가격대별 거래량":
                    var profile = (plot.HistoricalProfile.Length > 0 ? plot.HistoricalProfile : plot.Frame.Tape.Profile)
                        .OrderByDescending(v => v.Volume).Take(8).ToArray();
                    detail = profile.Length == 0 ? "" : $"최다 {Value(profile[0].Price)}  ·  {profile[0].Volume:N0}계약";
                    Distribution(dc, rect, profile.OrderByDescending(p => p.Price).Select(p => (Value(p.Price), (decimal)p.Volume)).ToArray());
                    break;
                case "업종 확산":
                    var sectors = plot.Frame.Research?.Sectors ?? [];
                    Distribution(dc, rect, sectors.Where(s => s.BreadthPercent.HasValue).Take(8)
                        .Select(s => ($"{s.Name} {s.Count}종목{(s.Partial ? " · 부분" : "")}", s.BreadthPercent!.Value)).ToArray());
                    break;
                default:
                    DrawValues(dc, rect, axis, panel, false);
                    break;
            }
            var name = price && panel.Points.All(p => p.Candle?.Vwap == null) ? "가격" : panel.Name;
            var showNotice = price || panel.FallbackFor != null && plot.Panels[0].Name != "가격 · VWAP";
            var notice = showNotice && plot.Notice.Length > 0 ? plot.Notice + "    " : "";
            if (panel.Historical)
            {
                var period=axis.DisplayMinutes==1440 ? "일봉" : $"{axis.DisplayMinutes}분";
                var first=shared ? "" : panel.Points.Length==1 ? "단일 관측 " : $"별도 시간축 {Time(panel.Points[0].At)} ~ ";
                notice=$"{panel.Points[^1].Source} · {period} · {first}{Time(panel.Points[^1].At)} KST    ";
            }
            if (panel.Name == "가격대별 거래량" && plot.HistoricalProfile.Length>0) notice = "저장 분포 · 상위 관측값    ";
            if (panel.Name is ("10단 잔량" or "5단 잔량") && plot.HistoricalDepth is { } saved)
                notice = $"저장 호가 · {Time(saved.ReceivedAtUtc)} KST 수신    ";
            var reason = panel.FallbackFor == null ? "" : $"  ·  {panel.FallbackFor} 자료 없음";
            Label(dc, $"{mark}    {notice}{name} ({panel.Unit}){reason}     {detail}", 3, top + 2, ActualWidth - 6,
                notice.Length > 0 || panel.FallbackFor != null ? "Perf.Gold" : linked.Length > 0 ? "Accent" : "TextPrimary", 11.5);
            if (i == 0 && shared) DrawPins(dc, rect, plot);
            if (cursor.HasValue)
            {
                var column=X(axis,rect,cursor.Value);
                dc.DrawLine(new Pen(Color("TextSecondary"),1) { DashStyle=DashStyles.Dot },
                    new(column,rect.Top),new(column,rect.Bottom));
            }
        }
        if (activeAt.HasValue)
        {
            var x = X(activeAxis, new(3, 0, width, 1), activeAt.Value);
            Label(dc, Time(activeAt), Math.Clamp(x - 40, 0, ActualWidth - 105), 4*h + 1, 105, "Accent");
        }
        else if (plot.Pins.Length > 0 || plot.Panels.Any(p => p.Points.Length > 0) || plot.Frame.Tape.Book != null)
        {
            string AxisDate(DateTimeOffset time) => plot.DisplayMinutes == 1440
                ? TimeZoneInfo.ConvertTime(time, MarketTime.Seoul).ToString("yyyy-MM-dd") : Time(time);
            var margin = TimeSpan.FromMinutes(plot.DisplayMinutes * .5);
            Label(dc, AxisDate(plot.Start + margin), 3, 4*h + 1, 110);
            Label(dc, AxisDate(plot.End - margin) + " KST", width - 55, 4*h + 1, 130);
        }
    }

    private static bool Matches(MonitoringEvidence e, string name) => e.Series switch
    {
        "price" => name == "가격 · VWAP", "book" => name is "5단 잔량" or "10단 잔량",
        "flow" => name is "CVD" or "순체결 비율", "investor" => name is "기관" or "외국인",
        "breadth" => name == "시장 상승 비율", "relative" => name == "업종 대비 강도",
        "program" => name == "프로그램", _ => false
    };

    private static double X(MonitoringPlot p, Rect r, DateTimeOffset at) =>
        r.Left + r.Width * Math.Clamp((at - p.Start).TotalSeconds / (p.End - p.Start).TotalSeconds, 0, 1);

    private void DrawValues(DrawingContext dc, Rect r, MonitoringPlot p, MonitoringSeries series, bool preview)
    {
        var data = series.Points.Where(s => s.At >= p.Start && s.At <= p.End).ToArray();
        if (data.Length == 0)
        {
            if (!preview) Empty(dc, r, series.Name == "이동 상관" && p.Frame.Minutes != 5 ? "5분봉에서 비교" :
                series.Points.Length > 0 ? "표시 기간에 해당 자료 없음" :
                p.Notice.Contains("실패") ? p.Notice : "이 지표의 수집 이력 없음");
            return;
        }
        var price = series.Name == "가격 · VWAP";
        var min = data.Min(s => Math.Min(s.Candle?.Low ?? s.Value, s.Candle?.Vwap ?? s.Second ?? s.Value));
        var max = data.Max(s => Math.Max(s.Candle?.High ?? s.Value, s.Candle?.Vwap ?? s.Second ?? s.Value));
        if (series.Bars) { min = Math.Min(min, 0); max = Math.Max(max, 0); }
        var span = max - min;
        var showVolume = price && p.Panels[1].Name != "거래량";
        var height = r.Height * (showVolume ? .69 : 1);
        double Y(decimal v) => r.Top + height * (span == 0 ? .5 : .94 - .88 * (double)((v - min) / span));
        var bar = Math.Clamp(r.Width * TimeSpan.FromMinutes(p.DisplayMinutes).TotalSeconds / (p.End - p.Start).TotalSeconds * .7, 1, 13);
        var volume = Math.Max(1, data.Max(s => s.Candle?.Volume ?? 0L));
        if (!preview)
        {
            foreach (var v in new[] { max, min }.Distinct())
            {
                dc.DrawLine(new Pen(Color("Border"), .7), new(r.Left, Y(v)), new(r.Right, Y(v)));
                Label(dc, Value(v), r.Right + 5, Y(v)-7, 71);
            }
            if (series.Bars) dc.DrawLine(new Pen(Color("TextSecondary"), .8), new(r.Left, Y(0)), new(r.Right, Y(0)));
            if (showVolume && data.Any(s => s.Candle != null))
                Label(dc, $"{volume:N0}{(p.Future ? "계약" : "주")}", r.Right + 5, r.Bottom - 15, 72);
        }
        Point? prev = null, second = null;
        DateTimeOffset? last = null;
        foreach (var s in data)
        {
            var x = X(p, r, s.At);
            var y = Y(s.Value);
            if (s.At - last > TimeSpan.FromMinutes(p.DisplayMinutes * 2))
                prev = second = null;
            last = s.At;
            void Line(ref Point? old, double value, string brush)
            {
                var point = new Point(x, value);
                if (old.HasValue) dc.DrawLine(new Pen(Color(brush), 1.5), old.Value, point);
                else dc.DrawEllipse(Color(brush), null, point, 1.6, 1.6);
                old = point;
            }
            if (price && s.Candle is { } c)
            {
                var brush = Color(c.Close >= c.Open ? "Up" : "Down");
                var pen = new Pen(brush, 1);
                dc.DrawLine(pen, new(x, Y(c.High)), new(x, Y(c.Low)));
                dc.DrawRectangle(c.Complete ? brush : null, pen,
                    new(x - bar/2, Math.Min(y, Y(c.Open)), bar, Math.Max(1, Math.Abs(y - Y(c.Open)))));
                if (showVolume)
                {
                    var vh = r.Height * .24 * c.Volume / volume;
                    dc.DrawRectangle(brush, null, new(x - bar/2, r.Bottom - vh, bar, vh));
                }
                if (c.Vwap is { } v) Line(ref second, Y(v), "Perf.Gold");
                else second = null;
            }
            else if (price)
                dc.DrawEllipse(Color("Perf.Violet"), null, new(x, y), 3, 3);
            else if (series.Bars)
                dc.DrawRectangle(Color(series.Name == "거래량" ? "Accent" : s.Value >= 0 ? "Up" : "Down"), null,
                    new(x - bar/2, Math.Min(y, Y(0)), bar, Math.Max(1, Math.Abs(y-Y(0)))));
            else
            {
                Line(ref prev, y, "Accent");
                if (s.Second is { } v) Line(ref second, Y(v), "Perf.Violet");
            }
        }
    }

    private void DrawPins(DrawingContext dc, Rect r, MonitoringPlot plot)
    {
        foreach (var d in plot.Pins.Where(d => d.PublishedAtUtc >= plot.Start && d.PublishedAtUtc <= plot.End).Reverse())
        {
            var x = X(plot, r, d.PublishedAtUtc);
            var center = new Point(x, r.Top + 9);
            _pins.Add((center, d));
            dc.DrawLine(new Pen(Color("Perf.Violet"), 1) { DashStyle = DashStyles.Dash }, center, new(x, r.Bottom));
            dc.DrawEllipse(Color("Perf.Violet"), null, center, 9, 9);
            Label(dc, "AI", x - 5, r.Top + 2, 15, "Card", 10);
        }
    }

    private void DrawBook(DrawingContext dc, Rect r, MonitoringDepth? book)
    {
        if (book == null || book.BidSizes.Length == 0 || book.BidSizes.Length != book.AskSizes.Length)
        {
            Empty(dc, r, "해당 시각의 호가 이력 없음");
            return;
        }
        var half = r.Width / 2;
        var step = half / book.BidSizes.Length;
        var max = Math.Max(1, Math.Max(book.BidSizes.Max(), book.AskSizes.Max()));
        for (int i = 0; i < book.BidSizes.Length; i++)
        {
            void Draw(double start, long size, string name)
            {
                var height = r.Height * size / max;
                dc.DrawRectangle(Color(name), null, new(start + 1, r.Bottom - height, Math.Max(1, step-2), height));
            }
            Draw(r.Left + half - step*(i+1), book.BidSizes[i], "Down");
            Draw(r.Left + half + step*i, book.AskSizes[i], "Up");
        }
        Label(dc, "매수 / 매도", r.Right + 5, r.Top, 72);
        Label(dc, $"{max:N0}", r.Right + 5, r.Top + 14, 72);
    }

    private void Distribution(DrawingContext dc, Rect r, (string Label, decimal Value)[] values)
    {
        if (values.Length == 0) { Empty(dc, r, "이력 부족"); return; }
        var step = r.Width / values.Length;
        var max = Math.Max(1, values.Max(v => v.Value));
        for (var i = 0; i < values.Length; i++)
        {
            var x = r.Left + step*i;
            var h = Math.Max(0, r.Height - 16) * (double)(values[i].Value/max);
            dc.DrawRectangle(Color("AccentSoft"), null, new(x, r.Bottom - 16 - h, Math.Max(1,step-2), h));
            Label(dc, values[i].Label, x+2, r.Bottom - 15, step - 2);
            Label(dc, Value(values[i].Value), x+2, r.Top, step - 2, "Accent");
        }
    }

    private void Empty(DrawingContext dc, Rect r, string label) =>
        Label(dc, label, Math.Max(5, r.Width / 2 - 56), r.Top + r.Height / 2 - 8, 180);

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (Preview) return;
        _cursor = e.GetPosition(this);
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        _cursor = null;
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (Preview || Plot is not MonitoringPlot plot) return;
        var pos = e.GetPosition(this);
        var hit = _pins.LastOrDefault(pin => (pin.Center - pos).Length <= 12);
        if (hit.Pin != null) PinClicked?.Invoke(hit.Pin);
        else
        {
            var selected = plot.Panels[_lane].Historical ||
                plot.UsesStored && plot.Panels[_lane].Name == "가격 · VWAP" ? null :
                plot.Evidence.FirstOrDefault(row => row.Source.Panel == "ABC"[_lane].ToString() &&
                Matches(row.Source, plot.Panels[_lane].Name) && _observed.HasValue &&
                row.Source.Observations.Any(o => (o.AsOfUtc ?? o.ReceivedAtUtc) == _observed));
            Inspected?.Invoke(selected, _inspection);
        }
    }
}
