using System.Text.Json;
using DumbTrader.Services;

if (args.Length != 2)
    throw new ArgumentException("Expected the Res directory and output file.");

var destination = Path.GetFullPath(args[1]);
try
{
    var entries = XingTrInventory.Scan(args[0]);
    WriteIfChanged(destination, JsonSerializer.SerializeToUtf8Bytes(entries));
    return 0;
}
catch (Exception error) when (error is IOException or UnauthorizedAccessException)
{
    Console.Error.WriteLine($"TrInventory : error TRINV001: '{args[0]}' -> '{destination}' " +
        $"({error.GetType().Name}, 0x{error.HResult:X8}) {error.Message}");
    return 1;
}

static void WriteIfChanged(string destination, byte[] json)
{
    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
    var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
    var staged = false;
    try
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                // Another build may have published the same inventory while we waited.
                if (HasSameContents(destination, json)) return;
                if (!staged)
                {
                    File.WriteAllBytes(temporary, json);
                    staged = true;
                }
                File.Move(temporary, destination, overwrite: true);
                return;
            }
            // Windows can report a file in use as access denied, sharing or lock violation.
            catch (Exception error) when (attempt < 10 && error is IOException or UnauthorizedAccessException &&
                (error.HResult & 0xffff) is 5 or 32 or 33)
            {
                Thread.Sleep(100);
            }
        }
    }
    finally
    {
        if (File.Exists(temporary)) File.Delete(temporary);
    }
}

static bool HasSameContents(string path, byte[] json)
{
    if (!File.Exists(path)) return false;
    using var input = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
    if (input.Length != json.Length) return false;
    var current = new byte[json.Length];
    input.ReadExactly(current);
    return current.AsSpan().SequenceEqual(json);
}
