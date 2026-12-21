using System.Text;
using HomelabDiagram.App.Services;
using HomelabDiagram.Core.Commands;
using HomelabDiagram.Core.Layout;
using HomelabDiagram.Core.Model;
using HomelabDiagram.Core.Rendering;
using HomelabDiagram.Core.Routing;
using HomelabDiagram.Core.Templates;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace HomelabDiagram.App.Components;

public partial class Canvas
{
    [Inject] public EditorState State { get; set; } = null!;
    [Inject] public JsBridge Js { get; set; } = null!;
    /// <summary>Load a bundled example; the argument is its file name (ProjectFiles.Example or SmallLab).</summary>
    [Parameter] public EventCallback<string> OnLoadExample { get; set; }
    [Parameter] public EventCallback OnOpen { get; set; }
    /// <summary>Keyboard shortcuts the editor shell handles (save, open…). Return true when handled.</summary>
    [Parameter] public Func<string, bool, bool, bool>? ShellKey { get; set; }
    [Parameter] public EventCallback<double> ZoomChanged { get; set; }
    /// <summary>On screen. Behind the inventory the canvas draws nothing and leaves the keyboard to the shell, except undo,
    /// redo, Delete and Escape; it draws the current diagram again when it comes back.</summary>
    [Parameter] public bool Active { get; set; } = true;

    protected override bool ShouldRender() => Active;

    private ElementReference _svg, _viewport;
    private DotNetObjectReference<Canvas>? _ref;

    private const double Grid = 8;

    // ---- gesture state
    private enum Gesture { None, MoveNodes, Reorder, Cable, Segment, Resize, Link, Label, Tile }
    private Gesture _gesture;
    private Pt _start;
    private bool _toggleOnClick;
    private string? _pressedId;
    private Dictionary<string, Pt> _moveStart = [];
    private string? _primary;
    private readonly List<(Pt A, Pt B)> _guides = [];
    private PortRef? _cableFrom;
    private Pt _cableFromPt, _cursor;
    private PortRef? _cableTarget;
    /// <summary>Card under the pointer while dragging a cable (no free jack under it): the cable goes into its first free port, or a new one.</summary>
    private string? _cableCard;
    private string? _segmentCable;
    // hand routing: the route at the start of the drag, and what is dragged ("seg:3", "corner:3", "end:a", "end:b"; "bundle:a",
    // where a bond meets a card without its port row)
    private RouteEdit? _route;
    private string? _routePart;
    /// <summary>A bond's end dragged as one: from its first cable's end to the middle of the bundle there.</summary>
    private Pt _bundleShift;
    /// <summary>
    /// The end of a bond's cable on a port row grabbed by its handle (the cable and "a"/"b"). It picks the edge the whole bundle
    /// enters the card by, so the drag edits the bond's route (its first cable's) at that card; dropped on another port, card
    /// or chip, only this cable is plugged in there. Null for every other drag.
    /// </summary>
    private (string Cable, string End)? _endOf;
    /// <summary>While a bond's route is dragged: its other cables' ports on port rows and how far their lanes run from the route.</summary>
    private List<(Pt Port, double Lane)> _lanes = [];
    private bool _alt;
    private RouteEdit? _routeNow;   // the route while dragging: drawn on the canvas, stored on release
    /// <summary>A corner of the selected cable picked with a click (Delete removes it); only for the layout it was picked in.</summary>
    private (string Cable, int Index, DiagramLayout Layout)? _corner;
    private (HitRegion Region, NodeLayout Owner, Slot Slot)? _drop;
    private Rect? _ghost;
    private PortRef? _hoverPort;
    private bool _hoverPortUsed;
    /// <summary>Top-level card under the pointer (hover outline, port dots).</summary>
    private string? _hoverNode;
    private PortRef? _pressedPort;

    private string CursorClass => _gesture switch
    {
        Gesture.MoveNodes or Gesture.Reorder or Gesture.Tile => "grabbing",
        Gesture.Cable or Gesture.Link => "connecting",
        Gesture.Segment => "grabbing",
        Gesture.Resize => "ew-resize",
        Gesture.Label => "moving",
        _ => _hoverPort is null ? "" : _hoverPortUsed ? "port-used" : "port-hover",
    };

    protected override void OnInitialized() => State.Changed += Rerender;

    private void Rerender() => InvokeAsync(StateHasChanged);

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        await AfterRenderEditingAsync();
        if (!firstRender)
        {
            if (Active && _addedWhileHidden is { } added)
            {
                _addedWhileHidden = null;
                await ShowAddedAsync(added);
            }
            return;
        }
        _ref = DotNetObjectReference.Create(this);
        await Js.InvokeVoid("init", _svg, _viewport, _ref);
        await FitAsync();
    }

    public async Task FitAsync()
    {
        if (!State.Layout.Nodes.Any()) return;
        var b = State.Layout.Bounds;
        await Js.InvokeVoid("fit", b.X, b.Y, b.W, b.H, IsEmptyDiagram);
    }

    // cards added while the inventory was shown: checked when the diagram is shown again
    private IReadOnlyList<string>? _addedWhileHidden;

    /// <summary>After an import: when a card it added is outside the view, fit the diagram (as after New and Open), so
    /// the result is in sight. Cards that were only updated don't move the view.</summary>
    public async Task ShowAddedAsync(IReadOnlyList<string> ids)
    {
        Rect? all = null;
        foreach (var id in ids)
            if (State.RectOf(id) is { } r) all = all is { } a ? Rect.Union(a, r) : r;
        if (all is not { } b) return;
        switch (await Js.Invoke<bool?>("inView", b.X, b.Y, b.W, b.H))
        {
            case null: _addedWhileHidden = ids; break;
            case false: await FitAsync(); break;
        }
    }

    /// <summary>Only panels (title, network table…): the empty state shows, the diagram is framed from the top-left.</summary>
    private bool IsEmptyDiagram => !State.Project.Nodes.Any(n => n is DeviceNode or InternetNode);

    /// <summary>Pan so a node is fully in view (zooms out only when it doesn't fit).</summary>
    public async Task RevealAsync(string id)
    {
        if (State.RectOf(id) is { } r) await Js.InvokeVoid("reveal", r.X, r.Y, r.W, r.H);
    }

    /// <summary>Centre a node (nested ones too) in the view, zooming in when the view is too far out to read it.</summary>
    public async Task FocusNodeAsync(string id)
    {
        if (State.RectOf(id) is { } r) await Js.InvokeVoid("focusRect", r.X, r.Y, r.W, r.H);
    }

    public async ValueTask DisposeAsync()
    {
        State.Changed -= Rerender;
        _ref?.Dispose();
        await Task.CompletedTask;
    }

    // ================================================================ hit testing

    private IEnumerable<NodeLayout> TopDown => State.Layout.Nodes.Values.Reverse();

    /// <summary>The topmost node that takes a press at the point (a locked one only on its name, content and ports).</summary>
    private NodeLayout? NodeAt(Pt p) => TopDown.FirstOrDefault(n => Hits(n, p));

    /// <summary>Port under the point: a jack on a port row, or near an edge anchor.</summary>
    private (NodeLayout Node, PortAnchor Anchor)? PortAt(Pt p, bool onlyFree = false)
    {
        foreach (var n in TopDown)
        {
            if (!n.Bounds.Inflate(14).Contains(p)) continue;
            foreach (var a in n.Ports.Values)
            {
                if (onlyFree && State.Project.LinkAt(n.Node.Id, a.PortId) is not null) continue;
                var hit = a.JackHit is { } jack
                    ? n.Abs(jack).Contains(p)
                    : Dist(p, n.Abs(a.Top)) < 14 || Dist(p, n.Abs(a.Bottom)) < 14;
                if (hit) return (n, a);
            }
        }
        return null;
    }

    private static double Dist(Pt a, Pt b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    /// <summary>Deepest nested node (item, group, zone) under the point inside a top-level node.</summary>
    private HitRegion? RegionAt(NodeLayout n, Pt p)
    {
        var local = new Pt(p.X - n.X, p.Y - n.Y);
        int Depth(string kind) => kind switch { "item" => 3, "group" => 2, "zone" => 1, _ => 0 };
        // an item inside an item (a pool in its VM's card): the smaller one
        return n.Regions.Where(r => Depth(r.Kind) > 0 && r.Rect.Contains(local))
            .OrderByDescending(r => Depth(r.Kind)).ThenBy(r => r.Rect.W * r.Rect.H).FirstOrDefault();
    }

    // ================================================================ JS callbacks

    [JSInvokable]
    public void OnPointerDown(double x, double y, bool add, bool alt, string? cableId, string? handle)
    {
        var p = new Pt(x, y);
        _start = _cursor = p;
        _guides.Clear();
        _drop = null;
        _ghost = null;
        _toggleOnClick = false;
        _menu = null;
        _hint = null;
        _alt = alt;
        _corner = null;
        _tile = null;
        _tileDrop = null;
        if (State.ReadOnly)
        {
            if (cableId is not null && State.Project.FindLink(cableId) is not null)
            {
                State.SelectCable(cableId);
                return;
            }
            var roNode = NodeAt(p);
            if (roNode is null)
            {
                if (!add) State.ClearSelection();
                return;
            }
            var roRegion = RegionAt(roNode, p);
            State.SelectNode(roRegion?.Id ?? roNode.Node.Id, add);
            return;
        }
        if (handle is not null && (handle.StartsWith("corner:") || handle.StartsWith("end:") || handle.StartsWith("bundle:")) && State.Selection.Cable is { } selCable)
        {
            StartRoute(selCable, handle);
            return;
        }
        if (handle == "link")
        {
            StartLinkGesture();
            return;
        }
        if (handle == "label" && cableId is not null && State.Project.FindLink(cableId) is not null)
        {
            StartLabel(cableId, p);
            return;
        }
        if (handle is not null)
        {
            StartResize(handle, p);
            return;
        }

        if (cableId is not null && State.Project.FindLink(cableId) is not null)
        {
            State.SelectCable(cableId);
            StartRoute(cableId, null, p);
            return;
        }

        _pressedPort = PortAt(p) is { } anyPort ? new PortRef(anyPort.Node.Node.Id, anyPort.Anchor.PortId) : null;
        _portAdd = add;
        if (_pressedPort is null && !add) State.ClearPorts();   // a press beside the selected ports lets go of them
        if (PortAt(p, onlyFree: true) is { } port)
        {
            _gesture = Gesture.Cable;
            _cableFrom = new PortRef(port.Node.Node.Id, port.Anchor.PortId);
            _cableFromPt = Nearest(port.Node, port.Anchor, p);
            _cableTarget = null;
            Rerender();
            return;
        }

        var node = NodeAt(p);
        if (node is null)
        {
            if (!add) State.ClearSelection();
            return;
        }
        var region = RegionAt(node, p);
        var id = region?.Id ?? node.Node.Id;
        _pressedId = id;
        if (add) _toggleOnClick = true;
        else if (!State.Selection.Nodes.Contains(id)) State.SelectNode(id);

        // items, groups and zones are dragged within their card or onto another one (any device takes items and zones)
        if (region is not null)
        {
            _gesture = Gesture.Reorder;
            return;
        }
        // a service or hardware tile is dragged to another place in its list (a click opens it in the panel)
        if (!add && PressTile(node, p)) return;
        if (IsLocked(node))
        {
            PressLocked(node);
            return;
        }

        _gesture = Gesture.MoveNodes;
        _primary = node.Node.Id;
        var ids = State.Selection.Nodes.Contains(id) && !add ? State.Selection.Nodes : new HashSet<string> { id };
        _moveStart = ids.Select(i => State.Project.Find(i)).OfType<Node>().Where(n => n.Parent is null && !Locks.IsPinned(n))
            .ToDictionary(n => n.Id, n => new Pt(n.X ?? 0, n.Y ?? 0));
        if (!_moveStart.ContainsKey(_primary)) _moveStart[_primary] = new Pt(node.X, node.Y);
        // an area takes the cards inside it along; with Alt only the frame moves
        if (!alt && _moveStart.Keys.Any(k => State.Project.Find(k) is AreaNode))
            foreach (var inside in Areas.Moving(State.Project, State.Areas, [.. _moveStart.Keys]))
                if (!_moveStart.ContainsKey(inside) && State.Project.Find(inside) is { } n)
                    _moveStart[inside] = new Pt(n.X ?? 0, n.Y ?? 0);
    }

    private static Pt Nearest(NodeLayout n, PortAnchor a, Pt p)
    {
        var top = n.Abs(a.Top);
        var bottom = n.Abs(a.Bottom);
        return Dist(p, top) <= Dist(p, bottom) ? top : bottom;
    }

    [JSInvokable]
    public void OnPointerMove(double x, double y, bool alt)
    {
        var p = new Pt(x, y);
        _cursor = p;
        switch (_gesture)
        {
            case Gesture.MoveNodes: MoveNodes(p, snap: !alt); break;
            case Gesture.Reorder: UpdateDrop(p); break;
            case Gesture.Tile: UpdateTileDrop(p); break;
            case Gesture.Cable:
                var t = PortAt(p, onlyFree: true);
                _cableTarget = t is { } hit && !(hit.Node.Node.Id == _cableFrom!.Node && hit.Anchor.PortId == _cableFrom.Port)
                    ? new PortRef(hit.Node.Node.Id, hit.Anchor.PortId) : null;
                _cableCard = _cableTarget is null && AnyNodeAt(p) is { Node: DeviceNode or InternetNode } card && card.Node.Id != _cableFrom!.Node
                    ? card.Node.Id : null;
                Rerender();
                break;
            case Gesture.Segment:
                _alt = alt;
                DragRoute(p);
                break;
            case Gesture.Resize:
                if (ResizeCommand(p) is { } rc) State.Preview(rc);
                break;
            case Gesture.Link:
                UpdateLinkTarget(p);
                break;
            case Gesture.Label:
                MoveLabel(p);
                break;
        }
    }

    [JSInvokable]
    public void OnPointerUp(double x, double y, bool moved)
    {
        var p = new Pt(x, y);
        var g = _gesture;
        _gesture = Gesture.None;
        switch (g)
        {
            case Gesture.MoveNodes when moved:
                State.Commit(MoveCommand(p, snap: true, guides: false), makeRoom: true);
                break;
            case Gesture.MoveNodes or Gesture.None when !moved && _pressedPort is { } clicked:
                ClickPort(clicked);
                break;
            case Gesture.MoveNodes or Gesture.None when !moved && _toggleOnClick && _pressedId is not null:
                State.SelectNode(_pressedId, add: true);
                break;
            case Gesture.Reorder when moved:
                CommitDrop();
                break;
            case Gesture.Reorder when _toggleOnClick && _pressedId is not null:
                State.SelectNode(_pressedId, add: true);
                break;
            case Gesture.Tile when moved:
                CommitTileDrop();
                break;
            case Gesture.Cable:
                if (_cableTarget is not null) Connect(_cableFrom!, _cableTarget);
                else if (_cableCard is not null) ConnectToCard(_cableFrom!, _cableCard);
                else if (!moved && _pressedPort is { } fp) ClickPort(fp);
                break;
            case Gesture.Segment when !moved && CornerHandle(_routePart) is { } corner && State.Selection.Cable is { } picked:
                SelectCorner(picked, corner);
                break;
            case Gesture.None when _lockedPress is not null:
                ReleaseLocked(moved);
                break;
            case Gesture.Segment when moved:
                DragRoute(p);
                if (_replug is not null && _routePart is "end:a" or "end:b")
                    CommitReplug(_endOf?.Cable ?? _segmentCable!, _endOf?.End ?? _routePart[4..]);   // dropped on another port, card or chip: plugged in there
                else if (_routeNow is not null && State.Project.FindLink(_segmentCable!) is { } routed)
                    State.Dispatch(_routeNow.ToCommand(State.Project, routed, State.Layout.Nodes));
                break;
            case Gesture.Resize when moved:
                if (ResizeCommand(p) is { } rc) State.Commit(rc); else State.CancelPreview();
                break;
            case Gesture.Link:
                FinishLinkGesture(p);
                break;
            case Gesture.Label when moved:
                MoveLabel(p);
                CommitLabel();
                break;
        }
        // a click on a service or hardware tile opens it in the device's panel
        if (!moved && _tile is { } tile) State.FocusTile(tile.Device, tile.Kind, tile.Index);
        ResetGesture();
        OnHover(x, y);   // the hover from before the press is stale now
    }

    [JSInvokable]
    public void OnPointerCancel(double x, double y, bool moved)
    {
        if (_gesture is Gesture.MoveNodes or Gesture.Resize) State.CancelPreview();
        _gesture = Gesture.None;
        ResetGesture();
        OnHoverEnd();
    }

    private void ResetGesture()
    {
        _guides.Clear();
        _drop = null;
        _ghost = null;
        _cableFrom = null;
        _cableTarget = null;
        _cableCard = null;
        _segmentCable = null;
        _endOf = null;
        _labelLink = null;
        _labelAt = null;
        _route = null;
        _routeNow = null;
        _moveOffset = null;
        _routePart = null;
        _pressedId = null;
        _linkFrom = null;
        _linkTarget = null;
        _replug = null;
        _lockedPress = null;
        _tile = null;
        _tileDrop = null;
        Rerender();
    }

    [JSInvokable]
    public void OnBackgroundClick()
    {
        _hint = null;
        State.ClearSelection();
    }

    [JSInvokable]
    public void OnHover(double x, double y)
    {
        var p = new Pt(x, y);
        var h = PortAt(p);
        var hp = h is { } hit ? new PortRef(hit.Node.Node.Id, hit.Anchor.PortId) : null;
        var used = hp is not null && State.Project.LinkAt(hp.Node, hp.Port) is not null;
        var node = NodeAt(p)?.Node.Id ?? h?.Node.Node.Id;
        if (hp == _hoverPort && used == _hoverPortUsed && node == _hoverNode) return;
        (_hoverPort, _hoverPortUsed, _hoverNode) = (hp, used, node);
        Rerender();
    }

    [JSInvokable]
    public void OnHoverEnd()
    {
        if (_hoverPort is null && _hoverNode is null) return;
        (_hoverPort, _hoverPortUsed, _hoverNode) = (null, false, null);
        Rerender();
    }

    [JSInvokable]
    public async Task OnViewChanged(double zoom)
    {
        _zoom = zoom;
        await ZoomChanged.InvokeAsync(zoom);
    }

    /// <summary>The view's zoom (screen px per diagram px), for distances meant on screen.</summary>
    private double _zoom = 1;

    [JSInvokable]
    public void OnUnload() { }

    /// <summary>Ctrl+V on the canvas (the browser's paste event, not in a field): <paramref name="text"/> is the clipboard's text.</summary>
    [JSInvokable]
    public Task OnPaste(string? text) => Active ? InvokeAsync(() => PasteText(null, text)) : Task.CompletedTask;

    [JSInvokable]
    public bool OnKey(string key, bool ctrl, bool shift)
    {
        if (ShellKey?.Invoke(key, ctrl, shift) == true) return true;
        if (State.ReadOnly)
        {
            switch (key)
            {
                case "Escape": State.ClearSelection(); return true;
                case "c" or "C" when ctrl && !shift && Active: _ = InvokeAsync(CopyAsync); return State.Selection.Nodes.Count > 0;
                case "a" or "A" when ctrl && Active: SelectAll(); return true;
                case "0" when ctrl && Active: _ = FitAsync(); return true;
            }
            return false;
        }
        if (!Active)
        {
            switch (key)
            {
                case "l" or "L" when ctrl && shift: ToggleLock(); return true;
                case "Escape": State.ClearSelection(); return true;
                case "Delete" or "Backspace" when !ctrl: State.DeleteSelection(); return true;
                case "z" or "Z" when ctrl && !shift: State.Undo(); return true;
                case "z" or "Z" or "y" or "Y" when ctrl: State.Redo(); return true;
            }
            return false;
        }
        switch (key)
        {
            case "Escape" when _menu is not null || _rename is not null:
                _menu = null;
                _rename = null;
                Rerender();
                return true;
            case "F2" when State.Selection.Single is { } renameId:
                _ = InvokeAsync(() => StartRename(renameId));
                return true;
            case "c" or "C" when ctrl && !shift:
                _ = InvokeAsync(CopyAsync);
                return State.Selection.Nodes.Count > 0;
            case "x" or "X" when ctrl:
                _ = InvokeAsync(CutAsync);
                return State.Selection.Nodes.Count > 0;
            case "d" or "D" when ctrl:
                Duplicate();
                return true;
            case "l" or "L" when ctrl && shift:
                ToggleLock();
                return true;
            case "Escape":
                if (_gesture != Gesture.None) OnPointerCancel(0, 0, false);
                else if (SelectedCorner() is not null) { _corner = null; Rerender(); }
                else if (!State.ClearPorts()) State.ClearSelection();   // selected ports first, then the card
                return true;
            case "Delete" or "Backspace" when !ctrl:
                // a picked corner goes, not the cable
                if (SelectedCorner() is { } picked) RemoveCorner(picked.Cable, picked.Index);
                else State.DeleteSelection();
                return true;
            case "z" or "Z" when ctrl && !shift:
                State.Undo();
                return true;
            case "z" or "Z" or "y" or "Y" when ctrl:
                State.Redo();
                return true;
            case "a" or "A" when ctrl:
                SelectAll();
                return true;
            case "0" when ctrl:
                _ = FitAsync();
                return true;
            case "ArrowLeft" or "ArrowRight" or "ArrowUp" or "ArrowDown":
                Nudge(key, shift ? 32 : Grid);
                return State.Selection.Nodes.Count > 0;
        }
        return false;
    }

    // ================================================================ gestures

    private void Nudge(string key, double step)
    {
        var (dx, dy) = key switch { "ArrowLeft" => (-step, 0.0), "ArrowRight" => (step, 0.0), "ArrowUp" => (0.0, -step), _ => (0.0, step) };
        // a selected area takes the cards inside it along, as when it is dragged
        var move = Areas.Move(State.Project, State.Areas, State.Selection.Nodes, dx, dy);
        if (move.Commands.Count > 0) State.Dispatch(move);
        else SayLocked(State.Selection.Nodes);
    }

    /// <summary>While cards are dragged they are only drawn offset (no relayout, no re-routing); the move is stored on release.</summary>
    private void MoveNodes(Pt p, bool snap)
    {
        var o = MoveOffset(p, snap, guides: true);
        if (_moveOffset == o) return;
        _moveOffset = o;
        Rerender();
    }

    private Pt? _moveOffset;

    /// <summary>
    /// While cards are dragged: the frame of the area the dragged card's centre is over, when that is another area than the
    /// one it started in (dropping it there moves it into that room, rack or site). Null otherwise.
    /// </summary>
    private Rect? AreaUnderMove()
    {
        if (_primary is null || _moveOffset is not { } o || !State.Layout.Nodes.TryGetValue(_primary, out var moved)) return null;
        if (State.Project.TopLevel.All(n => n is not AreaNode)) return null;
        var r = moved.Bounds.Offset(o.X, o.Y);
        return AreaAt(new Pt(r.Cx, r.Cy), moved.Node is AreaNode ? r.W * r.H : 0, State.Areas.AreaOf(_primary));
    }

    /// <summary>The frame of the innermost area (not being moved, bigger than <paramref name="minSize"/>) that holds
    /// <paramref name="at"/>; null when there is none or it is <paramref name="current"/>.</summary>
    private Rect? AreaAt(Pt at, double minSize, string? current)
    {
        NodeLayout? best = null;
        foreach (var l in State.Layout.Nodes.Values)
        {
            if (l.Node is not AreaNode || (_gesture == Gesture.MoveNodes && _moveStart.ContainsKey(l.Node.Id)) || !l.Bounds.Contains(at)) continue;
            var size = l.Bounds.W * l.Bounds.H;
            if (size > minSize && (best is null || size < best.Bounds.W * best.Bounds.H)) best = l;
        }
        return best is null || best.Node.Id == current ? null : best.Bounds;
    }

    private string TopOf(string id)
    {
        var n = State.Project.Find(id);
        while (n?.Parent is { } parent && State.Project.Find(parent) is { } up) n = up;
        return n?.Id ?? id;
    }

    private Pt OffsetOf(string id) =>
        _moveOffset is { } o && _moveStart.ContainsKey(id) ? o : default;

    private Command MoveCommand(Pt p, bool snap, bool guides)
    {
        var (dx, dy) = MoveOffset(p, snap, guides);
        var cmds = _moveStart.Select(kv => (Command)new MoveNode { Id = kv.Key, X = Math.Round(kv.Value.X + dx, 1), Y = Math.Round(kv.Value.Y + dy, 1) }).ToList();
        // the corners of cables between cards that all move go along (a room dragged with its cards)
        cmds.AddRange(Areas.CarriedRoutes(State.Project, _moveStart.Keys, dx, dy));
        return new Batch { Commands = [.. cmds], Name = "Move" };
    }

    private Pt MoveOffset(Pt p, bool snap, bool guides)
    {
        var dx = p.X - _start.X;
        var dy = p.Y - _start.Y;
        if (guides) _guides.Clear();
        if (snap && _primary is not null && _moveStart.TryGetValue(_primary, out var ps))
        {
            var nx = ps.X + dx;
            var ny = ps.Y + dy;
            var layout = State.Layout.Nodes[_primary];
            var (sx, sy) = Snap(nx, ny, layout.Width, layout.Height, guides);
            dx = sx - ps.X;
            dy = sy - ps.Y;
        }
        return new Pt(Math.Round(dx, 1), Math.Round(dy, 1));
    }

    /// <summary>Align edges/centres with other nodes within a few px; otherwise snap to the grid.</summary>
    private (double X, double Y) Snap(double x, double y, double w, double h, bool recordGuides)
    {
        var tol = 6;
        double? bestX = null, bestY = null;
        double bestDx = tol + 1, bestDy = tol + 1;
        (Pt, Pt)? gx = null, gy = null;
        foreach (var o in State.Layout.Nodes.Values)
        {
            if (_moveStart.ContainsKey(o.Node.Id)) continue;
            var b = o.Bounds;
            foreach (var (mine, theirs) in new[] { (x, b.X), (x + w / 2, b.Cx), (x + w, b.Right), (x, b.Right), (x + w, b.X) })
            {
                var d = Math.Abs(mine - theirs);
                if (d < bestDx)
                {
                    bestDx = d;
                    bestX = x + theirs - mine;
                    gx = (new Pt(theirs, Math.Min(y, b.Y) - 16), new Pt(theirs, Math.Max(y + h, b.Bottom) + 16));
                }
            }
            foreach (var (mine, theirs) in new[] { (y, b.Y), (y + h / 2, b.Cy), (y + h, b.Bottom) })
            {
                var d = Math.Abs(mine - theirs);
                if (d < bestDy)
                {
                    bestDy = d;
                    bestY = y + theirs - mine;
                    gy = (new Pt(Math.Min(x, b.X) - 16, theirs), new Pt(Math.Max(x + w, b.Right) + 16, theirs));
                }
            }
        }
        if (recordGuides)
        {
            if (gx is { } a) _guides.Add(a);
            if (gy is { } c) _guides.Add(c);
        }
        return (bestX ?? Math.Round(x / Grid) * Grid, bestY ?? Math.Round(y / Grid) * Grid);
    }

    private void UpdateDrop(Pt p)
    {
        var moving = _pressedId is null ? null : State.Project.Find(_pressedId);
        if (moving is null) return;
        _drop = null;
        foreach (var n in TopDown)
        {
            var local = new Pt(p.X - n.X, p.Y - n.Y);
            // the smallest place under the pointer that can take it (not itself or what is inside it; an item into an item only
            // one level deep); onto an item's middle (kind "into") without the margin, so the gaps beside it stay for reordering
            var region = n.Regions.Where(r => r.Takes(moving.Kind) && r.Slots.Count > 0 && r.Rect.Inflate(r.Kind == "into" ? 0 : 8).Contains(local)
                    && r.Container != moving.Id && !State.Ancestors(r.Container!).Contains(moving.Id) && Holds(r.Container!, moving))
                .OrderBy(r => r.Rect.W * r.Rect.H).FirstOrDefault();
            if (region is not null)
            {
                var slot = region.Slots.OrderBy(s => Math.Abs(s.Y - local.Y)).First();
                _drop = (region, n, slot);
                break;
            }
            if (!n.Bounds.Contains(p) || n.Node is AreaNode) continue;
            // anywhere else on a card that takes it: last into that card
            _drop = CardDrop(n, moving);
            break;
        }
        var r0 = State.RectOf(moving.Id);
        if (r0 is { } r) _ghost = new Rect(p.X - (_start.X - r.X), p.Y - (_start.Y - r.Y), r.W, Math.Min(r.H, 120));
        Rerender();
    }

    /// <summary>Can the container hold the node (the kinds, and items in items one level deep)?</summary>
    private bool Holds(string container, Node moving) => Command.CanHold(State.Project, State.Project.Find(container), moving);

    /// <summary>A drop on the card itself (not on a list inside it): the node goes last into the card. Null when the card can't
    /// hold it or already does.</summary>
    private (HitRegion Region, NodeLayout Owner, Slot Slot)? CardDrop(NodeLayout n, Node moving)
    {
        if (!Command.Accepts(n.Node.Kind, moving.Kind) || moving.Parent == n.Node.Id) return null;
        var slot = new Slot(n.Height, State.Project.Children(n.Node.Id).Count());
        return (new HitRegion(n.Node.Id + ":card", "card", new Rect(0, 0, n.Width, n.Height)) { Container = n.Node.Id, Slots = [slot] }, n, slot);
    }

    private void CommitDrop()
    {
        if (_drop is not { } d || _pressedId is null) return;
        var moving = State.Project.Find(_pressedId);
        if (moving is null) return;
        var fromCard = TopOf(moving.Id);
        var container = d.Region.Container!;
        var index = d.Slot.Index;
        var cmds = new List<Command>();
        if (moving.Parent == container)
        {
            var siblings = State.Project.Children(container).ToList();
            var old = siblings.FindIndex(s => s.Id == moving.Id);
            if (old < index) index--;
            cmds.Add(new ReorderNode { Id = moving.Id, Index = index });
        }
        else
        {
            cmds.Add(new ReparentNode { Id = moving.Id, Parent = container, Index = index });
        }
        var column = moving switch { GroupNode g => g.Column, ItemNode i => i.Column, _ => -1 };
        if (d.Region.Column >= 0 && column != d.Region.Column)
            cmds.Add(new SetNodeProps { Id = moving.Id, Props = new System.Text.Json.Nodes.JsonObject { ["column"] = d.Region.Column } });
        if (!State.Dispatch(new Batch { Commands = [.. cmds], Name = "Move into" }).Ok) return;
        // onto another card, or into an item (a VM): say where it went, with Undo next to it
        if ((d.Owner.Node.Id != fromCard || State.Project.Find(container) is ItemNode) && State.Project.Find(container) is { } into)
            State.Notify(L["Moved “{0}” to {1}.", moving.DisplayName, string.Join(" › ", State.Ancestors(container).Reverse()
                .Select(a => State.Project.Find(a)!.DisplayName).Append(into.DisplayName))], undoable: true);
    }

    /// <summary>
    /// While an item, zone or group is dragged (from the canvas or the palette): a dashed outline on every card that can take it
    /// (any device for an item or a zone, every zone for a group), so it is clear where it can go.
    /// </summary>
    private void AppendDropCandidates(StringBuilder sb, string kind, string color)
    {
        string F(double v) => SvgEl.F(v);
        foreach (var n in State.Layout.Nodes.Values)
        {
            // a card a little outside its edge (like the hover outline), a zone just around its frame
            IEnumerable<Rect> rects = Command.Accepts(n.Node.Kind, kind) ? [n.Bounds.Inflate(6)]
                : kind == "group" ? n.Regions.Where(r => r.Kind == "zone").Select(r => n.Abs(r.Rect).Inflate(3))
                : [];
            foreach (var r in rects)
            {
                sb.Append($"<rect class=\"drop-candidate\" x=\"{F(r.X)}\" y=\"{F(r.Y)}\" width=\"{F(r.W)}\" height=\"{F(r.H)}\" rx=\"14\" fill=\"none\" stroke=\"{color}\" stroke-opacity=\"0.55\" stroke-width=\"1.5\" stroke-dasharray=\"6 5\" vector-effect=\"non-scaling-stroke\" pointer-events=\"none\"/>");
            }
        }
    }

    private void Connect(PortRef a, PortRef b)
    {
        // a network cable, or the link of a port type such as HDMI
        var link = Connections.PortToPort(State.Project, a, b);
        var r = State.Dispatch(new Connect { Link = link, ShareNetworks = link.Kind == LinkKind.Cable });
        if (r.Ok && r.Created.Count > 0) State.SelectCable(r.Created[0]);
    }

    /// <summary>Cable dropped on a card: into its first free port, or a new port (one undo step).</summary>
    private void ConnectToCard(PortRef from, string node)
    {
        var r = State.Dispatch(Connections.ConnectToNode(State.Project, from, node));
        if (r.Ok && r.Created.FirstOrDefault(id => State.Project.FindLink(id) is not null) is { } cable) State.SelectCable(cable);
    }

    private RoutedLink? Routed(string id) => State.Layout.Links.FirstOrDefault(c => c.Link.Id == id);

    /// <summary>The bond (LACP) a cable is in, or null.</summary>
    private Bond? BondOf(string cableId) => Bonds.For(State.Project, cableId);

    /// <summary>The cable whose route an edit of this one's corners and stretches changes: a bond has one route, its first
    /// cable's (the others follow it); any other link its own.</summary>
    private string RouteOwner(string cableId) => BondOf(cableId)?.Members[0].Id ?? cableId;

    /// <summary>The middle of a bond's cables' ends on a card (where it meets a card without its port row).</summary>
    private Pt BundleEnd(Bond bond, string card)
    {
        var ends = bond.Members.Select(m => Routed(m.Id)).OfType<RoutedLink>().Select(r => r.A.NodeId == card ? r.A.Point : r.B.Point).ToList();
        return ends.Count == 0 ? default : new Pt(ends.Average(e => e.X), ends.Average(e => e.Y));
    }

    /// <summary>A bond's other cables: their ports on port rows, and their lanes beside its route as it is now.</summary>
    private List<(Pt Port, double Lane)> LanesOf(Bond bond)
    {
        var members = bond.Members.Select(m => Routed(m.Id)).OfType<RoutedLink>().ToList();
        if (members.Count < 2) return [];
        var laid = CableRouter.Follow(bond, members, l => LinkRenderer.LookOf(State.Layout.Ctx, l).Width);
        return [.. laid.Skip(1).SelectMany(r => new[] { r.A, r.B }.Where(e => e.OnRow).Select(e => (e.Point, r.Lane)))];
    }

    /// <summary>
    /// Starts dragging part of a cable: a stretch under the pointer, a corner or an end handle. Corners and stretches of a bond's
    /// cables are those of the bond's route (its first cable's); an end is the cable's own.
    /// </summary>
    private void StartRoute(string cableId, string? handle, Pt? at = null)
    {
        var owner = RouteOwner(cableId);
        if (handle?.StartsWith("end:") == true)
        {
            // "end:a" of the cable, or "end:a:<id>" of one cable of a bond
            var bits = handle.Split(':', 3);
            owner = bits.Length == 3 ? bits[2] : cableId;
            handle = $"end:{bits[1]}";
            if (BondOf(owner) is { } endBond && State.Project.FindLink(owner) is { } member && State.Project.FindLink(endBond.Members[0].Id) is { } lead)
            {
                _endOf = (owner, bits[1]);
                var node = bits[1] == "a" ? member.A.Node : member.B.Node;
                owner = lead.Id;
                handle = lead.A.Node == node ? "end:a" : "end:b";
            }
        }
        if (Routed(owner) is not { } rc) return;
        var route = RouteEdit.From(rc);
        var part = handle;
        _lanes = [];
        if (BondOf(owner) is { } bond && bond.Members[0].Id == owner)
        {
            if (handle?.StartsWith("bundle:") == true)
            {
                var lead = handle == "bundle:a" ? rc.A : rc.B;
                var mid = BundleEnd(bond, lead.NodeId);
                _bundleShift = new Pt(mid.X - lead.Point.X, mid.Y - lead.Point.Y);
            }
            else if (handle is null || handle.StartsWith("corner:"))
                _lanes = LanesOf(bond);
        }
        if (part is null && at is { } p)
        {
            // on another cable of the bond: the bond's stretch nearest to the pointer that runs the same way as the one grabbed
            bool? vertical = null;
            if (owner != cableId && Routed(cableId) is { } grabbed && RouteEdit.From(grabbed) is var own && own.SegmentAt(p) is var g and >= 0)
                vertical = own.Segments()[g].Vertical;
            if (route.SegmentAt(p, vertical) is var i and >= 0) part = $"seg:{i}";
        }
        if (part is null) return;
        _gesture = Gesture.Segment;
        _segmentCable = owner;
        _route = route;
        _routePart = part;
    }

    /// <summary>How close (in screen px) a dragged corner or stretch has to come to a port or corner to line up with it.</summary>
    private const double SnapReach = 6;

    /// <summary>
    /// A dragged corner's or stretch's coordinate: in line with the link's own ends and corners or a port nearby when one is
    /// within <see cref="SnapReach"/> (a guide line shows it), else on the grid; with Alt held, where the pointer is.
    /// </summary>
    private RouteSnap.Axis SnapRoute(double v, bool x, Pt near, IEnumerable<Pt>? more = null)
    {
        if (_alt || _route is null) return new RouteSnap.Axis(Math.Round(v), null);
        var targets = RouteSnap.Targets(_route, State.Layout, near, 400);
        if (more is not null) targets.AddRange(more);
        return x ? RouteSnap.X(v, targets, SnapReach / _zoom) : RouteSnap.Y(v, targets, SnapReach / _zoom);
    }

    /// <summary>A guide along the snapped line, from the point it lines up with across what is dragged (<paramref name="from"/> → <paramref name="to"/>).</summary>
    private void Guide(RouteSnap.Axis s, bool x, Pt from, Pt to)
    {
        if (s.With is not { } w) return;
        _guides.Add(x
            ? (new Pt(s.Value, Math.Min(w.Y, Math.Min(from.Y, to.Y))), new Pt(s.Value, Math.Max(w.Y, Math.Max(from.Y, to.Y))))
            : (new Pt(Math.Min(w.X, Math.Min(from.X, to.X)), s.Value), new Pt(Math.Max(w.X, Math.Max(from.X, to.X)), s.Value)));
    }

    private void DragRoute(Pt p)
    {
        if (_segmentCable is null || _route is null || _routePart is null) return;
        if (State.Project.FindLink(_segmentCable) is not { } cable) return;
        // corners and stretches move with the pointer from where they were grabbed
        var (dx, dy) = (p.X - _start.X, p.Y - _start.Y);
        RouteEdit? edited = null;
        _guides.Clear();
        var colon = _routePart.IndexOf(':');
        var (kind, arg) = (_routePart[..colon], _routePart[(colon + 1)..]);
        switch (kind)
        {
            case "seg" when int.TryParse(arg, out var i):
                var seg = _route.Segments()[i];
                // a bond's stretch also lines up so that one of its other cables runs straight into its port
                var len = Math.Max(0.001, Math.Abs(seg.Q.X - seg.P.X) + Math.Abs(seg.Q.Y - seg.P.Y));
                var (nx, ny) = (-(seg.Q.Y - seg.P.Y) / len, (seg.Q.X - seg.P.X) / len);
                var lanes = _lanes.Select(l => (At: new Pt(l.Port.X - nx * l.Lane, l.Port.Y - ny * l.Lane), l.Port, l.Lane)).ToList();
                var v = SnapRoute(seg.Vertical ? seg.P.X + dx : seg.P.Y + dy, seg.Vertical, p, lanes.Select(l => l.At));
                edited = _route.MoveSegment(i, v.Value);
                if (lanes.FindIndex(l => v.With == l.At) is var hit and >= 0 && lanes[hit] is var (_, port, d))
                    Guide(new RouteSnap.Axis(seg.Vertical ? port.X : port.Y, port), seg.Vertical,
                        new Pt(seg.P.X + nx * d, seg.P.Y + ny * d), new Pt(seg.Q.X + nx * d, seg.Q.Y + ny * d));
                else Guide(v, seg.Vertical, seg.P, seg.Q);
                break;
            case "corner" when int.TryParse(arg, out var k) && _route.Corners().FirstOrDefault(c => c.Index == k) is { Point: var at }:
                var q = new Pt(at.X + dx, at.Y + dy);
                var (sx, sy) = (SnapRoute(q.X, true, q), SnapRoute(q.Y, false, q));
                var to = new Pt(sx.Value, sy.Value);
                edited = _route.MoveCorner(k, to);
                Guide(sx, true, to, to);
                Guide(sy, false, to, to);
                break;
            case "end":
                // over another port, card or chip: it will be plugged in there; over its own card a cable's end slides along it
                // (a bond's: the bundle's end at that card, on the edge the pointer is nearer), and an end without a port goes to
                // the card's or chip's edge nearest the pointer (any of the four) and along it
                _replug = _endOf is var (grabbed, grabbedEnd) && State.Project.FindLink(grabbed) is { } grabbedLink
                    ? ReplugAt(p, grabbedLink, grabbedEnd) : ReplugAt(p, cable, arg);
                var end = arg == "a" ? cable.A : cable.B;
                if (_replug is null && State.Layout.Nodes.TryGetValue(end.Node, out var nl) && end.Port is { } endPort && nl.Ports.TryGetValue(endPort, out var anchor))
                    edited = _route.MoveEnd(arg == "a", p, nl, anchor);
                else if (_replug is null && end.Port is null)
                    edited = _route.MoveBoxEnd(arg == "a", p, BoxEndWalls());
                _routeNow = edited;
                Rerender();
                return;
            case "bundle":
                // the middle of the bundle follows the pointer along the card's edges
                var lead = arg == "a" ? cable.A : cable.B;
                if (State.Layout.Nodes.TryGetValue(lead.Node, out var bn) && lead.Port is { } bp && bn.Ports.TryGetValue(bp, out var ba))
                    edited = _route.MoveEnd(arg == "a", new Pt(p.X - _bundleShift.X, p.Y - _bundleShift.Y), bn, ba);
                break;
        }
        if (edited is null) return;
        _routeNow = edited;
        Rerender();
    }

    /// <summary>The cards a moved end's line goes around: every card, chip and zone drawn (not the areas).</summary>
    private List<Rect> BoxEndWalls() =>
        [.. State.Layout.Nodes.Values.Where(n => n.Node is not AreaNode).Select(n => n.Bounds)];

    /// <summary>
    /// Links drawn fresh this frame instead of from the cache: the one being routed, or those between cards that move together
    /// (moved as they are, with their labels and bond rings). A link from a moving card to one that stays isn't drawn until
    /// the drop, when it gets its new route.
    /// </summary>
    private List<RoutedLink> LiveCables()
    {
        if (DraggedCables() is { } d) return d;
        if (LiveLabel() is { } label) return [label];
        if (_moveOffset is not { } o) return [];
        // an end inside a card (a chip) moves with its card
        return [.. State.Layout.Links.Where(rc => _moveStart.ContainsKey(rc.A.CardId) && _moveStart.ContainsKey(rc.B.CardId)).Select(rc => rc.Moved(o.X, o.Y))];
    }

    /// <summary>The links whose route is being dragged, as they are now: the one dragged, or the whole bond when it is a bond's
    /// route (its first cable's, the others alongside); null when nothing is dragged.</summary>
    private List<RoutedLink>? DraggedCables()
    {
        if (_routeNow is not { } r || _segmentCable is null || Routed(_segmentCable) is not { } rc) return null;
        // an end without a port may have moved to another edge (left or right too)
        var live = rc with
        {
            Points = r.Points(),
            A = (r.EndA ?? rc.A) with { Point = r.A, FromAbove = r.AUp },
            B = (r.EndB ?? rc.B) with { Point = r.B, FromAbove = r.BUp },
        };
        // its label goes along: on the longest stretch (left out while another link carries it), and a label moved by hand
        // keeps its share of the line
        if (rc.Label is not null) live = live with { LabelPlaced = false, Label = null };
        if ((_routePart?.StartsWith("end:") == true && _endOf is null) || BondOf(_segmentCable) is not { } bond || bond.Members[0].Id != _segmentCable)
            return [RouteLabel.Place(State.Layout.Ctx, live, LabelCards())];
        var members = bond.Members.Select(m => m.Id == live.Link.Id ? live : Routed(m.Id)).OfType<RoutedLink>().ToList();
        var cards = State.Layout.Nodes.Values.Where(n => n.Node is not AreaNode).Select(n => n.Bounds.Inflate(6)).ToList();
        return CableRouter.Follow(bond, members, l => LinkRenderer.LookOf(State.Layout.Ctx, l).Width, cards);
    }

    /// <summary>The ids of the links drawn fresh while a route is dragged (not from the cache).</summary>
    private HashSet<string> DraggedIds() =>
        _segmentCable is null ? [] : _routePart?.StartsWith("end:") == true && _endOf is null ? [_segmentCable]
            : [.. BondOf(_segmentCable)?.Members.Select(m => m.Id) ?? [_segmentCable]];

    // link drawing is cached per layout; only the dragged links (or those on moved cards) are drawn fresh
    private (DiagramLayout? Layout, string? Skip, string Cables, string Labels, string Over) _cableCache;

    private void BuildCableCache()
    {
        HashSet<string> dragged = _routeNow is not null ? DraggedIds() : LiveLabel() is not null ? [_labelLink!] : [];
        var skip = dragged.Count > 0 ? string.Join(",", dragged) : _moveOffset is not null ? string.Join(",", _moveStart.Keys) : null;
        var moved = dragged.Count == 0 && _moveOffset is not null;
        if (ReferenceEquals(_cableCache.Layout, State.Layout) && _cableCache.Skip == skip) return;
        var cables = new StringBuilder();
        var labels = new StringBuilder();
        var over = new StringBuilder();
        foreach (var c in State.Layout.Links)
        {
            if (moved ? _moveStart.ContainsKey(c.A.CardId) || _moveStart.ContainsKey(c.B.CardId) : dragged.Contains(c.Link.Id)) continue;
            LinkRenderer.Render(State.Layout.Ctx, c).WriteTo(c.Over ? over : cables);
            LinkRenderer.Labels(State.Layout.Ctx, c)?.WriteTo(labels);
        }
        _cableCache = (State.Layout, skip, cables.ToString(), labels.ToString(), over.ToString());
    }

    /// <summary>Adds a small detour to the link at <paramref name="p"/> that can be dragged into shape.</summary>
    private Task AddBend(string cableId, Pt p)
    {
        var owner = RouteOwner(cableId);
        if (State.Project.FindLink(owner) is not { } cable || Routed(owner) is not { } rc) return Task.CompletedTask;
        State.Dispatch(RouteEdit.From(rc).AddBend(p).ToCommand(State.Project, cable, State.Layout.Nodes));
        return Task.CompletedTask;
    }

    /// <summary>The corner index of a "corner:3" handle, or null for other handles.</summary>
    private static int? CornerHandle(string? handle) =>
        handle is not null && handle.StartsWith("corner:") && int.TryParse(handle[7..], out var k) ? k : null;

    private void SelectCorner(string cableId, int index)
    {
        _corner = (cableId, index, State.Layout);
        Rerender();
    }

    /// <summary>The picked corner, while its cable is selected and the route hasn't changed since.</summary>
    private (string Cable, int Index)? SelectedCorner() =>
        _corner is { } c && State.Selection.Cable == c.Cable && ReferenceEquals(c.Layout, State.Layout) ? (c.Cable, c.Index) : null;

    private bool CanRemoveCorner(string cableId, int index) =>
        Routed(RouteOwner(cableId)) is { } rc && RouteEdit.From(rc).WithoutCorner(index) is not null;

    /// <summary>Removes a corner of a link's route (a bond's: of all its cables), in one undo step, or says why it has to stay.</summary>
    private void RemoveCorner(string cableId, int index)
    {
        _corner = null;
        var owner = RouteOwner(cableId);
        if (State.Project.FindLink(owner) is not { } cable || Routed(owner) is not { } rc) return;
        if (RouteEdit.From(rc).WithoutCorner(index) is { } edit) State.Dispatch(edit.ToCommand(State.Project, cable, State.Layout.Nodes));
        else State.Fail(L["This corner has to stay: the cable needs it to get from one port to the other."]);
    }

    // ================================================================ markup

    private string CablesMarkup()
    {
        BuildCableCache();
        var live = LiveCables().Where(c => !c.Over).ToList();
        if (live.Count == 0) return _cableCache.Cables;
        var sb = new StringBuilder(_cableCache.Cables);
        foreach (var c in live) LinkRenderer.Render(State.Layout.Ctx, c).WriteTo(sb);
        return sb.ToString();
    }

    /// <summary>The labels of all links: over every line, so none runs through one.</summary>
    private string LabelsMarkup()
    {
        BuildCableCache();
        var live = LiveCables();
        if (live.Count == 0) return _cableCache.Labels;
        var sb = new StringBuilder(_cableCache.Labels);
        foreach (var c in live) LinkRenderer.Labels(State.Layout.Ctx, c)?.WriteTo(sb);
        return sb.ToString();
    }

    /// <summary>Links to something inside a card: over the cards (their labels are with the others).</summary>
    private string OverMarkup()
    {
        BuildCableCache();
        var live = LiveCables().Where(c => c.Over).ToList();
        if (live.Count == 0) return _cableCache.Over;
        var sb = new StringBuilder(_cableCache.Over);
        foreach (var c in live) LinkRenderer.Render(State.Layout.Ctx, c).WriteTo(sb);
        return sb.ToString();
    }

    private string OverlayMarkup()
    {
        var t = State.Layout.Ctx.Theme;
        var sel = t.Selection;
        var sb = new StringBuilder();
        string F(double v) => SvgEl.F(v);

        // hover: a faint outline on the card under the pointer
        if (_gesture == Gesture.None && _hoverNode is { } hov && !State.Selection.Nodes.Contains(hov) && State.Layout.Nodes.TryGetValue(hov, out var hl))
        {
            var hr = hl.Bounds.Inflate(6);
            sb.Append($"<rect class=\"hover\" x=\"{F(hr.X)}\" y=\"{F(hr.Y)}\" width=\"{F(hr.W)}\" height=\"{F(hr.H)}\" rx=\"16\" fill=\"none\" stroke=\"{sel}\" stroke-opacity=\"0.45\" stroke-width=\"1.5\" vector-effect=\"non-scaling-stroke\" pointer-events=\"none\"/>");
        }

        foreach (var id in State.Selection.Nodes)
        {
            if (State.RectOf(id) is not { } r0) continue;
            var shift = OffsetOf(TopOf(id));
            var r = r0.Offset(shift.X, shift.Y);
            var nested = State.Project.Find(id)?.Parent is not null;
            var rr = r.Inflate(nested ? 3 : 6);
            sb.Append($"<rect class=\"sel\" x=\"{F(rr.X)}\" y=\"{F(rr.Y)}\" width=\"{F(rr.W)}\" height=\"{F(rr.H)}\" rx=\"{(nested ? 11 : 16)}\" fill=\"none\" stroke=\"{sel}\" stroke-width=\"2\" vector-effect=\"non-scaling-stroke\"/>");
        }
        if (State.Selection.Cable is { } cid && Routed(cid) is not null)
        {
            var live = DraggedCables();
            RoutedLink? Now(string id) => live?.FirstOrDefault(l => l.Link.Id == id) ?? Routed(id);
            // a bond reads as one link: all its cables light up
            foreach (var id in BondOf(cid)?.Members.Select(m => m.Id) ?? [cid])
                if (Now(id) is { } lit)
                    sb.Append($"<path d=\"{Draw.Rounded(lit.Points, 10)}\" fill=\"none\" stroke=\"{sel}\" stroke-opacity=\"0.55\" stroke-width=\"{F(LinkRenderer.LookOf(State.Layout.Ctx, lit.Link).Width + 8)}\" stroke-linecap=\"round\" stroke-linejoin=\"round\" pointer-events=\"none\"/>");
            var rc = Now(cid)!;
            if ((_gesture != Gesture.Segment || _routePart?.StartsWith("seg:") != true) && Now(RouteOwner(cid)) is { } owner)
            {
                // corners move both stretches, ends slide along the card (or to its other edge). A bond's corners are its
                // route's (its first cable's), drawn in the middle of the bundle.
                var middle = owner.Bond is { Middle: not 0 } mark ? CableRouter.Offset(owner.Points, mark.Middle) : null;
                Pt Shown(Pt pt)
                {
                    if (middle is null) return pt;
                    var i = Enumerable.Range(0, owner.Points.Count).FirstOrDefault(j => Math.Abs(owner.Points[j].X - pt.X) < 0.01 && Math.Abs(owner.Points[j].Y - pt.Y) < 0.01, -1);
                    return i >= 0 ? middle[i] : pt;
                }
                var picked = _gesture == Gesture.None ? SelectedCorner()?.Index : null;
                foreach (var (k, corner) in RouteEdit.From(owner).Corners())
                {
                    // the picked one is filled and a little bigger (Delete removes it)
                    var pt = Shown(corner);
                    var (r, fill) = k == picked ? (6.5, sel) : (4.5, "#0b0f15");
                    sb.Append($"<g class=\"handle{(k == picked ? " picked" : null)}\" data-handle=\"corner:{k}\" style=\"cursor:move\">")
                      .Append($"<circle cx=\"{F(pt.X)}\" cy=\"{F(pt.Y)}\" r=\"10\" fill=\"transparent\"/>")
                      .Append($"<rect x=\"{F(pt.X - r)}\" y=\"{F(pt.Y - r)}\" width=\"{F(2 * r)}\" height=\"{F(2 * r)}\" rx=\"2\" fill=\"{fill}\" stroke=\"{sel}\" stroke-width=\"2\" vector-effect=\"non-scaling-stroke\"/>")
                      .Append("</g>");
                }
            }
            var ends = new List<(Pt At, string Handle)>();
            if (BondOf(cid) is { } selBond && Now(selBond.Members[0].Id) is { } leadNow)
            {
                // a bond: on a port row every cable's end (each plugs in elsewhere); else one end for the bundle
                foreach (var (leadEnd, name) in new[] { (leadNow.A, "a"), (leadNow.B, "b") })
                {
                    if (!leadEnd.OnRow)
                    {
                        var cables = selBond.Members.Select(m => Now(m.Id)).OfType<RoutedLink>().Select(r => r.A.NodeId == leadEnd.NodeId ? r.A.Point : r.B.Point).ToList();
                        ends.Add((new Pt(cables.Average(q => q.X), cables.Average(q => q.Y)), $"bundle:{name}"));
                        continue;
                    }
                    foreach (var m in selBond.Members)
                        if (Now(m.Id) is { } mr)
                            ends.Add(mr.A.NodeId == leadEnd.NodeId ? (mr.A.Point, $"end:a:{m.Id}") : (mr.B.Point, $"end:b:{m.Id}"));
                }
            }
            else ends.AddRange([(rc.A.Point, "end:a"), (rc.B.Point, "end:b")]);
            foreach (var (pt, name) in ends)
                sb.Append($"<g class=\"handle\" data-handle=\"{name}\" style=\"cursor:grab\">")
                  .Append($"<circle cx=\"{F(pt.X)}\" cy=\"{F(pt.Y)}\" r=\"11\" fill=\"transparent\"/>")
                  .Append($"<circle cx=\"{F(pt.X)}\" cy=\"{F(pt.Y)}\" r=\"6\" fill=\"{sel}\" stroke=\"#0b0f15\" stroke-width=\"2\" vector-effect=\"non-scaling-stroke\"/>")
                  .Append("</g>");
        }
        if (_gesture == Gesture.MoveNodes && AreaUnderMove() is { } into)
        {
            // dropping a card into an area (a room, a rack, a site): its frame lights up
            var ar = into.Inflate(4);
            sb.Append($"<rect x=\"{F(ar.X)}\" y=\"{F(ar.Y)}\" width=\"{F(ar.W)}\" height=\"{F(ar.H)}\" rx=\"20\" fill=\"#3fb950\" fill-opacity=\"0.05\" stroke=\"#3fb950\" stroke-width=\"2\" vector-effect=\"non-scaling-stroke\" pointer-events=\"none\"/>");
        }
        foreach (var (a, b) in _guides)
            sb.Append($"<line x1=\"{F(a.X)}\" y1=\"{F(a.Y)}\" x2=\"{F(b.X)}\" y2=\"{F(b.Y)}\" stroke=\"#f778ba\" stroke-width=\"1\" stroke-dasharray=\"4 4\" vector-effect=\"non-scaling-stroke\" pointer-events=\"none\"/>");
        // free ports of cards without a port row sit on the card's edge: show them on hover and selection
        if (_gesture == Gesture.None)
        {
            var shown = State.Selection.Nodes.Where(id => State.Layout.Nodes.ContainsKey(id)).ToHashSet();
            if (_hoverNode is not null) shown.Add(_hoverNode);
            foreach (var id in shown) AppendEdgePorts(sb, id, sel);
        }
        AppendSelectedPorts(sb, sel);
        if (_hoverPort is not null && _gesture == Gesture.None && (!_hoverPortUsed || IsRowPort(_hoverPort)))
            AppendPortRing(sb, _hoverPort, sel, _hoverPortUsed ? 0.5 : 1);
        if (_gesture == Gesture.Cable && _cableFrom is not null)
        {
            const string target = "#3fb950";
            var end = _cursor;
            if (_cableTarget is not null)
            {
                AppendPortRing(sb, _cableTarget, target);
                var tl = State.Layout.Nodes[_cableTarget.Node];
                end = Nearest(tl, tl.Ports[_cableTarget.Port], _cursor);
            }
            else if (_cableCard is not null && State.Layout.Nodes.TryGetValue(_cableCard, out var cl))
            {
                // dropping on the card: its first free port (or a new one) takes the cable
                var cr = cl.Bounds.Inflate(6);
                sb.Append($"<rect x=\"{F(cr.X)}\" y=\"{F(cr.Y)}\" width=\"{F(cr.W)}\" height=\"{F(cr.H)}\" rx=\"16\" fill=\"{target}\" fill-opacity=\"0.06\" stroke=\"{target}\" stroke-width=\"2\" vector-effect=\"non-scaling-stroke\" pointer-events=\"none\"/>");
                AppendEdgePorts(sb, _cableCard, target);
                if (Connections.FirstFreePort(State.Project, _cableCard, _cableFrom) is { } free && cl.Ports.TryGetValue(free.Id, out var fa))
                {
                    AppendPortRing(sb, new PortRef(_cableCard, free.Id), target);
                    end = Nearest(cl, fa, _cursor);
                }
            }
            sb.Append($"<path d=\"M{F(_cableFromPt.X)},{F(_cableFromPt.Y)} L{F(_cableFromPt.X)},{F((_cableFromPt.Y + end.Y) / 2)} L{F(end.X)},{F((_cableFromPt.Y + end.Y) / 2)} L{F(end.X)},{F(end.Y)}\" fill=\"none\" stroke=\"{sel}\" stroke-width=\"3\" stroke-dasharray=\"6 4\" pointer-events=\"none\"/>");
        }
        if (_gesture == Gesture.Reorder)
        {
            if (_ghost is not null && _pressedId is not null && State.Project.Find(_pressedId) is { } dragged)
                AppendDropCandidates(sb, dragged.Kind, sel);
            if (_ghost is { } g)
                sb.Append($"<rect x=\"{F(g.X)}\" y=\"{F(g.Y)}\" width=\"{F(g.W)}\" height=\"{F(g.H)}\" rx=\"9\" fill=\"{sel}\" fill-opacity=\"0.12\" stroke=\"{sel}\" stroke-dasharray=\"5 4\" pointer-events=\"none\"/>");
            if (_drop is { Region.Kind: "card" } cd)
            {
                // onto another card: the whole card lights up, as for a palette drop
                var r = cd.Owner.Bounds.Inflate(6);
                sb.Append($"<rect x=\"{F(r.X)}\" y=\"{F(r.Y)}\" width=\"{F(r.W)}\" height=\"{F(r.H)}\" rx=\"16\" fill=\"#3fb950\" fill-opacity=\"0.08\" stroke=\"#3fb950\" stroke-width=\"2\" vector-effect=\"non-scaling-stroke\" pointer-events=\"none\"/>");
            }
            else if (_drop is { Region.Kind: "into" } id && id.Owner.Regions.FirstOrDefault(x => x.Id == id.Region.Container && x.Kind == "item") is { } target)
            {
                // onto an item (a VM): the item lights up, it goes inside it
                var r = id.Owner.Abs(target.Rect).Inflate(4);
                sb.Append($"<rect x=\"{F(r.X)}\" y=\"{F(r.Y)}\" width=\"{F(r.W)}\" height=\"{F(r.H)}\" rx=\"12\" fill=\"#3fb950\" fill-opacity=\"0.08\" stroke=\"#3fb950\" stroke-width=\"2\" vector-effect=\"non-scaling-stroke\" pointer-events=\"none\"/>");
            }
            else if (_drop is { } d)
            {
                var r = d.Owner.Abs(d.Region.Rect);
                var y = d.Owner.Y + d.Slot.Y;
                sb.Append($"<rect x=\"{F(r.X)}\" y=\"{F(r.Y)}\" width=\"{F(r.W)}\" height=\"{F(r.H)}\" rx=\"10\" fill=\"{sel}\" fill-opacity=\"0.06\" stroke=\"{sel}\" stroke-opacity=\"0.5\" pointer-events=\"none\"/>");
                sb.Append($"<line x1=\"{F(r.X + 4)}\" y1=\"{F(y)}\" x2=\"{F(r.Right - 4)}\" y2=\"{F(y)}\" stroke=\"{sel}\" stroke-width=\"3\" stroke-linecap=\"round\" pointer-events=\"none\"/>");
            }
        }
        AppendTileDrag(sb, sel);
        AppendLinkGesture(sb, sel);
        AppendPalettePreview(sb, sel);
        HandlesMarkup(sb);
        return sb.ToString();
    }

    private bool IsRowPort(PortRef r) => State.Layout.Nodes.TryGetValue(r.Node, out var n) && n.Ports.TryGetValue(r.Port, out var a) && a.OnRow;

    /// <summary>Dots on the free ports of a card without a port row (its ports sit on the card's top and bottom edge).</summary>
    private void AppendEdgePorts(StringBuilder sb, string nodeId, string color)
    {
        if (!State.Layout.Nodes.TryGetValue(nodeId, out var n)) return;
        string F(double v) => SvgEl.F(v);
        var bg = State.Layout.Ctx.Theme.Background;
        foreach (var a in n.Ports.Values)
        {
            if (a.OnRow || State.Project.LinkAt(nodeId, a.PortId) is not null) continue;
            foreach (var pt in new[] { n.Abs(a.Top), n.Abs(a.Bottom) })
                sb.Append($"<circle class=\"port-dot\" cx=\"{F(pt.X)}\" cy=\"{F(pt.Y)}\" r=\"6\" fill=\"{bg}\" stroke=\"{color}\" stroke-width=\"2\" vector-effect=\"non-scaling-stroke\" pointer-events=\"none\"/>");
        }
    }

    private void AppendPortRing(StringBuilder sb, PortRef r, string color, double opacity = 1)
    {
        if (!State.Layout.Nodes.TryGetValue(r.Node, out var n) || !n.Ports.TryGetValue(r.Port, out var a)) return;
        string F(double v) => SvgEl.F(v);
        if (a.JackFrame is { } frame)
        {
            var rr = n.Abs(frame);
            sb.Append($"<rect x=\"{F(rr.X)}\" y=\"{F(rr.Y)}\" width=\"{F(rr.W)}\" height=\"{F(rr.H)}\" rx=\"8\" fill=\"none\" stroke=\"{color}\" stroke-opacity=\"{F(opacity)}\" stroke-width=\"2\" pointer-events=\"none\"/>");
        }
        else
        {
            foreach (var pt in new[] { n.Abs(a.Top), n.Abs(a.Bottom) })
                sb.Append($"<circle cx=\"{F(pt.X)}\" cy=\"{F(pt.Y)}\" r=\"7\" fill=\"{color}\" fill-opacity=\"0.25\" stroke=\"{color}\" stroke-width=\"2\" pointer-events=\"none\"/>");
        }
    }

    // ================================================================ palette

    [JSInvokable]
    public async Task OnPaletteDrop(string key, double x, double y)
    {
        _paletteDrag = null;
        if (AddPreset(key, new Pt(x, y), dropped: true) is { } why) await ShowHintAt(new Pt(x, y), why);
    }

    // ---- why a drop did nothing: said at the pointer, not in the status bar
    private sealed record HintState(string Text, double Left, double Top);
    private HintState? _hint;
    private int _hintId;

    private async Task ShowHintAt(Pt p, string text)
    {
        var pos = await Js.Invoke<LocalPoint>("toLocal", p.X, p.Y);
        var id = ++_hintId;
        // centred below the pointer, kept inside the canvas (the bubble is at most 280 px wide)
        _hint = new HintState(text, Math.Clamp(pos.X, 148, Math.Max(148, pos.W - 148)), Math.Min(pos.Y, Math.Max(0, pos.H - 96)));
        Rerender();
        await Task.Delay(6000);
        if (id != _hintId) return;
        _hint = null;
        Rerender();
    }

    /// <summary>A palette item being dragged over the canvas (null key: it left or was dropped). Drives the drop preview.</summary>
    [JSInvokable]
    public void OnPaletteDragOver(string? key, double x, double y)
    {
        (string, Pt)? next = key is null ? null : (key, new Pt(Math.Round(x / 4) * 4, Math.Round(y / 4) * 4));
        if (next == _paletteDrag) return;
        if (_paletteDrag is null) _presetSize.Clear();   // a new drag: sizes may depend on the project (network table, legend)
        _paletteDrag = next;
        Rerender();
    }

    private (string Key, Pt At)? _paletteDrag;
    private readonly Dictionary<string, (double W, double H)> _presetSize = [];

    /// <summary>Where a nested palette item dropped at a point goes: the container, its zone column and slot, and the area to highlight.</summary>
    private sealed record DropTarget(string? Parent, int? Column, int? Index, Rect Highlight);

    private DropTarget? DropTargetAt(string kind, Pt at)
    {
        foreach (var n in TopDown)
        {
            var local = new Pt(at.X - n.X, at.Y - n.Y);
            var region = n.Regions.Where(r => r.Takes(kind) && r.Rect.Contains(local) && CanTake(r.Container, kind)).OrderBy(r => r.Rect.W * r.Rect.H).FirstOrDefault();
            if (region is not null)
                return new(region.Container, region.Column >= 0 ? region.Column : null,
                    region.Slots.Count > 0 ? region.Slots.OrderBy(s => Math.Abs(s.Y - local.Y)).First().Index : null,
                    // onto an item: the item lights up
                    n.Abs(region.Kind == "into" && n.Regions.FirstOrDefault(x => x.Id == region.Container && x.Kind == "item") is { } item ? item.Rect : region.Rect));
            if (n.Bounds.Contains(at) && Command.Accepts(n.Node.Kind, kind)) return new(n.Node.Id, null, null, n.Bounds);
            if (n.Bounds.Contains(at) && RegionAt(n, at) is { } inner && CanTake(inner.Id, kind))
                return new(inner.Id, null, null, n.Abs(inner.Rect));
        }
        return null;
    }

    /// <summary>Can the container take a new node of this kind (a new item into an item only one level deep)?</summary>
    private bool CanTake(string? container, string kind) =>
        container is not null && State.Project.Find(container) is { } c && Command.Accepts(c.Kind, kind)
        && (c is not ItemNode || Command.CanHold(State.Project, c, c, holds: false));

    /// <summary>Drop preview: a ghost of a card where it will land, or the container a VM / zone / group goes into.</summary>
    private void AppendPalettePreview(StringBuilder sb, string sel)
    {
        if (_paletteDrag is not { } pd || TemplateSet.BuiltIn.Find(pd.Key) is not { } preset) return;
        string F(double v) => SvgEl.F(v);
        var node = preset.Create();
        if (Command.Accepts(null, node.Kind))
        {
            if (!_presetSize.TryGetValue(pd.Key, out var size))
            {
                var l = NodeRenderer.Render(new RenderContext(State.Project, State.Options), node with { Id = "\u0001ghost", X = 0, Y = 0 });
                _presetSize[pd.Key] = size = (l.Width, l.Height);
            }
            var (x, y) = (Math.Round((pd.At.X - 24) / Grid) * Grid, Math.Round((pd.At.Y - 16) / Grid) * Grid);
            if (AreaAt(new Pt(x + size.W / 2, y + size.H / 2), node is AreaNode ? size.W * size.H : 0, null) is { } into)
            {
                // a new card dropped into an area (a room, a rack, a site): the frame lights up
                var ar = into.Inflate(4);
                sb.Append($"<rect x=\"{F(ar.X)}\" y=\"{F(ar.Y)}\" width=\"{F(ar.W)}\" height=\"{F(ar.H)}\" rx=\"20\" fill=\"#3fb950\" fill-opacity=\"0.05\" stroke=\"#3fb950\" stroke-width=\"2\" vector-effect=\"non-scaling-stroke\" pointer-events=\"none\"/>");
            }
            sb.Append($"<rect x=\"{F(x)}\" y=\"{F(y)}\" width=\"{F(size.W)}\" height=\"{F(size.H)}\" rx=\"12\" fill=\"{sel}\" fill-opacity=\"0.08\" stroke=\"{sel}\" stroke-width=\"2\" stroke-dasharray=\"6 4\" vector-effect=\"non-scaling-stroke\" pointer-events=\"none\"/>");
            return;
        }
        AppendDropCandidates(sb, node.Kind, sel);
        if (DropTargetAt(node.Kind, pd.At) is { } t)
        {
            var r = t.Highlight.Inflate(4);
            sb.Append($"<rect x=\"{F(r.X)}\" y=\"{F(r.Y)}\" width=\"{F(r.W)}\" height=\"{F(r.H)}\" rx=\"12\" fill=\"#3fb950\" fill-opacity=\"0.08\" stroke=\"#3fb950\" stroke-width=\"2\" vector-effect=\"non-scaling-stroke\" pointer-events=\"none\"/>");
        }
    }

    /// <summary>
    /// Add a palette item: dropped = at the point (into the container under it, or top-level);
    /// clicked = on a free spot outside the areas (next in the internet → ISP → firewall → switch → devices → servers order,
    /// or near <paramref name="at"/>, the middle of the view), or into the selected area, scrolled into view; a nested item
    /// goes into the selection, or into the only container that takes it. The new item is selected and its name is ready to type over.
    /// </summary>
    /// <returns>Null when it was added, else why not (the caller shows it next to the palette item or the drop point).</returns>
    public string? AddPreset(string key, Pt at, bool dropped)
    {
        var preset = TemplateSet.BuiltIn.Find(key);
        if (preset is null) return null;
        var node = preset.Create();
        if (Command.Accepts(null, node.Kind))
        {
            // a click with an area selected puts the card into it (a quick way to fill a rack); not the panels
            if (!dropped && node is not (TitleNode or VlanTableNode or LegendNode)
                && State.Selection.Single is { } area && State.Project.Find(area) is AreaNode { X: not null, Y: not null })
            {
                var into = State.Dispatch(AutoPlace.AddInto(State.Project, node, area, State.Layout.Nodes.ToDictionary(kv => kv.Key, kv => kv.Value.Bounds)));
                if (into.Ok) Added(into.Created[0], node, reveal: true);
                return null;
            }
            Pt spot;
            if (dropped)
                spot = new Pt(Math.Round((at.X - 24) / Grid) * Grid, Math.Round((at.Y - 16) / Grid) * Grid);
            else
                spot = AutoPlace.SpotFor(State.Project, node, at, State.Layout.Nodes.ToDictionary(kv => kv.Key, kv => kv.Value.Bounds));
            var r = State.Dispatch(new AddNode { Node = node with { X = spot.X, Y = spot.Y } });
            if (r.Ok) Added(r.Created[0], node, reveal: !dropped);
            return null;
        }

        // nested kinds: find a container under the point (or the selection when added by click)
        string? parent = null;
        int? column = null;
        int? index = null;
        if (dropped)
        {
            if (DropTargetAt(node.Kind, at) is { } t) (parent, column, index) = (t.Parent, t.Column, t.Index);
        }
        else
        {
            if (State.Selection.Single is { } sel && State.Project.Find(sel) is { } s)
            {
                // into an item only when it holds items already (a VM with its pools); with any other chip selected, beside it
                if (Command.CanHold(State.Project, s, node, holds: false) && (s is not ItemNode || Command.HoldsItems(State.Project, s.Id))) parent = s.Id;
                else if (s.Parent is { } sp && Command.CanHold(State.Project, State.Project.Find(sp), node, holds: false)) parent = sp;
            }
            // nothing that takes it is selected: the only server or NAS (zone, item) or the only zone (group), else ask
            if (parent is null)
            {
                var hosts = AutoPlace.ContainersFor(State.Project, node.Kind);
                var devices = State.Project.Nodes.Any(n => n is DeviceNode);
                if (hosts.Count == 1) parent = hosts[0];
                else
                    return (node.Kind, hosts.Count, devices) switch
                    {
                        ("zone", 0, false) => L["Add a device first: a zone goes inside a device."],
                        ("zone", _, _) => L["Select a device first, or drag the zone onto one."],
                        ("group", 0, _) => L["Add a zone to a device first: a group goes inside a zone."],
                        ("group", _, _) => L["Select a zone first, or drag the group onto one."],
                        ("item", 0, false) => L["Add a device first: VMs, containers, apps and pools go inside a device."],
                        ("item", _, _) => L["Select a device, zone or group first, or drag it onto one."],
                        _ => L["This item needs a container."],
                    };
            }
        }
        if (parent is null)
            return node.Kind switch
            {
                "item" => L["Drop it onto a device, a zone or a group."],
                "group" => L["Drop a group onto a zone."],
                "zone" => L["Drop a zone onto a device."],
                _ => L["This item needs a container."],
            };
        // a zone is named after what its device runs ("Docker" on a NAS); a click puts an item into its device's zone for that
        // type, as a chip beside the others, rather than in the device as a wide card; a click fills a zone's columns evenly
        if (node is ZoneNode z && State.Project.Find(parent) is DeviceNode)
            node = z with { Name = Zones.NameFor(State.Project, parent) };
        if (!dropped && node is ItemNode it && State.Project.Find(parent) is DeviceNode dev && Zones.For(State.Project, dev, it.Type) is { } zone)
            parent = zone.Id;
        if (!dropped && column is null && State.Project.Find(parent) is ZoneNode inZone)
            column = Zones.FreeColumn(State.Project, inZone);
        node = node with { Parent = parent };
        if (column is { } c)
            node = node switch { GroupNode g => g with { Column = c }, ItemNode i => i with { Column = c }, _ => node };
        var res = State.Dispatch(new AddNode { Node = node, Index = index });
        if (res.Ok) Added(res.Created[0], node, reveal: !dropped);
        return null;
    }

    /// <summary>
    /// A new item is selected and takes the keyboard: its name (a note's text) is ready to type over, as after a double-click.
    /// Not for the internet cloud and the network table / legend, whose names rarely change.
    /// </summary>
    private void Added(string id, Node node, bool reveal)
    {
        State.SelectNode(id);
        var rename = node is DeviceNode or ItemNode or ZoneNode or GroupNode or NoteNode or AreaNode or TitleNode;
        _ = InvokeAsync(async () =>
        {
            if (reveal) await RevealAsync(id);
            if (rename && State.Selection.Single == id) await StartRename(id);
        });
    }
}
