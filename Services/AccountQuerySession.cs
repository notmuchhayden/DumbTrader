namespace DumbTrader.Services;

internal sealed class AccountQuerySession : IDisposable
{
    private readonly IXASessionService _session;
    private string? _pendingPassword;
    internal string? Password { get; private set; }
    internal event EventHandler? Ended;

    public AccountQuerySession(IXASessionService session)
    {
        _session = session;
        session.AddLoginEventHandler(OnLogin);
        session.AddLogoutEventHandler(Clear);
        session.AddDisconnectEventHandler(Clear);
    }

    internal bool Login(string username, string password, string certPassword = "")
    {
        Clear();
        _pendingPassword = password;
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

    internal string RequirePassword() => Password switch
    {
        null => throw new XingQueryException("broker_offline", "DumbTrader 로그인 세션이 종료되었습니다."),
        { Length: < 1 or > 8 } => throw new XingQueryException("credential_length", "로그인 암호가 Xing 계좌 조회의 8자리 제한을 벗어납니다."),
        var password => password
    };

    private void OnLogin(string code, string message)
    {
        if (code == "0000") Password = _pendingPassword;
        else Clear();
        _pendingPassword = null;
    }

    internal void Clear()
    {
        var wasAuthenticated = Password is not null;
        Password = null;
        _pendingPassword = null;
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
