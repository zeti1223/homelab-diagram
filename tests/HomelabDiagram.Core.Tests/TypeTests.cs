using HomelabDiagram.Core.Commands;
using HomelabDiagram.Core.Model;
using HomelabDiagram.Core.Templates;

namespace HomelabDiagram.Core.Tests;

/// <summary>Link and port types are stored in project and template files: they must survive saving, sharing, pasting and deleting.</summary>
public class TypeTests
{
    private static readonly LinkType Hdmi = new() { Id = "hdmi", Name = "HDMI", Color = "#c678dd", Pattern = LinePattern.Solid, Width = 1.6, End = LinkEndMark.Arrow };

    private static readonly CustomPortType HdmiPort = new()
    {
        Id = "hdmi-port",
        Name = "HDMI",
        Width = JackWidth.Wide,
        Link = "hdmi",
        Svg = "<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 28 12'><path d='M1 1h26v6l-4 4H5L1 7z' fill='currentColor'/></svg>",
    };

    /// <summary>A pc and a screen joined by an HDMI link between their HDMI ports.</summary>
    private static Project Wired() => Desk() with
    {
        Nodes =
        [
            new DeviceNode { Id = "pc", Name = "pc", Ports = [new Port { Id = "hdmi1", Type = PortType.Other, CustomType = "hdmi-port" }, new Port { Id = "eth0" }] },
            new DeviceNode { Id = "screen", Name = "screen", Ports = [new Port { Id = "eth0" }, new Port { Id = "in1", Type = PortType.Other, CustomType = "hdmi-port" }] },
        ],
        PortTypes = [HdmiPort],
        Links = [],
    };

    private static Project Desk() => new()
    {
        Nodes =
        [
            new DeviceNode { Id = "pc", Name = "pc" },
            new DeviceNode { Id = "screen", Name = "screen" },
        ],
        LinkTypes = [Hdmi],
        HiddenLinkTypes = ["hdmi"],
        Links = [new Link { Id = "pc-screen", Kind = LinkKind.Console, Type = "hdmi", A = new PortRef("pc"), B = new PortRef("screen"), Label = "DP 1.4" }],
    };

    [Fact]
    public void A_project_keeps_its_link_types_and_their_links_through_saving()
    {
        var json = ProjectJson.Serialize(Desk());
        var back = ProjectJson.Deserialize(json);
        Assert.Equal([Hdmi], back.LinkTypes);
        Assert.Equal(["hdmi"], back.HiddenLinkTypes!);
        Assert.Equal(("hdmi", LinkKind.Console), (back.Links[0].Type, back.Links[0].Kind));
        Assert.False(back.Shows(back.Links[0]));
        // a project without link types writes no key for them
        Assert.DoesNotContain("linkTypes", ProjectJson.Serialize(new Project()));
    }

    [Fact]
    public void Deleting_a_link_type_keeps_its_links_as_console_links()
    {
        var r = new RemoveLinkType { Id = "hdmi" }.Apply(Desk());
        Assert.True(r.Ok);
        var link = Assert.Single(r.Project!.Links);
        Assert.Equal((LinkKind.Console, null, "DP 1.4"), (link.Kind, link.Type, link.Label));
        Assert.Empty(r.Project.LinkTypes);
        Assert.Null(r.Project.HiddenLinkTypes);
    }

    [Fact]
    public void Shared_link_types_read_back_and_bad_ones_are_refused_with_a_reason()
    {
        var shared = TemplateFile.Read(TemplateFile.WriteTypes([Hdmi], [HdmiPort]));
        Assert.True(shared.Ok);
        Assert.Equal([Hdmi], shared.File!.LinkTypes);
        Assert.Equal([HdmiPort], shared.File.PortTypes);

        var read = TemplateFile.Read("""
            { "schemaVersion": 1, "linkTypes": [
                { "id": "usb", "name": "USB" },
                { "id": "thick", "name": "Thick", "width": 9 },
                { "id": "usb", "name": "USB again" },
                { "id": "odd", "name": "Odd", "pattern": "zigzag" }
            ] }
            """);
        Assert.Equal(["usb"], read.File!.LinkTypes.Select(t => t.Id));
        Assert.Equal(
        [
            "Link type “{0}” is not valid: {1}",
            "Link type “{0}” has the key “{1}” of a link type before it; kept the first.",
            "Link type “{0}” can't be read: {1}",
        ], read.Problems.Select(p => p.Text));
    }

    [Fact]
    public void Importing_keeps_the_projects_own_link_types_and_gives_a_taken_key_a_new_one()
    {
        var p = Desk();
        var restyled = new LinkType { Id = "video", Name = "hdmi", Color = "#e06c75" };   // the project's HDMI, another look
        var monitor = new LinkType { Id = "hdmi", Name = "Monitor cable" };                            // the project's key, another name
        var usb = new LinkType { Id = "usb", Name = "USB" };
        var result = TypeImport.Into(p, [Hdmi with { Id = "copy" }, restyled, monitor, usb]);
        Assert.Equal((2, 1), (result.Added, result.Same));
        Assert.Equal(["hdmi"], result.Kept);
        Assert.Equal(["Monitor cable"], result.Renamed);
        var after = result.Command!.Apply(p).Project!;
        Assert.Equal(["hdmi", "hdmi-2", "usb"], after.LinkTypes.Select(t => t.Id));
        Assert.Equal(Hdmi, after.FindLinkType("hdmi"));
    }

    [Fact]
    public void A_project_keeps_its_port_types_and_deleting_one_keeps_its_ports()
    {
        var p = Wired();
        var back = ProjectJson.Deserialize(ProjectJson.Serialize(p));
        Assert.Equal([HdmiPort], back.PortTypes);
        Assert.Equal("hdmi-port", back.Find<DeviceNode>("pc")!.Ports[0].CustomType);
        Assert.DoesNotContain("portTypes", ProjectJson.Serialize(new Project()));

        var r = new RemovePortType { Id = "hdmi-port" }.Apply(p);
        Assert.True(r.Ok);
        var port = r.Project!.Find<DeviceNode>("pc")!.Ports[0];
        Assert.Equal(("hdmi1", PortType.Other, null), (port.Id, port.Type, port.CustomType));
    }

    [Fact]
    public void A_drag_from_a_typed_port_makes_its_link_and_a_cable_leaves_those_ports_out()
    {
        var p = Wired();
        // port to port: the HDMI link, not a cable
        var link = Connections.PortToPort(p, new PortRef("pc", "hdmi1"), new PortRef("screen", "eth0"));
        Assert.Equal((LinkKind.Console, "hdmi", (string?)null), (link.Kind, link.Type, link.SpeedSet));
        // dropped on the card: into its free HDMI port
        var after = Connections.ConnectToNode(p, new PortRef("pc", "hdmi1"), "screen").Apply(p).Project!;
        var made = Assert.Single(after.Links);
        Assert.Equal(("in1", LinkKind.Console, "hdmi"), (made.B.Port, made.Kind, made.Type));
        // a network cable goes into a port that takes one
        Assert.Equal("eth0", Connections.FirstFreePort(p, "screen", new PortRef("pc", "eth0"))!.Id);
        Assert.Equal("eth0", Connections.FirstFreePort(p, "screen")!.Id);
    }

    [Fact]
    public void Importing_gives_a_port_type_the_key_its_link_type_has_in_the_project()
    {
        var p = Desk();   // has HDMI as "hdmi"
        var file = TemplateFile.Read(TemplateFile.WriteTypes([Hdmi with { Id = "video" }], [HdmiPort with { Link = "video" }])).File!;
        var result = TypeImport.Into(p, file.LinkTypes, file.PortTypes);
        Assert.Equal((0, 1, 1), (result.LinkTypes, result.PortTypes, result.Same));
        Assert.Equal("hdmi", result.Command!.Apply(p).Project!.FindPortType("hdmi-port")!.Link);
    }

    [Fact]
    public void Pasting_into_another_diagram_brings_the_link_and_port_types_along()
    {
        var p = Wired();
        p = new Connect { Link = new Link { Id = "", Kind = LinkKind.Console, Type = "hdmi", A = new PortRef("pc", "hdmi1"), B = new PortRef("screen", "in1") } }.Apply(p).Project!;
        var clip = ClipboardOps.FromJson(ClipboardOps.ToJson(ClipboardOps.Copy(p, ["pc", "screen"])))!;
        var r = ClipboardOps.Paste(new Project(), clip).Command.Apply(new Project());
        Assert.True(r.Ok, r.Error);
        Assert.Equal([Hdmi], r.Project!.LinkTypes);
        Assert.Equal([HdmiPort], r.Project.PortTypes);
        Assert.Equal("hdmi", Assert.Single(r.Project.Links).Type);
    }
}
