using System.Windows.Input;
using DumbTrader.Core;
using DumbTrader.Services;

namespace DumbTrader.ViewModels;

internal sealed record MonitoringEvent(DateTimeOffset At, string Market, string Target, string Kind,
    string Text, MonitoringDecision? Decision = null)
{
    public string Time => $"{TimeZoneInfo.ConvertTime(At, MarketTime.Seoul):MM/dd HH:mm:ss}";
    public string Label => Market == "Stock" ? "국내주식" : "해외선물";
}

// Only the active view owns subscriptions. Selections survive navigation, and replay
// uses a separate board so it cannot overwrite the live instrument or panel choices.
internal sealed class AiMonitoringViewModel : ViewModelBase
{
    private readonly MarketSupervisor _supervisor;
    private readonly MonitoringData _data;
    private readonly TimeProvider _clock;
    private CancellationTokenSource? _active;
    private long _version = -1;
    private MonitoringMarket? _detail;
    private MonitoringEvent[] _events = [];
    private string _header = "", _notice = "", _comparison = "";
    private SupervisorInstrument[] _catalog = [];
    private bool _refreshing;

    public AiMonitoringViewModel(MarketSupervisor supervisor, MonitoringData data, TimeProvider clock)
    {
        _supervisor = supervisor;
        _data = data;
        _clock = clock;
        Stock = new("Stock", supervisor.Monitoring, data, Refresh);
        Future = new("OFuture", supervisor.Monitoring, data, Refresh);
        Navigate = new RelayCommand(x => Show(x as string));
        ReturnLive = new RelayCommand(_ => Show(Detail?.Market));
    }

    public MonitoringMarket Stock { get; }
    public MonitoringMarket Future { get; }
    public MonitoringMarket? Detail => _detail;
    public bool IsOverview => Detail is null;
    public bool StockOpen => Detail?.Market == "Stock";
    public bool FutureOpen => Detail?.Market == "OFuture";
    public bool IsReplay => Detail?.Frozen == true;
    public string Comparison { get => _comparison; private set => SetProperty(ref _comparison, value); }
    public string Header { get => _header; private set => SetProperty(ref _header, value); }
    public string Notice { get => _notice; private set => SetProperty(ref _notice, value); }
    public MonitoringEvent[] Events { get => _events; private set => SetProperty(ref _events, value); }
    public ICommand Navigate { get; }
    public ICommand ReturnLive { get; }

    internal async Task ActivateAsync()
    {
        if (_active != null) return;
        _active = new();
        var token = _active.Token;
        _version = -1;
        Notice = "";
        Refresh();
        try
        {
            var items = await Task.Run(() => _data.CatalogAsync(token), token);
            if (token.IsCancellationRequested) return;
            _catalog = items;
            _version = -1;
            Refresh();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning("Monitoring catalog: {0}", ex.GetType().Name);
            if (!token.IsCancellationRequested) Notice = "종목 마스터 조회 지연 · 발표 이력 기준";
        }
    }

    internal void Deactivate()
    {
        _active?.Cancel();
        _active?.Dispose();
        _active = null;
        Stock.Stop();
        Future.Stop();
        _data.Tape.Sync([]);
    }

    internal void Show(string? market)
    {
        _detail = market switch { "Stock" => Stock, "OFuture" => Future, _ => null };
        PageChanged();
    }

    internal void Freeze(MonitoringDecision decision)
    {
        var board = new MonitoringMarket(decision.Market, _supervisor.Monitoring, _data, Refresh);
        board.Freeze(decision, MonitoringData.Replay(decision, _supervisor.Monitoring.Snapshot(decision.DecisionId)),
            decision.Market == "Stock" ? Stock : Future);
        _detail = board;
        PageChanged();
    }

    private void PageChanged()
    {
        OnPropertyChanged(nameof(Detail));
        OnPropertyChanged(nameof(IsOverview));
        OnPropertyChanged(nameof(StockOpen));
        OnPropertyChanged(nameof(FutureOpen));
        OnPropertyChanged(nameof(IsReplay));
        Refresh();
    }

    internal void Refresh()
    {
        if (_active == null || _refreshing) return;
        _refreshing = true;
        try
        {
            var now = _clock.GetUtcNow();
            var journal = _supervisor.Monitoring;
            var version = journal.Version;
            if (version != _version)
            {
                Stock.Load(journal.History("Stock"), _catalog);
                Future.Load(journal.History("OFuture"), _catalog);
                _version = version;
            }
            var comparison = Detail == Future ? Future.Peer : null;
            _data.Tape.Sync(new[] { Stock.Item, Future.Item, comparison }.OfType<SupervisorInstrument>());
            RefreshMarket(Stock);
            RefreshMarket(Future, comparison);
            void RefreshMarket(MonitoringMarket board, SupervisorInstrument? peer = null)
            {
                try { board.Tick(now, _active.Token, peer); }
                catch (Exception error)
                {
                    board.MarkDelayed();
                    System.Diagnostics.Trace.TraceWarning("Monitoring {0}: {1}", board.Market, error.GetType().Name);
                }
            }
            if (IsOverview) Comparison = AlignedReturns(Stock.Plot?.Frame, Future.Plot?.Frame, now);
            var mode = !_supervisor.AnalysisEnabled ? "분석 중지" : _supervisor.Automatic ? "자동 매매 중" : "분석 전용";
            Header = IsReplay ? $"이력 고정   ·   {Detail!.Published} KST" :
                $"{mode}    ·    {TimeZoneInfo.ConvertTime(now, MarketTime.Seoul):HH:mm:ss} KST";
            var events = (Detail?.Timeline ?? Stock.Timeline.Concat(Future.Timeline))
                .OrderByDescending(e => e.At).Take(240).ToArray();
            if (!Events.SequenceEqual(events)) Events = events;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning("Monitoring read: {0}", ex.GetType().Name);
            Notice = "모니터링 자료 갱신 지연 · 이전 수신 시각 확인";
        }
        finally { _refreshing = false; }
    }

    // Compare percentages only when both markets cover exactly the same five completed minutes.
    internal static string AlignedReturns(MonitoringFrame? stock, MonitoringFrame? future, DateTimeOffset now)
    {
        const string waiting = "선택 대상별 발표   ·   예측 검증 중";
        if (stock?.Minutes != 1 || future?.Minutes != 1 || future.Tape.OpenedUtc == null ||
            future.Tape.ClosedUtc == null || stock.Tape.Status != "실시간" || future.Tape.Status != "실시간") return waiting;
        var end = now.UtcTicks / TimeSpan.TicksPerMinute - 1;
        string? Measure(MonitoringSnapshot data)
        {
            var bars = data.Candles.Where(c => c.Complete && c.Close > 0 && c.ReceivedAtUtc <= now).TakeLast(6).ToArray();
            if (bars.Length != 6 || bars.Where((c, i) => c.AtUtc.UtcTicks / TimeSpan.TicksPerMinute != end - 5 + i ||
                    c.AtUtc < data.OpenedUtc || c.AtUtc >= data.ClosedUtc).Any()) return null;
            var variance = bars.Zip(bars.Skip(1), (x, y) => Math.Pow(Math.Log((double)(y.Close / x.Close)), 2)).Sum();
            return $"{(bars[^1].Close / bars[0].Close - 1) * 100:+0.00;-0.00;0.00}% / {Math.Sqrt(variance) * 100:F2}%";
        }
        return Measure(stock.Tape) is { } s && Measure(future.Tape) is { } f
            ? $"동일 5분 수익률 / 실현 변동성     주식 {s}     선물 {f}" : waiting;
    }
}
