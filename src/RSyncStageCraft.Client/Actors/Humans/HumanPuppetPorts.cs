namespace RSyncStageCraft.Core.Actors.Humans;

/// <summary>
/// What a live object says about itself, read without writing anything.
/// <see cref="Customize"/> is the 26-byte customize array, or null when it
/// cannot be read. <see cref="NameTerminated"/>: the name buffer holds a NUL
/// directly after <see cref="Name"/>. <see cref="Targetable"/>: the object's
/// targetable bit is set (H1-e); a puppet must never have it.
/// </summary>
public sealed record HumanPuppetFacts(
    int GlobalIndex,
    ulong GameObjectId,
    uint EntityId,
    int RawKind,
    string? Name,
    bool NameTerminated,
    ushort HomeWorld,
    uint NameId,
    ulong OwnerId,
    bool HasHumanModel,
    byte[]? Customize,
    bool Targetable)
{
    /// <summary>The game's "no owner" object id.</summary>
    public const ulong NoOwner = 0xE0000000;

    public const int CustomizeLength = 26;
}

/// <summary>One object-table entry's identity for the O1 scan, as all three plugins see it.</summary>
public readonly record struct HumanPuppetScanEntry(int GlobalIndex, string Name, ushort HomeWorld);

/// <summary>Penumbra's answer for one object (<c>GetCollectionForObject</c>).</summary>
public readonly record struct HumanCollectionReading(bool ObjectValid, bool IndividualSet, Guid EffectiveCollection);

/// <summary>Penumbra's assignment answer: only <see cref="Success"/> assigned anything.</summary>
public enum HumanAssignmentResult
{
    Success,

    /// <summary>An exact temporary or permanent entry exists (the non-forced call refused).</summary>
    Refused,

    Failed,
}
