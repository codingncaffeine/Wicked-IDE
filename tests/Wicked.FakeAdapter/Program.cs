using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Wicked.FakeAdapter;

// Runs the scripted debug adapter: over standard input and output, or (with --port N) as a TCP server for one client.
// With --acp it is a coding agent that speaks the Agent Client Protocol (ScriptedAgent) instead, and with --lsp a
// language server (ScriptedLanguageServer).
// Flags: --no-terminate (the adapter does not offer a terminate request), --restart (it offers restart).

var arguments = args.ToList();
if (arguments.Contains("--lsp"))
{
    // A language server (ScriptedLanguageServer); --busy N turns its first N diagnostic requests away as "not ready",
    // --push makes it send some problems by itself as well, --early makes it warn the user before it has started.
    var busy = arguments.IndexOf("--busy");
    await ScriptedLanguageServer.RunAsync(busy >= 0 ? int.Parse(arguments[busy + 1], CultureInfo.InvariantCulture) : 0, arguments.Contains("--push"), arguments.Contains("--early"));
    return;
}

if (arguments.Contains("--acp"))
{
    await ScriptedAgent.RunAsync(arguments.Contains("--sign-in"));
    return;
}

var options = new ScriptedAdapterOptions
{
    SupportsTerminate = !arguments.Contains("--no-terminate"),
    SupportsRestart = arguments.Contains("--restart"),
};
var portIndex = arguments.IndexOf("--port");
if (portIndex >= 0)
{
    var listener = new TcpListener(IPAddress.Loopback, int.Parse(arguments[portIndex + 1], CultureInfo.InvariantCulture));
    listener.Start();
    Console.Error.WriteLine("listening");
    while (true)
    {
        var client = await listener.AcceptTcpClientAsync();
        _ = Task.Run(async () =>
        {
            using (client)
            {
                var stream = client.GetStream();
                await new ScriptedAdapter(stream, stream, options).RunAsync(CancellationToken.None);
            }
        });
    }
}

await new ScriptedAdapter(Console.OpenStandardInput(), Console.OpenStandardOutput(), options).RunAsync(CancellationToken.None);
