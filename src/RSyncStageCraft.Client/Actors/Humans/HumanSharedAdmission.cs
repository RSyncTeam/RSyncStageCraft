using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Core.Actors.Humans;

/// <summary>One tick's admission decision for the shared humans of the player's current scene.</summary>
/// <remarks><paramref name="WaitingOrder"/> lists the
/// <paramref name="Waiting"/> humans in the order the planner considered them
/// (redrawing humans first, then object-id order): the place queue.</remarks>
public sealed record HumanAdmissionPlan(
    IReadOnlyList<RscObjectId> Admit,
    IReadOnlyDictionary<RscObjectId, string> Waiting,
    IReadOnlyDictionary<RscObjectId, string> Refuse)
{
    public IReadOnlyList<RscObjectId> WaitingOrder { get; init; } = [];
}

/// <summary>
/// Which desired humans of the current scene a
/// multi-human host admits now. Plain values only; game thread.
/// <list type="bullet">
/// <item>Only a human that has no pipeline and is not latched as refused is
/// considered; an admitted human keeps its place and is never evicted.</item>
/// <item>A lasting block (a load refusal, a latched STOP, or holds retained
/// after an unconfirmed cleanup: the owner's conservative rule) refuses every
/// new human for the rest of the load. Existing pipelines are not touched.</item>
/// <item>Otherwise humans are admitted in object-id order while the client's
/// ledger has a free place: the creature host's places plus every human
/// pipeline's places plus those admitted on this tick, below the actor limit.
/// The first that does not fit waits, and so does every later one, so none
/// jumps ahead.</item>
/// <item>Protocol 8: a human being redrawn for a new weapon setting
/// (<c>redrawing</c>) is considered first. Its place stayed counted while it
/// left, so on the normal path it takes that place back on the same tick,
/// before any human that was waiting. It never exceeds the limit: when no
/// place is free (the scene count was unreadable that tick and a creature
/// took the place, or ended residue holds it) it waits, still ahead of the
/// humans that were waiting before it.</item>
/// </list>
/// </summary>
public static class HumanSharedAdmission
{
    public static HumanAdmissionPlan Decide(
        IReadOnlyList<RscObjectId> desiredHere,
        IReadOnlySet<RscObjectId> followed,
        IReadOnlySet<RscObjectId> refused,
        string? block,
        int creaturePlaces,
        int humanPlaces,
        IReadOnlySet<RscObjectId>? redrawing = null)
    {
        ArgumentNullException.ThrowIfNull(desiredHere);
        ArgumentNullException.ThrowIfNull(followed);
        ArgumentNullException.ThrowIfNull(refused);
        var admit = new List<RscObjectId>();
        var waiting = new Dictionary<RscObjectId, string>();
        var refuse = new Dictionary<RscObjectId, string>();
        var order = new List<RscObjectId>();
        string? full = null;
        foreach (var id in desiredHere.Distinct().OrderBy(value => redrawing?.Contains(value) == true ? 0 : 1).ThenBy(value => value.Value))
        {
            if (followed.Contains(id) || refused.Contains(id))
                continue;
            if (block is not null)
            {
                refuse[id] = block;
                continue;
            }
            full ??= HumanCoexistence.HumanAdmissionRefusal(creaturePlaces, SafeAdd(humanPlaces, admit.Count));
            if (full is not null)
            {
                waiting[id] = full;
                order.Add(id);
                continue;
            }
            admit.Add(id);
        }
        return new(admit, waiting, refuse) { WaitingOrder = order };
    }

    private static int SafeAdd(int places, int admitted) =>
        places < 0 ? places : (int)Math.Min((long)places + admitted, int.MaxValue);
}
