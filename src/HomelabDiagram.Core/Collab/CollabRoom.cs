using System.Collections.Immutable;
using System.Text.Json;
using HomelabDiagram.Core.Commands;
using HomelabDiagram.Core.Model;

namespace HomelabDiagram.Core.Collab;

/// <summary>What the server did with a change.</summary>
public sealed record RoomApply(bool Ok, long Rev, string? Error);

/// <summary>
/// One shared diagram on the server: the project as it is now, the number of changes made to it (<see cref="Rev"/>) and who is
/// working on it. The server is the only one that changes the project: every change arrives as a command, is applied to the
/// current project and gets the next number, so all editors see the same changes in the same order. Commands are pure
/// functions of the project, so an editor that applies them in that order ends up with the same project as the room.
/// </summary>
public sealed class CollabRoom(Project initial)
{
    /// <summary>The colours editors get, in this order, the first one not in use.</summary>
    public static readonly ImmutableArray<string> Palette =
        ["#58a6ff", "#f0883e", "#3fb950", "#d2a8ff", "#ff7b72", "#39c5cf", "#e3b341", "#f778ba"];

    public const int MaxPeers = 8;

    private readonly object _gate = new();
    private Project _project = initial;
    private long _rev;
    private readonly Dictionary<string, Peer> _peers = [];

    /// <summary>Raised (outside the lock) after a change was applied, with the project and its number; the server saves it.</summary>
    public event Action<Project, long>? Changed;

    public long Rev
    {
        get { lock (_gate) return _rev; }
    }

    public Project Project
    {
        get { lock (_gate) return _project; }
    }

    public ImmutableList<Peer> Peers
    {
        get { lock (_gate) return [.. _peers.Values]; }
    }

    /// <summary>The project file's JSON and the number of its latest change, taken together.</summary>
    public (string Json, long Rev) Snapshot()
    {
        lock (_gate) return (ProjectJson.Serialize(_project), _rev);
    }

    /// <summary>Replace the room's diagram (e.g. an unlocked editor loading a file) and advance <see cref="Rev"/>.</summary>
    public long Reset(Project project)
    {
        long rev;
        lock (_gate)
        {
            _project = project;
            rev = ++_rev;
        }
        Changed?.Invoke(project, rev);
        return rev;
    }

    /// <summary>Let an editor in (again, when it reconnects under the same id); null when the room is full.</summary>
    public Peer? Join(string clientId, string name)
    {
        lock (_gate)
        {
            if (_peers.TryGetValue(clientId, out var known))
            {
                var renamed = known with { Name = name };
                _peers[clientId] = renamed;
                return renamed;
            }
            if (_peers.Count >= MaxPeers) return null;
            var used = _peers.Values.Select(p => p.Color).ToHashSet();
            var color = Palette.FirstOrDefault(c => !used.Contains(c)) ?? Palette[_peers.Count % Palette.Length];
            var peer = new Peer { ClientId = clientId, Name = name, Color = color };
            _peers[clientId] = peer;
            return peer;
        }
    }

    public void Leave(string clientId)
    {
        lock (_gate) _peers.Remove(clientId);
    }

    /// <summary>Remember where an editor's pointer and selection are; the selection is cut to what exists.</summary>
    public void SetPresence(string clientId, IReadOnlyList<string> selection, double? x, double? y)
    {
        lock (_gate)
        {
            if (!_peers.TryGetValue(clientId, out var peer)) return;
            _peers[clientId] = peer with
            {
                Selection = [.. selection.Take(200).Where(id => _project.HasId(id))],
                X = x is { } fx && double.IsFinite(fx) ? fx : null,
                Y = y is { } fy && double.IsFinite(fy) ? fy : null,
            };
        }
    }

    /// <summary>Apply an editor's command to the diagram as it is now.</summary>
    public RoomApply Apply(string commandJson)
    {
        Project project;
        long rev;
        lock (_gate)
        {
            if (commandJson.Length > CollabWire.MaxCommandLength) return new RoomApply(false, _rev, "the change is too big");
            Command command;
            try
            {
                command = ProjectJson.DeserializeCommand(commandJson);
            }
            catch (JsonException e)
            {
                return new RoomApply(false, _rev, $"not a command: {e.Message}");
            }
            var r = command.Apply(_project);
            if (!r.Ok) return new RoomApply(false, _rev, r.Error);
            _project = r.Project!;
            _rev++;
            (project, rev) = (_project, _rev);
        }
        Changed?.Invoke(project, rev);
        return new RoomApply(true, rev, null);
    }
}

/// <summary>The rooms of a server by name. A room is made when the first editor comes to it; it lives as long as the server.</summary>
public sealed class CollabHub
{
    private readonly object _gate = new();
    private readonly Dictionary<string, CollabRoom> _rooms = new(StringComparer.Ordinal);

    /// <summary>Called for a new room: the saved project of that name, or null.</summary>
    public Func<string, Project?>? Load { get; init; }

    /// <summary>Called after each change of a room, to save it.</summary>
    public Action<string, Project, long>? Save { get; init; }

    public const int MaxRooms = 200;

    /// <summary>A room's name: letters, digits, <c>- _ .</c>, up to 64 characters (it is also a file name).</summary>
    public static bool IsValidName(string name) => Ids.IsValid(name) && !name.StartsWith('.');

    /// <summary>The room, made if it is new (from the saved project, else from <paramref name="seed"/>, else empty); null when the
    /// name is not valid, the seed is not a project or there are too many rooms.</summary>
    public CollabRoom? Open(string name, string? seed)
    {
        if (!IsValidName(name)) return null;
        lock (_gate)
        {
            if (_rooms.TryGetValue(name, out var room)) return room;
            if (_rooms.Count >= MaxRooms) return null;
            Project? start = Load?.Invoke(name);
            if (start is null && seed is not null)
            {
                try
                {
                    start = ProjectJson.Deserialize(seed);
                }
                catch (JsonException)
                {
                    return null;
                }
            }
            room = new CollabRoom(start ?? new Project());
            if (Save is { } save) room.Changed += (p, rev) => save(name, p, rev);
            _rooms[name] = room;
            return room;
        }
    }
}
