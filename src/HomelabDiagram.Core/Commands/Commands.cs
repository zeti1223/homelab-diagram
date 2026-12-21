using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using HomelabDiagram.Core.Model;
using HomelabDiagram.Core.Rendering;

namespace HomelabDiagram.Core.Commands;

/// <summary>
/// The only way to change a project. UI gestures, file import and (later) MCP tools all produce commands.
/// A command is a pure function Project → Project; it validates and returns an error instead of throwing.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "op")]
[JsonDerivedType(typeof(AddNode), "addNode")]
[JsonDerivedType(typeof(RemoveNode), "removeNode")]
[JsonDerivedType(typeof(MoveNode), "moveNode")]
[JsonDerivedType(typeof(SetNodeProps), "setNodeProps")]
[JsonDerivedType(typeof(ReparentNode), "reparentNode")]
[JsonDerivedType(typeof(ReorderNode), "reorderNode")]
[JsonDerivedType(typeof(ApplyTemplate), "applyTemplate")]
[JsonDerivedType(typeof(AddPort), "addPort")]
[JsonDerivedType(typeof(SetPort), "setPort")]
[JsonDerivedType(typeof(RemovePort), "removePort")]
[JsonDerivedType(typeof(Connect), "connect")]
[JsonDerivedType(typeof(Disconnect), "disconnect")]
[JsonDerivedType(typeof(SetLink), "setLink")]
[JsonDerivedType(typeof(SetLinkRoute), "setLinkRoute")]
[JsonDerivedType(typeof(MoveLinkLabel), "moveLinkLabel")]
[JsonDerivedType(typeof(MoveLinkEnd), "moveLinkEnd")]
[JsonDerivedType(typeof(ReverseLink), "reverseLink")]
[JsonDerivedType(typeof(SetLayers), "setLayers")]
[JsonDerivedType(typeof(AddVlan), "addVlan")]
[JsonDerivedType(typeof(SetVlan), "setVlan")]
[JsonDerivedType(typeof(RemoveVlan), "removeVlan")]
[JsonDerivedType(typeof(AddLinkType), "addLinkType")]
[JsonDerivedType(typeof(SetLinkType), "setLinkType")]
[JsonDerivedType(typeof(RemoveLinkType), "removeLinkType")]
[JsonDerivedType(typeof(AddPortType), "addPortType")]
[JsonDerivedType(typeof(SetPortType), "setPortType")]
[JsonDerivedType(typeof(RemovePortType), "removePortType")]
[JsonDerivedType(typeof(SetMeta), "setMeta")]
[JsonDerivedType(typeof(SetRedaction), "setRedaction")]
[JsonDerivedType(typeof(AddIcon), "addIcon")]
[JsonDerivedType(typeof(RemoveIcon), "removeIcon")]
[JsonDerivedType(typeof(SetThemeColors), "setThemeColors")]
[JsonDerivedType(typeof(Batch), "batch")]
[JsonDerivedType(typeof(RestorePatch), "restorePatch")]
public abstract record Command
{
    /// <summary>Short text for the undo menu: a fixed English text, translated by the UI; {0}, {1}… stand for <see cref="LabelArgs"/>.</summary>
    [JsonIgnore] public string Label => Describe();
    protected abstract string Describe();

    /// <summary>The values in <see cref="Label"/> (names, as the user wrote them); empty for most commands.</summary>
    [JsonIgnore] public virtual ImmutableList<string> LabelArgs => [];

    public CommandResult Apply(Project p)
    {
        try { return Run(p); }
        catch (CommandException e) { return CommandResult.Fail(e.Message); }
        catch (JsonException e) { return CommandResult.Fail($"invalid properties: {e.Message}"); }
        catch (InvalidOperationException e) { return CommandResult.Fail($"invalid properties: {e.Message}"); }
    }

    protected abstract CommandResult Run(Project p);

    // ---- helpers shared by the commands
    protected static CommandException Err(string msg) => new(msg);

    protected static Node Need(Project p, string id) => p.Find(id) ?? throw Err($"no node '{id}'");

    protected static Project Replace(Project p, Node old, Node updated) =>
        p with { Nodes = p.Nodes.Replace(old, updated) };

    protected static Vlan NeedVlan(Project p, string id) => p.FindVlan(id) ?? throw Err($"no VLAN '{id}'");

    internal static ImmutableList<Port>? PortsOf(Node n) => n switch
    {
        DeviceNode d => d.Ports,
        InternetNode i => i.Ports,
        _ => null,
    };

    internal static Port? PortOf(Project p, PortRef r) =>
        p.Find(r.Node) is { } n ? PortsOf(n)?.Find(x => x.Id == r.Port) : null;

    internal static Node WithPorts(Node n, ImmutableList<Port> ports) => n switch
    {
        DeviceNode d => d with { Ports = ports },
        InternetNode i => i with { Ports = ports },
        _ => throw Err($"'{n.Id}' ({n.Kind}) has no ports"),
    };

    /// <summary>Which child kinds a parent kind accepts (null = top level). An item holds items, one level deep: see
    /// <see cref="CanHold"/> for the rule that needs the project.</summary>
    public static bool Accepts(string? parentKind, string childKind) => (parentKind, childKind) switch
    {
        (null, "internet" or "device" or "title" or "vlanTable" or "legend" or "note" or "area") => true,
        ("device", "zone" or "item") => true,
        ("zone", "group" or "item") => true,
        ("group", "item") => true,
        ("item", "item") => true,
        _ => false,
    };

    /// <summary>
    /// Can <paramref name="parent"/> (null: the top level) hold <paramref name="child"/>? The kinds must fit
    /// (<see cref="Accepts"/>), and items hold items one level deep: an item inside an item holds nothing, and an item that holds
    /// items (<paramref name="holds"/>; null: it has children in the project) can't go into an item.
    /// </summary>
    public static bool CanHold(Project p, Node? parent, Node child, bool? holds = null) => WhyNot(p, parent, child, holds) is null;

    /// <summary>Why <paramref name="parent"/> can't hold <paramref name="child"/> (English, naming the cards), or null when it can.</summary>
    public static string? WhyNot(Project p, Node? parent, Node child, bool? holds = null)
    {
        if (!Accepts(parent?.Kind, child.Kind))
            return parent is null ? $"a {child.Kind} can't be top-level" : $"a {parent.Kind} can't hold a {child.Kind}";
        if (parent is not ItemNode item) return null;
        if (item.Parent is { } up && p.Find(up) is ItemNode outer)
            return $"{item.DisplayName} is inside {outer.DisplayName}, and an item inside an item can't hold items (one level deep)";
        if (HoldsNoItems(item))
            return $"{item.DisplayName} is a {item.Type.Trim()} item: it holds data (datasets, shares, readings), not other items";
        if (holds ?? HoldsItems(p, child.Id))
            return $"{child.DisplayName} holds items itself, so it can't go into an item (items hold items one level deep)";
        return null;
    }

    /// <summary>Items that hold data, not guests: a pool, a share or a wireless device (Zigbee, Thread) holds no items.</summary>
    public static bool HoldsNoItems(ItemNode g) => g.Type.Trim().ToUpperInvariant() is "POOL" or "SHARE" or "ZB" or "ZIGBEE" or "THREAD";

    /// <summary>Does the node hold anything (an item: the items inside it)?</summary>
    public static bool HoldsItems(Project p, string id) => p.Nodes.Any(n => n.Parent == id);

    protected static void CheckVlanRefs(Project p, IEnumerable<string?> ids)
    {
        foreach (var id in ids)
            if (id is not null && p.FindVlan(id) is null)
                throw Err($"no VLAN '{id}'");
    }

    /// <summary>Most fields a node may carry (they are for a few facts, not a database).</summary>
    public const int MaxFields = 30;

    /// <summary>Longest item type ("CT", "DOCKER", "POOL"…): it is a short tag before the ref.</summary>
    public const int MaxTypeLength = 16;

    /// <summary>Longest item ref (a VMID, a pod or container name).</summary>
    public const int MaxRefLength = 64;

    /// <summary>Most columns the items inside an item are laid out in.</summary>
    public const int MaxItemColumns = 4;

    /// <summary>Most columns a device's services are drawn in.</summary>
    public const int MaxServiceColumns = 4;

    /// <summary>Most rows a device's port row has.</summary>
    public const int MaxPortRows = 2;

    /// <summary>An absolute http:// or https:// address.</summary>
    public static bool IsWebUrl(string? s) =>
        Uri.TryCreate(s, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps);

    /// <summary>Notes, link, tags and fields: the same rules for every kind of node.</summary>
    private static void CheckInfo(Node n)
    {
        if (n.Url is not null && !IsWebUrl(n.Url)) throw Err("url must start with http:// or https://");
        if (n.Tags?.Any(string.IsNullOrWhiteSpace) == true) throw Err("a tag can't be empty");
        if (n.Fields is { } fields)
        {
            if (fields.Count > MaxFields) throw Err($"at most {MaxFields} fields per node");
            if (fields.Any(f => string.IsNullOrWhiteSpace(f.Name))) throw Err("every field needs a name");
        }
    }

    protected static void CheckNode(Project p, Node n)
    {
        CheckInfo(n);
        switch (n)
        {
            case DeviceNode d:
                CheckVlanRefs(p, [d.Vlan, .. d.Overlays ?? []]);
                CheckPorts(p, d.Ports);
                CheckVlanRefs(p, d.Ssids.SelectMany(s => s.Vlans.Prepend(s.Vlan)));
                CheckMembers(p, d);
                if (d.ServiceColumns is < 1 or > MaxServiceColumns) throw Err($"serviceColumns must be 1–{MaxServiceColumns}");
                if (d.PortRows is < 1 or > MaxPortRows) throw Err($"portRows must be 1–{MaxPortRows}");
                break;
            case InternetNode i: CheckPorts(p, i.Ports); break;
            case ZoneNode z:
                CheckVlanRefs(p, [z.Vlan]);
                if (z.Columns is < 1 or > 12) throw Err("zone columns must be 1–12");
                break;
            case GroupNode g when g.Column < 0: throw Err("group column must be ≥ 0");
            case AreaNode a:
                CheckVlanRefs(p, [a.Vlan]);
                if (a.H is < 40 or > 20000) throw Err("area height must be 40–20000");
                break;
            case ItemNode i:
                CheckVlanRefs(p, [i.Vlan, .. i.Overlays ?? []]);
                if (i.Type.Length > MaxTypeLength) throw Err($"type must be at most {MaxTypeLength} characters (CT, VM, DOCKER, POOL…)");
                if (i.Ref?.Length > MaxRefLength) throw Err($"ref must be at most {MaxRefLength} characters");
                if (i.Exposure is not (null or "public" or "local")) throw Err("exposure must be public, local or null");
                if (i.Column < 0) throw Err("item column must be ≥ 0");
                if (i.Columns is < 1 or > MaxItemColumns) throw Err($"an item's columns must be 1–{MaxItemColumns}");
                if (i.Pool is { } pool) CheckPool(pool);
                break;
        }
    }

    /// <summary>Most vdevs (disk groups) a pool may list, and most disks in one.</summary>
    public const int MaxVdevs = 32, MaxDisks = 100;

    private static void CheckPool(PoolInfo pool)
    {
        if (pool.UsedPercent is { } pct && (double.IsNaN(pct) || pct is < 0 or > 100)) throw Err("pool usedPercent must be 0–100");
        if (pool.Vdevs.Count > MaxVdevs) throw Err($"at most {MaxVdevs} vdevs per pool");
        if (pool.Vdevs.Any(v => v.Count is < 1 or > MaxDisks)) throw Err($"a vdev's count must be 1–{MaxDisks}");
    }

    /// <summary>
    /// Why a node can't be added as it is, by the checks every new node passes, against an empty project (a template's node
    /// names no network or card); null when it can. The text is the command's English message.
    /// </summary>
    internal static string? NodeProblem(Node n)
    {
        try
        {
            CheckNode(new Project(), n);
            return null;
        }
        catch (CommandException e)
        {
            return e.Message;
        }
    }

    /// <summary>A cluster's nodes: devices or items in the diagram, each once, not the cluster itself (messages name the cards).</summary>
    private static void CheckMembers(Project p, DeviceNode d)
    {
        if (d.Members is not { } members) return;
        var seen = new HashSet<string>();
        foreach (var id in members)
        {
            if (id == d.Id) throw Err($"{d.Name} can't be a node of itself");
            if (!seen.Add(id)) throw Err($"{p.Find(id)?.DisplayName ?? id} is a node of {d.Name} twice");
            switch (p.Find(id))
            {
                case null: throw Err($"a node of {d.Name} (“{id}”) isn't in the diagram");
                case DeviceNode or ItemNode: break;
                case var other: throw Err($"a cluster's nodes are devices or items, not {A(other)} ({other.DisplayName})");
            }
        }
    }

    /// <summary>Every cluster without the ids in <paramref name="gone"/> among its nodes (they were deleted).</summary>
    internal static ImmutableList<Node> WithoutMembers(ImmutableList<Node> nodes, IReadOnlySet<string> gone)
    {
        if (!nodes.Any(n => n is DeviceNode { Members: { } m } && m.Any(gone.Contains))) return nodes;
        return [.. nodes.Select(n => n is DeviceNode { Members: { } m } d && m.Any(gone.Contains)
            ? d with { Members = m.RemoveAll(gone.Contains) is { Count: > 0 } rest ? rest : null }
            : n)];
    }

    protected static void CheckPorts(Project p, IReadOnlyList<Port> ports)
    {
        var seen = new HashSet<string>();
        foreach (var port in ports)
        {
            if (!Ids.IsValid(port.Id)) throw Err($"invalid port id '{port.Id}'");
            if (!seen.Add(port.Id)) throw Err($"duplicate port id '{port.Id}'");
            CheckVlanRefs(p, port.Tagged.Prepend(port.Untagged));
            if (port.CustomType is { } t && p.FindPortType(t) is null) throw Err($"no port type '{t}' (port '{port.Id}')");
        }
    }

    /// <summary>A membership list without <paramref name="id"/> (null when nothing is left, so the file stays clean).</summary>
    internal static ImmutableList<string>? Leave(ImmutableList<string>? list, string id) =>
        list?.Remove(id) is { Count: > 0 } rest ? rest : null;

    /// <summary>Nodes a link may end on: anything drawn as a box (a device, the internet, a zone, an item).</summary>
    public static bool IsLinkEnd(Node n) => n is DeviceNode or InternetNode or ZoneNode or ItemNode;

    /// <summary>Can a link of this kind end on this node? Power and powerline only on devices (a UPS feeds boxes, not
    /// containers or pools; a powerline adapter plugs into a device), a cable only where there are ports, the rest on any box.</summary>
    public static bool CanEnd(LinkKind kind, Node n) => kind switch
    {
        LinkKind.Power or LinkKind.Powerline => n is DeviceNode,
        LinkKind.Cable => PortsOf(n) is not null,
        _ => IsLinkEnd(n),
    };

    /// <summary>
    /// The rules for a link's ends. A cable: a port at both ends, on a device or the internet node. Other kinds: any box, with a
    /// port only where the node has ports. A named port must exist and carry no other link. The network must exist.
    /// </summary>
    protected static void CheckLink(Project p, Link c)
    {
        if (c.A.Node == c.B.Node && c.A.Port == c.B.Port)
            throw Err(c.Kind == LinkKind.Cable ? "a cable needs two different ports" : "a link needs two different ends");
        // the messages name the cards as the canvas shows them, not by their keys
        foreach (var end in new[] { c.A, c.B })
        {
            var n = Need(p, end.Node);
            var name = n.DisplayName;
            if (c.Kind == LinkKind.Cable)
            {
                if (PortsOf(n) is null) throw Err($"{name} is {A(n)} and has no ports; a cable goes from port to port");
                if (end.Port is null) throw Err($"a cable needs a port at both ends; pick one on {name}");
            }
            else if (!IsLinkEnd(n)) throw Err($"a link can't end on {A(n)} ({name})");
            if (c.Kind == LinkKind.Power && n is not DeviceNode)
                throw Err($"power runs between devices (a UPS or PDU and what it feeds), not to {(n is InternetNode ? "the internet" : $"{A(n)} ({name})")}");
            if (c.Kind == LinkKind.Powerline && n is not DeviceNode)
                throw Err($"powerline runs between devices (two adapters, or the devices behind them), not to {(n is InternetNode ? "the internet" : $"{A(n)} ({name})")}");
            if (end.Port is not { } port) continue;
            var ports = PortsOf(n) ?? throw Err($"{name} is {A(n)} and has no ports");
            if (ports.Find(x => x.Id == port) is not { } jack) throw Err($"{name} has no port {port}");
            if (p.LinkAt(end.Node, port) is { } used && used.Id != c.Id)
            {
                var other = used.Other(end.Node, port) is { } o ? p.Find(o.Node)?.DisplayName ?? o.Node : null;
                throw Err($"port {jack.Label ?? jack.Id} on {name} is taken by the {(used.Kind == LinkKind.Cable ? "cable" : "link")}{(other is null ? "" : $" to {other}")}");
            }
        }
        CheckVlanRefs(p, [c.Vlan]);
        if (c.Type is { } type)
        {
            if (c.Kind != LinkKind.Console) throw Err($"a link type goes on a console link; this is a {LinkRenderer.Key(c.Kind)} link");
            if (p.FindLinkType(type) is null) throw Err($"no link type '{type}'");
        }
    }

    /// <summary>"an item", "a zone", "a device"… for messages.</summary>
    private static string A(Node n) => n switch
    {
        ItemNode => "an item",
        InternetNode => "the internet",
        VlanTableNode => "a network table",
        _ => $"a {n.Kind}",
    };

    /// <summary>A port goes away: its cable goes with it; other links stay, on the card.</summary>
    internal static Project Unplug(Project p, string node, string port) => p with
    {
        Links = [.. p.Links.Where(c => c.Kind != LinkKind.Cable || !(c.A.Matches(node, port) || c.B.Matches(node, port)))
            .Select(c => c with
            {
                A = c.A.Matches(node, port) ? c.A with { Port = null } : c.A,
                B = c.B.Matches(node, port) ? c.B with { Port = null } : c.B,
            })],
    };

    protected static Node Patched(Node n, JsonObject props)
    {
        foreach (var k in props.Select(kv => kv.Key))
            if (k is "id" or "kind" or "parent")
                throw Err($"'{k}' can't be set here (use reparentNode to move a node into another container)");
        return ProjectJson.NodeFromJson(ProjectJson.Merge(ProjectJson.ToJsonObject(n), props));
    }

    /// <summary>Insert <paramref name="n"/> into the flat list so it becomes child number <paramref name="index"/> of its parent.</summary>
    protected static ImmutableList<Node> InsertAt(ImmutableList<Node> nodes, Node n, int? index)
    {
        var siblings = nodes.Where(x => x.Parent == n.Parent).ToList();
        if (index is null || index >= siblings.Count)
        {
            if (siblings.Count == 0) return nodes.Add(n);
            // after the last sibling's subtree end is irrelevant for order; place right after the last sibling
            return nodes.Insert(nodes.IndexOf(siblings[^1]) + 1, n);
        }
        var at = Math.Max(0, index.Value);
        return nodes.Insert(nodes.IndexOf(siblings[at]), n);
    }
}

public sealed record AddNode : Command
{
    /// <summary>The new node. Empty <c>id</c> = generated from its name.</summary>
    public required Node Node { get; init; }
    /// <summary>Position among the parent's children; null = last.</summary>
    public int? Index { get; init; }
    protected override string Describe() => "Add";

    protected override CommandResult Run(Project p)
    {
        var n = Node;
        if (string.IsNullOrEmpty(n.Id)) n = n with { Id = Ids.NewNodeId(p, n.DisplayName == "" ? n.Kind : n.DisplayName) };
        if (!Ids.IsValid(n.Id)) throw Err($"invalid id '{n.Id}' (letters, digits, - _ .)");
        if (p.HasId(n.Id)) throw Err($"id '{n.Id}' is already used");
        var parent = n.Parent is null ? null : Need(p, n.Parent);
        // a new node holds nothing yet (what goes inside it is added after it)
        if (WhyNot(p, parent, n, holds: false) is { } why) throw Err(why);
        if (parent is not null) n = n with { X = null, Y = null, W = null, Locked = false };
        CheckNode(p, n);
        return CommandResult.Success(p with { Nodes = InsertAt(p.Nodes, n, Index) }, n.Id);
    }
}

public sealed record RemoveNode : Command
{
    public required string Id { get; init; }
    protected override string Describe() => "Delete";

    protected override CommandResult Run(Project p)
    {
        Need(p, Id);
        var gone = p.Descendants(Id).Select(d => d.Id).Append(Id).ToHashSet();
        return CommandResult.Success(p with
        {
            // a deleted node is no longer a node of any cluster
            Nodes = WithoutMembers(p.Nodes.RemoveAll(n => gone.Contains(n.Id)), gone),
            Links = p.Links.RemoveAll(c => gone.Contains(c.A.Node) || gone.Contains(c.B.Node)),
        });
    }
}

public sealed record MoveNode : Command
{
    public required string Id { get; init; }
    public double X { get; init; }
    public double Y { get; init; }
    protected override string Describe() => "Move";

    protected override CommandResult Run(Project p)
    {
        var n = Need(p, Id);
        if (n.Parent is not null) throw Err($"'{Id}' is inside '{n.Parent}'; only top-level nodes have positions");
        if (!double.IsFinite(X) || !double.IsFinite(Y)) throw Err("position must be finite");
        if (Locks.IsPinned(n) && (n.X != X || n.Y != Y)) throw Err($"{Locks.NameOf(p, n)} is locked; unlock it to move it");
        return CommandResult.Success(Replace(p, n, n with { X = X, Y = Y }));
    }
}

public sealed record SetNodeProps : Command
{
    public required string Id { get; init; }
    /// <summary>Properties to change (JSON names). null removes an optional property.</summary>
    public required JsonObject Props { get; init; }
    protected override string Describe() => "Edit properties";

    /// <summary>Properties that are never drawn: a patch of only these keeps the rest of the node as it is (same lists), so the
    /// layout cache keeps the card's drawing and the routes (tags for many rows at once from the inventory, a lock).</summary>
    private static readonly HashSet<string> InfoOnly = ["notes", "url", "tags", "locked"];

    private static Node WithInfo(Node n, JsonObject props)
    {
        foreach (var (k, v) in props)
            n = k switch
            {
                "notes" => n with { Notes = v?.GetValue<string>() },
                "url" => n with { Url = v?.GetValue<string>() },
                "locked" => n with { Locked = v?.GetValue<bool>() ?? false },
                _ => n with { Tags = v is null ? null : [.. v.AsArray().Select(t => t?.GetValue<string>() ?? throw Err("a tag can't be empty"))] },
            };
        return n;
    }

    protected override CommandResult Run(Project p)
    {
        var n = Need(p, Id);
        var updated = Props.Count > 0 && Props.All(kv => InfoOnly.Contains(kv.Key)) ? WithInfo(n, Props) : Patched(n, Props);
        if (n.Parent is not null && (updated.X is not null || updated.Y is not null || updated.Locked))
            updated = updated with { X = null, Y = null, Locked = false };
        if (Locks.IsPinned(n) && Locks.IsLocked(updated) && (updated.X != n.X || updated.Y != n.Y))
            throw Err($"{Locks.NameOf(p, n)} is locked; unlock it to move it");
        CheckNode(p, updated);
        // ports removed by the patch take their cables with them (other links stay, on the card)
        var p2 = Replace(p, n, updated);
        if (PortsOf(n) is { } before && PortsOf(updated) is { } after)
        {
            var removed = before.Select(x => x.Id).Except(after.Select(x => x.Id)).ToList();
            foreach (var port in removed) p2 = Unplug(p2, Id, port);
        }
        return CommandResult.Success(p2);
    }
}

public sealed record ReparentNode : Command
{
    public required string Id { get; init; }
    /// <summary>New container, or null for top level (needs X/Y).</summary>
    public string? Parent { get; init; }
    public int? Index { get; init; }
    public double? X { get; init; }
    public double? Y { get; init; }
    protected override string Describe() => "Move into";

    protected override CommandResult Run(Project p)
    {
        var n = Need(p, Id);
        var parent = Parent is null ? null : Need(p, Parent);
        if (Parent is not null && (Parent == Id || p.Descendants(Id).Any(d => d.Id == Parent)))
            throw Err("can't move a node into itself");
        if (WhyNot(p, parent, n) is { } why) throw Err(why);
        var moved = parent is null ? n with { Parent = null, X = X ?? n.X ?? 0, Y = Y ?? n.Y ?? 0 }
                                   : n with { Parent = Parent, X = null, Y = null, W = null, Locked = false };
        return CommandResult.Success(p with { Nodes = InsertAt(p.Nodes.Remove(n), moved, Index) });
    }
}

public sealed record ReorderNode : Command
{
    public required string Id { get; init; }
    public required int Index { get; init; }
    protected override string Describe() => "Reorder";

    protected override CommandResult Run(Project p)
    {
        var n = Need(p, Id);
        return CommandResult.Success(p with { Nodes = InsertAt(p.Nodes.Remove(n), n, Index) });
    }
}

/// <summary>
/// Change what a device, item or area is, with a built-in template (<see cref="Templates.TemplateSet.BuiltIn"/>): a device takes the
/// template's role, type, port row, hidden sections and (unless the user picked their own) icons, and remembers the template;
/// an item its type and icons; an area (a place) its kind of place and border. Name, size, addresses, ports and their cables,
/// children and notes stay. Refuses a template of another node kind.
/// </summary>
public sealed record ApplyTemplate : Command
{
    public required string Id { get; init; }
    /// <summary>Template id ("sbc", "nas", "docker", "pool"…).</summary>
    public required string Template { get; init; }
    protected override string Describe() => "Change type";

    protected override CommandResult Run(Project p)
    {
        var n = Need(p, Id);
        var t = Templates.TemplateSet.BuiltIn.Find(Template) ?? throw Err($"no template '{Template}'");
        if (n is not (DeviceNode or ItemNode or AreaNode)) throw Err($"a {n.Kind} has no type to change");
        var updated = t.Apply(n) ?? throw Err($"the template '{Template}' makes another kind of node ({t.Kind}) than '{Id}' ({n.Kind})");
        CheckNode(p, updated);
        return CommandResult.Success(Replace(p, n, updated));
    }
}

public sealed record AddPort : Command
{
    public required string Node { get; init; }
    /// <summary>Empty id = generated from the label.</summary>
    public required Port Port { get; init; }
    public int? Index { get; init; }
    protected override string Describe() => "Add port";

    protected override CommandResult Run(Project p)
    {
        var n = Need(p, Node);
        var ports = PortsOf(n) ?? throw Err($"'{Node}' ({n.Kind}) has no ports");
        var port = string.IsNullOrEmpty(Port.Id) ? Port with { Id = Ids.NewPortId(ports, Port.Label ?? "port") } : Port;
        if (ports.Any(x => x.Id == port.Id)) throw Err($"'{Node}' already has a port '{port.Id}'");
        var list = Index is { } i && i >= 0 && i < ports.Count ? ports.Insert(i, port) : ports.Add(port);
        CheckPorts(p, list);
        return CommandResult.Success(Replace(p, n, WithPorts(n, list)), port.Id);
    }
}

public sealed record SetPort : Command
{
    public required string Node { get; init; }
    public required string Port { get; init; }
    public required JsonObject Props { get; init; }
    /// <summary>When the networks change, give the port at the other end of its cable the same ones.</summary>
    public bool SyncPeer { get; init; }
    protected override string Describe() => "Edit port";

    protected override CommandResult Run(Project p)
    {
        var n = Need(p, Node);
        var ports = PortsOf(n) ?? throw Err($"'{Node}' has no ports");
        var old = ports.Find(x => x.Id == Port) ?? throw Err($"'{Node}' has no port '{Port}'");
        if (Props.ContainsKey("id")) throw Err("a port's id can't be changed");
        var updated = ProjectJson.PortFromJson(ProjectJson.Merge(ProjectJson.ToJsonObject(old), Props));
        var list = ports.Replace(old, updated);
        CheckPorts(p, list);
        p = Replace(p, n, WithPorts(n, list));
        if (SyncPeer && (Props.ContainsKey("untagged") || Props.ContainsKey("tagged")))
            p = CopyNetworks(p, updated, p.LinkAt(Node, Port)?.Other(Node, Port));
        return CommandResult.Success(p);
    }

    /// <summary>Gives the port <paramref name="to"/> the networks of <paramref name="from"/>.</summary>
    internal static Project CopyNetworks(Project p, Port from, PortRef? to)
    {
        if (to is null || p.Find(to.Node) is not { } peer || PortsOf(peer) is not { } peerPorts) return p;
        if (peerPorts.Find(x => x.Id == to.Port) is not { } pp) return p;
        if (pp.Untagged == from.Untagged && pp.Tagged.SequenceEqual(from.Tagged)) return p;
        return Replace(p, peer, WithPorts(peer, peerPorts.Replace(pp, pp with { Untagged = from.Untagged, Tagged = from.Tagged })));
    }
}

public sealed record RemovePort : Command
{
    public required string Node { get; init; }
    public required string Port { get; init; }
    protected override string Describe() => "Delete port";

    protected override CommandResult Run(Project p)
    {
        var n = Need(p, Node);
        var ports = PortsOf(n) ?? throw Err($"'{Node}' has no ports");
        var old = ports.Find(x => x.Id == Port) ?? throw Err($"'{Node}' has no port '{Port}'");
        return CommandResult.Success(Unplug(Replace(p, n, WithPorts(n, ports.Remove(old))), Node, Port));
    }
}

/// <summary>
/// Adds a link. A cable needs a free port at both ends (on a device or the internet node). Other kinds end on any box (device,
/// internet, zone, item); a port is optional, but one that is named must exist and be free.
/// </summary>
public sealed record Connect : Command
{
    /// <summary>Empty id = generated.</summary>
    public required Link Link { get; init; }
    /// <summary>When only one end has networks set, give the other end the same ones.</summary>
    public bool ShareNetworks { get; init; }
    protected override string Describe() => "Connect";

    protected override CommandResult Run(Project p)
    {
        var c = string.IsNullOrEmpty(Link.Id) ? Link with { Id = Ids.NewNodeId(p, $"{Link.A.Node}-{Link.B.Node}") } : Link;
        if (!Ids.IsValid(c.Id)) throw Err($"invalid link id '{c.Id}'");
        if (p.HasId(c.Id)) throw Err($"id '{c.Id}' is already used");
        CheckLink(p, c);
        p = p with { Links = p.Links.Add(c) };
        if (ShareNetworks && PortOf(p, c.A) is { } pa && PortOf(p, c.B) is { } pb)
        {
            static bool Set(Port x) => x.Untagged is not null || x.Tagged.Count > 0;
            if (Set(pa) && !Set(pb)) p = SetPort.CopyNetworks(p, pa, c.B);
            else if (Set(pb) && !Set(pa)) p = SetPort.CopyNetworks(p, pb, c.A);
        }
        return CommandResult.Success(p, c.Id);
    }
}

public sealed record Disconnect : Command
{
    public required string Id { get; init; }
    protected override string Describe() => "Delete link";

    protected override CommandResult Run(Project p)
    {
        var c = p.FindLink(Id) ?? throw Err($"no link '{Id}'");
        return CommandResult.Success(p with { Links = p.Links.Remove(c) });
    }
}

/// <summary>Changes a link's kind, speed, label or network. Its ends change with <see cref="MoveLinkEnd"/>.</summary>
public sealed record SetLink : Command
{
    public required string Id { get; init; }
    /// <summary>kind, speed, label, vlan (JSON names; null removes one).</summary>
    public required JsonObject Props { get; init; }
    protected override string Describe() => "Edit link";

    protected override CommandResult Run(Project p)
    {
        var c = p.FindLink(Id) ?? throw Err($"no link '{Id}'");
        foreach (var k in Props.Select(kv => kv.Key))
            if (k is "id" or "a" or "b") throw Err($"'{k}' can't be changed here; use moveLinkEnd to plug an end in elsewhere");
        var updated = ProjectJson.LinkFromJson(ProjectJson.Merge(ProjectJson.ToJsonObject(c), Props));
        // another kind: the link type was the console link's look, so it goes with it
        if (updated.Kind != LinkKind.Console && !Props.ContainsKey("type")) updated = updated with { Type = null };
        CheckLink(p, updated);
        return CommandResult.Success(p with { Links = p.Links.Replace(c, updated) });
    }
}

/// <summary>Stores a link's route: waypoints and where each end touches its card. All left out = routed automatically again.</summary>
public sealed record SetLinkRoute : Command
{
    public required string Id { get; init; }
    public ImmutableList<Pt> Waypoints { get; init; } = [];
    /// <summary>Where each end touches its card. Leave all out (and no waypoints) to reset the route.</summary>
    public PortSide? SideA { get; init; }
    public double? AtA { get; init; }
    public PortSide? SideB { get; init; }
    public double? AtB { get; init; }
    protected override string Describe() => Waypoints.IsEmpty && SideA is null && SideB is null && AtA is null && AtB is null ? "Reset route" : "Route link";

    protected override CommandResult Run(Project p)
    {
        var c = p.FindLink(Id) ?? throw Err($"no link '{Id}'");
        var updated = c with
        {
            Waypoints = Waypoints,
            A = c.A with { Side = SideA, At = AtA },
            B = c.B with { Side = SideB, At = AtB },
        };
        return CommandResult.Success(p with { Links = p.Links.Replace(c, updated) });
    }
}

/// <summary>Moves a link's label along its line: <see cref="At"/> is the share of the route from end a (0–1); null puts it back
/// where the router places it.</summary>
public sealed record MoveLinkLabel : Command
{
    public required string Id { get; init; }
    public double? At { get; init; }
    protected override string Describe() => At is null ? "Reset label position" : "Move label";

    protected override CommandResult Run(Project p)
    {
        var c = p.FindLink(Id) ?? throw Err($"no link '{Id}'");
        var at = At is { } v ? Math.Round(Math.Clamp(v, 0, 1), 4) : (double?)null;
        return CommandResult.Success(p with { Links = p.Links.Replace(c, c with { LabelAt = at }) });
    }
}

/// <summary>
/// Plugs one end of a link in elsewhere: another port, another card or chip. The same checks as <see cref="Connect"/>; kind,
/// speed, label and network stay, the route goes back to automatic. A cable's new port without networks gets the old port's.
/// </summary>
public sealed record MoveLinkEnd : Command
{
    public required string Id { get; init; }
    /// <summary>"a" or "b".</summary>
    public required string End { get; init; }
    public required PortRef To { get; init; }
    protected override string Describe() => "Re-plug link";

    protected override CommandResult Run(Project p)
    {
        var c = p.FindLink(Id) ?? throw Err($"no link '{Id}'");
        var isA = End switch { "a" or "A" => true, "b" or "B" => false, _ => throw Err("end must be a or b") };
        var to = To with { Side = null, At = null };
        var old = isA ? c.A : c.B;
        if (old.Node == to.Node && old.Port == to.Port) return CommandResult.Success(p);
        var updated = (isA ? c with { A = to } : c with { B = to }) with { Waypoints = [] };
        updated = updated with { A = updated.A with { Side = null, At = null }, B = updated.B with { Side = null, At = null } };
        CheckLink(p, updated);
        var moved = p with { Links = p.Links.Replace(c, updated) };
        // the cable keeps its networks: a new port without any takes the old port's
        if (PortOf(p, old) is { } was && PortOf(moved, to) is { Untagged: null, Tagged.Count: 0 } && (was.Untagged is not null || was.Tagged.Count > 0))
            moved = SetPort.CopyNetworks(moved, was, to);
        return CommandResult.Success(moved);
    }
}

/// <summary>Swaps a link's ends (a flow's arrow and a power link's direction turn round); the route stays.</summary>
public sealed record ReverseLink : Command
{
    public required string Id { get; init; }
    protected override string Describe() => "Reverse link";

    protected override CommandResult Run(Project p)
    {
        var c = p.FindLink(Id) ?? throw Err($"no link '{Id}'");
        return CommandResult.Success(p with { Links = p.Links.Replace(c, c with { A = c.B, B = c.A, Waypoints = c.Waypoints.Reverse() }) });
    }
}

/// <summary>Which link kinds and link types are not drawn (on the canvas and in exports).</summary>
public sealed record SetLayers : Command
{
    public ImmutableList<LinkKind> Hidden { get; init; } = [];
    /// <summary>Keys of the link types that are not drawn; null leaves them as they are.</summary>
    public ImmutableList<string>? HiddenTypes { get; init; }
    protected override string Describe() => "Show or hide layers";

    protected override CommandResult Run(Project p)
    {
        var hidden = Hidden.Distinct().OrderBy(k => k).ToImmutableList();
        p = p with { HiddenLayers = hidden.IsEmpty ? null : hidden };
        if (HiddenTypes is { } types)
        {
            var known = p.LinkTypes.Select(t => t.Id).Where(types.Contains).ToImmutableList();
            p = p with { HiddenLinkTypes = known.IsEmpty ? null : known };
        }
        return CommandResult.Success(p);
    }
}

/// <summary>Adds a link type to the project (<see cref="Project.LinkTypes"/>).</summary>
public sealed record AddLinkType : Command
{
    public required LinkType LinkType { get; init; }
    public int? Index { get; init; }
    protected override string Describe() => "Add link type";

    protected override CommandResult Run(Project p)
    {
        if (LinkType.Problem() is { } wrong) throw Err(wrong);
        if (p.FindLinkType(LinkType.Id) is not null) throw Err($"link type '{LinkType.Id}' exists");
        var t = LinkType with { Name = LinkType.Name.Trim() };
        var list = Index is { } i && i >= 0 && i < p.LinkTypes.Count ? p.LinkTypes.Insert(i, t) : p.LinkTypes.Add(t);
        return CommandResult.Success(p with { LinkTypes = list }, t.Id);
    }
}

/// <summary>Changes a link type's name or look; its links follow. Its key stays.</summary>
public sealed record SetLinkType : Command
{
    public required string Id { get; init; }
    /// <summary>name, color, pattern, width, start, end (JSON names).</summary>
    public required JsonObject Props { get; init; }
    protected override string Describe() => "Edit link type";

    protected override CommandResult Run(Project p)
    {
        var t = p.FindLinkType(Id) ?? throw Err($"no link type '{Id}'");
        if (Props.ContainsKey("id")) throw Err("a link type's key can't be changed");
        var updated = ProjectJson.LinkTypeFromJson(ProjectJson.Merge(ProjectJson.ToJsonObject(t), Props));
        if (updated.Problem() is { } wrong) throw Err(wrong);
        return CommandResult.Success(p with { LinkTypes = p.LinkTypes.Replace(t, updated with { Name = updated.Name.Trim() }) });
    }
}

/// <summary>Removes a link type. Its links stay, as plain console links.</summary>
public sealed record RemoveLinkType : Command
{
    public required string Id { get; init; }
    protected override string Describe() => "Delete link type";

    protected override CommandResult Run(Project p)
    {
        var t = p.FindLinkType(Id) ?? throw Err($"no link type '{Id}'");
        var hidden = p.HiddenLinkTypes?.Remove(Id);
        return CommandResult.Success(p with
        {
            LinkTypes = p.LinkTypes.Remove(t),
            HiddenLinkTypes = hidden is { IsEmpty: false } ? hidden : null,
            Links = [.. p.Links.Select(l => l.Type == Id ? l with { Type = null } : l)],
        });
    }
}

/// <summary>Adds a port type to the project (<see cref="Project.PortTypes"/>).</summary>
public sealed record AddPortType : Command
{
    public required CustomPortType PortType { get; init; }
    public int? Index { get; init; }
    protected override string Describe() => "Add port type";

    protected override CommandResult Run(Project p)
    {
        if (PortType.Problem() is { } wrong) throw Err(wrong);
        if (p.FindPortType(PortType.Id) is not null) throw Err($"port type '{PortType.Id}' exists");
        var t = PortType with { Name = PortType.Name.Trim() };
        var list = Index is { } i && i >= 0 && i < p.PortTypes.Count ? p.PortTypes.Insert(i, t) : p.PortTypes.Add(t);
        return CommandResult.Success(p with { PortTypes = list }, t.Id);
    }
}

/// <summary>Changes a port type's name, width, picture or link; its ports follow. Its key stays.</summary>
public sealed record SetPortType : Command
{
    public required string Id { get; init; }
    /// <summary>name, width, svg, link (JSON names).</summary>
    public required JsonObject Props { get; init; }
    protected override string Describe() => "Edit port type";

    protected override CommandResult Run(Project p)
    {
        var t = p.FindPortType(Id) ?? throw Err($"no port type '{Id}'");
        if (Props.ContainsKey("id")) throw Err("a port type's key can't be changed");
        var updated = ProjectJson.PortTypeFromJson(ProjectJson.Merge(ProjectJson.ToJsonObject(t), Props));
        if (updated.Problem() is { } wrong) throw Err(wrong);
        return CommandResult.Success(p with { PortTypes = p.PortTypes.Replace(t, updated with { Name = updated.Name.Trim() }) });
    }
}

/// <summary>Removes a port type. Its ports stay, drawn as their plain type (other); their links stay too.</summary>
public sealed record RemovePortType : Command
{
    public required string Id { get; init; }
    protected override string Describe() => "Delete port type";

    protected override CommandResult Run(Project p)
    {
        var t = p.FindPortType(Id) ?? throw Err($"no port type '{Id}'");
        var nodes = p.Nodes.Select(n => PortsOf(n) is { } ports && ports.Any(x => x.CustomType == Id)
            ? WithPorts(n, [.. ports.Select(x => x.CustomType == Id ? x with { CustomType = null } : x)])
            : n);
        return CommandResult.Success(p with { PortTypes = p.PortTypes.Remove(t), Nodes = [.. nodes] });
    }
}

public sealed record AddVlan : Command
{
    public required Vlan Vlan { get; init; }
    public int? Index { get; init; }
    protected override string Describe() => "Add network";

    protected override CommandResult Run(Project p)
    {
        if (!Ids.IsValid(Vlan.Id)) throw Err($"invalid VLAN key '{Vlan.Id}'");
        if (p.FindVlan(Vlan.Id) is not null) throw Err($"VLAN '{Vlan.Id}' exists");
        if (p.HasId(Vlan.Id)) throw Err($"id '{Vlan.Id}' is already used by a node or link");
        var list = Index is { } i && i >= 0 && i < p.Vlans.Count ? p.Vlans.Insert(i, Vlan) : p.Vlans.Add(Vlan);
        return CommandResult.Success(p with { Vlans = list }, Vlan.Id);
    }
}

public sealed record SetVlan : Command
{
    public required string Id { get; init; }
    public required JsonObject Props { get; init; }
    protected override string Describe() => "Edit network";

    protected override CommandResult Run(Project p)
    {
        var v = NeedVlan(p, Id);
        if (Props.ContainsKey("id")) throw Err("a VLAN's key can't be changed");
        var updated = ProjectJson.VlanFromJson(ProjectJson.Merge(ProjectJson.ToJsonObject(v), Props));
        p = p with { Vlans = p.Vlans.Replace(v, updated) };
        // no longer an overlay: nothing is a member of it any more
        if (v.Overlay && !updated.Overlay)
            p = p with
            {
                Nodes = [.. p.Nodes.Select(n => n switch
                {
                    DeviceNode d when d.Overlays?.Contains(Id) == true => d with { Overlays = Leave(d.Overlays, Id) },
                    ItemNode i when i.Overlays?.Contains(Id) == true => i with { Overlays = Leave(i.Overlays, Id) },
                    _ => n,
                })],
            };
        return CommandResult.Success(p);
    }
}

/// <summary>Removes a VLAN and every reference to it (ports, devices, items, zones, SSIDs, links).</summary>
public sealed record RemoveVlan : Command
{
    public required string Id { get; init; }
    protected override string Describe() => "Delete network";

    protected override CommandResult Run(Project p)
    {
        var v = NeedVlan(p, Id);
        string? Drop(string? x) => x == Id ? null : x;
        Port Clean(Port port) => port with { Untagged = Drop(port.Untagged), Tagged = port.Tagged.Remove(Id) };
        Node Strip(Node n) => n switch
        {
            DeviceNode d => d with
            {
                Vlan = Drop(d.Vlan),
                Ports = [.. d.Ports.Select(Clean)],
                Ssids = [.. d.Ssids.Select(s => s with { Vlan = Drop(s.Vlan), Vlans = s.Vlans.Remove(Id) })],
                Overlays = Leave(d.Overlays, Id),
            },
            InternetNode i => i with { Ports = [.. i.Ports.Select(Clean)] },
            ZoneNode z => z with { Vlan = Drop(z.Vlan) },
            ItemNode i => i with { Vlan = Drop(i.Vlan), Overlays = Leave(i.Overlays, Id) },
            _ => n,
        };
        return CommandResult.Success(p with
        {
            Vlans = p.Vlans.Remove(v),
            Nodes = [.. p.Nodes.Select(Strip)],
            Links = [.. p.Links.Select(l => l.Vlan == Id ? l with { Vlan = null } : l)],
        });
    }
}

public sealed record SetMeta : Command
{
    public required JsonObject Props { get; init; }
    protected override string Describe() => "Edit project";

    protected override CommandResult Run(Project p) =>
        CommandResult.Success(p with { Meta = ProjectJson.MetaFromJson(ProjectJson.Merge(ProjectJson.ToJsonObject(p.Meta), Props)).Migrated() });
}

public sealed record SetRedaction : Command
{
    public required JsonObject Props { get; init; }
    protected override string Describe() => "Edit redaction";

    protected override CommandResult Run(Project p) =>
        CommandResult.Success(p with { Redaction = ProjectJson.RedactionFromJson(ProjectJson.Merge(ProjectJson.ToJsonObject(p.Redaction), Props)) });
}

public sealed record AddIcon : Command
{
    public required string Name { get; init; }
    public required string Svg { get; init; }
    protected override string Describe() => "Add icon";

    protected override CommandResult Run(Project p)
    {
        if (!Ids.IsValid(Name)) throw Err($"invalid icon name '{Name}'");
        // project icons are looked up first: one with a built-in name would replace that icon everywhere
        if (IconStore.BundledSvg(Name) is not null) throw Err($"'{Name}' is a built-in icon");
        if (!Svg.Contains("<svg", StringComparison.OrdinalIgnoreCase)) throw Err("icon is not an SVG");
        if (Svg.Length > 512 * 1024) throw Err("icon is larger than 512 KB");
        return CommandResult.Success(p with { Icons = p.Icons.SetItem(Name, Svg) });
    }
}

/// <summary>
/// Remove an embedded icon and every use of it (cards, hardware tiles, services, rows): a name left behind would be
/// downloaded again from the icon collection on the next open, or show the placeholder.
/// </summary>
public sealed record RemoveIcon : Command
{
    public required string Name { get; init; }
    protected override string Describe() => "Remove icon";

    protected override CommandResult Run(Project p)
    {
        if (!p.Icons.ContainsKey(Name)) throw Err($"no icon '{Name}' in the project");
        var nodes = p.Nodes.Select(n => n switch
        {
            DeviceNode d when d.Icons.Contains(Name) || d.Hardware.Any(h => h.Icon == Name) || d.Services.Any(s => s.Icon == Name) =>
                d with
                {
                    Icons = d.Icons.Remove(Name),
                    Hardware = [.. d.Hardware.Select(h => h.Icon == Name ? h with { Icon = null } : h)],
                    Services = [.. d.Services.Select(s => s.Icon == Name ? s with { Icon = null } : s)],
                },
            ItemNode i when i.Icons.Contains(Name) || i.Rows.Any(r => r.Icon == Name) =>
                i with { Icons = i.Icons.Remove(Name), Rows = [.. i.Rows.Select(r => r.Icon == Name ? r with { Icon = null } : r)] },
            _ => n,
        }).ToImmutableList();
        return CommandResult.Success(p with { Icons = p.Icons.Remove(Name), Nodes = nodes });
    }
}

/// <summary>Replace theme colours ("#rrggbb"); a null value resets that colour to the theme's own.</summary>
public sealed record SetThemeColors : Command
{
    public required JsonObject Colors { get; init; }
    /// <summary>Remove every override first.</summary>
    public bool ResetAll { get; init; }
    protected override string Describe() => ResetAll ? "Reset colours" : "Change colours";

    protected override CommandResult Run(Project p)
    {
        var colors = ResetAll ? ImmutableDictionary<string, string>.Empty : p.ThemeColors;
        foreach (var (k, v) in Colors)
        {
            if (!Themes.Theme.ColorKeys.Contains(k)) throw Err($"unknown theme colour '{k}'");
            if (v is null) { colors = colors.Remove(k); continue; }
            var s = v.GetValue<string>();
            if (!Themes.Theme.IsColor(s)) throw Err($"'{s}' is not a colour (use #rrggbb)");
            colors = colors.SetItem(k, s.ToLowerInvariant());
        }
        return CommandResult.Success(p with { ThemeColors = colors });
    }
}

/// <summary>Several commands as one step: all apply or none.</summary>
public sealed record Batch : Command
{
    public ImmutableList<Command> Commands { get; init; } = [];
    public string? Name { get; init; }

    /// <summary>The values for {0}, {1}… in <see cref="Name"/>, e.g. the name of the cluster whose nodes changed.</summary>
    public ImmutableList<string> NameArgs { get; init; } = [];

    protected override string Describe() => Name ?? (Commands.Count == 1 ? Commands[0].Label : "Several changes");
    public override ImmutableList<string> LabelArgs => Name is not null ? NameArgs : Commands.Count == 1 ? Commands[0].LabelArgs : [];

    protected override CommandResult Run(Project p)
    {
        var created = new List<string>();
        for (var i = 0; i < Commands.Count; i++)
        {
            var r = Commands[i].Apply(p);
            if (!r.Ok) return CommandResult.Fail(Commands.Count == 1 ? r.Error! : $"step {i + 1} ({Commands[i].Label}): {r.Error}");
            p = r.Project!;
            created.AddRange(r.Created);
        }
        return CommandResult.Success(p, [.. created]);
    }
}
