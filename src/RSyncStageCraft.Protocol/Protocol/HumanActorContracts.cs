namespace RSyncStageCraft.Core.Protocol;

/// <summary>
/// Protocol 7: the shared human actor's bounds. The server and every client
/// validate against the same values.
/// </summary>
public static class HumanActorLimits
{
    // There is no separate human cap. Humans share their scene with
    // base-game (BNpc) actors, furniture and lights, and humans and BNpc actors
    // together count towards ActorCapacityPolicy.ActiveMaximumActorsPerScene.

    /// <summary>
    /// The bundle id is the bundle's content hash: exactly 64 lowercase
    /// hexadecimal characters, never normalized.
    /// </summary>
    public static bool IsValidBundleId(string? value)
    {
        if (value is not { Length: 64 })
            return false;
        foreach (var character in value)
        {
            if (character is not ((>= '0' and <= '9') or (>= 'a' and <= 'f')))
                return false;
        }
        return true;
    }
}

/// <summary>
/// Protocol 8: how a shared human's sheathed weapon is shown. Every client
/// applies it through Glamourer at <c>Equipment.Weapon</c> of the bundle's
/// stored state, in memory; the bundle itself never changes. There is no
/// zero member, so a missing value is never a valid default.
/// </summary>
public enum HumanWeaponVisibility
{
    /// <summary>The saved look's own setting, unchanged.</summary>
    AsSavedLook = 1,

    /// <summary>The sheathed weapon is hidden. New humans start here.</summary>
    Hidden = 2,

    /// <summary>The sheathed weapon is shown, over a hidden saved look.</summary>
    Shown = 3,
}

/// <summary>
/// Protocol 7: a shared human actor. It names one immutable appearance bundle
/// by its id (the SHA-256 of the canonical manifest). Only an authorized
/// replacement can change this binding. It carries no label, name,
/// synthetic puppet name, object index, collection or receipt; every client
/// derives those locally. Position and yaw only: no scale and no controls.
/// Owner-only editing, as for every actor. Protocol 8 adds the required
/// <see cref="WeaponVisibility"/>, changed only by <see cref="HumanDisplayPatch"/>.
/// </summary>
public sealed record HumanActorState(
    RscObjectId ObjectId,
    ObjectRevision Revision,
    RscUserId OwnerId,
    RscSceneId? SceneId,
    string AppearanceBundleId,
    Vector3State Position,
    float Yaw,
    HumanWeaponVisibility WeaponVisibility)
    : AuthoritativeObjectState(ObjectId, Revision, SceneId)
{
    // Zero is the initial appearance. On explicit replacement the authority
    // stamps the resulting object revision, even for an identical bundle.
    public long AppearanceRevision { get; init; }
    public string BodyPose { get; init; } = HumanBodyPose.Idle;

    public override RscObjectKind Kind => RscObjectKind.Human;

    public override bool IsValid =>
        CommonIsValid && HumanBodyPose.IsKnown(BodyPose) && AppearanceRevision >= 0 && AppearanceRevision <= Revision.Value &&
        OwnerId.IsValid &&
        HumanActorLimits.IsValidBundleId(AppearanceBundleId) &&
        ActorLimits.IsValidPosition(Position) &&
        ActorLimits.IsValidYaw(Yaw) &&
        Enum.IsDefined(WeaponVisibility);
}

/// <summary>
/// Protocol 7: creates a shared human actor from one of the caller's own,
/// group-published, format-3 appearance bundles. The server checks the
/// bundle; a create never carries appearance content. Protocol 8 adds the
/// required <see cref="WeaponVisibility"/>; the client creates every new
/// human with <see cref="HumanWeaponVisibility.Hidden"/>.
/// </summary>
public sealed record HumanActorCreatePayload(
    RscSceneId? SceneId,
    string AppearanceBundleId,
    Vector3State Position,
    float Yaw,
    HumanWeaponVisibility WeaponVisibility,
    SceneLocation? Location = null)
    : ObjectCreatePayload(SceneId, Location)
{
    public override RscObjectKind Kind => RscObjectKind.Human;

    public override bool IsValid =>
        SceneIsValid &&
        HumanActorLimits.IsValidBundleId(AppearanceBundleId) &&
        ActorLimits.IsValidPosition(Position) &&
        ActorLimits.IsValidYaw(Yaw) &&
        Enum.IsDefined(WeaponVisibility);
}

/// <summary>
/// Protocol 7: the owner's human actor transform change, position and yaw
/// only. Separate from <see cref="ActorTransformPatch"/>, which is
/// actor-kind and carries a scale.
/// </summary>
public sealed record HumanTransformPatch(
    Vector3State? Position,
    float? Yaw) : ObjectPatch
{
    public override RscObjectKind Kind => RscObjectKind.Human;
    public override bool IsValid =>
        (Position is not null || Yaw is not null) &&
        (Position is not { } position || ActorLimits.IsValidPosition(position)) &&
        (Yaw is not { } yaw || ActorLimits.IsValidYaw(yaw));
}

/// <summary>
/// Protocol 8: the owner's change to how a human is displayed: the weapon
/// visibility only. It never changes the bundle, position or yaw, and it is
/// separate from <see cref="HumanTransformPatch"/>. Every client redraws the
/// human locally when it applies the change.
/// </summary>
public sealed record HumanDisplayPatch(HumanWeaponVisibility WeaponVisibility) : ObjectPatch
{
    public override RscObjectKind Kind => RscObjectKind.Human;
    public override bool IsValid => Enum.IsDefined(WeaponVisibility);
}

/// <summary>Protocol 11 built-in resting poses. Never put game row IDs on the wire.</summary>
public static class HumanBodyPose
{
    public const string Idle = "idle";
    // Append-only semantic keys. Bump on any change to the admitted catalogue.
    // Never accept native timeline IDs from the network or a persisted scene.
    public const int CatalogRevision = 1;
    public static bool IsKnown(string? key) => key is
        Idle or "stand1" or "stand2" or "stand3" or "stand4" or "stand5" or "stand6" or
        "ground" or "ground2" or "ground3" or "ground4" or
        "chair" or "chair2" or "chair3" or "chair4" or "chair5" or
        "sleep" or "sleep2" or "sleep3";
}

public sealed record HumanPosePatch(string BodyPose) : ObjectPatch
{
    public override RscObjectKind Kind => RscObjectKind.Human;
    public override bool IsValid => HumanBodyPose.IsKnown(BodyPose);
}
