using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Appearance;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Ui;

/// <summary>
/// The last classified catalogue rows and the look chosen
/// for Actors, shared by the Appearances and Actors tabs. UI state only: it
/// reads nothing and sends nothing. The rules (newest load wins,
/// ownership by the current signed-in id) are <see cref="HumanLookSelection"/>'s.
/// </summary>
internal sealed class HumanLookChoice : HumanLookSelection
{
    private (RscUserId? User, long Serial)? context;
    private volatile string? lastFailure;

    internal string? LoadError(RscUserId? self) => IsLoadedFor(self) ? null : lastFailure;

    internal bool RefuseLoad(long ticket, string reason)
    {
        // Discard stale picks only when no later load (in either tab) has already won.
        if (!CompleteLoad(ticket, null, []))
            return false;
        lastFailure = reason;
        return true;
    }

    // A late load from the previous session cannot win over the new, empty catalogue.
    internal bool Observe(RscUserId? user, long serial)
    {
        if (context == (user, serial))
            return false;
        var changed = context.HasValue;
        context = (user, serial);
        if (changed)
        {
            lastFailure = null;
            Choose(null);
            CompleteLoad(BeginLoad(), null, []);
        }
        return changed;
    }
}

/// <summary>Identity of one confirmed look. Never recover it from the displayed name or an abbreviated hash.</summary>
internal sealed record LookHandoff(ContentHash Id, RscUserId Owner, long Session)
{
    internal static LookHandoff? FromUpload(HumanLookUploadPublishOutcome result, RscUserId owner, long serial) =>
        result is { Status: HumanLookUploadPublishStatus.Ready, BundleId: { } id } && serial != 0 && owner.IsValid
            ? new(id, owner, serial) : null;

    internal HumanLookRow? Resolve(HumanLookSelection catalogue, RscUserId? user, long session)
    {
        if (Owner != user || session == 0 || Session != session || !catalogue.IsLoadedFor(user))
            return null;
        HumanLookRow? found = null;
        foreach (var row in catalogue.Rows)
        {
            if (row.Bundle.BundleId != Id)
                continue;
            if (found is not null || !HumanLookSelection.CanUseInActors(row, user))
                return null;
            found = row;
        }
        return found;
    }

    internal bool Open(HumanLookSelection catalogue, RscUserId? user, long session, MainWindowNavigation navigation)
    {
        if (Resolve(catalogue, user, session) is null)
            return false;
        catalogue.Choose(Id);
        if (catalogue.Chosen(user)?.Bundle.BundleId != Id)
            return false;
        navigation.HumanPlacement = true;
        navigation.Request(MainTab.Actors);
        return true;
    }
}

/// <summary>A confirmation belongs to a visible entry in exactly one list. Reappearing never arms it.</summary>
internal sealed class LookDeletion
{
    private string? pending;

    internal bool ArmedFor(string id) => pending is not null && pending == id;
    internal void Arm(string id) => pending = id.Length == 0 ? null : id;
    internal void Disarm() => pending = null;

    internal void Observe(string? visibleId)
    {
        if (pending != visibleId)
            Disarm();
    }
}
