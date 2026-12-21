namespace DumbTrader.Services;

internal sealed class XingTrResponse
{
    private sealed record Block(Dictionary<string, int> Indices, string[][] Rows);
    private readonly Dictionary<string, Block> _blocks = new(StringComparer.OrdinalIgnoreCase);
    private const int MaxRows = 30_000;

    internal bool IsNext { get; }
    internal string ContinueKey { get; }
    internal DateTime ReceivedAtUtc { get; }
    internal bool Truncated { get; private set; }

    internal XingTrResponse(string code, IXAQueryService query, string? decompress = null,
        IReadOnlyDictionary<string, string[]>? fields = null, int maxRows = MaxRows, TimeProvider? clock = null)
    {
        ReceivedAtUtc = (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;
        if (decompress is not null && query.Decompress(decompress) < 0)
            throw new XingQueryException("response_error", $"{code} 압축 응답을 해제하지 못했습니다.");
        IsNext = query.IsNext;
        ContinueKey = query.ContinueKey;
        foreach (var block in XingTrResource.Load(code).Blocks)
        {
            if (block.Input || fields is not null && !fields.ContainsKey(block.Name)) continue;
            var selected = fields is null ? block.Fields.Select(field => field.Name) : fields[block.Name];
            var names = selected.Where(name => !name.Contains("pwd", StringComparison.OrdinalIgnoreCase)
                && !name.Contains("passw", StringComparison.OrdinalIgnoreCase)).ToArray();
            var indices = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < names.Length; i++) indices.TryAdd(names[i], i);

            var count = block.Repeated ? Math.Max(0, query.GetBlockCount(block.Name)) : 1;
            var limit = Math.Min(count, maxRows);
            Truncated |= limit != count;
            var rows = new string[limit][];
            for (var row = 0; row < rows.Length; row++)
            {
                var values = rows[row] = new string[names.Length];
                for (var field = 0; field < names.Length; field++)
                    values[field] = query.GetFieldData(block.Name, names[field], row) ?? string.Empty;
            }
            _blocks.Add(block.Name, new(indices, rows));
        }
    }

    internal string GetFieldData(string block, string field, int row) =>
        _blocks.TryGetValue(block, out var data) && row >= 0 && row < data.Rows.Length
            && data.Indices.TryGetValue(field, out var index) ? data.Rows[row][index] : string.Empty;

    internal int GetBlockCount(string block) => _blocks.TryGetValue(block, out var data) ? data.Rows.Length : 0;
}

internal static class XingTrInput
{
    // Older KRX-only t8412 schemas have no market selector.
    internal static bool LegacyMinuteField(string block, string field, XingTrResource? resource = null) =>
        block == "t8412InBlock" && field == "krx_mmk_gubun" &&
        !(resource ?? XingTrResource.Load("t8412")).Blocks.Single(b => b.Input && b.Name == block)
            .Fields.Any(f => f.Name == field);

    internal static void Set(IXAQueryService query, string block, params (string Field, string Value)[] fields)
    {
        query.ClearBlockdata(block);
        foreach (var (field, value) in fields)
            if (!LegacyMinuteField(block,field)) query.SetFieldData(block, field, 0, value);
    }
}
