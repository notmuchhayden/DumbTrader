namespace DumbTrader.Services;

internal static class XingAccountAccess
{
    // Call from the Xing owner thread immediately before preparing an account TR.
    internal static string RequireMember(IXASessionService session, string requested)
    {
        var count = session.GetAccountListCount();
        for (var index = 0; index < count; index++)
        {
            var account = session.GetAccountList(index).Trim();
            if (Matches(account, requested)) return account;
        }
        throw new XingQueryException("not_entitled", "현재 로그인 세션에 등록된 계좌를 선택하세요.");
    }

    internal static bool Matches(string account, string requested)
    {
        var normalized = account.Trim().Replace("-", "", StringComparison.Ordinal);
        return normalized.Length > 0 && normalized == requested.Trim().Replace("-", "", StringComparison.Ordinal);
    }

    internal static bool MatchesOptionalEcho(string echo, string requested)
    {
        echo = echo.TrimEnd('\0', ' ', '\t', '\r', '\n');
        if (string.IsNullOrWhiteSpace(echo)) return true;
        var expected = requested.Trim().Replace("-", "", StringComparison.Ordinal);
        var returned = new string(echo.Where(value => value != '-' && !char.IsWhiteSpace(value)).ToArray());
        if (expected.Length == 0 || returned.Length == 0) return false;
        if (returned == expected || returned.All(value => value == '0')) return true;
        if (returned.Length == expected.Length)
            return !returned.Where((value, index) => !IsEchoMask(value) && value != expected[index]).Any();

        // A character field can redact one run of digits with a mask of a different width.
        var maskStart = returned.AsSpan().IndexOfAny(EchoMasks);
        if (maskStart < 0) return false;
        var maskEnd = returned.AsSpan().LastIndexOfAny(EchoMasks);
        if (returned[maskStart..(maskEnd + 1)].Any(value => !IsEchoMask(value))) return false;
        var prefix = returned[..maskStart];
        var suffix = returned[(maskEnd + 1)..];
        return prefix.Length + suffix.Length < expected.Length
            && expected.StartsWith(prefix, StringComparison.Ordinal) && expected.EndsWith(suffix, StringComparison.Ordinal);
    }

    private const string EchoMasks = "*＊Xx•●";
    private static bool IsEchoMask(char value) => EchoMasks.Contains(value);

    // Report field format only so a failed comparison can be diagnosed without copying an account number.
    internal static string DescribeOptionalEcho(string echo, string requested) =>
        $"요청 숫자 수={requested.Count(char.IsAsciiDigit)}, 응답 숫자 수={echo.Count(char.IsAsciiDigit)}, " +
        $"마스킹 문자 수={echo.Count(IsEchoMask)}, 그 외 문자 수={echo.Count(value =>
            !char.IsAsciiDigit(value) && !IsEchoMask(value) && value is not ('-' or '\0') && !char.IsWhiteSpace(value))}";
}
