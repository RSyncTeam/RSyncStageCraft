using System.Numerics;
using RSyncStageCraft.Core.Furniture;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Core.Actors.Humans;

public readonly record struct HumanActorDraftApply(
    FurnitureDraftApplyStatus Status,
    HumanActorState? Basis,
    Vector3 Position,
    float Yaw,
    string? Message);

/// <summary>
/// The selected own human's typed fields, position and
/// facing only (a human has no scale), as one draft like
/// <see cref="ActorDraft"/>. Editing changes only the draft;
/// <see cref="TryApply"/> gives one transform from the revision the edits
/// started from. Values within display rounding count as unchanged;
/// out-of-bounds or non-finite values are refused before anything is sent.
/// </summary>
public sealed class HumanActorDraft
{
    private const float PositionTolerance = 0.0006f; // shown with three decimals

    private HumanActorState? basis;
    private HumanActorState? latest;

    public RscObjectId? ObjectId => basis?.ObjectId;
    public Vector3 Position { get; private set; }

    /// <summary>Facing in degrees, 0 (inclusive) to 360 (exclusive).</summary>
    public float Facing { get; private set; }

    public bool IsDirty { get; private set; }

    /// <summary>Every frame, with the selected human's authoritative state (null when none).</summary>
    public void Sync(HumanActorState? state, bool locked)
    {
        latest = state;
        if (state is null)
        {
            basis = null;
            IsDirty = false;
            return;
        }
        if (basis is null || basis.ObjectId != state.ObjectId)
        {
            Load(state);
            return;
        }
        if (!IsDirty && !locked)
            Load(state);
    }

    public void Edit(Vector3 position, float facingDegrees)
    {
        if (basis is null)
            return;
        var facing = float.IsFinite(facingDegrees) ? FurnitureTransformDraft.NormalizeDegrees(facingDegrees) : facingDegrees;
        if (position.Equals(Position) && facing.Equals(Facing))
            return;
        Position = position;
        Facing = facing;
        IsDirty = true;
    }

    public void Reset()
    {
        if (latest is not null)
            Load(latest);
        else
        {
            basis = null;
            IsDirty = false;
        }
    }

    public HumanActorDraftApply TryApply()
    {
        if (basis is null || latest is null || latest.ObjectId != basis.ObjectId)
            return new(FurnitureDraftApplyStatus.NoItem, null, default, 0, null);
        if (latest != basis)
        {
            Load(latest);
            return new(FurnitureDraftApplyStatus.Stale, null, default, 0, "It changed meanwhile; showing the current values.");
        }
        if (!float.IsFinite(Position.X) || !float.IsFinite(Position.Y) || !float.IsFinite(Position.Z) || !float.IsFinite(Facing))
            return Invalid("Enter numbers only.");
        var shown = new Vector3(basis.Position.X, basis.Position.Y, basis.Position.Z);
        var position = new Vector3(
            Pick(Position.X, shown.X), Pick(Position.Y, shown.Y), Pick(Position.Z, shown.Z));
        if (!ActorLimits.IsValidPosition(new Vector3State(position.X, position.Y, position.Z)))
            return Invalid($"Coordinates must be between -{ActorLimits.MaximumCoordinate:0} and {ActorLimits.MaximumCoordinate:0}.");
        var turned = DegreesApart(Facing, FacingOf(basis)) > FurnitureTransformDraft.FacingStep;
        if (position == shown && !turned)
        {
            Load(basis);
            return new(FurnitureDraftApplyStatus.NothingChanged, null, default, 0, null);
        }
        IsDirty = false;
        var yaw = turned ? ActorLimits.NormalizeYaw(Facing * MathF.PI / 180f) : basis.Yaw;
        return new(FurnitureDraftApplyStatus.Ready, basis, position, yaw, null);
    }

    /// <summary>The facing of a human in degrees, 0 to 360, as the fields show it.</summary>
    public static float FacingOf(HumanActorState state) =>
        FurnitureTransformDraft.NormalizeDegrees(state.Yaw * 180f / MathF.PI);

    private static HumanActorDraftApply Invalid(string message) => new(FurnitureDraftApplyStatus.Invalid, null, default, 0, message);

    private void Load(HumanActorState state)
    {
        basis = state;
        Position = new Vector3(state.Position.X, state.Position.Y, state.Position.Z);
        Facing = FacingOf(state);
        IsDirty = false;
    }

    private static float DegreesApart(float a, float b)
    {
        var difference = MathF.Abs(a - b) % 360f;
        return difference > 180f ? 360f - difference : difference;
    }

    private static float Pick(float typed, float shown) => MathF.Abs(typed - shown) <= PositionTolerance ? shown : typed;
}
