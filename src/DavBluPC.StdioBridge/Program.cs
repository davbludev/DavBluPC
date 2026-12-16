using System.Runtime.InteropServices;
using DavBluPC.StdioBridge;

const string DefaultUrl = "http://127.0.0.1:17890/mcp";

// stdout belongs to the MCP protocol, so every diagnostic goes to stderr.
var url = Environment.GetEnvironmentVariable("DAVBLUPC_URL");
var token = Environment.GetEnvironmentVariable("DAVBLUPC_TOKEN");

for (var i = 0; i < args.Length; i++)
{
    if (args[i] is not ("--url" or "--token") || i + 1 >= args.Length)
    {
        Console.Error.WriteLine($"Unexpected or incomplete argument '{args[i]}'.");
        Console.Error.WriteLine("Usage: davblupc-bridge [--url <endpoint>] [--token <token>]");
        return 2;
    }

    var value = args[i + 1];
    if (args[i] == "--url")
    {
        url = value;
    }
    else
    {
        token = value;
    }

    i++;
}

if (string.IsNullOrWhiteSpace(url))
{
    url = DefaultUrl;
}

if (!Uri.TryCreate(url, UriKind.Absolute, out var endpoint) || endpoint.Scheme is not ("http" or "https"))
{
    Console.Error.WriteLine($"Invalid endpoint URL '{url}'.");
    return 2;
}

using var shutdown = new CancellationTokenSource();
using var finished = new ManualResetEventSlim();

// Windows terminates the process as soon as a close/logoff/shutdown handler returns, so the handler has to wait until
// the session has been closed.
void OnSignal(PosixSignalContext context)
{
    context.Cancel = true;
    shutdown.Cancel();
    finished.Wait(TimeSpan.FromSeconds(4));
}

using var sigInt = PosixSignalRegistration.Create(PosixSignal.SIGINT, OnSignal);
using var sigTerm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, OnSignal);
using var sigHup = PosixSignalRegistration.Create(PosixSignal.SIGHUP, OnSignal);

try
{
    using var bridge = new HttpBridge(endpoint, token, Console.OpenStandardInput(), Console.OpenStandardOutput());
    await bridge.RunAsync(shutdown.Token);
    return 0;
}
finally
{
    finished.Set();
}
