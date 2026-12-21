using System.Globalization;
using System.Text.Json;
using HomelabDiagram.Core.Commands;
using HomelabDiagram.Core.Mcp;
using HomelabDiagram.Core.Model;
using HomelabDiagram.Core.Rendering;
using Microsoft.Extensions.Localization;
using Microsoft.JSInterop;

namespace HomelabDiagram.App.Services;

/// <summary>
/// This tab's end of MCP: an AI assistant connected to the server (<c>/mcp</c>) reads and changes the diagram open here. The
/// server relays each tool call over the socket <see cref="Wire.SocketPath"/>; the tab runs it on its project
/// (<see cref="McpTools.Run"/>) and a change goes through <see cref="EditorState.Dispatch"/> as one undo step ("Assistant: …"),
/// so the canvas, MakeRoom, autosave and Undo work as for an edit by hand.
/// <para>
/// Nothing happens before the user clicks Allow in the consent dialog (<see cref="AskConsent"/>); that lasts until Disconnect
/// or the tab closes, and is not stored. Calls run one at a time. A call id that came before is answered from memory, so a
/// call the server sends again after a reconnect never applies twice; the tab's id, the consent and that memory live as long
/// as the page (a reload is a new tab).
/// </para>
/// </summary>
public sealed class McpBridge(EditorState state, JsBridge js, ExportService export, IconService icons,
    IStringLocalizer<Resources.Strings> l) : IDisposable
{
    /// <summary>How long the consent dialog waits for an answer.</summary>
    public static readonly TimeSpan ConsentWait = TimeSpan.FromSeconds(60);

    /// <summary>How long a call waits for a drag to end before it answers busy.</summary>
    public static readonly TimeSpan PreviewWait = TimeSpan.FromSeconds(2);

    /// <summary>How many answers the tab remembers (by call id).</summary>
    private const int Remembered = 64;

    /// <summary>The longest image (base64 characters) a render answer carries: an answer may be 1 MiB, so with room to spare.</summary>
    private const int MaxImageChars = 700_000;

    /// <summary>The server offers MCP (<c>/api/config</c>): the status bar shows the assistant entry.</summary>
    public bool Enabled { get; private set; }

    /// <summary>A hosted server: clients need its token.</summary>
    public bool Hosted { get; private set; }

    /// <summary>Where assistants connect (<c>http://127.0.0.1:4780/mcp</c>).</summary>
    public string Url { get; private set; } = "";

    /// <summary>Local mode, from the server: how Claude Desktop starts its executable (path, or dotnet and the dll), before
    /// <c>--mcp-stdio</c>; null until the server said, and when hosted.</summary>
    public IReadOnlyList<string>? StdioCommand { get; private set; }

    /// <summary>The socket to the server is open.</summary>
    public bool Connected { get; private set; }

    /// <summary>The server welcomed this tab: calls can come (hosted: it took the token).</summary>
    public bool Welcomed { get; private set; }

    /// <summary>Hosted mode: the server refused the token this browser had (or none was given); the user enters it again.</summary>
    public bool TokenRefused { get; private set; }

    /// <summary>Hosted mode: this tab can't get calls until the user enters the server's token (the Connect dialog asks).</summary>
    public bool NeedsToken => Hosted && !Welcomed;

    /// <summary>Hosted mode: a token was entered and the server hasn't answered yet.</summary>
    public bool Connecting => Hosted && !Welcomed && !TokenRefused && _token is not null;

    /// <summary>The user clicked Allow in this tab (until Disconnect).</summary>
    public bool Allowed { get; private set; }

    /// <summary>A call is waiting or running.</summary>
    public bool Working => _running.Count > 0;

    /// <summary>Raised when one of the properties above changes.</summary>
    public event Action? Changed;

    /// <summary>A change added these nodes: the canvas brings them into view when one is outside it.</summary>
    public event Action<IReadOnlyList<string>>? Added;

    /// <summary>
    /// The editor's consent dialog: asks whether the assistant (the client's name and version, when it said) may read and
    /// change the diagram; true = Allow. When the token is cancelled the dialog closes and the answer is false.
    /// </summary>
    public Func<string?, CancellationToken, Task<bool>>? AskConsent { get; set; }

    /// <summary>This page's id on the server (not stored: a reload is a new tab, with no consent and no memory of calls).</summary>
    public string TabId { get; } = Guid.NewGuid().ToString("N");

    /// <summary>Runs a tool (<see cref="McpTools.Run"/>; tests put in their own).</summary>
    public Func<string, System.Text.Json.Nodes.JsonObject?, ToolContext, ToolOutcome> RunTool { get; init; } = McpTools.Run;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, WireMessage> _answers = [];
    private readonly Queue<string> _answerOrder = new();
    private readonly Dictionary<string, CancellationTokenSource> _running = [];
    private DotNetObjectReference<McpBridge>? _ref;
    private bool _focused, _visible;
    private WireState? _sent;
    /// <summary>Hosted mode: the server's token, stored in this browser (editor.js keeps it per origin); null in local mode.</summary>
    private string? _token;

    /// <summary>Connects when the server offers MCP; does nothing on static hosting or a hosted server without a token. A
    /// hosted server's socket opens once this browser has its token (stored, or entered in the Connect dialog).</summary>
    public async Task StartAsync()
    {
        if (_ref is not null) return;
        _ref = DotNetObjectReference.Create(this);
        var info = await js.Invoke<ConnectInfo?>("connectMcp", _ref);
        if (info is null) return;
        (Enabled, Hosted, Url, _token) = (true, info.Mode == "hosted", info.Url, info.Token);
        state.Changed += OnEditorChanged;
        Changed?.Invoke();
    }

    private sealed record ConnectInfo(string Mode, string Url, string? Token);

    /// <summary>Hosted mode: the token the user entered in the Connect dialog. The browser keeps it and the tab connects again
    /// with it; <see cref="Welcomed"/> or <see cref="TokenRefused"/> tells how that went (<see cref="Changed"/>).</summary>
    public async Task UseTokenAsync(string token)
    {
        if (!Enabled || !Hosted || string.IsNullOrWhiteSpace(token)) return;
        (_token, TokenRefused, Welcomed) = (token.Trim(), false, false);
        Changed?.Invoke();
        await js.Invoke<bool>("mcpUseToken", _token);
    }

    /// <summary>Disconnect in the status bar: the assistant needs Allow again for its next call.</summary>
    public async Task DisconnectAsync()
    {
        if (!Allowed) return;
        Allowed = false;
        Changed?.Invoke();
        await SendStateAsync();
    }

    [JSInvokable]
    public async Task OnMcpOpen(bool focused, bool visible)
    {
        (Connected, _focused, _visible) = (true, focused, visible);
        Changed?.Invoke();
        var s = State();
        _sent = s;
        await SendAsync(new WireHello
        {
            TabId = TabId,
            App = BuildInfo.Version,
            Title = s.Title,
            File = s.File,
            Focused = s.Focused,
            Visible = s.Visible,
            Allowed = s.Allowed,
            Token = Hosted ? _token : null,
        });
    }

    [JSInvokable]
    public void OnMcpClosed()
    {
        if (!Connected) return;
        (Connected, Welcomed) = (false, false);
        Changed?.Invoke();
    }

    [JSInvokable]
    public async Task OnMcpFocus(bool focused, bool visible)
    {
        (_focused, _visible) = (focused, visible);
        await SendStateAsync();
    }

    [JSInvokable]
    public async Task OnMcpMessage(string json)
    {
        WireMessage? m;
        try { m = Wire.Read(json); }
        catch (WireVersionException e)
        {
            await SendAsync(new WireError { Code = WireError.VersionMismatch, Message = e.Message });
            return;
        }
        catch (JsonException e)
        {
            await SendAsync(new WireError { Code = WireError.BadMessage, Message = e.Message });
            return;
        }
        switch (m)
        {
            case WireWelcome w:
                (Hosted, StdioCommand, Welcomed, TokenRefused) = (w.Hosted, w.StdioCommand, true, false);
                Changed?.Invoke();
                break;
            case WireError { Code: WireError.Unauthorized, CallId: null }:
                // the server closes the socket: no reconnecting with this token, the browser forgets it
                (_token, TokenRefused, Welcomed) = (null, true, false);
                Changed?.Invoke();
                await js.InvokeVoid("mcpRefused");
                break;
            case WireCall call:
                _ = HandleCallAsync(call);
                break;
            case WireCancel cancel when _running.TryGetValue(cancel.CallId, out var cts):
                cts.Cancel();
                break;
        }
    }

    private void OnEditorChanged() => _ = SendStateAsync();

    private WireState State() => new()
    {
        Title = state.Project.Meta.Title,
        File = state.FileName,
        Focused = _focused,
        Visible = _visible,
        Allowed = Allowed,
    };

    /// <summary>Tells the server the title, file, focus, visibility and consent when one of them changed.</summary>
    private async Task SendStateAsync()
    {
        if (!Connected) return;
        var s = State();
        if (s == _sent) return;
        _sent = s;
        await SendAsync(s);
    }

    private async Task SendAsync(WireMessage m)
    {
        try { await js.Invoke<bool>("mcpSend", Wire.Write(m)); }
        catch (JSException) { /* the socket went away; the server sends an unanswered call again after the reconnect */ }
    }

    /// <summary>One call: answered from memory when it came before, else queued behind the running one, then run.</summary>
    public async Task HandleCallAsync(WireCall call)
    {
        if (_answers.TryGetValue(call.CallId, out var known))
        {
            await SendAsync(known);
            return;
        }
        if (_running.ContainsKey(call.CallId)) return;   // queued or running: its answer comes once
        using var cts = new CancellationTokenSource();
        _running[call.CallId] = cts;
        Changed?.Invoke();
        WireMessage? answer;
        try
        {
            await _gate.WaitAsync(cts.Token);
            try { answer = await RunAsync(call, cts.Token); }
            finally { _gate.Release(); }
        }
        catch (OperationCanceledException)
        {
            answer = null;   // the server stopped waiting before anything changed
        }
        catch (Exception e)
        {
            answer = new WireError { CallId = call.CallId, Code = WireError.Internal, Message = $"The editor failed to run {call.Tool}: {e.Message}" };
        }
        finally
        {
            _running.Remove(call.CallId);
            Changed?.Invoke();
        }
        if (answer is null) return;
        Remember(call.CallId, answer);
        await SendAsync(answer);
    }

    private void Remember(string callId, WireMessage answer)
    {
        // images are big and a read is safe to run again: only the rest is kept
        if (answer is WireResult r && r.Content.Any(c => c.Type == "image")) return;
        _answers[callId] = answer;
        _answerOrder.Enqueue(callId);
        while (_answerOrder.Count > Remembered) _answers.Remove(_answerOrder.Dequeue());
    }

    private async Task<WireMessage?> RunAsync(WireCall call, CancellationToken ct)
    {
        if (await ConsentAsync(call, ct) is { } refused) return refused;
        if (await WaitForDragAsync(call, ct) is { } busy) return busy;

        if (call.Tool == "render")
        {
            // icons the diagram names but doesn't have yet: fetched for the picture only, so the user's undo history stays
            // (FetchMissingAsync would start it over); and the export's fonts, so text is as wide as it was laid out
            var ctx = Context(state.Project);
            var iconCmds = await icons.DownloadMissingAsync(ctx.Project);
            if (iconCmds.Count > 0 && new Batch { Commands = [.. iconCmds] }.Apply(ctx.Project) is { Ok: true } withIcons)
                ctx = ctx with { Project = withIcons.Project! };
            ctx = ctx with { Fonts = await export.FontsAsync() };
            ct.ThrowIfCancellationRequested();
            var drawn = RunTool(call.Tool, call.Args, ctx);
            if (drawn.Error is { } failed) return Wire.Result(call.CallId, failed, isError: true);
            if (drawn.Svg is not { } svg) return Wire.Result(call.CallId, drawn.Text);
            var png = await export.RasterizeAsync(svg, drawn.MaxPx);
            var text = drawn.Text.Length > 0 ? drawn.Text : $"The diagram as the editor draws it, {png.Width} × {png.Height} px.";
            // an answer may be 1 MiB at most, and base64 makes the image a third bigger: a busy diagram is drawn smaller
            var (px, first) = (drawn.MaxPx, png.Width);
            for (var tries = 0; png.Data.Length > MaxImageChars && px > 256 && tries < 4; tries++)
            {
                px = Math.Max(256, (int)(px * Math.Sqrt((double)MaxImageChars / png.Data.Length) * 0.9));
                png = await export.RasterizeAsync(svg, px);
            }
            if (px != drawn.MaxPx)
                text += string.Create(CultureInfo.InvariantCulture,
                    $" The PNG was too big for one answer, so it was drawn smaller: {png.Width} × {png.Height} px (multiply image positions by {(double)first / png.Width:0.###} first). For details render ids=[…] for a part.");
            return Wire.Result(call.CallId, text, png: png.Data);
        }

        // the tool and its change in one turn: the project the tool saw is the one the change applies to
        var before = state.Project;
        var outcome = RunTool(call.Tool, call.Args, Context(before));
        IReadOnlyList<Command> newIcons = [];
        if (outcome.Command is { } probe && probe.Apply(before) is { Ok: true } tried)
        {
            // icons the change names that the diagram lacks go into its undo step; none to fetch: no wait
            var download = icons.DownloadMissingAsync(tried.Project!, before);
            if (download.IsCompleted) newIcons = download.Result;
            else
            {
                newIcons = await download;
                ct.ThrowIfCancellationRequested();
                if (await WaitForDragAsync(call, ct) is { } stillBusy) return stillBusy;
                // the user may have changed something meanwhile: the tool again, on the project as it is now
                before = state.Project;
                outcome = RunTool(call.Tool, call.Args, Context(before));
            }
        }
        if (outcome.Error is { } error) return Wire.Result(call.CallId, error, isError: true);
        if (outcome.Undo) return UndoLast(call, outcome);
        if (outcome.Command is not { } command) return Wire.Result(call.CallId, outcome.Text);
        var after = command.Apply(before).Project;
        var add = after is null ? [] : newIcons.OfType<AddIcon>().Where(i => !IconStore.Exists(after, i.Name)).ToList<Command>();
        return Apply(call, outcome, add.Count == 0 ? command : new Batch { Commands = [command, .. add], Name = command.Label, NameArgs = command.LabelArgs });
    }

    /// <summary>A drag in progress (a preview): a change now would cancel it under the user's pointer. Waits up to
    /// <see cref="PreviewWait"/>; then busy.</summary>
    private async Task<WireMessage?> WaitForDragAsync(WireCall call, CancellationToken ct)
    {
        for (var waited = TimeSpan.Zero; state.InPreview && waited < PreviewWait; waited += TimeSpan.FromMilliseconds(50))
            await Task.Delay(50, ct);
        return state.InPreview ? Error(call, WireError.Busy, "The user is dragging something in the editor. Try again in a moment.") : null;
    }

    private ToolContext Context(Project project) => new(project)
    {
        Areas = state.Areas,
        CardBounds = state.CardBounds(),
        FileName = state.FileName,
        UndoLabel = state.UndoLabel,
        UndoArgs = state.UndoArgs,
    };

    /// <summary>Asks the user once per tab session; null when the call may go on, else the error to answer.</summary>
    private async Task<WireMessage?> ConsentAsync(WireCall call, CancellationToken ct)
    {
        if (Allowed) return null;
        if (AskConsent is null) return Error(call, WireError.Declined, "The editor can't ask the user for access right now. Ask them to reload the editor tab.");
        using var timeout = new CancellationTokenSource(ConsentWait);
        using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        if (await AskConsent(call.Client, both.Token))
        {
            Allowed = true;
            Changed?.Invoke();
            await SendStateAsync();
            return null;
        }
        ct.ThrowIfCancellationRequested();
        return timeout.IsCancellationRequested
            ? Error(call, WireError.ConsentTimeout, "Nobody answered the editor's question whether you may use the diagram. Ask the user to look at the editor tab and click Allow, then try again.")
            : Error(call, WireError.Declined, "The user clicked Not now in the editor: they don't want an assistant to use this diagram at the moment. Don't try again until they ask you to.");
    }

    /// <summary>The change as one undo step, told in the status bar with Undo.</summary>
    private WireResult Apply(WireCall call, ToolOutcome outcome, Command step)
    {
        var before = state.Project;
        var r = state.Dispatch(step);
        if (!r.Ok)
        {
            state.ClearError();   // the assistant's mistake, not the user's: it gets the message, the status bar stays quiet
            return Wire.Result(call.CallId, r.Error!, isError: true);
        }
        var after = state.Project;
        if (!ReferenceEquals(after, before))
        {
            state.Notify(l[step.Label, [.. step.LabelArgs]], undoable: true);
            if (r.Created.Where(id => after.Find(id) is not null).ToList() is { Count: > 0 } added) Added?.Invoke(added);
        }
        string text;
        try { text = ChangeResult.Of(outcome, before, after, r.Created).ToJson(); }
        catch (Exception e) when (e is InvalidOperationException or JsonException or ArgumentException)
        {
            text = outcome.Text;   // it went through: never answer an error for a change that was made
        }
        return Wire.Result(call.CallId, text);
    }

    /// <summary>undo_last: the top undo step, only when it is the assistant's (the tool checked; the user may have acted since).</summary>
    private WireResult UndoLast(WireCall call, ToolOutcome outcome)
    {
        if (state.UndoLabel is not { } label || !McpTools.IsAssistantStep(label))
            return Wire.Result(call.CallId, "The last step in the editor isn't the assistant's: the user changed something since. Nothing was undone.", isError: true);
        var shown = state.UndoArgs.Count > 0 ? l[label, [.. state.UndoArgs]] : l[label];
        state.Undo();
        state.Notify(l["Undone: {0}", shown]);
        return Wire.Result(call.CallId, outcome.Text.Length > 0 ? outcome.Text : $"Undid “{shown}”.");
    }

    private static WireError Error(WireCall call, string code, string message) => new() { CallId = call.CallId, Code = code, Message = message };

    public void Dispose()
    {
        state.Changed -= OnEditorChanged;
        _ref?.Dispose();
    }
}
