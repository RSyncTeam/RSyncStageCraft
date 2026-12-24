using System.Numerics;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Core.Furniture;

public sealed class BuildingPreferences
{
    public static IReadOnlyList<float> Distances { get; } = Array.AsReadOnly<float>([.01f, .05f, .1f, .25f, .5f, 1]);
    public static IReadOnlyList<int> Angles { get; } = Array.AsReadOnly<int>([1, 5, 15, 30, 45, 90]);

    public bool SnapPosition { get; set; }
    public bool SnapRotation { get; set; }
    public bool World { get; set; }
    public float Distance { get; set; } = .1f;
    public int Degrees { get; set; } = 15;
    public HashSet<string> Favorites { get; set; } = [];

    // Preserve the two on-disk fields. An existing opt-in on either axis enables the shared toggle.
    public bool SnappingEnabled() => SnapPosition || SnapRotation;

    public void SetSnapping(bool enabled) => SnapPosition = SnapRotation = enabled;

    // Use the original, unsnapped mouse transform on every frame. A stationary axis
    // must stay off-grid even when another axis is moving in world mode.
    public (Vector3 Position, Quaternion Rotation) Snap(Vector3 start, Quaternion facing,
        Vector3 position, Quaternion rotation, bool bypass, bool localAxes = false)
    {
        if (bypass || !SnappingEnabled())
            return (position, rotation);
        if (Distances.Contains(Distance))
        {
            if (localAxes && !World)
            {
                var basis = Quaternion.CreateFromAxisAngle(Vector3.UnitY, FurnitureTransforms.Yaw(facing));
                var delta = Vector3.Transform(position - start, Quaternion.Conjugate(basis));
                var snapped = new Vector3(Axis(0, delta.X), Axis(0, delta.Y), Axis(0, delta.Z));
                position = start + Vector3.Transform(snapped, basis);
            }
            else
                position = new Vector3(Axis(start.X, position.X), Axis(start.Y, position.Y), Axis(start.Z, position.Z));
        }
        if (Angles.Contains(Degrees))
        {
            var yaw = FurnitureTransforms.Yaw(facing);
            var delta = FurnitureTransforms.WrapAngle(FurnitureTransforms.Yaw(rotation) - yaw);
            if (MathF.Abs(delta) >= FurnitureTransforms.AngleEpsilon)
            {
                var step = Degrees * (MathF.PI / 180);
                var turn = World ? Round(yaw + delta, step) - yaw : Round(delta, step);
                rotation = Quaternion.Normalize(Quaternion.CreateFromAxisAngle(Vector3.UnitY, turn) * facing);
            }
            else
                rotation = facing;
        }
        return (position, rotation);

        float Axis(float origin, float value) => MathF.Abs(value - origin) < FurnitureTransforms.PositionEpsilon
            ? origin : World ? Round(value, Distance) : origin + Round(value - origin, Distance);
        static float Round(float value, float step) => MathF.Round(value / step, MidpointRounding.AwayFromZero) * step;
    }
}

// Local values only. Neither creator nor object identity travels through the clipboard.
public sealed record BuildingCopy(Vector3State Position, RotationState? Rotation, byte? Dye,
    LightColor? Color, float? Intensity, float? Range)
{
    public static BuildingCopy? From(AuthoritativeObjectState source) => source switch
    {
        FurnitureState item => new(item.Position, item.Rotation, item.Stain, null, null, null),
        LightState light => new(light.Position, null, null, light.Color, light.Intensity, light.Range),
        _ => null,
    };

    public LightPointPatch LightPatch(LightState target, PasteFields fields) => new(
        fields.Position && Position != target.Position ? Position : null,
        fields.Color && Color != target.Color ? Color : null,
        fields.Intensity && Intensity != target.Intensity ? Intensity : null,
        fields.Range && Range != target.Range ? Range : null);

    public (Vector3 Position, Quaternion Rotation, byte? Stain) FurniturePatch(FurnitureState target, PasteFields fields) =>
        (FurnitureLocalObjectHost.ToVector(fields.Position ? Position : target.Position),
         FurnitureLocalObjectHost.ToQuaternion(fields.Rotation ? Rotation ?? target.Rotation : target.Rotation),
         fields.Dye && Dye != target.Stain ? Dye : null);
}

public sealed class PasteFields
{
    public bool Position;
    public bool Rotation = true;
    public bool Dye;
    public bool Color = true;
    public bool Intensity = true;
    public bool Range = true;
}
