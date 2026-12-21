using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using HomelabDiagram.Core.Commands;
using HomelabDiagram.Core.Templates;

namespace HomelabDiagram.Core.Model;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true,
    WriteIndented = true,
    AllowTrailingCommas = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    RespectRequiredConstructorParameters = true,
    AllowOutOfOrderMetadataProperties = true)]
[JsonSerializable(typeof(Project))]
[JsonSerializable(typeof(Node))]
[JsonSerializable(typeof(Port))]
[JsonSerializable(typeof(Link))]
[JsonSerializable(typeof(LinkKind))]
[JsonSerializable(typeof(Vlan))]
[JsonSerializable(typeof(LinkType))]
[JsonSerializable(typeof(CustomPortType))]
[JsonSerializable(typeof(Meta))]
[JsonSerializable(typeof(Redaction))]
[JsonSerializable(typeof(Command))]
[JsonSerializable(typeof(ImmutableList<Command>))]
[JsonSerializable(typeof(JsonObject))]
[JsonSerializable(typeof(ClipData))]
[JsonSerializable(typeof(TemplateFile))]
[JsonSerializable(typeof(Template))]
internal partial class ProjectJsonContext : JsonSerializerContext;

/// <summary>Read/write the .homelab.json project file and commands.</summary>
public static class ProjectJson
{
    public static JsonSerializerOptions Options => ProjectJsonContext.Default.Options;

    public static string Serialize(Project p) => JsonSerializer.Serialize(p, ProjectJsonContext.Default.Project);

    private static readonly JsonDocumentOptions ReadOptions = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

    /// <summary>Top-level properties only a project file has; a JSON object with none of them is something else.</summary>
    private static readonly string[] ProjectKeys = ["schemaVersion", "nodes", "links", "cables", "vlans", "meta"];

    /// <summary>
    /// False for JSON that is clearly not a project (an array, or an object without schemaVersion, nodes, links, cables, vlans
    /// or meta), so the editor can refuse it instead of opening an empty diagram. Broken JSON counts as a project:
    /// <see cref="Deserialize"/> then says where it breaks.
    /// </summary>
    public static bool LooksLikeProject(string json)
    {
        try
        {
            return JsonNode.Parse(json, documentOptions: ReadOptions) is JsonObject o && ProjectKeys.Any(o.ContainsKey);
        }
        catch (JsonException)
        {
            return true;
        }
    }

    /// <summary>Read a project file of any supported version (older files are upgraded, see <see cref="ProjectMigrations"/>).</summary>
    public static Project Deserialize(string json)
    {
        var node = JsonNode.Parse(json, documentOptions: ReadOptions)
                   as JsonObject ?? throw new JsonException("not a project file (expected a JSON object)");
        if (!ProjectKeys.Any(node.ContainsKey))
            throw new JsonException("not a homelab-diagram project file (it has no schemaVersion, nodes, links, vlans or meta)");
        node = ProjectMigrations.Upgrade(node);
        var p = node.Deserialize(ProjectJsonContext.Default.Project) ?? throw new JsonException("empty project file");
        return p with { SchemaVersion = Project.CurrentSchemaVersion, Meta = p.Meta.Migrated() };
    }

    public static string Serialize(Command c) => JsonSerializer.Serialize(c, ProjectJsonContext.Default.Command);
    public static Command DeserializeCommand(string json) =>
        JsonSerializer.Deserialize(json, ProjectJsonContext.Default.Command) ?? throw new JsonException("empty command");

    public static JsonObject ToJsonObject(Node n) =>
        (JsonObject)JsonSerializer.SerializeToNode(n, ProjectJsonContext.Default.Node)!;

    public static Node NodeFromJson(JsonObject o) =>
        o.Deserialize(ProjectJsonContext.Default.Node) ?? throw new JsonException("empty node");

    public static JsonObject ToJsonObject(Port p) =>
        (JsonObject)JsonSerializer.SerializeToNode(p, ProjectJsonContext.Default.Port)!;
    public static Port PortFromJson(JsonObject o) => o.Deserialize(ProjectJsonContext.Default.Port)!;
    public static JsonObject ToJsonObject(Link c) =>
        (JsonObject)JsonSerializer.SerializeToNode(c, ProjectJsonContext.Default.Link)!;
    public static Link LinkFromJson(JsonObject o) => o.Deserialize(ProjectJsonContext.Default.Link)!;
    public static JsonObject ToJsonObject(Vlan v) =>
        (JsonObject)JsonSerializer.SerializeToNode(v, ProjectJsonContext.Default.Vlan)!;
    public static Vlan VlanFromJson(JsonObject o) => o.Deserialize(ProjectJsonContext.Default.Vlan)!;
    public static JsonObject ToJsonObject(LinkType t) =>
        (JsonObject)JsonSerializer.SerializeToNode(t, ProjectJsonContext.Default.LinkType)!;
    public static LinkType LinkTypeFromJson(JsonObject o) => o.Deserialize(ProjectJsonContext.Default.LinkType)!;
    public static JsonObject ToJsonObject(CustomPortType t) =>
        (JsonObject)JsonSerializer.SerializeToNode(t, ProjectJsonContext.Default.CustomPortType)!;
    public static CustomPortType PortTypeFromJson(JsonObject o) => o.Deserialize(ProjectJsonContext.Default.CustomPortType)!;
    public static JsonObject ToJsonObject(Meta m) =>
        (JsonObject)JsonSerializer.SerializeToNode(m, ProjectJsonContext.Default.Meta)!;
    public static Meta MetaFromJson(JsonObject o) => o.Deserialize(ProjectJsonContext.Default.Meta)!;
    public static JsonObject ToJsonObject(Redaction r) =>
        (JsonObject)JsonSerializer.SerializeToNode(r, ProjectJsonContext.Default.Redaction)!;
    public static Redaction RedactionFromJson(JsonObject o) => o.Deserialize(ProjectJsonContext.Default.Redaction)!;

    /// <summary>The project as a JSON object, as in the file (used to compare and patch projects by entity).</summary>
    public static JsonObject ToNode(Project p) =>
        (JsonObject)JsonSerializer.SerializeToNode(p, ProjectJsonContext.Default.Project)!;

    /// <summary>A project from <see cref="ToNode"/>'s output; no migration (the object is already of the current format).</summary>
    public static Project FromNode(JsonObject o) =>
        o.Deserialize(ProjectJsonContext.Default.Project) ?? throw new JsonException("empty project");

    /// <summary>Shallow merge: each property in <paramref name="patch"/> replaces the target's; JSON null removes it.</summary>
    public static JsonObject Merge(JsonObject target, JsonObject patch)
    {
        var result = (JsonObject)target.DeepClone();
        foreach (var (k, v) in patch)
        {
            if (v is null) result.Remove(k);
            else result[k] = v.DeepClone();
        }
        return result;
    }
}
