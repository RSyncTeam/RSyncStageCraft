using System.Numerics;
using RSyncStageCraft.Core.Furniture;
using RSyncStageCraft.Core.Location;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Core.Connection;

/// <summary>Immutable preview. The source comes from the layout, independently
/// of the client's current location. Only explicit relative placement may retarget it.</summary>
public sealed class LayoutPreview
{
    public SceneLocation Source { get; }
    public SceneLocation Destination { get; }
    public bool IsRelative { get; }
    public IReadOnlyList<ObjectCreatePayload> Objects { get; }

    private LayoutPreview(SceneLocation source, SceneLocation destination, bool relative, ObjectCreatePayload[] items)
    {
        Source = source;
        Destination = destination;
        IsRelative = relative;
        Objects = Array.AsReadOnly(items);
    }

    public static LayoutPreview? Original(SceneLocation source, IReadOnlyList<ObjectCreatePayload> items) =>
        Prepare(source, items, source, null);

    /// <summary>Apply a world-Y yaw around the source anchor, then translate to the destination anchor.</summary>
    public static LayoutPreview? Relative(SceneLocation source, IReadOnlyList<ObjectCreatePayload> items,
        SceneLocation destination, Vector3 sourceAnchor, Vector3 destinationAnchor, float yawRadians)
    {
        if (!FurnitureTransforms.IsValidPosition(sourceAnchor) ||
            !FurnitureTransforms.IsValidPosition(destinationAnchor) || !float.IsFinite(yawRadians))
            return null;
        return Prepare(source, items, destination,
            new Placement(sourceAnchor, destinationAnchor, Quaternion.CreateFromAxisAngle(Vector3.UnitY, yawRadians)));
    }

    private readonly record struct Placement(Vector3 From, Vector3 To, Quaternion Turn);

    private static LayoutPreview? Prepare(SceneLocation source, IReadOnlyList<ObjectCreatePayload> items,
        SceneLocation destination, Placement? placement)
    {
        if (LocationScenes.SceneFor(source) is not { } origin ||
            LocationScenes.SceneFor(destination) is not { } target ||
            !ProtocolLimits.TryCopyBounded(items, ProtocolLimits.MaximumObjectsPerSnapshot, out var copy) ||
            copy.Length == 0)
            return null;

        for (int i = 0; i < copy.Length; i++)
        {
            var item = copy[i];
            if (item is not (FurnitureCreatePayload or LightCreatePayload) || !item.IsValid ||
                item.Location != source || item.SceneId != origin)
                return null;

            var p = item is FurnitureCreatePayload chair ? chair.Position : ((LightCreatePayload)item).Position;
            var point = new Vector3(p.X, p.Y, p.Z);
            if (!FurnitureTransforms.IsValidPosition(point)) return null;
            if (placement is { } move)
                point = move.To + Vector3.Transform(point - move.From, move.Turn);
            if (!FurnitureTransforms.IsValidPosition(point)) return null;
            var position = new Vector3State(point.X, point.Y, point.Z);
            if (item is FurnitureCreatePayload furniture)
            {
                var r = furniture.Rotation;
                if (!FurnitureTransforms.TryNormalize(new(r.X, r.Y, r.Z, r.W), out var orientation))
                    return null;
                if (placement is not { } transform) continue;
                var turned = Quaternion.Normalize(transform.Turn * orientation);
                copy[i] = furniture with { SceneId = target, Location = destination, Position = position,
                    Rotation = new(turned.X, turned.Y, turned.Z, turned.W) };
            }
            else if (placement.HasValue)
                copy[i] = (LightCreatePayload)item with { SceneId = target, Location = destination, Position = position };
        }
        return new(source, destination, placement.HasValue, copy);
    }
}
