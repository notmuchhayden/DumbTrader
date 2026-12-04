namespace DumbTrader.Services;

internal sealed class XingAccountQueries(XingQueryExecutor executor, XingReviewSession demo)
{
    internal async Task<T[]> ReadAsync<T>(string sessionKey, string code, Action<IXAQueryService, string?> prepare,
        Func<IXAQueryService, (T Value, string? Continuation)> read, CancellationToken token)
    {
        RequireDemo(sessionKey);
        var collected = new List<T>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        await executor.ReadAsync(code, (query, _) =>
            {
                RequireDemo(sessionKey);
                prepare(query, cursor);
                RequireDemo(sessionKey);
            }, read, page =>
            {
                RequireDemo(sessionKey);
                collected.Add(page.Value);
                cursor = page.Continuation;
                if (cursor is not null && (!used.Add(cursor) || collected.Count >= 15))
                    throw new InvalidOperationException($"{code} 연속 조회를 완료할 수 없습니다.");
                return cursor is not null;
            }, token, XingRequestPriority.Order, paged: true, lifetime: TimeSpan.FromSeconds(25)).ConfigureAwait(false);
        RequireDemo(sessionKey);
        return collected.ToArray();
    }

    private void RequireDemo(string sessionKey)
    {
        if (demo.Key != sessionKey)
            throw new MarketReadException("BROKER_OFFLINE", "조회가 시작된 Xing 모의 서버 세션을 확인할 수 없습니다.");
    }
}
