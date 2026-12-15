using System.IO;

namespace DumbTrader.Services;

internal sealed class AccountQuerySession : IDisposable
{
    private readonly IXASessionService _session;
    private readonly string _directory;
    private AccountPasswordStore? _pending;
    private volatile AccountPasswordStore? _active;
    internal bool IsAuthenticated => _active is not null;
    internal string? AuthenticatedServer => _active?.Server;
    internal event EventHandler<string>? PasswordChanged;
    internal event EventHandler? Ended;

    public AccountQuerySession(IXASessionService session) : this(session, Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DumbTrader", "AccountPasswords")) { }

    internal AccountQuerySession(IXASessionService session, string directory)
    {
        _session = session;
        _directory = directory;
        session.AddLoginEventHandler(OnLogin);
        session.AddLogoutEventHandler(Clear);
        session.AddDisconnectEventHandler(Clear);
    }

    internal bool Login(string server, string username, string password, string certPassword = "")
    {
        Clear();
        _pending = new AccountPasswordStore(_directory, server, username);
        var submitted = false;
        try
        {
            submitted = _session.Login(username, password, certPassword, 0, false);
            return submitted;
        }
        finally
        {
            if (!submitted) Clear();
        }
    }

    private AccountPasswordStore Active => _active ??
        throw new XingQueryException("broker_offline", "DumbTrader 로그인 세션이 종료되었습니다.");

    internal string RequirePassword(string number) => Active.Load(number) ??
        throw new XingQueryException("credential_missing", "계좌 관리에서 이 계좌의 비밀번호를 저장하세요.");

    internal void SetPassword(string number, string? password)
    {
        var store = Active;
        var member = XingAccountAccess.RequireMember(_session, number);
        store.Save(member, password);
        PasswordChanged?.Invoke(this, member);
    }

    private void OnLogin(string code, string message)
    {
        if (code == "0000" && _pending is not null) _active = _pending;
        else Clear();
        _pending = null;
    }

    internal void Clear()
    {
        var wasAuthenticated = IsAuthenticated;
        _active = null;
        _pending = null;
        if (wasAuthenticated) Ended?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        _session.RemoveLoginEventHandler(OnLogin);
        _session.RemoveLogoutEventHandler(Clear);
        _session.RemoveDisconnectEventHandler(Clear);
        Clear();
    }
}
