using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;
using HomelabDiagram.Core.Collab;
using HomelabDiagram.Server.Mcp;

namespace HomelabDiagram.Server.Collab;

/// <summary>
/// Shared editing on a hosted server: several people work on the same diagram at once. Off unless <c>HOMELAB_COLLAB_TOKEN</c>
/// (at least 16 characters; the people are given it with the address) is set, and only in hosted mode. The diagrams are saved
/// in <c>HOMELAB_DATA_DIR</c> (default <c>data</c>).
/// </summary>
public sealed record CollabSettings(bool Hosted, string? Token, string DataDir)
{
    public const string TokenVariable = "HOMELAB_COLLAB_TOKEN";
    public const string EditTokenVariable = "HOMELAB_EDIT_TOKEN";
    public const string DataDirVariable = "HOMELAB_DATA_DIR";

    public bool Enabled => Hosted && Token is not null;

    public static CollabSettings From(IConfiguration config, bool hosted)
    {
        var token = config[EditTokenVariable] is { Length: >= 16 } et ? et
            : config[TokenVariable] is { Length: >= 16 } ct ? ct : null;
        return new(hosted, token, config[DataDirVariable] is { Length: > 0 } d ? d : "data");
    }
}

/// <summary>
/// The server's part of <see cref="CollabWire"/>: each room's diagram lives here (<see cref="CollabRoom"/>), a change from one
/// editor is applied and then sent to all editors of the room in the order it was applied. Each editor has its own outgoing
/// queue and writer, so a slow one holds nobody up; one that falls too far behind is cut off and comes back with a fresh snapshot.
/// </summary>
public sealed class CollabHost : IDisposable
{
    private const int QueueLimit = 2000;
    private static readonly TimeSpan HelloTimeout = TimeSpan.FromSeconds(10);

    private sealed class Conn(Peer peer, WebSocket socket, bool canEdit)
    {
        public Peer Peer { get; set; } = peer;
        public WebSocket Socket { get; } = socket;
        public bool CanEdit { get; } = canEdit;
        public Channel<string> Out { get; } = Channel.CreateBounded<string>(new BoundedChannelOptions(QueueLimit) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    }

    private sealed class RoomState(CollabRoom room)
    {
        public CollabRoom Room { get; } = room;
        public object Gate { get; } = new();
        public List<Conn> Conns { get; } = [];
    }

    private readonly CollabSettings _settings;
    private readonly CollabStore _store;
    private readonly CollabHub _hub;
    private readonly ConcurrentDictionary<CollabRoom, RoomState> _states = new();
    private readonly ILogger<CollabHost> _log;

    public CollabHost(CollabSettings settings, ILogger<CollabHost> log)
    {
        _settings = settings;
        _log = log;
        _store = new CollabStore(settings.DataDir, log);
        _hub = new CollabHub { Load = _store.Load, Save = (name, project, _) => _store.Save(name, project) };
    }

    public const string DefaultRoom = "diagram";

    public bool TokenMatches(string? candidate) =>
        _settings.Token is { } token && McpSettings.TokenMatches(candidate, token);

    public (string Json, long Rev) GetSharedSnapshot()
    {
        var room = _hub.Open(DefaultRoom, null)!;
        return room.Snapshot();
    }

    public long ReplaceSharedDiagram(HomelabDiagram.Core.Model.Project project)
    {
        var room = _hub.Open(DefaultRoom, null)!;
        var state = _states.GetOrAdd(room, r => new RoomState(r));
        lock (state.Gate)
        {
            var rev = room.Reset(project);
            var json = HomelabDiagram.Core.Model.ProjectJson.Serialize(project);
            foreach (var c in state.Conns.ToList())
            {
                Enqueue(state, c, CollabWire.Write(new CollabSnapshot
                {
                    Rev = rev,
                    Project = json,
                    Peers = [],
                    You = c.Peer,
                }));
            }
            return rev;
        }
    }

    public void Dispose() => _store.Dispose();

    /// <summary>Serve one editor's socket until it closes.</summary>
    public async Task RunAsync(WebSocket socket, CancellationToken ct)
    {
        Conn? conn = null;
        RoomState? state = null;
        Task? writer = null;
        try
        {
            using var helloLimit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            helloLimit.CancelAfter(HelloTimeout);
            var first = await ReceiveAsync(socket, helloLimit.Token);
            if (first is null) return;
            if (!Parse(first, out var message, out var versionError) || message is not CollabHello hello)
            {
                await FailAsync(socket, versionError ? CollabError.VersionMismatch : CollabError.BadRequest, "the first message must be hello", ct);
                return;
            }
            var canEdit = false;
            if (!string.IsNullOrEmpty(hello.Token))
            {
                if (!TokenMatches(hello.Token))
                {
                    await FailAsync(socket, CollabError.Unauthorized, "wrong token", ct);
                    return;
                }
                canEdit = true;
            }
            var roomName = string.IsNullOrWhiteSpace(hello.Room) ? DefaultRoom : hello.Room;
            var room = hello.ClientId.Length is > 0 and <= 64 ? _hub.Open(roomName, hello.Seed) : null;
            if (room is null)
            {
                await FailAsync(socket, CollabError.BadRequest, "invalid client id or diagram", ct);
                return;
            }
            var peer = new Peer { ClientId = hello.ClientId, Name = canEdit ? "Editor" : "Viewer", Color = "#58a6ff" };

            state = _states.GetOrAdd(room, r => new RoomState(r));
            conn = new Conn(peer, socket, canEdit);
            writer = Task.Run(() => WriteLoopAsync(conn, ct), CancellationToken.None);
            lock (state.Gate)
            {
                // an editor that reconnects under the same id replaces its old socket
                foreach (var old in state.Conns.Where(c => c.Peer.ClientId == peer.ClientId).ToList())
                {
                    state.Conns.Remove(old);
                    old.Out.Writer.TryComplete();
                }
                state.Conns.Add(conn);
                var (json, rev) = room.Snapshot();
                Enqueue(state, conn, CollabWire.Write(new CollabSnapshot { Rev = rev, Project = json, Peers = [], You = peer }));
            }

            while (socket.State == WebSocketState.Open)
            {
                var text = await ReceiveAsync(socket, ct);
                if (text is null) break;
                if (!Parse(text, out var m, out _) || m is null) continue;
                switch (m)
                {
                    case CollabOp op:
                        if (!conn.CanEdit)
                        {
                            Enqueue(state, conn, CollabWire.Write(new CollabRejected { OpId = op.OpId, Error = "read-only viewer" }));
                            break;
                        }
                        lock (state.Gate)
                        {
                            var applied = room.Apply(op.Command);
                            if (applied.Ok)
                                Broadcast(state, new CollabApplied { Rev = applied.Rev, ClientId = peer.ClientId, OpId = op.OpId, Command = op.Command });
                            else
                                Enqueue(state, conn, CollabWire.Write(new CollabRejected { OpId = op.OpId, Error = applied.Error ?? "refused" }));
                        }
                        break;
                }
            }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or ObjectDisposedException) { /* closed or network dropped */ }
        finally
        {
            if (conn is not null && state is not null)
            {
                lock (state.Gate)
                {
                    state.Conns.Remove(conn);
                }
                conn.Out.Writer.TryComplete();
            }
            if (writer is not null) await writer;
        }
    }

    private static bool Parse(string json, out CollabMessage? message, out bool versionError)
    {
        versionError = false;
        message = null;
        try
        {
            message = CollabWire.Read(json);
            return true;
        }
        catch (System.Text.Json.JsonException e)
        {
            versionError = e.Message.StartsWith("collab version", StringComparison.Ordinal);
            return false;
        }
    }

    /// <summary>To everybody in the room, in order; the caller holds the room's lock, which is what keeps the order.</summary>
    private void Broadcast(RoomState state, CollabMessage message)
    {
        var json = CollabWire.Write(message);
        foreach (var c in state.Conns.ToList()) Enqueue(state, c, json);
    }

    private void Enqueue(RoomState state, Conn conn, string json)
    {
        if (conn.Out.Writer.TryWrite(json)) return;
        // too far behind (or already closed): drop it; the editor reconnects and gets a new snapshot
        _log.LogWarning("Editor {Client} is too far behind in room, closing its connection", conn.Peer.ClientId);
        state.Conns.Remove(conn);
        conn.Out.Writer.TryComplete();
        try { conn.Socket.Abort(); } catch (ObjectDisposedException) { }
    }

    private static async Task WriteLoopAsync(Conn conn, CancellationToken ct)
    {
        try
        {
            await foreach (var json in conn.Out.Reader.ReadAllAsync(ct))
            {
                if (conn.Socket.State != WebSocketState.Open) break;
                await conn.Socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, ct);
            }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or ObjectDisposedException or InvalidOperationException) { }
    }

    private static async Task FailAsync(WebSocket socket, string code, string message, CancellationToken ct)
    {
        try
        {
            var bytes = Encoding.UTF8.GetBytes(CollabWire.Write(new CollabError { Code = code, Message = message }));
            await socket.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
            await socket.CloseAsync(WebSocketCloseStatus.PolicyViolation, code, ct);
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or ObjectDisposedException) { }
    }

    private static async Task<string?> ReceiveAsync(WebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var ms = new MemoryStream();
        while (true)
        {
            var r = await socket.ReceiveAsync(buffer, ct);
            if (r.MessageType == WebSocketMessageType.Close) return null;
            ms.Write(buffer, 0, r.Count);
            // a little more than the biggest command: the envelope around it
            if (ms.Length > CollabWire.MaxCommandLength + 4096)
            {
                await socket.CloseAsync(WebSocketCloseStatus.MessageTooBig, "message too big", ct);
                return null;
            }
            if (r.EndOfMessage) return r.MessageType == WebSocketMessageType.Text ? Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length) : "";
        }
    }
}

public static class CollabEndpoint
{
    public static IServiceCollection AddHomelabCollab(this IServiceCollection services, CollabSettings settings)
    {
        services.AddSingleton(settings);
        if (settings.Enabled) services.AddSingleton<CollabHost>(sp => new CollabHost(settings, sp.GetRequiredService<ILogger<CollabHost>>()));
        return services;
    }

    /// <summary>
    /// <see cref="CollabWire.SocketPath"/> (when collaboration is on). Only from the editor's own page (its Origin must be the
    /// host the request went to, like the MCP socket); the people prove themselves with the token in their first message.
    /// </summary>
    public static void MapHomelabCollab(this WebApplication app, CollabSettings settings)
    {
        if (!settings.Enabled) return;
        app.MapGet("/api/diagram", (CollabHost host) =>
        {
            var (json, rev) = host.GetSharedSnapshot();
            return Results.Ok(new { rev, project = json });
        });
        app.MapPost("/api/diagram/unlock", async (HttpContext ctx, CollabHost host) =>
        {
            using var doc = await System.Text.Json.JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
            var token = doc.RootElement.TryGetProperty("token", out var t) ? t.GetString() : null;
            return host.TokenMatches(token) ? Results.Ok(new { ok = true }) : Results.Unauthorized();
        });
        app.MapPut("/api/diagram", async (HttpContext ctx, CollabHost host) =>
        {
            var auth = ctx.Request.Headers.Authorization.ToString();
            var token = auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? auth[7..].Trim() : null;
            if (!host.TokenMatches(token)) return Results.Unauthorized();
            using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
            var body = await reader.ReadToEndAsync(ctx.RequestAborted);
            if (body.Length > CollabWire.MaxCommandLength) return Results.BadRequest();
            try
            {
                var project = HomelabDiagram.Core.Model.ProjectJson.Deserialize(body);
                var rev = host.ReplaceSharedDiagram(project);
                return Results.Ok(new { rev });
            }
            catch (System.Text.Json.JsonException)
            {
                return Results.BadRequest();
            }
        });
        app.Map(CollabWire.SocketPath, async (HttpContext ctx, CollabHost host) =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest)
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            if (!McpEndpoint.SameOrigin(ctx.Request, ctx.Request.Headers.Origin.ToString()))
            {
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            await host.RunAsync(ws, ctx.RequestAborted);
        });
        app.Lifetime.ApplicationStopping.Register(() => app.Services.GetRequiredService<CollabHost>().Dispose());
    }
}
