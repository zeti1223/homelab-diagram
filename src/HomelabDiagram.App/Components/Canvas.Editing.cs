using System.Text.Json.Nodes;
using HomelabDiagram.App.Services;
using HomelabDiagram.Core.Commands;
using HomelabDiagram.Core.Layout;
using HomelabDiagram.Core.Model;
using HomelabDiagram.Core.Rendering;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;

namespace HomelabDiagram.App.Components;

/// <summary>Editing on the canvas: box select, rename in place, context menu, clipboard, resize handles.</summary>
public partial class Canvas
{
    // ================================================================ box select

    [JSInvokable]
    public void OnBoxSelect(double x0, double y0, double x1, double y1, bool add)
    {
        var box = new Rect(x0, y0, x1 - x0, y1 - y0);
        // areas only when fully inside the box (they are big and would always be hit); never what is locked
        var hits = State.Layout.Nodes.Values
            .Where(n => !IsLocked(n) && (n.Node is AreaNode ? Contains(box, n.Bounds) : box.Intersects(n.Bounds)))
            .Select(n => n.Node.Id);
        var set = add ? new HashSet<string>(State.Selection.Nodes) : [];
        set.UnionWith(hits);
        State.Select(new Selection(set, null));
    }

    private static bool Contains(Rect outer, Rect inner) =>
        inner.X >= outer.X && inner.Y >= outer.Y && inner.Right <= outer.Right && inner.Bottom <= outer.Bottom;

    // ================================================================ rename in place

    private sealed record RenameState(string? NodeId, string? CableId, string Text, double Left, double Top, double Width, bool Multiline);
    private RenameState? _rename;
    private ElementReference _renameInput;
    private bool _focusRename;

    [JSInvokable]
    public Task OnDoubleClick(double x, double y, string? cableId, string? handle)
    {
        if (State.ReadOnly) return Task.CompletedTask;
        // a double-click on a corner of the selected cable removes it
        if (CornerHandle(handle) is { } k)
        {
            if (State.Selection.Cable is { } sel) RemoveCorner(sel, k);
            return Task.CompletedTask;
        }
        return cableId is not null ? StartRenameCable(cableId) : StartRenameAt(new Pt(x, y));
    }

    private async Task StartRenameAt(Pt p)
    {
        var node = NodeAt(p);
        if (node is null) return;
        var id = RegionAt(node, p)?.Id ?? node.Node.Id;
        await StartRename(id);
    }

    public async Task StartRename(string id)
    {
        var n = State.Project.Find(id);
        if (n is null || State.RectOf(id) is not { } r) return;
        var text = NameOf(n);
        if (text is null) return;
        var pos = await Js.Invoke<LocalPoint>("toLocal", r.X, r.Y);
        var bodyTop = n is DeviceNode ? 0 : 0;
        State.SelectNode(id);
        _renameValue = null;   // not the text typed into the last rename
        // inside the canvas, also for a card at its edge (e.g. a new one beside the last of its row)
        var width = Math.Min(Math.Max(220, r.W * pos.K), Math.Max(220, pos.W - 16));
        var left = Math.Max(8, Math.Min(pos.X, pos.W - width - 8));
        var top = Math.Max(8, Math.Min(pos.Y + bodyTop, pos.H - (n is NoteNode ? 104 : 44)));
        _rename = new RenameState(id, null, text, left, top, width, n is NoteNode);
        _focusRename = true;
        StateHasChanged();
    }

    private async Task StartRenameCable(string id)
    {
        var rc = State.Layout.Links.FirstOrDefault(c => c.Link.Id == id);
        if (rc is null) return;
        var mid = rc.Points[rc.Points.Count / 2];
        var pos = await Js.Invoke<LocalPoint>("toLocal", mid.X, mid.Y);
        State.SelectCable(id);
        _renameValue = null;
        _rename = new RenameState(null, id, rc.Link.Label ?? "", pos.X - 110, pos.Y - 18, 220, false);
        _focusRename = true;
        StateHasChanged();
    }

    /// <summary>A point inside the canvas element, the zoom, and the canvas size.</summary>
    private sealed record LocalPoint(double X, double Y, double K, double W = 0, double H = 0);

    /// <summary>The text a double-click edits, or null when the node has none.</summary>
    private string? NameOf(Node n) => n switch
    {
        DeviceNode d => d.Name,
        ItemNode i => i.Name,
        ZoneNode z => z.Name,
        GroupNode g => g.Name,
        AreaNode a => a.Name,
        NoteNode t => t.Text,
        InternetNode i => i.Name,
        VlanTableNode v => v.Title,
        LegendNode l => l.Title,
        TitleNode => State.Project.Meta.Title,
        _ => null,
    };

    private Command? RenameCommand(Node n, string text)
    {
        if (n is TitleNode) return new SetMeta { Props = new JsonObject { ["title"] = text } };
        var key = n switch { NoteNode => "text", VlanTableNode or LegendNode => "title", _ => "name" };
        return new SetNodeProps { Id = n.Id, Props = new JsonObject { [key] = text } };
    }

    private void CommitRename(string? value)
    {
        var r = _rename;
        _rename = null;
        if (r is null || value is null) { StateHasChanged(); return; }
        var text = r.Multiline ? value.TrimEnd() : value.Trim();
        if (r.CableId is not null)
            State.Dispatch(new SetLink { Id = r.CableId, Props = new JsonObject { ["label"] = text.Length == 0 ? null : text } });
        else if (r.NodeId is not null && State.Project.Find(r.NodeId) is { } n && text.Length > 0 && text != r.Text && RenameCommand(n, text) is { } cmd)
            State.Dispatch(cmd);
        StateHasChanged();
    }

    private void RenameKey(KeyboardEventArgs e, string? current)
    {
        if (e.Key == "Escape") { _rename = null; StateHasChanged(); }
        else if (e.Key == "Enter" && (!(_rename?.Multiline ?? false) || e.CtrlKey || e.MetaKey)) CommitRename(current);
    }

    private string? _renameValue;

    // ================================================================ context menu

    private sealed record MenuItem(string Label, string? Shortcut, Func<Task> Run, bool Danger = false, bool Disabled = false, bool Default = false);
    /// <summary>An open menu: items (null = separator) and an optional heading. The default item takes the focus.</summary>
    private sealed record MenuState(double X, double Y, IReadOnlyList<MenuItem?> Items, string? Head = null);
    private MenuState? _menu;
    private ElementReference _menuEl;
    private bool _focusMenu;

    [JSInvokable]
    public void OnContextMenu(double x, double y, double lx, double ly, string? cableId, string? handle)
    {
        if (State.ReadOnly) return;
        var p = new Pt(x, y);
        var items = new List<MenuItem?>();
        string? head = null;
        if (CornerHandle(handle) is { } k && State.Selection.Cable is { } sel && State.Project.FindLink(sel) is { } routed)
        {
            // a corner of the selected cable: it gets selected, and the menu is about it
            SelectCorner(sel, k);
            items.Add(new(L["Remove corner"], "Del", () => { RemoveCorner(sel, k); return Task.CompletedTask; }, Disabled: !CanRemoveCorner(sel, k)));
            items.Add(new(L["Reset route"], null, () => Run(Connections.ResetRoute(State.Project, routed)), Disabled: !Connections.HasHandRoute(State.Project, routed)));
        }
        else if (cableId is not null && State.Project.FindLink(cableId) is { } cable)
        {
            State.SelectCable(cableId);
            items.Add(new(L["Edit label"], null, () => StartRenameCable(cableId)));
            items.Add(new(L["Add bend here"], null, () => AddBend(cableId, p)));
            items.Add(new(L["Reset route"], null, () => Run(Connections.ResetRoute(State.Project, cable)), Disabled: !Connections.HasHandRoute(State.Project, cable)));
            items.Add(new(L["Reset label position"], null, () => ResetLabel(cableId), Disabled: !LabelMoved(cableId)));
            if (cable.Kind is LinkKind.Flow or LinkKind.Power)
                items.Add(new(L["Reverse direction"], null, () => Run(new ReverseLink { Id = cableId })));
            items.Add(null);
            items.Add(new(cable.Kind == LinkKind.Cable ? L["Delete cable"] : L["Delete link"], "Del", () => Run(new Disconnect { Id = cableId }), Danger: true));
        }
        else if (PortAt(p) is { } port)
            head = PortMenu(port, items);
        else if (NodeAt(p) is { } node)
        {
            var id = RegionAt(node, p)?.Id ?? node.Node.Id;
            if (!State.Selection.Nodes.Contains(id)) State.SelectNode(id);
            var n = State.Project.Find(id)!;
            var many = State.Selection.Nodes.Count > 1;
            if (!many && NameOf(n) is not null) items.Add(new(L["Rename"], "F2", () => StartRename(id)));
            items.Add(new(L["Duplicate"], "Ctrl+D", () => { Duplicate(); return Task.CompletedTask; }));
            items.Add(new(L["Copy"], "Ctrl+C", CopyAsync));
            items.Add(new(L["Paste"], "Ctrl+V", () => PasteAsync(null)));
            if (!many && Command.IsLinkEnd(n))
                items.Add(new(L["Connect to…"], null, () => { State.StartConnect(n.Id); return Task.CompletedTask; }));
            if (!many && n is DeviceNode d)
                items.Add(new(L["Add port"], null, () => Run(new AddPort { Node = d.Id, Port = new Port { Id = Ids.NewPortId(d.Ports, $"port{d.Ports.Count + 1}"), Label = (d.Ports.Count + 1).ToString() } })));
            // what suits the host: a container (CT) on a server, a Docker container on a NAS, a Pi, a router…
            if (!many && n is DeviceNode or ZoneNode or GroupNode)
                items.Add(new(L["Add container or app"], null,
                    () => AddChildAsync(n.Id, HomelabDiagram.Core.Templates.TemplateSet.BuiltIn.ContainerFor(State.Project, n.Id).Create() with { Parent = n.Id })));
            if (!many && HomelabDiagram.Core.Templates.TemplateSet.BuiltIn.For(n).Count > 0)
                items.Add(new(L["Change type…"], null, () => { State.OpenNodeDialog("type", n.Id); return Task.CompletedTask; }));
            if (!many && n.Parent is not null)
                items.Add(new(L["Move to…"], null, () => { State.OpenNodeDialog("move", n.Id); return Task.CompletedTask; }));
            if (n.Parent is null)
            {
                items.Add(null);
                items.Add(new(L["Bring to front"], null, () => Run(new ReorderNode { Id = id, Index = int.MaxValue })));
                items.Add(new(L["Send to back"], null, () => Run(new ReorderNode { Id = id, Index = 0 })));
                var lockAll = State.Selection.Nodes.Any(s => State.Project.Find(s) is { Parent: null } top && !top.Locked);
                items.Add(new(lockAll ? L["Lock"] : L["Unlock"], "Ctrl+Shift+L", () => { ToggleLock(); return Task.CompletedTask; }));
            }
            items.Add(null);
            items.Add(new(many ? L["Delete {0} items", State.Selection.Nodes.Count] : L["Delete"], "Del",
                () => { State.DeleteSelection(); return Task.CompletedTask; }, Danger: true));
        }
        else
        {
            items.Add(new(L["Paste here"], "Ctrl+V", () => PasteAsync(p)));
            items.Add(new(L["Add note here"], null, () => { AddPreset("note", p, dropped: true); return Task.CompletedTask; }));
            items.Add(new(L["Add area here"], null, () => { AddPreset("area", p, dropped: true); return Task.CompletedTask; }));
            items.Add(null);
            items.Add(new(L["Select all"], "Ctrl+A", () => { SelectAll(); return Task.CompletedTask; }));
            items.Add(new(L["Fit diagram"], "Ctrl+0", FitAsync));
        }
        // a press on a locked card's body passes through it: it can still be unlocked from here
        if (cableId is null && LockedUnder(p) is { } locked && !State.Selection.Nodes.Contains(locked.Node.Id))
        {
            var lockedId = locked.Node.Id;
            items.Add(null);
            items.Add(new(L["Unlock “{0}”", Locks.NameOf(State.Project, locked.Node)], null, () => { State.SetLocked([lockedId], false); return Task.CompletedTask; }));
        }
        _menu = new MenuState(lx, ly, items, head);
        _focusMenu = true;
        Rerender();
    }

    private Task Run(Command c)
    {
        State.Dispatch(c);
        return Task.CompletedTask;
    }

    private Task AddChildAsync(string parent, Node child)
    {
        var r = State.Dispatch(new AddNode { Node = child });
        if (r.Ok) Added(r.Created[0], child, reveal: true);
        return Task.CompletedTask;
    }

    private async Task RunMenu(MenuItem item)
    {
        _menu = null;
        if (!item.Disabled) await item.Run();
        StateHasChanged();
    }

    private void MenuKey(KeyboardEventArgs e)
    {
        if (e.Key == "Escape") CloseMenu();
    }

    private void CloseMenu()
    {
        _menu = null;
        StateHasChanged();
    }

    /// <summary>Every card, area, note and panel that isn't locked.</summary>
    private void SelectAll() => State.Select(new Selection(State.Project.TopLevel.Where(n => !Locks.IsLocked(n)).Select(n => n.Id).ToHashSet(), null));

    // ================================================================ clipboard

    private ClipData? _clip;
    private int _pasteCount;

    public async Task CopyAsync()
    {
        if (State.Selection.Nodes.Count == 0) return;
        _clip = ClipboardOps.Copy(State.Project, State.Selection.Nodes);
        _pasteCount = 0;
        await Js.Invoke<bool>("clipWrite", ClipboardOps.ToJson(_clip));
    }

    public async Task CutAsync()
    {
        await CopyAsync();
        State.DeleteSelection();
    }

    /// <summary>The menus' Paste: from the system clipboard (the browser may ask first), or the last copy when it refuses.</summary>
    public async Task PasteAsync(Pt? at) => PasteText(at, await Js.Invoke<string?>("clipRead"));

    /// <summary>Paste a clip from <paramref name="text"/> (copied in another tab, or written by an AI), or else the last copy.</summary>
    private void PasteText(Pt? at, string? text)
    {
        var clip = ClipboardOps.FromJson(text) ?? _clip;
        if (clip is null || clip.Nodes.IsEmpty) return;
        _pasteCount++;
        Pt? offset = null;
        if (at is { } a && clip.Nodes.FirstOrDefault(n => clip.Roots.Contains(n.Id) && n.Parent is null) is { X: { } x, Y: { } y })
            offset = new Pt(Math.Round((a.X - x) / Grid) * Grid, Math.Round((a.Y - y) / Grid) * Grid);
        offset ??= new Pt(32 * _pasteCount, 32 * _pasteCount);
        var target = at is null ? State.Selection.Single : null;
        Paste(clip, target, offset.Value);
    }

    public void Duplicate()
    {
        if (State.Selection.Nodes.Count == 0) return;
        Paste(ClipboardOps.Copy(State.Project, State.Selection.Nodes), null, new Pt(32, 32));
    }

    private void Paste(ClipData clip, string? target, Pt offset)
    {
        var (cmd, roots) = ClipboardOps.Paste(State.Project, clip, target, offset);
        if (cmd.Commands.IsEmpty)
        {
            State.Fail(L["Nothing to paste here."]);
            return;
        }
        var r = State.Dispatch(cmd);
        if (r.Ok) State.Select(new Selection(roots.ToHashSet(), null));
    }

    // ================================================================ resize handles

    private string? _resizeId;
    private string? _resizeHandle;
    private double _resizeX, _resizeY, _resizeW, _resizeH;

    /// <summary>
    /// Which handles the single selected node gets: "cols" (zone columns), else the edges a handle moves: "w" the right edge
    /// (width), "h" the bottom edge (height), "x" the left edge and "y" the top edge (position and size); "wh", "xy", "xh"
    /// and "wy" are the corners.
    /// </summary>
    private string[] HandlesFor(Node n) => n switch
    {
        { Locked: true, Parent: null } => [],   // a locked node keeps its size
        AreaNode => ["w", "wh", "h", "xh", "x", "xy", "y", "wy"],
        ZoneNode => ["cols"],
        DeviceNode or NoteNode or VlanTableNode or LegendNode => ["w"],
        _ => [],
    };

    private void StartResize(string handle, Pt p)
    {
        if (State.Selection.Single is not { } id || State.RectOf(id) is not { } r) return;
        _gesture = Gesture.Resize;
        _resizeId = id;
        _resizeHandle = handle;
        (_resizeX, _resizeY, _resizeW, _resizeH) = (r.X, r.Y, r.W, r.H);
        _start = p;
    }

    private Command? ResizeCommand(Pt p)
    {
        if (_resizeId is null || State.Project.Find(_resizeId) is not { } n) return null;
        var dx = p.X - _start.X;
        var dy = p.Y - _start.Y;
        double W(double min) => Math.Max(min, Math.Round((_resizeW + dx) / Grid) * Grid);
        return n switch
        {
            AreaNode => AreaResize(n.Id, dx, dy),
            ZoneNode z => new SetNodeProps
            {
                Id = z.Id,
                Props = new JsonObject { ["columns"] = Math.Clamp((int)Math.Round((_resizeW + dx - 32 + ZoneColGap) / (ZoneColW + ZoneColGap)), 1, 12) },
            },
            _ => new SetNodeProps { Id = n.Id, Props = new JsonObject { ["w"] = W(120) } },
        };
    }

    /// <summary>
    /// An area's frame dragged by a handle (see <see cref="HandlesFor"/>): the edges it moves follow the pointer, the others
    /// stay, and the size snaps to the grid as on the right and bottom (at least 120 × 40). From the left or the top the frame
    /// moves too, in the same step, and only the frame: the cards in it stay where they are (as when it is dragged with Alt).
    /// </summary>
    private Command AreaResize(string id, double dx, double dy)
    {
        var handle = _resizeHandle ?? "";
        static double Size(double v, double min) => Math.Max(min, Math.Round(v / Grid) * Grid);
        var props = new JsonObject();
        var (x, y) = (_resizeX, _resizeY);
        if (handle.Contains('w')) props["w"] = Size(_resizeW + dx, 120);
        if (handle.Contains('h')) props["h"] = Size(_resizeH + dy, 40);
        if (handle.Contains('x'))
        {
            var w = Size(_resizeW - dx, 120);
            (props["w"], x) = (w, _resizeX + _resizeW - w);
        }
        if (handle.Contains('y'))
        {
            var h = Size(_resizeH - dy, 40);
            (props["h"], y) = (h, _resizeY + _resizeH - h);
        }
        var size = new SetNodeProps { Id = id, Props = props };
        if (!handle.Contains('x') && !handle.Contains('y')) return size;
        return new Batch { Name = "Resize", Commands = [new MoveNode { Id = id, X = x, Y = y }, size] };
    }

    private const double ZoneColW = 296, ZoneColGap = 14;

    private void HandlesMarkup(System.Text.StringBuilder sb)
    {
        if (_gesture is Gesture.MoveNodes or Gesture.Reorder || State.Selection.Single is not { } id) return;
        if (State.Project.Find(id) is not { } n || State.RectOf(id) is not { } r) return;
        string F(double v) => SvgEl.F(v);
        foreach (var h in HandlesFor(n))
        {
            var (x, y, cursor) = h switch
            {
                "wh" => (r.Right, r.Bottom, "nwse-resize"),
                "h" => (r.Cx, r.Bottom, "ns-resize"),
                "xh" => (r.X, r.Bottom, "nesw-resize"),
                "x" => (r.X, r.Cy, "ew-resize"),
                "xy" => (r.X, r.Y, "nwse-resize"),
                "y" => (r.Cx, r.Y, "ns-resize"),
                "wy" => (r.Right, r.Y, "nesw-resize"),
                _ => (r.Right, r.Cy, "ew-resize"),
            };
            sb.Append($"<g class=\"handle\" data-handle=\"{h}\" style=\"cursor:{cursor}\">")
              .Append($"<rect x=\"{F(x - 10)}\" y=\"{F(y - 10)}\" width=\"20\" height=\"20\" fill=\"transparent\"/>")
              .Append($"<rect x=\"{F(x - 5)}\" y=\"{F(y - 5)}\" width=\"10\" height=\"10\" rx=\"2\" fill=\"#0b0f15\" stroke=\"{State.Layout.Ctx.Theme.Selection}\" stroke-width=\"2\" vector-effect=\"non-scaling-stroke\"/>")
              .Append("</g>");
        }
    }

    private async Task AfterRenderEditingAsync()
    {
        if (_focusRename)
        {
            _focusRename = false;
            await Js.InvokeVoid("focusSelect", _renameInput);
        }
        if (_focusMenu)
        {
            _focusMenu = false;
            try { await Js.InvokeVoid("focusMenu", _menuEl); } catch (InvalidOperationException) { }
        }
    }
}
