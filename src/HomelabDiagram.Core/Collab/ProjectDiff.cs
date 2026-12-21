using System.Collections.Immutable;
using System.Text.Json.Nodes;
using HomelabDiagram.Core.Commands;
using HomelabDiagram.Core.Model;

namespace HomelabDiagram.Core.Collab;

/// <summary>
/// What one change did to a project, as a <see cref="RestorePatch"/> that takes it back. Both projects are compared as the JSON
/// of the project file: the lists of things with an id (nodes, links, networks, link types, port types) entity by entity,
/// everything else (meta, redaction, theme…) as a whole. Applying the patch to a project in which somebody else has changed one of
/// those things since refuses, so undoing never overwrites another editor's work.
/// </summary>
public static class ProjectDiff
{
    /// <summary>The project file's lists of things with an id.</summary>
    private static readonly string[] Lists = ["nodes", "links", "vlans", "linkTypes", "portTypes"];

    /// <summary>The patch that turns <paramref name="after"/> back into <paramref name="before"/>; null when they are the same.</summary>
    public static RestorePatch? Inverse(Project before, Project after, string? name = null)
    {
        if (ReferenceEquals(before, after)) return null;
        var b = ProjectJson.ToNode(before);
        var a = ProjectJson.ToNode(after);
        var entries = new List<PatchEntry>();
        var keys = b.Select(kv => kv.Key).Concat(a.Select(kv => kv.Key)).Distinct().ToList();
        foreach (var key in keys)
        {
            if (key == "schemaVersion") continue;
            if (Lists.Contains(key)) ListEntries(key, b[key] as JsonArray, a[key] as JsonArray, entries);
            else if (!JsonNode.DeepEquals(b[key], a[key]))
                entries.Add(new PatchEntry { Kind = key, Expect = Wrap(a[key]), Target = Wrap(b[key]) });
        }
        return entries.Count == 0 ? null : new RestorePatch { Entries = [.. entries], Name = name };
    }

    private static JsonObject? Wrap(JsonNode? v) => v is null ? null : new JsonObject { ["value"] = v.DeepClone() };

    private static void ListEntries(string key, JsonArray? before, JsonArray? after, List<PatchEntry> entries)
    {
        var b = Index(before);
        var a = Index(after);
        // entities in the order of the earlier list first (those that came back), then the new ones
        foreach (var id in b.Keys.Concat(a.Keys.Where(k => !b.ContainsKey(k))))
        {
            b.TryGetValue(id, out var was);
            a.TryGetValue(id, out var now);
            if (JsonNode.DeepEquals(was?.Item, now?.Item)) continue;
            entries.Add(new PatchEntry
            {
                Kind = key,
                Id = id,
                Expect = (JsonObject?)now?.Item?.DeepClone(),
                Target = (JsonObject?)was?.Item?.DeepClone(),
                Prev = was?.Prev,
            });
        }
        // a different relative order of the entities both have: put the earlier order back
        var common = b.Keys.Where(a.ContainsKey).ToList();
        if (!common.SequenceEqual(a.Keys.Where(b.ContainsKey)))
            entries.Add(new PatchEntry { Kind = "order", Id = key, Target = new JsonObject { ["ids"] = new JsonArray([.. common.Select(c => (JsonNode?)c)]) } });
    }

    private sealed record Slot(JsonObject Item, string? Prev);

    private static Dictionary<string, Slot> Index(JsonArray? list)
    {
        var map = new Dictionary<string, Slot>();
        string? prev = null;
        foreach (var n in list ?? [])
        {
            if (n is not JsonObject o || o["id"] is not JsonValue v || !v.TryGetValue<string>(out var id)) continue;
            map[id] = new Slot(o, prev);
            prev = id;
        }
        return map;
    }
}
