using HomelabDiagram.Core.Collab;
using HomelabDiagram.Core.Model;

namespace HomelabDiagram.Server.Collab;

/// <summary>
/// Keeps the rooms' diagrams as project files (<c>&lt;room&gt;.homelab.json</c>) in one folder, so they survive a restart. A change
/// is written about a second later (a drag is many changes), and everything still waiting is written when the server stops.
/// The room name is validated (<see cref="CollabHub.IsValidName"/>), so it is safe as a file name.
/// </summary>
public sealed class CollabStore : IDisposable
{
    private readonly string _dir;
    private readonly object _gate = new();
    private readonly Dictionary<string, Project> _waiting = [];
    private readonly Timer _timer;
    private readonly ILogger? _log;

    public CollabStore(string dir, ILogger? log = null, TimeSpan? delay = null)
    {
        _dir = dir;
        _log = log;
        Directory.CreateDirectory(dir);
        var every = delay ?? TimeSpan.FromSeconds(1);
        _timer = new Timer(_ => Flush(), null, every, every);
    }

    private string PathOf(string room) => Path.Combine(_dir, room + ".homelab.json");

    public Project? Load(string room)
    {
        try
        {
            var path = PathOf(room);
            return File.Exists(path) ? ProjectJson.Deserialize(File.ReadAllText(path)) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            _log?.LogError(e, "Can't read the saved diagram of room {Room}", room);
            return null;
        }
    }

    public void Save(string room, Project project)
    {
        lock (_gate) _waiting[room] = project;
    }

    /// <summary>Write what is waiting.</summary>
    public void Flush()
    {
        KeyValuePair<string, Project>[] work;
        lock (_gate)
        {
            work = [.. _waiting];
            _waiting.Clear();
        }
        foreach (var (room, project) in work)
        {
            try
            {
                var path = PathOf(room);
                var tmp = path + ".tmp";
                File.WriteAllText(tmp, ProjectJson.Serialize(project));
                File.Move(tmp, path, overwrite: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _log?.LogError(e, "Can't save the diagram of room {Room}", room);
                lock (_gate) _waiting.TryAdd(room, project);   // try again with the next flush, unless a newer one came
            }
        }
    }

    public void Dispose()
    {
        _timer.Dispose();
        Flush();
    }
}
