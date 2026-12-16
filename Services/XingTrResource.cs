using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace DumbTrader.Services;

internal sealed record XingTrField(string Name, string Description, string Type, string Size);

internal sealed record XingTrBlock(string Name, bool Input, bool Repeated, XingTrField[] Fields);

internal sealed record XingTrResource(string Kind, string Code, string Title, XingTrBlock[] Blocks, string ContentHash = "",
    string[]? HeaderAttributes = null)
{
    private sealed record CachedResource(DateTime LastWriteUtc, long Length, XingTrResource Schema);
    private static readonly ConcurrentDictionary<string, CachedResource> Resources = new(StringComparer.Ordinal);

    static XingTrResource() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    internal static string ResourcePath(string code) =>
        Path.Combine(AppContext.BaseDirectory, "Res", code + ".res");

    internal static XingTrResource Load(string code)
    {
        var file = new FileInfo(ResourcePath(code));
        var modified = file.LastWriteTimeUtc;
        var length = file.Length;
        if (Resources.TryGetValue(code, out var cached) && cached.LastWriteUtc == modified && cached.Length == length)
            return cached.Schema;
        var schema = ReadFile(file.FullName);
        if (schema.Kind != "Func" || !string.Equals(schema.Code, code, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"{code} 조회 리소스의 헤더가 일치하지 않습니다.");
        Resources[code] = new(modified, length, schema);
        return schema;
    }

    internal static XingTrResource ReadFile(string path)
    {
        var bytes = File.ReadAllBytes(path);
        using var reader = new StreamReader(new MemoryStream(bytes), Encoding.GetEncoding(949));
        return Parse(reader.ReadToEnd().Split('\n')) with { ContentHash = Convert.ToHexString(SHA256.HashData(bytes)) };
    }

    internal static XingTrResource Parse(IEnumerable<string> lines)
    {
        string? kind = null, code = null, title = null, blockName = null;
        string[]? attributes = null;
        var input = false;
        var repeated = false;
        var inData = false;
        var inBlock = false;
        var blocks = new List<XingTrBlock>();
        var fields = new List<XingTrField>();
        foreach (var line in lines)
        {
            var text = line.Split("/*", 2, StringSplitOptions.None)[0].Trim().TrimEnd(';').Trim();
            if (text.Equals("BEGIN_DATA_MAP", StringComparison.OrdinalIgnoreCase)) { inData = true; continue; }
            if (text.Equals("END_DATA_MAP", StringComparison.OrdinalIgnoreCase)) break;
            if (text.Equals("begin", StringComparison.OrdinalIgnoreCase)) { inBlock = true; continue; }
            if (text.Equals("end", StringComparison.OrdinalIgnoreCase))
            {
                if (blockName is null || !inBlock) throw new InvalidDataException("TR 블록 구조가 잘못되었습니다.");
                blocks.Add(new(blockName, input, repeated, fields.ToArray()));
                fields.Clear();
                blockName = null;
                inBlock = false;
                continue;
            }
            var parts = text.Split(',', StringSplitOptions.TrimEntries);
            if (!inData)
            {
                if (parts.Length >= 3 && parts[0] is ".Func" or ".Feed")
                {
                    (kind, title, code) = (parts[0][1..], parts[1], parts[2]);
                    attributes = parts.Skip(3).Where(part => part.Length != 0).ToArray();
                }
            }
            else if (!inBlock && parts.Length >= 3 && (parts[2].Equals("input", StringComparison.OrdinalIgnoreCase)
                || parts[2].Equals("output", StringComparison.OrdinalIgnoreCase)))
            {
                blockName = parts[0];
                input = parts[2].Equals("input", StringComparison.OrdinalIgnoreCase);
                repeated = parts.Skip(3).Contains("occurs", StringComparer.OrdinalIgnoreCase);
            }
            else if (inBlock && parts.Length >= 5)
            {
                // Some broker descriptions contain commas; the last four columns carry the field structure.
                fields.Add(new(parts[^3], string.Join(",", parts.Take(parts.Length - 4)), parts[^2], parts[^1]));
            }
        }
        if (kind is null || string.IsNullOrEmpty(code) || title is null || blocks.Count == 0 || inBlock)
            throw new InvalidDataException("TR 리소스 정의가 비어 있거나 완성되지 않았습니다.");
        return new(kind, code, title, blocks.ToArray(), HeaderAttributes: attributes);
    }
}
