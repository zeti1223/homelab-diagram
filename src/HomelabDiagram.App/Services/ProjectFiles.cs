using HomelabDiagram.Core.Import;
using System.Text.Json;
using HomelabDiagram.Core.Model;

namespace HomelabDiagram.App.Services;

/// <summary>Open/save .homelab.json files, the bundled example, and autosave to IndexedDB.</summary>
public sealed class ProjectFiles(EditorState state, JsBridge js, IconService icons,
    Microsoft.Extensions.Localization.IStringLocalizer<Resources.Strings> l)
{
    private const string AutosaveKey = "autosave";
    private CancellationTokenSource? _pending;
    public DateTime? LastAutosave { get; private set; }
    public bool Dirty { get; private set; }
    public event Action? StatusChanged;

    /// <summary>What the last inventory.yaml import could not carry over one to one (empty after a normal open).</summary>
    public IReadOnlyList<ImportWarning> ImportWarnings { get; private set; } = [];

    /// <summary>Name of the file the last import read ("inventory.yaml", "site.en.yaml"…).</summary>
    public string? ImportedFrom { get; private set; }

    public void Start() => state.ProjectChanged += OnProjectChanged;

    private void OnProjectChanged()
    {
        if (state.InCollab) return;
        Dirty = true;
        _pending?.Cancel();
        var cts = _pending = new CancellationTokenSource();
        _ = Task.Delay(800, cts.Token).ContinueWith(async t =>
        {
            if (t.IsCanceled) return;
            await AutosaveAsync();
        }, TaskScheduler.Default);
        StatusChanged?.Invoke();
    }

    private async Task AutosaveAsync()
    {
        try
        {
            await js.InvokeVoid("idbSet", AutosaveKey, JsonSerializer.Serialize(new Autosave(ProjectJson.Serialize(state.Project), state.FileName, Dirty)));
            LastAutosave = DateTime.Now;
            StatusChanged?.Invoke();
        }
        catch (Exception) { /* storage full or blocked: the file save still works */ }
    }

    /// <summary>Dirty = changes not saved to a file yet (kept across reloads, so New/Open still warn).</summary>
    private sealed record Autosave(string Project, string? FileName, bool Dirty = false);

    /// <summary>Restore the last session. Returns false when there is nothing to restore.</summary>
    public async Task<bool> RestoreAsync()
    {
        try
        {
            var raw = await js.Invoke<string?>("idbGet", AutosaveKey);
            if (raw is null) return false;
            var a = JsonSerializer.Deserialize<Autosave>(raw);
            if (a is null) return false;
            state.Load(ProjectJson.Deserialize(a.Project), a.FileName);
            Dirty = a.Dirty;
            var wasDirty = Dirty;
            _ = icons.FetchMissingAsync().ContinueWith(_ => { Dirty = wasDirty; StatusChanged?.Invoke(); }, TaskScheduler.Default);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>A diagram autosaved by the release version, offered as a copy on the preview's first start.</summary>
    public sealed record ReleaseCopy(Project Project, string? FileName, bool Dirty)
    {
        /// <summary>What the release's top bar shows for it: the file name, else the title.</summary>
        public string Name => FileName ?? Project.Meta.Title;
    }

    /// <summary>The preview only: the release's autosave, read without changing it. Null when there is none, it is empty,
    /// or it can't be read. Older formats are converted like any opened file.</summary>
    public async Task<ReleaseCopy?> FindReleaseCopyAsync()
    {
        if (!BuildInfo.IsPreview) return null;
        try
        {
            var raw = await js.Invoke<string?>("idbGetRelease", AutosaveKey);
            if (raw is null || JsonSerializer.Deserialize<Autosave>(raw) is not { } a) return null;
            var project = ProjectJson.Deserialize(a.Project);
            var worthIt = project.Nodes.Any(n => n is not (TitleNode or VlanTableNode or LegendNode)) || project.Vlans.Count > 0;
            return worthIt ? new ReleaseCopy(project, a.FileName, a.Dirty) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Open the copy and autosave it here at once, so the preview has its own from now on.</summary>
    public async Task OpenReleaseCopyAsync(ReleaseCopy copy)
    {
        state.Load(copy.Project, copy.FileName);
        ImportWarnings = [];
        state.ClearError();
        Dirty = false;
        await icons.FetchMissingAsync();
        Dirty = copy.Dirty;   // changes the release had not saved to a file are still not in one
        await AutosaveAsync();
    }

    public async Task<string?> OpenAsync()
    {
        var file = await js.Invoke<OpenedFile?>("openText", ".json,.homelab.json,application/json,.yaml,.yml");
        if (file is null) return null;
        var yaml = file.Name.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase) || file.Name.EndsWith(".yml", StringComparison.OrdinalIgnoreCase);
        // refuse files that are something else before they replace the open diagram
        if (yaml ? !LegacyInventory.Looks(file.Text) : !ProjectJson.LooksLikeProject(file.Text))
        {
            state.Fail(yaml
                ? l["{0} is not an inventory.yaml of the old tool, so nothing was opened. Open a .homelab.json project or an old inventory.yaml.", file.Name]
                : l["{0} is not a homelab-diagram project file, so nothing was opened.", file.Name]);
            return null;
        }
        try
        {
            if (yaml)
            {
                var r = LegacyInventory.Import(file.Text);
                state.Load(r.Project, Path.GetFileNameWithoutExtension(file.Name) + ".homelab.json");
                ImportWarnings = r.Warnings;
                ImportedFrom = file.Name;
            }
            else
            {
                state.Load(ProjectJson.Deserialize(file.Text), file.Name);
                ImportWarnings = [];
            }
        }
        catch (Exception e)
        {
            state.Fail(l["Could not open {0}: {1}", file.Name, e.Message]);
            return null;
        }
        state.ClearError(); // an earlier "could not open" no longer applies
        Dirty = false;
        await icons.FetchMissingAsync();
        Dirty = yaml; // an import isn't saved as a project file yet
        StatusChanged?.Invoke();
        return file.Name;
    }

    /// <summary>The bundled examples: a lab with VLANs and a Proxmox server, and a small lab on one network.</summary>
    public const string Example = "example.homelab.json", SmallLab = "small-lab.homelab.json";

    /// <summary>Load a bundled example (<see cref="Example"/> or <see cref="SmallLab"/>).</summary>
    public async Task LoadExampleAsync(string file = Example)
    {
        await using var stream = typeof(ProjectFiles).Assembly.GetManifestResourceStream(file)
                                 ?? throw new InvalidOperationException("example missing from the build");
        var json = await new StreamReader(stream).ReadToEndAsync();
        state.Load(ProjectJson.Deserialize(json), file);
        await icons.FetchMissingAsync();
        Dirty = false;
        StatusChanged?.Invoke();
    }

    public void New()
    {
        state.Load(new Project
        {
            Nodes = [new TitleNode { Id = "title", X = 40, Y = 40 }, new VlanTableNode { Id = "networks", X = 40, Y = 168 }],
        }, null);
        Dirty = false;
    }

    /// <summary>The project has nodes worth keeping (more than the title and table of a new project).</summary>
    public bool HasContent => state.Project.Nodes.Any(n => n is not (TitleNode or VlanTableNode or LegendNode)) || state.Project.Vlans.Count > 0;

    public async Task<string?> SaveAsync()
    {
        var suggested = state.FileName ?? "homelab.homelab.json";
        var name = await js.Invoke<string?>("saveText", suggested, ProjectJson.Serialize(state.Project), "application/json");
        if (name is null) return null;
        state.FileName = name;
        Dirty = false;
        StatusChanged?.Invoke();
        return name;
    }

    private sealed record OpenedFile(string Name, string Text);
}
