using System.Text;

if (args.Length != 2 || args[0] != "--client" || !Guid.TryParse(args[1], out var clientId))
{
    Console.Error.WriteLine("Use the registration command from DumbTrader's MCP settings.");
    return 2;
}

Console.InputEncoding = new UTF8Encoding(false);
Console.OutputEncoding = new UTF8Encoding(false);
await new StdioServer(clientId).RunAsync(Console.In, Console.Out);
return 0;
