using System.Windows;
using System.Windows.Threading;

namespace DumbTrader.Services;

internal sealed class XingReviewSession(IXASessionService session, MarketReadState market)
{
    private readonly Guid _process = Guid.NewGuid();
    internal string? Key => market.Connected && session is XASessionService broker && IsDemoServer(broker.ConnectedServer)
        ? $"{_process:N}/{market.ConnectionEpoch}" : null;
    internal static bool IsDemoServer(string? server) =>
        string.Equals(server, "demo.ebestsec.co.kr", StringComparison.OrdinalIgnoreCase);

    internal ReviewedAccount[] Accounts(string marketName)
    {
        if (Key is null) return [];
        return Enumerable.Range(0, session.GetAccountListCount()).Select(index => session.GetAccountList(index).Trim())
            .Where(number => number.Length > 0).Select(number => new ReviewedAccount(number,
                number.Length > 4 ? $"••••{number[^4..]}" : "••••", marketName)).ToArray();
    }

    internal Task<bool> HasAccountAsync(ReviewedAccount account, CancellationToken token) =>
        Application.Current.Dispatcher.InvokeAsync(() => Accounts(account.Market).Any(row => row.Number == account.Number),
            DispatcherPriority.Normal, token).Task;
}
