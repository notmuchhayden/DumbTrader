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
    private readonly CancellationTokenSource _closing = new();
    private sealed record ClientRow(Guid Id, string Label);
    private ClientRow? Selected => Clients.SelectedItem as ClientRow;
    private static string HostPath => Path.Combine(AppContext.BaseDirectory, "McpHost", "DumbTrader.McpHost.exe");

    public SettingsWindow()
    {
        InitializeComponent();
        var services = App.ServiceProvider ?? throw new InvalidOperationException("App services unavailable.");
        _grants = services.GetRequiredService<ClientGrants>();
        _bridge = services.GetRequiredService<MarketPipeBridge>();
        _snapshots = services.GetRequiredService<ReadSnapshots>();
        var connection = services.GetRequiredService<DumbTraderDbContext>().Database.GetDbConnection();
        DatabasePath.Text = $"시세 DB  {Path.GetFullPath(connection.DataSource)}";
        Closed += (_, _) => _closing.Cancel();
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
                    | (BrokerQueryScope.IsChecked == true ? ReadScope.BrokerQueries : ReadScope.None);
        var grant = _grants.Issue(ClientName.Text, scope);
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
        return string.Join(", ", labels);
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
