using System.IO;
using System.Windows;
using System.Windows.Controls;
using DumbTrader.Mcp;
using DumbTrader.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DumbTrader.Views;

public partial class SettingsWindow : Window
{
    private readonly ClientGrants _grants;
    private readonly MarketPipeBridge _bridge;
    private readonly ReadSnapshots _snapshots;
    private readonly SnapshotAnalysisService _analysis;
    private readonly CancellationTokenSource _closing = new();
    private sealed record ClientRow(Guid Id, string Label);
    private sealed record ExecutionChoice(ExecutionGrant Grant, string Label);
    private ClientRow? Selected => Clients.SelectedItem as ClientRow;
    private static string HostPath => Path.Combine(AppContext.BaseDirectory, "McpHost", "DumbTrader.McpHost.exe");

    public SettingsWindow()
    {
        InitializeComponent();
        var services = App.ServiceProvider ?? throw new InvalidOperationException("App services unavailable.");
        _grants = services.GetRequiredService<ClientGrants>();
        _bridge = services.GetRequiredService<MarketPipeBridge>();
        _snapshots = services.GetRequiredService<ReadSnapshots>();
        _analysis = services.GetRequiredService<SnapshotAnalysisService>();
        var connection = services.GetRequiredService<DumbTraderDbContext>().Database.GetDbConnection();
        DatabasePath.Text = $"시세 DB  {Path.GetFullPath(connection.DataSource)}";
        Closed += (_, _) => _closing.Cancel();
        Loaded += async (_, _) => await LoadExecutionAccountsAsync(services.GetRequiredService<ResearchStore>());
        RunSettings(() => Refresh());
    }

    private void BridgeEnabled_Click(object sender, RoutedEventArgs e) => RunSettings(() =>
    {
        var enabled = BridgeEnabled.IsChecked == true;
        _grants.SetEnabled(enabled);
        if (enabled) _bridge.Start();
        else _bridge.Dispose();
        Feedback.Text = enabled ? "브리지를 켰습니다. 등록한 클라이언트로 연결을 시험하세요." : "브리지를 껐습니다.";
        Refresh(Selected?.Id);
    });

    private void Issue_Click(object sender, RoutedEventArgs e) => RunSettings(() =>
    {
        var scope = (StatusScope.IsChecked == true ? ReadScope.Status : ReadScope.None)
                    | (MarketScope.IsChecked == true ? ReadScope.Market : ReadScope.None)
                    | (SignalScope.IsChecked == true ? ReadScope.Signals : ReadScope.None)
                    | (ResearchScope.IsChecked == true ? ReadScope.Research : ReadScope.None)
                    | (BrokerQueryScope.IsChecked == true ? ReadScope.BrokerQueries : ReadScope.None)
                    | (DraftScope.IsChecked == true ? ReadScope.Draft : ReadScope.None)
                    | (BacktestScope.IsChecked == true ? ReadScope.Backtest : ReadScope.None)
                    | (PaperScope.IsChecked == true ? ReadScope.Paper : ReadScope.None)
                    | (ExecutionScope.IsChecked == true ? ReadScope.Execution : ReadScope.None);
        var grant = _grants.Issue(ClientName.Text, scope, (ExecutionAccount.SelectedItem as ExecutionChoice)?.Grant);
        Refresh(grant.Id);
        Feedback.Text = "자격을 발급했습니다. 등록 명령을 복사해 PowerShell에서 실행하세요.";
    });

    private void Revoke_Click(object sender, RoutedEventArgs e) => RunSettings(() =>
    {
        if (Selected is not { } selected) return;
        _grants.Revoke(selected.Id);
        _snapshots.RemoveOwner(selected.Id);
        Refresh();
        Feedback.Text = "자격을 폐기했습니다.";
    });

    private void Copy_Click(object sender, RoutedEventArgs e) => RunSettings(() =>
    {
        if (Selected is not { } selected) return;
        if (!File.Exists(HostPath))
        {
            Feedback.Text = "앱 폴더의 McpHost 배포 파일을 찾을 수 없습니다.";
            return;
        }
        var path = HostPath.Replace("'", "''");
        var name = "dumbtrader-" + selected.Id.ToString("N")[..8];
        Clipboard.SetText($"codex mcp add {name} -- '{path}' --client {selected.Id:D}");
        Feedback.Text = "PowerShell 등록 명령을 복사했습니다.";
    });

    private async void Test_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } selected || !_bridge.Running) return;
        var token = _closing.Token;
        TestButton.IsEnabled = false;
        try
        {
            var grant = _grants.Current.Clients.SingleOrDefault(item => item.Id == selected.Id);
            if (grant is null) return;
            var result = await BridgeProtocol.SendAsync(
                new(Guid.NewGuid().ToString("N"), grant.Id, grant.Credential, BridgeProtocol.ListTool, BridgeProtocol.Empty), token);
            Feedback.Text = result.Data is { } tools
                ? $"파이프 연결 성공 · 허용 도구 {tools.GetArrayLength()}개"
                : $"연결 실패 · {result.Error?.Code}";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { Feedback.Text = $"연결 시험 실패 ({ex.GetType().Name})"; }
        finally { if (!token.IsCancellationRequested) UpdateButtons(); }
    }

    private void FindSnapshot_Click(object sender, RoutedEventArgs e)
    {
        SnapshotResult.Text = Guid.TryParse(SnapshotId.Text, out var id) && _snapshots.Describe(id) is { } description
            ? description
            : "현재 실행 중인 앱에서 해당 스냅숏을 찾을 수 없습니다.";
    }

    private async void Analyze_Click(object sender, RoutedEventArgs e)
    {
        if (!Guid.TryParse(SnapshotId.Text, out var id) || _snapshots.FindEvidence(id) is null)
        {
            AnalysisResult.Text = "완성봉이 있는 스냅숏 ID를 입력하세요.";
            return;
        }
        var token = _closing.Token;
        AnalyzeButton.IsEnabled = false;
        AnalysisResult.Text = "Codex 응답을 기다리는 중입니다.";
        try
        {
            var decision = await Task.Run(() => _analysis.AnalyzeAsync(id, token), token);
            var result = decision.Response;
            var conclusion = result.Conclusion == "observe" ? "관찰" : "보류";
            var validUntilKorea = TimeZoneInfo.ConvertTime(result.ValidUntilUtc, MarketTime.Seoul);
            AnalysisResult.Text = $"{conclusion} · 유효 {validUntilKorea:g} KST · 결정 ID {decision.DecisionId:D}\n" +
                $"{result.Rationale}\n무효 조건  {result.Invalidation}\n누락 자료  {result.MissingInputs}\n다음 점검  {result.NextCheck}";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (InvalidOperationException ex) { AnalysisResult.Text = ex.Message; }
        catch (TimeoutException ex) { AnalysisResult.Text = ex.Message; }
        catch (Exception ex) { AnalysisResult.Text = $"분석 실패 ({ex.GetType().Name})"; }
        finally { if (!token.IsCancellationRequested) AnalyzeButton.IsEnabled = true; }
    }

    private void Refresh(Guid? selected = null)
    {
        var settings = _grants.Current;
        BridgeEnabled.IsChecked = settings.Enabled;
        var rows = settings.Clients.Select(grant => new ClientRow(grant.Id,
            $"{grant.Name} · {ScopeLabel(grant.Scope)} · {grant.Id.ToString("N")[..8]}")).ToArray();
        Clients.ItemsSource = rows;
        Clients.SelectedItem = rows.FirstOrDefault(row => row.Id == selected);
        UpdateButtons();
    }

    private static string ScopeLabel(ReadScope scope)
    {
        var labels = new List<string>();
        if (scope.HasFlag(ReadScope.Status)) labels.Add("상태");
        if (scope.HasFlag(ReadScope.Market)) labels.Add("시세");
        if (scope.HasFlag(ReadScope.BrokerQueries)) labels.Add("증권사 시장 조회");
        if (scope.HasFlag(ReadScope.Signals)) labels.Add("신호");
        if (scope.HasFlag(ReadScope.Research)) labels.Add("연구 기록");
        if (scope.HasFlag(ReadScope.Draft)) labels.Add("초안 제출");
        if (scope.HasFlag(ReadScope.Backtest)) labels.Add("과거 재생");
        if (scope.HasFlag(ReadScope.Paper)) labels.Add("그림자·모의 운용");
        if (scope.HasFlag(ReadScope.Execution)) labels.Add("주문 대사 조회");
        return string.Join(", ", labels);
    }

    private async Task LoadExecutionAccountsAsync(ResearchStore store)
    {
        var token = _closing.Token;
        try
        {
            var rows = await Task.Run(() => store.ReviewedOrders().Select(record => record.Proposal)
                .DistinctBy(record => record.AccountKey)
                .Select(record => new ExecutionChoice(new(record.AccountKey, record.AccountAlias),
                    $"{record.AccountAlias} · {record.Target.Instrument.Market} · {record.AccountKey[..6]}")).ToArray(), token);
            if (token.IsCancellationRequested) return;
            ExecutionAccount.ItemsSource = rows;
            ExecutionScope.IsEnabled = rows.Length > 0;
            ExecutionAccount.SelectedIndex = rows.Length == 1 ? 0 : -1;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { Feedback.Text = $"주문 조회 권한의 계좌 목록 실패 ({ex.GetType().Name})"; }
    }

    private void Clients_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateButtons();

    private void UpdateButtons()
    {
        if (CopyButton is null || _bridge is null) return;
        CopyButton.IsEnabled = RevokeButton.IsEnabled = Selected is not null;
        TestButton.IsEnabled = Selected is not null && _bridge.Running;
    }

    private void RunSettings(Action action)
    {
        try { action(); }
        catch (ArgumentException ex) { Feedback.Text = ex.Message; }
        catch (Exception ex) { Feedback.Text = $"MCP 설정 작업 실패 ({ex.GetType().Name})"; }
    }
}
