#if RSC_DEVELOPMENT
namespace RSyncStageCraft;

internal enum LocalLookWork
{
    None,

    /// <summary>A capture, rename or delete of a saved look, from the moment it is queued until its step has ended.</summary>
    Catalogue,

    /// <summary>A probe spawn, from the moment it is queued until its actor is gone, its check has ended and no hold is left.</summary>
    Probe,
}

/// <summary>
/// Debug only: makes the probe's spawns and the catalogue's capture, rename
/// and delete mutually exclusive, in both directions. Each side takes the
/// gate when its work is queued, before anything runs, and keeps it while
/// that work is queued, running or (for the probe) its actor or holds
/// exist. The other side is refused while it is held, and each side checks
/// again that it still holds the gate at its final step (the probe's spawn,
/// the catalogue's task start). A side releases only its own hold, and only
/// once it is idle. Thread-safe.
/// </summary>
internal sealed class WeaponProbeAdmission
{
    private readonly object gate = new();
    private LocalLookWork holder;

    internal LocalLookWork Holder
    {
        get
        {
            lock (gate)
                return holder;
        }
    }

    /// <summary>
    /// Takes the gate for <paramref name="work"/>: null when it is now held
    /// by that side (also when it already was), otherwise why not.
    /// </summary>
    internal string? TryEnter(LocalLookWork work)
    {
        if (work == LocalLookWork.None)
            throw new ArgumentOutOfRangeException(nameof(work));
        lock (gate)
        {
            if (holder == LocalLookWork.None || holder == work)
            {
                holder = work;
                return null;
            }
            return holder == LocalLookWork.Probe
                ? "a weapon visibility probe spawn is queued, being prepared or shown, or its files are held"
                : "a saved-look capture, rename or delete is queued or running";
        }
    }

    /// <summary>True while <paramref name="work"/> holds the gate (the final check before its step).</summary>
    internal bool IsHeldBy(LocalLookWork work)
    {
        lock (gate)
            return work != LocalLookWork.None && holder == work;
    }

    /// <summary>Releases <paramref name="work"/>'s hold when <paramref name="busy"/> is false; another side's hold is never touched.</summary>
    internal void ReleaseIfIdle(LocalLookWork work, bool busy)
    {
        if (busy)
            return;
        lock (gate)
        {
            if (holder == work)
                holder = LocalLookWork.None;
        }
    }
}

/// <summary>
/// Debug only: the probe's two startup registrations (its console command,
/// then the plugin-list subscription). Register all callbacks as a unit.
/// If registration fails, undo all earlier registrations
/// before the exception continues; <see cref="Undo"/> undoes a completed
/// startup when a later step of the composing constructor fails, and at
/// unload. Each registration is undone at most once; an exception while
/// undoing is reported and never hides the original one.
/// </summary>
internal sealed class WeaponProbeRegistration(
    Func<bool> addCommand,
    Action removeCommand,
    Action subscribe,
    Action unsubscribe,
    Action<string> report)
{
    internal bool CommandAdded { get; private set; }

    /// <summary>True while the plugin-list subscription is held.</summary>
    internal bool Subscribed { get; private set; }

    /// <summary>
    /// Registers the command, then (only if it was registered) subscribes.
    /// False when the command manager refused the command: nothing is then
    /// held. Throws, with nothing held, when either step throws.
    /// </summary>
    internal bool Start()
    {
        try
        {
            CommandAdded = addCommand();
            if (!CommandAdded)
                return false;
            subscribe();
            Subscribed = true;
            return true;
        }
        catch
        {
            Undo();
            throw;
        }
    }

    /// <summary>Undoes what is held: the subscription first, then the command. Idempotent; never throws.</summary>
    internal void Undo()
    {
        if (Subscribed)
        {
            Subscribed = false;
            try
            {
                unsubscribe();
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                report($"the plugin-list subscription could not be removed ({exception.GetType().Name})");
            }
        }
        UndoCommand();
    }

    /// <summary>Removes the command only, when it is held (the unload's first step). Idempotent; never throws.</summary>
    internal void UndoCommand()
    {
        if (CommandAdded)
        {
            CommandAdded = false;
            try
            {
                removeCommand();
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                report($"the console command could not be removed ({exception.GetType().Name})");
            }
        }
    }
}
#endif
