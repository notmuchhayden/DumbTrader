using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace DumbTrader.Mcp;

[Flags]
public enum ReadScope
{
    None = 0, Status = 1, Market = 2, Signals = 4, Research = 8, Draft = 16, Backtest = 32, Paper = 64, Execution = 128,
    BrokerQueries = 256
}

public sealed record ExecutionGrant(string AccountKey, string Alias);
public sealed record ClientGrant(Guid Id, string Name, ReadScope Scope, string Credential, ExecutionGrant? Execution = null);
public sealed record BridgeSettings(bool Enabled, ClientGrant[] Clients);

public sealed class ClientGrants(string? path = null)
{
    private readonly string _path = path ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DumbTrader", "mcp-grants.v1.dpapi");
    private readonly object _gate = new();

    public BridgeSettings Current
    {
        get
        {
            lock (_gate)
            {
                var settings = Read();
                return settings with { Clients = [.. settings.Clients] };
            }
        }
    }

    public ClientGrant? Authenticate(Guid clientId, string? credential)
    {
        if (credential is not { Length: 64 }) return null;
        lock (_gate)
        {
            var settings = Read();
            var grant = settings.Clients.SingleOrDefault(client => client.Id == clientId);
            return settings.Enabled && grant is not null && CryptographicOperations.FixedTimeEquals(
                System.Text.Encoding.ASCII.GetBytes(grant.Credential), System.Text.Encoding.ASCII.GetBytes(credential))
                ? grant : null;
        }
    }

    public void SetEnabled(bool enabled)
    {
        lock (_gate) Save(Read() with { Enabled = enabled });
    }

    public ClientGrant Issue(string name, ReadScope scope, ExecutionGrant? execution = null)
    {
        name = name.Trim();
        if (name.Length is < 1 or > 40 || scope == ReadScope.None ||
            (scope & ~(ReadScope.Status | ReadScope.Market | ReadScope.Signals | ReadScope.Research |
                       ReadScope.Draft | ReadScope.Backtest | ReadScope.Paper | ReadScope.Execution | ReadScope.BrokerQueries)) != 0)
            throw new ArgumentException("클라이언트 이름(1~40자)과 조회 권한을 선택하세요.");
        if (scope.HasFlag(ReadScope.Execution) && (execution is null || execution.AccountKey.Length != 64 ||
            !execution.AccountKey.All(Uri.IsHexDigit) || execution.Alias.Length is < 1 or > 24))
            throw new ArgumentException("운영 조회 권한을 연결할 계좌를 선택하세요.");
        lock (_gate)
        {
            var current = Read();
            if (current.Clients.Length >= 32) throw new InvalidOperationException("등록한 클라이언트가 32개입니다.");
            var grant = new ClientGrant(Guid.NewGuid(), name, scope, Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),
                scope.HasFlag(ReadScope.Execution) ? execution : null);
            Save(current with { Clients = [.. current.Clients, grant] });
            return grant;
        }
    }

    public void Revoke(Guid id)
    {
        lock (_gate) Save(Read() with { Clients = Read().Clients.Where(grant => grant.Id != id).ToArray() });
    }

    private BridgeSettings Read()
    {
        byte[] protectedBytes;
        try
        {
            using var input = File.Open(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (input.Length is <= 0 or > 64 * 1024) throw new InvalidDataException("Invalid MCP settings size.");
            protectedBytes = new byte[(int)input.Length];
            input.ReadExactly(protectedBytes);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new(false, []);
        }
        var bytes = ProtectedData.Unprotect(protectedBytes, null, DataProtectionScope.CurrentUser);
        try
        {
            return JsonSerializer.Deserialize<BridgeSettings>(bytes, BridgeProtocol.Json)
                ?? throw new InvalidDataException("Invalid MCP settings.");
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private void Save(BridgeSettings settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var bytes = JsonSerializer.SerializeToUtf8Bytes(settings, BridgeProtocol.Json);
        try
        {
            File.WriteAllBytes(temporary, ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser));
            File.Move(temporary, _path, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            File.Delete(temporary);
        }
    }
}
