using System.Text.Json.Nodes;
using HomelabDiagram.Core.Collab;
using HomelabDiagram.Core.Commands;
using HomelabDiagram.Core.Model;

namespace HomelabDiagram.Core.Tests;

public class CollabTests
{
    /// <summary>A room and the editors in it, with the server's part played by hand: an editor's change is applied to the room and
    /// the answer goes to everybody, so a test decides who gets what and when.</summary>
    private sealed class Net
    {
        public readonly CollabRoom Room = new(TestData.Small());
        public readonly List<CollabSession> Editors = [];

        public CollabSession Join(string id)
        {
            var s = new CollabSession(id);
            s.Reset(Room.Project, Room.Rev);
            Editors.Add(s);
            return s;
        }

        public SyncResult? Send(CollabSession from, CollabOp? op)
        {
            Assert.NotNull(op);
            var r = Room.Apply(op.Command);
            if (!r.Ok) return from.OnRejected(new CollabRejected { OpId = op.OpId, Error = r.Error! });
            SyncResult? own = null;
            foreach (var e in Editors)
            {
                var res = e.OnApplied(new CollabApplied { Rev = r.Rev, ClientId = from.ClientId, OpId = op.OpId, Command = op.Command });
                if (e == from) own = res;
            }
            return own;
        }

        public void AssertSame()
        {
            var room = ProjectJson.Serialize(Room.Project);
            foreach (var e in Editors)
            {
                Assert.Equal(0, e.PendingCount);
                Assert.Equal(room, ProjectJson.Serialize(e.Confirmed));
                Assert.Equal(room, ProjectJson.Serialize(e.Current));
            }
        }
    }

    private static string Json(Project p) => ProjectJson.Serialize(p);
    private static Command Move(string id, double x, double y) => new MoveNode { Id = id, X = x, Y = y };
    private static Command Rename(string id, string name) => new SetNodeProps { Id = id, Props = new JsonObject { ["name"] = name } };

    [Fact]
    public void The_room_applies_changes_in_order_and_refuses_what_does_not_fit()
    {
        var room = new CollabRoom(TestData.Small());
        var ok = room.Apply(ProjectJson.Serialize(Move("pc", 10, 20)));
        Assert.True(ok.Ok);
        Assert.Equal(1, ok.Rev);
        var bad = room.Apply(ProjectJson.Serialize(Move("nope", 1, 1)));
        Assert.False(bad.Ok);
        Assert.Contains("no node", bad.Error);
        Assert.Equal(1, room.Rev);
        Assert.False(room.Apply("{ not json").Ok);
        Assert.Equal(10, ((DeviceNode)room.Project.Find("pc")!).X);
    }

    [Fact]
    public void Editors_who_change_things_at_the_same_time_end_with_the_same_diagram()
    {
        var net = new Net();
        var a = net.Join("a");
        var b = net.Join("b");
        // both edit before they hear of each other's change
        var opA = a.Submit(Move("pc", 11, 12), out _);
        var opB = b.Submit(Move("srv", 21, 22), out _);
        Assert.Equal(11, ((DeviceNode)a.Current.Find("pc")!).X);       // visible at once
        Assert.Equal(21, ((DeviceNode)b.Current.Find("srv")!).X);
        net.Send(a, opA);
        Assert.Equal(11, ((DeviceNode)b.Current.Find("pc")!).X);       // b sees a's change and keeps its own pending one
        Assert.Equal(21, ((DeviceNode)b.Current.Find("srv")!).X);
        net.Send(b, opB);
        net.AssertSame();
    }

    [Fact]
    public void A_change_the_server_refuses_is_taken_out_and_the_editor_shows_the_room_again()
    {
        var net = new Net();
        var a = net.Join("a");
        var b = net.Join("b");
        var opA = a.Submit(new AddNode { Node = new DeviceNode { Id = "nas", Name = "NAS" } }, out _);
        var opB = b.Submit(new AddNode { Node = new DeviceNode { Id = "nas", Name = "Other NAS" } }, out _);
        net.Send(a, opA);
        // b's change now clashes: its pending copy no longer applies on top of a's, and the server says no too
        var res = net.Send(b, opB);
        Assert.NotNull(res);
        Assert.NotEmpty(res.Errors);
        net.AssertSame();
        Assert.Equal("NAS", ((DeviceNode)net.Room.Project.Find("nas")!).Name);
    }

    [Fact]
    public void Undo_takes_back_only_your_own_change_and_leaves_the_others_alone()
    {
        var net = new Net();
        var a = net.Join("a");
        var b = net.Join("b");
        net.Send(a, a.Submit(Move("pc", 11, 12), out _));
        net.Send(b, b.Submit(Rename("srv", "Big server"), out _));
        Assert.True(a.CanUndo);

        net.Send(a, a.Undo(out var error));
        Assert.Null(error);
        net.AssertSame();
        Assert.Equal(0, ((DeviceNode)net.Room.Project.Find("pc")!).X);                 // a's move is gone
        Assert.Equal("Big server", ((DeviceNode)net.Room.Project.Find("srv")!).Name);   // b's rename stays
        Assert.False(a.CanUndo);
        Assert.True(a.CanRedo);
        Assert.False(b.CanRedo);

        net.Send(a, a.Redo(out error));
        Assert.Null(error);
        Assert.Equal(11, ((DeviceNode)net.Room.Project.Find("pc")!).X);
        net.AssertSame();
    }

    [Fact]
    public void Undo_refuses_when_somebody_else_changed_the_same_thing_since()
    {
        var net = new Net();
        var a = net.Join("a");
        var b = net.Join("b");
        net.Send(a, a.Submit(Move("pc", 11, 12), out _));
        net.Send(b, b.Submit(Move("pc", 99, 98), out _));

        Assert.Null(a.Undo(out var error));
        Assert.Contains("someone else changed", error);
        Assert.Equal(99, ((DeviceNode)net.Room.Project.Find("pc")!).X);               // b's move is not overwritten
        net.AssertSame();
    }

    [Fact]
    public void Undoing_a_delete_brings_back_the_node_with_what_was_in_it_and_its_cables_in_their_places()
    {
        var net = new Net();
        var a = net.Join("a");
        var before = Json(net.Room.Project);
        net.Send(a, a.Submit(new RemoveNode { Id = "srv" }, out _));
        Assert.Null(net.Room.Project.Find("srv"));
        Assert.Null(net.Room.Project.Find("ct1"));

        net.Send(a, a.Undo(out var error));
        Assert.Null(error);
        Assert.Equal(before, Json(net.Room.Project));
        net.AssertSame();
    }

    [Fact]
    public void A_changed_order_is_put_back_by_undo()
    {
        var net = new Net();
        var a = net.Join("a");
        var before = Json(net.Room.Project);
        net.Send(a, a.Submit(new ReorderNode { Id = "ct2", Index = 0 }, out var e));
        Assert.Null(e);
        Assert.Equal(["ct2", "ct1"], net.Room.Project.Children("g1").Select(n => n.Id));
        net.Send(a, a.Undo(out e));
        Assert.Null(e);
        Assert.Equal(before, Json(net.Room.Project));
    }

    [Fact]
    public void A_late_joiner_starts_from_the_snapshot_and_follows_on()
    {
        var net = new Net();
        var a = net.Join("a");
        net.Send(a, a.Submit(Move("pc", 5, 6), out _));
        var late = net.Join("late");
        Assert.Equal(1, late.Rev);
        net.Send(late, late.Submit(Move("srv", 7, 8), out _));
        net.AssertSame();
        // a gap in the numbers means the editor missed something: it asks for a snapshot
        var gap = late.OnApplied(new CollabApplied { Rev = late.Rev + 2, ClientId = "x", OpId = "x-1", Command = ProjectJson.Serialize(Move("pc", 1, 1)) });
        Assert.Equal(SyncKind.Desync, gap.Kind);
    }

    [Fact]
    public void Peers_get_colours_names_and_a_room_has_a_limit()
    {
        var room = new CollabRoom(TestData.Small());
        var first = room.Join("a", "Anna")!;
        var second = room.Join("b", "Bela")!;
        Assert.NotEqual(first.Color, second.Color);
        Assert.Equal("Anna2", room.Join("a", "Anna2")!.Name);              // the same id again: the same colour
        Assert.Equal(first.Color, room.Join("a", "Anna2")!.Color);
        room.SetPresence("a", ["pc", "nothing"], 10, double.NaN);
        var seen = room.Peers.Single(p => p.ClientId == "a");
        Assert.Equal(["pc"], seen.Selection);
        Assert.Null(seen.Y);
        for (var i = 0; i < CollabRoom.MaxPeers; i++) room.Join($"p{i}", "x");
        Assert.Null(room.Join("one-too-many", "x"));
        room.Leave("b");
        Assert.NotNull(room.Join("one-too-many", "x"));
    }

    [Fact]
    public void The_hub_opens_rooms_by_valid_name_from_the_saved_project_or_the_seed()
    {
        var saved = new List<(string, long)>();
        var hub = new CollabHub { Load = name => name == "old" ? TestData.Small() : null, Save = (n, _, rev) => saved.Add((n, rev)) };
        Assert.Null(hub.Open("../etc", null));
        Assert.Null(hub.Open(".hidden", null));
        Assert.NotNull(hub.Open("old", null)!.Project.Find("sw"));
        var fresh = hub.Open("new", ProjectJson.Serialize(TestData.Small()))!;
        Assert.NotNull(fresh.Project.Find("pc"));
        Assert.Same(fresh, hub.Open("new", null));
        Assert.Null(hub.Open("broken", "{ nope"));
        fresh.Apply(ProjectJson.Serialize(Move("pc", 1, 2)));
        Assert.Equal([("new", 1L)], saved);
    }

    [Fact]
    public void Messages_round_trip_and_unknown_types_and_versions_are_told_apart()
    {
        CollabMessage[] messages =
        [
            new CollabHello { Room = "lab", ClientId = "a", Name = "Anna", Token = "t", Seed = "{}" },
            new CollabSnapshot { Rev = 3, Project = "{}", You = new Peer { ClientId = "a", Name = "Anna", Color = "#fff" }, Peers = [new Peer { ClientId = "b", Name = "Bela", Color = "#000", Selection = ["pc"], X = 1, Y = 2 }] },
            new CollabOp { OpId = "a-1", Command = "{}" },
            new CollabApplied { Rev = 4, ClientId = "a", OpId = "a-1", Command = "{}" },
            new CollabRejected { OpId = "a-1", Error = "no" },
            new CollabPresence { Selection = ["pc"], X = 1.5, Y = null },
            new CollabPeers { Peers = [new Peer { ClientId = "a", Name = "Anna", Color = "#fff" }] },
            new CollabError { Code = CollabError.Unauthorized, Message = "no" },
        ];
        foreach (var m in messages)
        {
            var json = CollabWire.Write(m);
            Assert.Equal(m.GetType(), CollabWire.Read(json)!.GetType());
        }
        Assert.Null(CollabWire.Read("""{"v":1,"type":"from-the-future"}"""));
        Assert.Throws<System.Text.Json.JsonException>(() => CollabWire.Read("""{"v":2,"type":"hello"}"""));
        Assert.Throws<System.Text.Json.JsonException>(() => CollabWire.Read("""{"type":"hello"}"""));
    }
}
