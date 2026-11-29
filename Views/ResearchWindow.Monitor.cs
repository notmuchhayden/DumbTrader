using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using DumbTrader.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32;

namespace DumbTrader.Views;

public partial class ResearchWindow
{
    private bool _loadingMonitor;
    private sealed record MarketActivity(string Market, DateTimeOffset? LastObservationUtc, int ActiveShadow, int ActivePaper);
    private sealed record QueueActivity(string Kind, string State, int Count);
    private sealed record OrderActivity(Guid IntentId, string InstrumentId, string State, long Filled, long Remaining, Guid DecisionId);
    private sealed record MonitorSnapshot(DateTimeOffset CapturedAtUtc, bool Connected, bool Collect, bool Analyze, bool AutoPaper,
        bool NewEntriesBlocked, int DroppedAnalysisSignals, int DroppedLegacyFills, long DroppedSimulatedTrades,
        DateTimeOffset? LastOperationPollUtc, MarketActivity[] Markets, QueueActivity[] Queue, OrderActivity[] PendingOrders);

    private async void RefreshMonitor_Click(object sender, RoutedEventArgs e) => await RefreshMonitorAsync();

    private async Task RefreshMonitorAsync()
    {
        if (_closed || _loadingMonitor) return;
        _loadingMonitor = true;
        try
        {
            var state = await Task.Run(CaptureMonitor, _draftCancellation.Token);
            if (!_closed) MonitorText.Text = FormatMonitor(state);
        }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception ex) { if (!_closed) MonitorText.Text = ex.Message; }
        finally { _loadingMonitor = false; }
    }

    private MonitorSnapshot CaptureMonitor()
    {
        var services = App.ServiceProvider ?? throw new InvalidOperationException("운용 서비스가 초기화되지 않았습니다.");
        var clock = services.GetRequiredService<TimeProvider>();
        var quotes = services.GetRequiredService<MarketReadState>();
        var now = clock.GetUtcNow();
        var options = _options.Load();
        var risks = services.GetRequiredService<StrategyCandidateRepository>().LoadOptions();
        var runs = _store.Runs(activeOnly: true);
        var activity = new[] { "Stock", "OFuture" }.Select(market =>
            new MarketActivity(market, quotes.LatestTrade(market),
                runs.Count(run => run.Definition.Target.Instrument.Market == market && run.Definition.Mode == "shadow"),
                runs.Count(run => run.Definition.Target.Instrument.Market == market && run.Definition.Mode == "paper"))).ToArray();
        var queue = _store.QueueCounts(DailyResearchMemory.Start(DailyResearchMemory.KoreaDay(now)))
            .Select(row => new QueueActivity(row.Kind, row.State, row.Count)).ToArray();
        var orders = _store.ReviewedOrders(pending: true).Select(order => new OrderActivity(order.Proposal.Id,
            order.Proposal.Target.InstrumentId, order.State, order.Filled, order.Remaining, order.Proposal.DecisionId)).ToArray();
        return new(now, quotes.Connected, options.Collect, options.Analyze, options.Analyze && options.AutomatePaper,
            risks.KillSwitch, _runtime.DroppedSignals, _runtime.DroppedPaperFills, _operationRuntime.DroppedTrades,
            _operationRuntime.LastPollUtc, activity, queue, orders);
    }

    private static string FormatMonitor(MonitorSnapshot state)
    {
        var text = new StringBuilder();
        text.AppendLine($"기준 {Korea(state.CapturedAtUtc)} KST · Xing {(state.Connected ? "연결됨" : "연결 대기")}");
        text.AppendLine($"공식 자료 수집 {Switch(state.Collect)} · 예약 분석 {Switch(state.Analyze)} · 자동 모의 {Switch(state.AutoPaper)}");
        text.AppendLine($"전략 신규 진입 중지 {Switch(state.NewEntriesBlocked)} · 운용 확인 {Korea(state.LastOperationPollUtc)}").AppendLine();
        foreach (var market in state.Markets)
            text.AppendLine($"{(market.Market == "Stock" ? "국내주식" : "해외선물")} · 마지막 시세 {Korea(market.LastObservationUtc)} · 그림자 {market.ActiveShadow} · 모의 {market.ActivePaper}");
        text.AppendLine(FormattableString.Invariant($"처리량 초과로 건너뛴 분석 신호 {state.DroppedAnalysisSignals} · 기존 모의 원장 체결 {state.DroppedLegacyFills} · 검증 모의 시세 {state.DroppedSimulatedTrades}")).AppendLine();
        foreach (var job in state.Queue)
            text.AppendLine(FormattableString.Invariant($"{job.Kind} · {job.State} {job.Count}건"));
        if (state.PendingOrders.Length > 0) text.AppendLine().AppendLine("Xing 모의 서버 · 주문 확인");
        foreach (var order in state.PendingOrders)
            text.AppendLine(FormattableString.Invariant($"{order.InstrumentId} · {order.State} · 체결 {order.Filled} · 잔량 {order.Remaining} · 의도 {order.IntentId:D}"));
        return text.ToString();
    }

    private async void ExportMonitor_Click(object sender, RoutedEventArgs e)
    {
        if (_closed) return;
        var dialog = new SaveFileDialog
        {
            Filter = "JSON (*.json)|*.json", AddExtension = true, DefaultExt = ".json",
            FileName = "DumbTrader-audit-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var snapshot = await Task.Run(CaptureMonitor, _draftCancellation.Token);
            var payload = ResearchJson.Write(new { schemaVersion = 1, Snapshot = snapshot });
            await File.WriteAllTextAsync(dialog.FileName, payload, new UTF8Encoding(false), _draftCancellation.Token);
            if (!_closed) Status.Text = "감사 요약을 저장했습니다.";
        }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception ex) { if (!_closed) Status.Text = ex.Message; }
    }

    private static string Switch(bool value) => value ? "켜짐" : "꺼짐";
}
