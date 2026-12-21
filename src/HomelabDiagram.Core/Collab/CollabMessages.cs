using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace HomelabDiagram.Core.Collab;

/// <summary>
/// The messages on the WebSocket <see cref="SocketPath"/> between the server and the editors working on one diagram. The server
/// keeps the diagram of each room and decides the order of the changes: an editor sends its change as a command
/// (<see cref="CollabOp"/>), the server applies it and tells everybody (<see cref="CollabApplied"/>), the sender included,
/// which is its confirmation. A change the server can't apply is answered with <see cref="CollabRejected"/>.
/// <para>
/// Each message is one JSON text frame with <c>v</c> (<see cref="Version"/>) and <c>type</c>, camelCase. Fields may be added
/// within a version; a reader skips a <c>type</c> it doesn't know (<see cref="Read"/> gives null).
/// </para>
/// <code>
/// editor → server   hello, op, presence
/// server → editor   snapshot (answer to hello), applied, rejected, peers, error
/// </code>
/// </summary>
public static class CollabWire
{
    public const int Version = 1;
    public const string SocketPath = "/ws/collab";

    /// <summary>Most characters of one command or snapshot; an embedded image is the biggest thing a command carries.</summary>
    public const int MaxCommandLength = 4 * 1024 * 1024;

    private static readonly HashSet<string> Types = ["hello", "snapshot", "op", "applied", "rejected", "presence", "peers", "error"];

    public static string Write(CollabMessage m) => JsonSerializer.Serialize(m, CollabJsonContext.Default.CollabMessage);

    /// <summary>A message from its JSON text; null for a type this version doesn't know. Throws <see cref="JsonException"/> for anything else wrong.</summary>
    public static CollabMessage? Read(string json)
    {
        var o = JsonNode.Parse(json) as JsonObject ?? throw new JsonException("a collab message is a JSON object");
        var v = o["v"] is JsonValue jv && jv.TryGetValue<int>(out var n) ? n : throw new JsonException("a collab message needs its version (v)");
        if (v != Version) throw new JsonException($"collab version {v}, this side speaks {Version}");
        if (o["type"] is not JsonValue jt || !jt.TryGetValue<string>(out var type)) throw new JsonException("a collab message needs a type");
        if (!Types.Contains(type)) return null;
        return o.Deserialize(CollabJsonContext.Default.CollabMessage) ?? throw new JsonException("empty collab message");
    }
}

/// <summary>Somebody working on the diagram, as the others see them.</summary>
public sealed record Peer
{
    public required string ClientId { get; init; }
    public required string Name { get; init; }
    /// <summary>A colour from the room's palette, the same for everybody.</summary>
    public required string Color { get; init; }
    /// <summary>Ids of the nodes this editor has selected.</summary>
    public ImmutableList<string> Selection { get; init; } = [];
    /// <summary>The pointer in diagram coordinates; null when it is outside the canvas.</summary>
    public double? X { get; init; }
    public double? Y { get; init; }
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(CollabHello), "hello")]
[JsonDerivedType(typeof(CollabSnapshot), "snapshot")]
[JsonDerivedType(typeof(CollabOp), "op")]
[JsonDerivedType(typeof(CollabApplied), "applied")]
[JsonDerivedType(typeof(CollabRejected), "rejected")]
[JsonDerivedType(typeof(CollabPresence), "presence")]
[JsonDerivedType(typeof(CollabPeers), "peers")]
[JsonDerivedType(typeof(CollabError), "error")]
public abstract record CollabMessage
{
    public int V { get; init; } = CollabWire.Version;
}

/// <summary>The first message of an editor: which diagram it wants to work on and who it is.</summary>
public sealed record CollabHello : CollabMessage
{
    /// <summary>The diagram (a short name the people agree on); the server makes the room when it is the first one in.</summary>
    public required string Room { get; init; }
    public required string ClientId { get; init; }
    public required string Name { get; init; }
    /// <summary>The access token of a hosted server (null on one without).</summary>
    public string? Token { get; init; }
    /// <summary>The diagram to start the room with, as a project file; used only when the room is new, else ignored.</summary>
    public string? Seed { get; init; }
}

/// <summary>The room's diagram as it is now: the answer to <see cref="CollabHello"/> (also sent again when an editor got out of step).</summary>
public sealed record CollabSnapshot : CollabMessage
{
    public required long Rev { get; init; }
    /// <summary>The project file's JSON.</summary>
    public required string Project { get; init; }
    public ImmutableList<Peer> Peers { get; init; } = [];
    /// <summary>The colour and name the server gave this editor.</summary>
    public required Peer You { get; init; }
}

/// <summary>A change from an editor: a command as JSON (<c>ProjectJson.Serialize</c>).</summary>
public sealed record CollabOp : CollabMessage
{
    /// <summary>The editor's own id for this change; comes back in <see cref="CollabApplied"/> or <see cref="CollabRejected"/>.</summary>
    public required string OpId { get; init; }
    public required string Command { get; init; }
}

/// <summary>The server applied a change; <see cref="Rev"/> counts the changes of the room, one by one.</summary>
public sealed record CollabApplied : CollabMessage
{
    public required long Rev { get; init; }
    public required string ClientId { get; init; }
    public required string OpId { get; init; }
    public required string Command { get; init; }
}

/// <summary>The server could not apply a change (a command that doesn't fit the diagram as it is now); nothing changed.</summary>
public sealed record CollabRejected : CollabMessage
{
    public required string OpId { get; init; }
    public required string Error { get; init; }
}

/// <summary>Where an editor's pointer and selection are; the server adds name and colour and passes it on in <see cref="CollabPeers"/>.</summary>
public sealed record CollabPresence : CollabMessage
{
    public ImmutableList<string> Selection { get; init; } = [];
    public double? X { get; init; }
    public double? Y { get; init; }
}

/// <summary>Everybody in the room (you included, to be found by <see cref="Peer.ClientId"/>), sent when it changes.</summary>
public sealed record CollabPeers : CollabMessage
{
    public ImmutableList<Peer> Peers { get; init; } = [];
}

public sealed record CollabError : CollabMessage
{
    public const string Unauthorized = "unauthorized";
    public const string BadRequest = "bad_request";
    public const string RoomFull = "room_full";
    public const string VersionMismatch = "version_mismatch";

    public required string Code { get; init; }
    public required string Message { get; init; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    RespectRequiredConstructorParameters = true,
    AllowOutOfOrderMetadataProperties = true)]
[JsonSerializable(typeof(CollabMessage))]
internal partial class CollabJsonContext : JsonSerializerContext;
