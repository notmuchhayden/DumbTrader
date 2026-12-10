using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DumbTrader.Models;
using DumbTrader.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DumbTrader.Views;

internal sealed class FilterRegistrationWindow : Window
{
    private readonly ResearchStore _store;
    private readonly IServiceProvider _services;
    private readonly Dictionary<string, TextBox> _fields = [];
    private readonly ComboBox _market = new() { ItemsSource = new[] { "국내주식", "해외선물" }, SelectedIndex = 0 };
    private readonly TextBlock _notice = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button _save = new() { Content = "조건 동결 및 실험 등록", HorizontalAlignment = HorizontalAlignment.Right };
    internal Guid StudyId { get; private set; }

    internal FilterRegistrationWindow(ResearchStore store, IServiceProvider services)
    {
        _store = store; _services = services;
        Title = "진입 필터 실험 등록"; Width = 690; Height = 720; MinHeight = 460; MinWidth = 510;
        Icon = App.AppIcon;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/DumbTrader;component/Views/PerformanceTheme.xaml", UriKind.Relative) });
        SetResourceReference(BackgroundProperty, "Perf.Panel");
        SetResourceReference(ForegroundProperty, "Perf.Ink");
        SetResourceReference(FontFamilyProperty, "AppFont");
        var body = new StackPanel { Margin = new Thickness(20) };
        var scroll = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }; Content = scroll;
        body.Children.Add(new TextBlock { Text = "실험 조건 등록", FontSize = 24, FontWeight = FontWeights.Bold });
        var description = new TextBlock
        {
            Text = "종목당 하루 첫 돌파에 1주 또는 1계약을 배정합니다. 정한 보유 시간이 지나면 다음 체결로 청산하고, 당일 미청산 거래는 별도로 남깁니다. 거래량 이력 또는 유효 호가가 없으면 필터가 진입을 보류합니다.",
            Margin = new Thickness(0, 6, 0, 12),
            TextWrapping = TextWrapping.Wrap
        };
        description.SetResourceReference(TextBlock.ForegroundProperty, "Perf.Muted");
        body.Children.Add(description);
        var grid = new Grid(); grid.ColumnDefinitions.Add(new ColumnDefinition()); grid.ColumnDefinitions.Add(new ColumnDefinition()); body.Children.Add(grid);
        var today = DateOnly.FromDateTime(DateTime.Today);
        void Place(int index, string label, Control control)
        {
            if (index % 2 == 0) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var box = new StackPanel { Margin = new Thickness(0, 0, 10, 7) };
            box.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 0, 0, 3) });
            box.Children.Add(control); System.Windows.Automation.AutomationProperties.SetName(control, label);
            Grid.SetColumn(box, index % 2); Grid.SetRow(box, index / 2); grid.Children.Add(box);
        }
        void Field(int n, string key, string label, string value)
        {
            var input = new TextBox { Text = value }; _fields.Add(key, input); Place(n, label, input);
        }
        Place(0, "시장", _market); Field(1, "symbol", "종목 또는 만기 계약 코드", "005930");
        Field(2, "start", "학습 시작일", today.AddDays(10).ToString("yyyy-MM-dd"));
        Field(3, "forward", "전진 검증 1 시작일", today.AddDays(45).ToString("yyyy-MM-dd"));
        Field(4, "second", "전진 검증 2 시작일", today.AddDays(66).ToString("yyyy-MM-dd"));
        Field(5, "final", "최종 검증 시작일", today.AddDays(87).ToString("yyyy-MM-dd"));
        Field(6, "end", "최종 종료일 (포함)", today.AddDays(108).ToString("yyyy-MM-dd"));
        Field(7, "thresholds", "탐색할 임계값 (쉼표 구분)", "0.8,1,1.2,1.5");
        Field(8, "history", "상대 거래량 기준 거래일 수", "5"); Field(9, "hold", "보유 시간 (분)", "10");
        Field(10, "minimum", "구간별 최소 완료 거래", "5"); Field(11, "share", "단일 거래일 손익 집중도 상한 (0~1)", "0.5");
        Field(12, "capital", "시작 자본 (종목 통화)", "10000000"); Field(13, "fee", "편도 주당·계약당 고정 수수료", "0");
        Field(14, "rate", "편도 거래대금 비용률 (소수)", "0.00015"); Field(15, "sell", "매도 추가 비용률 (소수)", "0.0015");
        Field(16, "slip", "편도 슬리피지 (틱)", "1"); Field(17, "hyp", "검증할 가설", "동시간 상대 거래량이 높은 돌파의 비용 차감 순손익이 더 크다.");
        Field(18, "coverage", "원신호의 최소 유효 관측 비율 (0~1)", "0.8");
        Field(19, "days", "달력 평일의 최소 관측 비율 (0~1)", "0.8");
        Field(20, "signalGap", "신호 탐색 시 허용 관측 공백 (분)", "15");
        Field(21, "executionGap", "진입·보유 중 허용 관측 공백 (분)", "5");
        _market.SelectionChanged += (_, _) =>
        {
            bool stock = _market.SelectedIndex == 0;
            _fields["symbol"].Text = stock ? "005930" : "";
            _fields["thresholds"].Text = stock ? "0.8,1,1.2,1.5" : "1,2,3,4";
            _fields["hyp"].Text = stock ? "동시간 상대 거래량이 높은 돌파의 비용 차감 순손익이 더 크다." : "호가 차이가 작은 돌파의 비용 차감 순손익이 더 크다.";
            _fields["capital"].Text = stock ? "10000000" : "100000"; _fields["fee"].Text = stock ? "0" : "2";
            _fields["rate"].Text = stock ? "0.00015" : "0"; _fields["sell"].Text = stock ? "0.0015" : "0";
        };
        _notice.Text = "입력 비용은 기본 모의 가정입니다. 등록한 날짜별 비용표가 있으면 체결일별로 우선 적용합니다. 검증은 순손익 개선, 비용 2배 양수, 일별 재표집 95% 하한 양수를 확인합니다.";
        _notice.SetResourceReference(TextBlock.ForegroundProperty, "Perf.Gold");
        _notice.Margin = new Thickness(0, 4, 0, 10);
        body.Children.Add(_notice); body.Children.Add(_save); _save.Click += Save;
    }

    private async void Save(object sender, RoutedEventArgs e)
    {
        _save.IsEnabled = false;
        try
        {
            string S(string k) => _fields[k].Text.Trim();
            double D(string k) => double.Parse(S(k), NumberStyles.Float, CultureInfo.InvariantCulture);
            int I(string k) => int.Parse(S(k), CultureInfo.InvariantCulture);
            DateOnly Date(string k) => DateOnly.ParseExact(S(k), "yyyy-MM-dd", CultureInfo.InvariantCulture);
            var symbol = S("symbol").ToUpperInvariant();
            var stock = _market.SelectedIndex == 0;
            var factory = _services.GetRequiredService<IDbContextFactory<DumbTraderDbContext>>();
            await using var db = await factory.CreateDbContextAsync();
            if (!File.Exists(db.Database.GetDbConnection().DataSource))
                throw new InvalidOperationException("로컬 시세 DB가 없습니다. 종목 마스터를 받은 DumbTrader 환경에서 실험을 등록하세요.");
            StrategyInstrument inst;
            string zone;
            if (stock)
            {
                var asset = await db.Stocks.AsNoTracking().SingleOrDefaultAsync(x => x.shcode == symbol)
                    ?? throw new InvalidOperationException("저장된 국내 종목 마스터에서 코드를 확인하세요.");
                inst = MarketSnapshotBuilder.Stock(asset); zone = MarketTime.Seoul.Id;
            }
            else
            {
                var asset = await db.OFutureContracts.AsNoTracking().SingleOrDefaultAsync(x => x.Symbol == symbol)
                    ?? throw new InvalidOperationException("저장된 해외선물 마스터에서 만기 계약 코드를 확인하세요.");
                inst = MarketSnapshotBuilder.Instrument(asset);
                if (inst.Margin <= 0 || string.IsNullOrWhiteSpace(inst.Currency)) throw new InvalidOperationException("계약의 개시증거금·통화가 필요합니다.");
                zone = MarketTime.FutureZone(asset.ExchangeCode)?.Id ?? throw new InvalidOperationException("거래소 시간대를 확인할 수 없습니다.");
            }
            var thresholds = S("thresholds").Split(',').Select(t => double.Parse(t.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture)).ToArray();
            var spec = new FilterStudy(Guid.NewGuid(), inst, zone, S("hyp"), Date("start"), Date("forward"), Date("second"), Date("final"), Date("end"),
                thresholds, I("history"), I("hold"), I("minimum"), D("share"), D("capital"), new(D("fee"), D("slip"), D("rate"), D("sell")), DateTimeOffset.UtcNow)
            {
                MinimumCoverage = D("coverage"), MinimumWeekdayCoverage = D("days"),
                MaximumSignalGapMinutes = I("signalGap"), MaximumExecutionGapMinutes = I("executionGap")
            };
            await Task.Run(() => _store.RegisterFilter(spec));
            StudyId = spec.Id; DialogResult = true;
        }
        catch (Exception ex) { _notice.Text = ex is FormatException ? "숫자와 날짜(yyyy-MM-dd)의 입력 형식을 확인하세요." : ex.Message; }
        finally { _save.IsEnabled = true; }
    }
}
