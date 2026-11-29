using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace DumbTrader.Services;

internal sealed class XingAccountQueries(XingTrQuerySchedulerService scheduler, XingReviewSession demo)
{
    internal async Task<T[]> ReadAsync<T>(string sessionKey, string code, Action<IXAQueryService, string?> prepare,
        Func<IXAQueryService, (T Value, string? Continuation)> read, CancellationToken token)
    {
        var dispatcher = Application.Current.Dispatcher;
        var action = await dispatcher.InvokeAsync(() => ReadOnOwnerAsync(sessionKey, code, prepare, read, token),
            DispatcherPriority.Normal, token).Task.ConfigureAwait(false);
        return await action.ConfigureAwait(false);
    }

    private async Task<T[]> ReadOnOwnerAsync<T>(string sessionKey, string code, Action<IXAQueryService, string?> prepare,
        Func<IXAQueryService, (T Value, string? Continuation)> read, CancellationToken token)
    {
        RequireDemo(sessionKey);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        using var query = new XAQueryService();
        if (!query.LoadFromResFile(Path.Combine(AppContext.BaseDirectory, "Res", code + ".res")))
            throw new InvalidOperationException($"{code} 조회 리소스가 없습니다.");
        TaskCompletionSource<(T Value, string? Continuation)>? completion = null;
        query.AddReceiveDataEventHandler(_ =>
        {
            try { completion?.TrySetResult(read(query)); }
            catch (Exception ex) { completion?.TrySetException(ex); }
            finally { scheduler.Complete(code, query); }
        });
        query.AddReceiveMessageEventHandler((systemError, reply, _) =>
        {
            if (systemError || reply.StartsWith("-", StringComparison.Ordinal))
                scheduler.Fail(code, query, $"{code} 계좌 조회 응답 거부");
        });
        var collected = new List<T>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        try
        {
            do
            {
                var pageCursor = cursor;
                var response = new TaskCompletionSource<(T Value, string? Continuation)>(TaskCreationOptions.RunContinuationsAsynchronously);
                completion = response;
                if (!scheduler.Enqueue(code, query, () =>
                    {
                        RequireDemo(sessionKey);
                        prepare(query, pageCursor);
                        RequireDemo(sessionKey);
                        return query.Request(pageCursor is not null);
                    }, onRejected: _ => response.TrySetException(new InvalidOperationException($"{code} 조회 실패")),
                    cancellationToken: deadline.Token, responseTimeout: TimeSpan.FromSeconds(10)))
                    throw new InvalidOperationException($"{code} 공통 조회 큐에 요청하지 못했습니다.");
                var page = await response.Task.WaitAsync(deadline.Token);
                RequireDemo(sessionKey);
                collected.Add(page.Value);
                cursor = page.Continuation;
                if (cursor is not null && (!used.Add(cursor) || collected.Count >= 15))
                    throw new InvalidOperationException($"{code} 연속 조회를 완료할 수 없습니다.");
            } while (cursor is not null);
            return collected.ToArray();
        }
        finally { scheduler.Complete(code, query); }
    }

    private void RequireDemo(string sessionKey)
    {
        if (demo.Key != sessionKey)
            throw new MarketReadException("BROKER_OFFLINE", "조회가 시작된 Xing 모의 서버 세션을 확인할 수 없습니다.");
    }
}
