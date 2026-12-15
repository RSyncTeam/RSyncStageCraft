using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Appearance;

namespace RSyncStageCraft.Adapters;

/// <summary>
/// The diagnostic's reads, for
/// <see cref="HumanSkeletonDiagnostic.Collect"/>, which orders them and
/// revalidates the actor and the local player around the Penumbra call. Read
/// only, memory only; the file names are never logged.
/// </summary>
internal sealed class HumanSkeletonDiagnosticRead(HumanActorNativeBackend backend, HumanActorPenumbraIpc penumbra) : IHumanSkeletonDiagnosticReads
{
    /// <summary>The object table's entry 0: a table read, never through an address.</summary>
    public nint LocalPlayer => backend.LocalPlayer;

    public HumanSkeletonDiagnosticIdentity? Identity(nint address)
    {
        if (address == 0)
            return null;
        var facts = backend.ReadFacts(address);
        return facts.GlobalIndex < 0 ? null : new HumanSkeletonDiagnosticIdentity(facts.GlobalIndex, facts.GameObjectId, facts.EntityId);
    }

    public IReadOnlyList<string?>? SkeletonFiles(nint address) => HumanSkeletonNative.SkeletonFiles(address);

    public IReadOnlyList<string>? SkeletonSummary(nint address) =>
        HumanCatalogueSkeletonSummary.Normalize(HumanSkeletonNative.SkeletonSummary(address, "player"), "player");

    public (IReadOnlyList<AppearanceResourceEntry>? First, IReadOnlyList<AppearanceResourceEntry>? Second)? ResourcePaths(int first, int second) =>
        penumbra.ResourcePaths(first, second);
}
