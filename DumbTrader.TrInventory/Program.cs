using System.Text.Json;
using DumbTrader.Services;

if (args.Length != 2)
    throw new ArgumentException("Expected the Res directory and output file.");

var entries = XingTrInventory.Scan(args[0]);
var destination = Path.GetFullPath(args[1]);
Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
try
{
    using (var output = File.Create(temporary)) JsonSerializer.Serialize(output, entries);
    File.Move(temporary, destination, overwrite: true);
}
finally
{
    if (File.Exists(temporary)) File.Delete(temporary);
}
