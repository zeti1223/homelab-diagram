using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using HomelabDiagram.Server;
using HomelabDiagram.Server.Collab;
using HomelabDiagram.Server.Mcp;

// Homelab Diagram server: serves the editor (Blazor WebAssembly) and, in local mode, stops itself
// when the last browser tab is closed.
//   (default)        local: 127.0.0.1, port 4780 (or a free one), opens the browser, auto-shutdown
//   --hosted         public server: listens on the configured URLs, no browser, no auto-shutdown
//   --port <n>       fixed port
//   --no-browser     don't open the browser (local mode)
// MCP at /mcp (AI assistants drive the open tab, Server/Mcp): on in local mode; hosted only with HOMELAB_MCP_TOKEN set.
// Shared editing at /ws/collab (several people on one diagram, Server/Collab): hosted only, with HOMELAB_COLLAB_TOKEN set;
//   the diagrams are kept in HOMELAB_DATA_DIR (default ./data).
//   --mcp-stdio [--url <mcp url>]   no server: MCP on stdin/stdout for Claude Desktop, relayed to the running editor's /mcp
//                                   (default http://127.0.0.1:4780/mcp; the token from HOMELAB_MCP_TOKEN)

const int DefaultPort = 4780;
var version = typeof(TabTracker).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0] ?? "dev";
if (args.Contains("--mcp-stdio"))
{
    // stdout is the MCP client's: nothing else may be written there
    Environment.ExitCode = await StdioBridge.RunAsync(StdioBridge.UrlFrom(args, DefaultPort), Environment.GetEnvironmentVariable(McpSettings.TokenVariable), version);
    return;
}

var hosted = args.Contains("--hosted");
var noBrowser = args.Contains("--no-browser") || hosted;
int? fixedPort = ArgValue(args, "--port") is { } ps && int.TryParse(ps, out var pp) ? pp : null;

var appArgs = args.Where((a, i) => a is not ("--hosted" or "--no-browser" or "--port") && (i == 0 || args[i - 1] != "--port")).ToArray();
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = appArgs,
    // single-file: wwwroot sits next to the executable, not in the current directory
    ContentRootPath = File.Exists(Path.Combine(AppContext.BaseDirectory, "HomelabDiagram.Server.staticwebassets.endpoints.json"))
        ? AppContext.BaseDirectory : null,
});
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Logging.AddFilter("Microsoft.Hosting.Lifetime", hosted ? LogLevel.Information : LogLevel.Warning);
builder.Logging.AddFilter("ModelContextProtocol", LogLevel.Warning);

string? url = null;
if (!hosted && builder.Configuration["urls"] is null)
{
    var port = fixedPort ?? DefaultPort;
    if (!PortFree(port))
    {
        // another instance of this app already running there? use it
        if (await IsOurs(port))
        {
            url = $"http://127.0.0.1:{port}/";
            Console.WriteLine($"Homelab Diagram is already running: {url}");
            if (!noBrowser) OpenBrowser(url);
            return;
        }
        if (fixedPort is not null)
        {
            Console.Error.WriteLine($"Port {port} is in use.");
            Environment.Exit(1);
        }
        port = FreePort();
    }
    url = $"http://127.0.0.1:{port}/";
    builder.WebHost.UseUrls(url.TrimEnd('/'));
}
else if (fixedPort is not null)
{
    builder.WebHost.UseUrls($"http://0.0.0.0:{fixedPort}");
}

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(sp => new TabTracker(sp.GetRequiredService<TimeProvider>(),
    () => sp.GetRequiredService<IHostApplicationLifetime>().StopApplication()));
var mcp = new McpSettings(hosted, McpSettings.TokenFrom(builder.Configuration), url, version);
builder.Services.AddHomelabMcp(mcp);
var collab = CollabSettings.From(builder.Configuration, hosted);
builder.Services.AddHomelabCollab(collab);

var app = builder.Build();

app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(15) });
app.MapStaticAssets();
app.MapGet("/api/ping", () => Results.Ok(new { app = "homelab-diagram", version }));
app.MapGet("/api/config", () => Results.Ok(new { mode = hosted ? "hosted" : "local", version, mcp = mcp.Enabled, collab = collab.Enabled }));
app.MapHomelabMcp(mcp);
app.MapHomelabCollab(collab);

app.Map("/ws/lifetime", async (HttpContext ctx, TabTracker tabs) =>
{
    if (!ctx.WebSockets.IsWebSocketRequest)
    {
        ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }
    using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
    tabs.Connected();
    try
    {
        var buf = new byte[256];
        while (ws.State == System.Net.WebSockets.WebSocketState.Open)
        {
            var r = await ws.ReceiveAsync(buf, ctx.RequestAborted);
            if (r.MessageType == System.Net.WebSockets.WebSocketMessageType.Close) break;
        }
    }
    catch (Exception) { /* tab closed or network dropped */ }
    finally
    {
        tabs.Disconnected();
    }
});

// The SPA fallback to index.html comes from MapStaticAssets (StaticWebAssetSpaFallbackEnabled in the App project);
// a second MapFallbackToFile would make "/" ambiguous.

if (!hosted)
{
    app.Services.GetRequiredService<TabTracker>();   // start the first-connect timer
    app.Lifetime.ApplicationStarted.Register(() =>
    {
        Console.WriteLine($"Homelab Diagram {version} is running at {url}");
        if (url is not null) Console.WriteLine($"AI assistants connect over MCP at {url}mcp");
        Console.WriteLine("Close the browser tab to stop it, or press Ctrl+C.");
        if (!noBrowser && url is not null) OpenBrowser(url);
    });
    app.Lifetime.ApplicationStopping.Register(() => Console.WriteLine("All editor tabs closed, stopping."));
}
else
{
    // the logs of a container or service say which version runs
    app.Lifetime.ApplicationStarted.Register(() => Console.WriteLine(mcp.Enabled
        ? $"Homelab Diagram {version} (hosted mode, MCP at /mcp with the token)"
        : $"Homelab Diagram {version} (hosted mode)"));
}

app.Run();

static string? ArgValue(string[] args, string name)
{
    var i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}

static bool PortFree(int port)
{
    try
    {
        using var l = new TcpListener(IPAddress.Loopback, port);
        l.Start();
        return true;
    }
    catch (SocketException)
    {
        return false;
    }
}

static int FreePort()
{
    using var l = new TcpListener(IPAddress.Loopback, 0);
    l.Start();
    return ((IPEndPoint)l.LocalEndpoint).Port;
}

static async Task<bool> IsOurs(int port)
{
    try
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        var s = await http.GetStringAsync($"http://127.0.0.1:{port}/api/ping");
        return s.Contains("\"homelab-diagram\"");
    }
    catch
    {
        return false;
    }
}

static void OpenBrowser(string url)
{
    try
    {
        if (OperatingSystem.IsWindows()) Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        else if (OperatingSystem.IsMacOS()) Process.Start("open", url);
        else Process.Start("xdg-open", url);
    }
    catch (Exception)
    {
        Console.WriteLine($"Open {url} in your browser.");
    }
}

public partial class Program;
