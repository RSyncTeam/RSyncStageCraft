using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using RSyncStageCraft.Core.Furniture;
using RSyncStageCraft.Core.Location;
using RSyncStageCraft.Core.Protocol;
using RSyncStageCraft.Core.Storage;

namespace RSyncStageCraft.Core.Connection;

internal interface ILayoutWriteTicket
{
    IDisposable LockParent(string path);
    void DiscardStage(string path, byte[] expected);
    void Commit(string staged, string path, byte[] expected, Func<bool>? storageReady);
}

internal enum LayoutScope { Selection, Nearby, Location }

internal sealed class LayoutTooLargeException : IOException { }

/// <summary>Portable, versioned data only. No envelopes, object IDs, owners, paths or session state.</summary>
internal sealed class SharedLayout
{
    internal const float DefaultRadius = 25;
    internal LayoutPreview Original { get; }
    internal Vector3 Anchor { get; }
    private SharedLayout(LayoutPreview original, Vector3 anchor) => (Original, Anchor) = (original, anchor);
    internal SharedLayout WithAnchor(Vector3 point) => FurnitureTransforms.IsValidPosition(point)
        ? new(Original, point) : throw new ArgumentOutOfRangeException(nameof(point));

    private sealed record Document(int Version, SceneLocation Source, Vector3State Anchor, Entry[] Objects);
    [JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
    [JsonDerivedType(typeof(Furnishing), "furniture")]
    [JsonDerivedType(typeof(Point), "light")]
    private abstract record Entry(Vector3State Position);
    private sealed record Furnishing(Vector3State Position, string Identity, RotationState Rotation, byte Stain)
        : Entry(Position);
    private sealed record Point(Vector3State Position, LightColor Color, float Intensity, float Range, Vector3State Scale)
        : Entry(Position);

    private static readonly JsonSerializerOptions Format = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        IgnoreReadOnlyProperties = true,
        MaxDepth = 8,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver().WithAddedModifier(info =>
        {
            if (!info.Type.IsValueType || info.Kind != JsonTypeInfoKind.Object) return;
            // Struct constructors would otherwise silently supply missing zero coordinates.
            foreach (var property in info.Properties)
                if (property.Set != null) property.IsRequired = true;
                else property.Get = null;
        }),
    };

    internal static Vector3 Position(ObjectCreatePayload item) =>
        FurnitureLocalObjectHost.ToVector(item switch
        {
            FurnitureCreatePayload f => f.Position,
            LightCreatePayload l => l.Position,
            _ => throw new InvalidDataException(),
        });

    internal static SharedLayout? Capture(SceneLocation here, IReadOnlyList<AuthoritativeObjectState> states,
        LayoutScope scope, IReadOnlySet<RscObjectId> selected, Vector3? player, float radius = DefaultRadius)
    {
        if (LocationScenes.SceneFor(here) is not { } scene || states.Count > ProtocolLimits.MaximumObjectsPerSnapshot ||
            !Enum.IsDefined(scope) || (scope == LayoutScope.Nearby &&
            (player is not { } center || !FurnitureTransforms.IsValidPosition(center) || !float.IsFinite(radius) || radius <= 0)))
            return null;
        List<ObjectCreatePayload> objects = [];
        foreach (var state in states)
        {
            if (state.Location != here || state is not (FurnitureState or LightState) ||
                (scope == LayoutScope.Selection && !selected.Contains(state.ObjectId))) continue;
            if (!state.IsValid || state.SceneId != scene) return null;
            ObjectCreatePayload item = state switch
            {
                FurnitureState f => new FurnitureCreatePayload(scene, f.FurnitureIdentity, f.Position, f.Rotation, here)
                    { Stain = f.Stain },
                LightState l => new LightCreatePayload(scene, l.LightIdentity, l.Position, l.Scale, here)
                    { Color = l.Color, Intensity = l.Intensity, Range = l.Range },
                _ => throw new InvalidDataException(),
            };
            if (scope != LayoutScope.Nearby || Vector3.Distance(Position(item), player!.Value) <= radius)
                objects.Add(item);
        }
        if (scope == LayoutScope.Selection && objects.Count != selected.Count) return null;
        if (LayoutPreview.Original(here, objects) is not { } preview) return null;
        return new(preview, scope == LayoutScope.Nearby ? player!.Value : Position(objects[0]));
    }

    internal LayoutPreview? Place(SceneLocation here, Vector3? destination, float yaw) =>
        destination is { } point ? LayoutPreview.Relative(Original.Source, Original.Objects, here, Anchor, point, yaw)
            : here == Original.Source ? Original : null;

    internal byte[] Encode()
    {
        Entry[] entries = Original.Objects.Select<ObjectCreatePayload, Entry>(item => item switch
        {
            FurnitureCreatePayload f => new Furnishing(f.Position, f.FurnitureIdentity, f.Rotation, f.Stain),
            LightCreatePayload l => new Point(l.Position, l.Color, l.Intensity, l.Range, l.Scale),
            _ => throw new InvalidDataException(),
        }).ToArray();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new Document(1, Original.Source,
            new(Anchor.X, Anchor.Y, Anchor.Z), entries), Format);
        return bytes.Length <= ProtocolLimits.MaximumControlMessageBytes ? bytes : throw new InvalidDataException();
    }

    internal static SharedLayout Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length is 0 or > ProtocolLimits.MaximumControlMessageBytes) throw new InvalidDataException();
        // Bound the number of entries before materializing the document.
        var reader = new Utf8JsonReader(data, new JsonReaderOptions { MaxDepth = 8 });
        int count = 0;
        bool inList = false;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.StartArray)
            {
                if (reader.CurrentDepth != 1) throw new InvalidDataException();
                inList = true;
            }
            if (reader.TokenType == JsonTokenType.EndArray) inList = false;
            if (inList && reader.CurrentDepth == 2 && reader.TokenType != JsonTokenType.EndObject &&
                (reader.TokenType != JsonTokenType.StartObject || ++count > ProtocolLimits.MaximumObjectsPerSnapshot))
                throw new InvalidDataException();
        }
        var file = JsonSerializer.Deserialize<Document>(data, Format);
        if (file is not { Version: 1, Objects.Length: > 0 and <= ProtocolLimits.MaximumObjectsPerSnapshot } ||
            LocationScenes.SceneFor(file.Source) is not { } scene ||
            !FurnitureTransforms.IsValidPosition(FurnitureLocalObjectHost.ToVector(file.Anchor)))
            throw new InvalidDataException();
        var items = file.Objects.Select<Entry, ObjectCreatePayload>(item => item switch
        {
            Furnishing f => new FurnitureCreatePayload(scene, f.Identity, f.Position, f.Rotation, file.Source)
                { Stain = f.Stain },
            Point l => new LightCreatePayload(scene, "light:point", l.Position, l.Scale, file.Source)
                { Color = l.Color, Intensity = l.Intensity, Range = l.Range },
            _ => throw new InvalidDataException(),
        }).ToArray();
        return new(LayoutPreview.Original(file.Source, items) ?? throw new InvalidDataException(),
            FurnitureLocalObjectHost.ToVector(file.Anchor));
    }

    private static string Parent(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
            Path.GetDirectoryName(path) is not { } parent || StorageFiles.LinkInPath(parent) ||
            (OperatingSystem.IsWindows() && !StorageDestination.LocalFixedDrive(parent)))
            throw new InvalidDataException();
        return parent;
    }

    internal static SharedLayout Read(string path)
    {
        Parent(path);
        if (StorageFiles.IsLink(new FileInfo(path))) throw new InvalidDataException();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > ProtocolLimits.MaximumControlMessageBytes) throw new LayoutTooLargeException();
        if (stream.Length == 0) throw new InvalidDataException();
        var data = new byte[stream.Length];
        stream.ReadExactly(data);
        if (stream.ReadByte() != -1) throw new InvalidDataException();
        return Decode(data);
    }

    internal void Write(string path, ILayoutWriteTicket? ticket = null, Func<bool>? storageReady = null)
    {
        var folder = Parent(path);
        var data = Encode();
        if (storageReady?.Invoke() == false) throw new IOException();
        using var held = ticket?.LockParent(path);
        var temp = Path.Combine(folder, $"rsc-layout-{Guid.NewGuid():N}.tmp");
        var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (stream)
            {
                stream.Write(data);
                stream.Flush(flushToDisk: true);
            }
            if (storageReady?.Invoke() == false) throw new IOException();
            if (ticket == null) File.Move(temp, path, overwrite: false);
            else ticket.Commit(temp, path, data, storageReady);
        }
        catch
        {
            // A failed replacement can leave either name pointing at recovery material.
            // Do not delete an unverified path after releasing the staging handle.
            if (ticket == null) StorageFiles.TryDeleteFile(temp);
            else ticket.DiscardStage(temp, data);
            throw;
        }
    }
}
