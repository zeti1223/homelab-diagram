using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using HomelabDiagram.Core.Collab;
using HomelabDiagram.Core.Model;
using Microsoft.Extensions.Localization;
using Microsoft.JSInterop;

namespace HomelabDiagram.App.Services;

/// <summary>
/// Server-backed shared diagram: everyone visiting the page sees the same diagram in read-only viewer mode,
/// and entering the secret code unlocks editing and saves changes back to the server.
/// </summary>
public sealed class CollabService(EditorState state, JsBridge js, HttpClient http, IStringLocalizer<Resources.Strings> l) : IDisposable
{
    public bool Enabled { get; private set; }
    public bool Ready { get; private set; }
    public bool Connected { get; private set; }
    public bool CanEdit { get; private set; }
    public bool Unlocking { get; private set; }
    public string? Error { get; private set; }
    public string ClientId { get; } = Guid.NewGuid().ToString("N");

    public event Action? Changed;

    private DotNetObjectReference<CollabService>? _ref;
    private string? _token;
    private bool _started;

    private sealed record CollabConfig(bool Enabled, string? Token);
    private sealed record DiagramDto(long Rev, string Project);

    public async Task<bool> StartAsync()
    {
        if (_started) return Enabled;
        _started = true;
        var cfg = await js.Invoke<CollabConfig?>("collabConfig");
        if (cfg is not { Enabled: true }) return false;

        Enabled = true;
        _token = string.IsNullOrWhiteSpace(cfg.Token) ? null : cfg.Token.Trim();
        CanEdit = _token is not null;
        state.ReadOnly = !CanEdit;
        state.CollabOpReady += OnLocalOp;

        try
        {
            var dto = await http.GetFromJsonAsync<DiagramDto>("api/diagram");
            if (dto is not null)
            {
                var session = new CollabSession(ClientId);
                session.Reset(ProjectJson.Deserialize(dto.Project), dto.Rev);
                state.JoinCollab(session);
                Ready = true;
            }
        }
        catch
        {
            // WebSocket snapshot will populate it on connect
        }

        _ref ??= DotNetObjectReference.Create(this);
        await js.InvokeVoid("collabConnect", _ref);
        Changed?.Invoke();
        return true;
    }

    public async Task<bool> UnlockAsync(string token)
    {
        if (!Enabled || string.IsNullOrWhiteSpace(token)) return false;
        var trimmed = token.Trim();
        Unlocking = true;
        Error = null;
        Changed?.Invoke();
        try
        {
            var res = await http.PostAsJsonAsync("api/diagram/unlock", new { token = trimmed });
            if (!res.IsSuccessStatusCode)
            {
                Error = l["Wrong secret code."];
                return false;
            }
            _token = trimmed;
            CanEdit = true;
            state.ReadOnly = false;
            await js.InvokeVoid("collabSaveToken", trimmed);
            await js.InvokeVoid("collabReconnect");
            return true;
        }
        catch
        {
            Error = l["Could not reach the server."];
            return false;
        }
        finally
        {
            Unlocking = false;
            Changed?.Invoke();
        }
    }

    public async Task LockAsync()
    {
        if (!Enabled) return;
        _token = null;
        CanEdit = false;
        state.ReadOnly = true;
        Error = null;
        await js.InvokeVoid("collabClearToken");
        await js.InvokeVoid("collabReconnect");
        Changed?.Invoke();
    }

    public async Task ReplaceDiagramAsync(Project project)
    {
        if (!Enabled || !CanEdit || string.IsNullOrEmpty(_token)) return;
        using var req = new HttpRequestMessage(HttpMethod.Put, "api/diagram")
        {
            Content = new StringContent(ProjectJson.Serialize(project), Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        await http.SendAsync(req);
    }

    [JSInvokable]
    public async Task OnCollabOpen()
    {
        Connected = true;
        var hello = new CollabHello
        {
            Room = "diagram",
            ClientId = ClientId,
            Name = CanEdit ? "Editor" : "Viewer",
            Token = _token,
        };
        await js.Invoke<bool>("collabSend", CollabWire.Write(hello));
        Changed?.Invoke();
    }

    [JSInvokable]
    public void OnCollabClosed()
    {
        Connected = false;
        Changed?.Invoke();
    }

    [JSInvokable]
    public async Task OnCollabMessage(string json)
    {
        CollabMessage? message;
        try
        {
            message = CollabWire.Read(json);
        }
        catch (System.Text.Json.JsonException)
        {
            return;
        }
        switch (message)
        {
            case CollabSnapshot snap:
                var project = ProjectJson.Deserialize(snap.Project);
                if (!state.InCollab)
                {
                    var session = new CollabSession(ClientId);
                    session.Reset(project, snap.Rev);
                    state.JoinCollab(session);
                }
                else
                {
                    state.ApplyRemoteSnapshot(project, snap.Rev);
                }
                Ready = true;
                Error = null;
                Changed?.Invoke();
                break;

            case CollabApplied applied:
                var sync = state.ApplyRemoteOp(applied);
                if (sync?.Kind == SyncKind.Desync)
                    await js.InvokeVoid("collabReconnect");
                break;

            case CollabRejected rejected:
                state.ApplyRemoteRejected(rejected);
                break;

            case CollabError err when err.Code == CollabError.Unauthorized:
                // stored token is no longer valid: fall back to viewer mode
                _token = null;
                CanEdit = false;
                state.ReadOnly = true;
                await js.InvokeVoid("collabClearToken");
                await js.InvokeVoid("collabReconnect");
                Changed?.Invoke();
                break;
        }
    }

    private void OnLocalOp(CollabOp op)
    {
        if (!Connected || !CanEdit) return;
        _ = js.Invoke<bool>("collabSend", CollabWire.Write(op));
    }

    public void Dispose()
    {
        state.CollabOpReady -= OnLocalOp;
        _ref?.Dispose();
    }
}
