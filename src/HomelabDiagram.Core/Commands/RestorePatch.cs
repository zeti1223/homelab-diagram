using System.Collections.Immutable;
using System.Text.Json.Nodes;
using HomelabDiagram.Core.Model;

namespace HomelabDiagram.Core.Commands;

/// <summary>
/// One thing a <see cref="RestorePatch"/> puts back: a node, link, network, link type or port type (by <see cref="Id"/>), or a
/// whole top-level part of the project (<see cref="Id"/> null, the value wrapped as <c>{"value": …}</c>), or the order of a list
/// (<see cref="Kind"/> <c>order</c>, <see cref="Id"/> the list, <see cref="Target"/> <c>{"ids": […]}</c>).
/// </summary>
public sealed record PatchEntry
{
    /// <summary>The project file's key: <c>nodes</c>, <c>links</c>, <c>vlans</c>, <c>linkTypes</c>, <c>portTypes</c>, <c>meta</c>…, or <c>order</c>.</summary>
    public required string Kind { get; init; }
    public string? Id { get; init; }
    /// <summary>What must be there now for the entry to apply (null = nothing). Another editor's change in between makes the patch refuse.</summary>
    public JsonObject? Expect { get; init; }
    /// <summary>What to put there (null = remove it).</summary>
    public JsonObject? Target { get; init; }
    /// <summary>When a removed entity comes back: the id of the one before it in its list (null = first), so it returns to its place.</summary>
    public string? Prev { get; init; }
}

/// <summary>
/// Puts back what an earlier change touched, and only that: the inverse of one user's change that leaves everybody else's
/// edits alone (undo in a shared diagram, see <see cref="Collab.ProjectDiff"/>). It refuses when someone has changed one of the
/// things it would put back since (<see cref="PatchEntry.Expect"/>), instead of overwriting their work.
/// </summary>
public sealed record RestorePatch : Command
{
    public ImmutableList<PatchEntry> Entries { get; init; } = [];
    /// <summary>The label of the change this undoes or redoes, for the undo menu.</summary>
    public string? Name { get; init; }

    protected override string Describe() => Name ?? "Several changes";

    protected override CommandResult Run(Project p)
    {
        var doc = ProjectJson.ToNode(p);
        foreach (var e in Entries.Where(e => e.Kind != "order")) ApplyEntry(doc, e);
        foreach (var e in Entries.Where(e => e.Kind == "order")) ApplyOrder(doc, e);
        return CommandResult.Success(ProjectJson.FromNode(doc));
    }

    private static string Describe(PatchEntry e) => e.Id is null ? e.Kind : $"{e.Kind} '{e.Id}'";

    private static void ApplyEntry(JsonObject doc, PatchEntry e)
    {
        if (e.Id is null)
        {
            var now = doc[e.Kind] is { } v ? new JsonObject { ["value"] = v.DeepClone() } : null;
            if (!JsonNode.DeepEquals(now, e.Expect)) throw new CommandException($"someone else changed {Describe(e)} since");
            if (e.Target is null) doc.Remove(e.Kind);
            else doc[e.Kind] = e.Target["value"]?.DeepClone();
            return;
        }

        var list = doc[e.Kind] as JsonArray;
        var index = list is null ? -1 : IndexOf(list, e.Id);
        var current = index >= 0 ? list![index] as JsonObject : null;
        if (!JsonNode.DeepEquals(current, e.Expect)) throw new CommandException($"someone else changed {Describe(e)} since");
        if (e.Target is null)
        {
            if (index >= 0) list!.RemoveAt(index);
            return;
        }
        var value = (JsonObject)e.Target.DeepClone();
        if (index >= 0)
        {
            list![index] = value;
            return;
        }
        if (list is null) doc[e.Kind] = list = [];
        var at = e.Prev is null ? 0 : IndexOf(list, e.Prev) is var i and >= 0 ? i + 1 : list.Count;
        list.Insert(at, value);
    }

    /// <summary>Put the entities both lists have into the target's relative order; the ones only the current list has stay where they are.</summary>
    private static void ApplyOrder(JsonObject doc, PatchEntry e)
    {
        if (e.Id is null || doc[e.Id] is not JsonArray list || e.Target?["ids"] is not JsonArray want) return;
        var order = want.Select(x => (string?)x).Where(x => x is not null).Select((id, n) => (id: id!, n)).ToDictionary(t => t.id, t => t.n);
        var slots = new List<int>();
        var items = new List<JsonNode?>();
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i] is JsonObject o && o["id"]?.GetValue<string>() is { } id && order.ContainsKey(id))
            {
                slots.Add(i);
                items.Add(o);
            }
        }
        var sorted = items.OrderBy(o => order[o!["id"]!.GetValue<string>()]).Select(o => o!.DeepClone()).ToList();
        foreach (var o in items) list.Remove(o);
        for (var k = 0; k < slots.Count; k++) list.Insert(slots[k], sorted[k]);
    }

    private static int IndexOf(JsonArray list, string id)
    {
        for (var i = 0; i < list.Count; i++)
            if (list[i] is JsonObject o && o["id"] is JsonValue v && v.TryGetValue<string>(out var s) && s == id) return i;
        return -1;
    }
}
