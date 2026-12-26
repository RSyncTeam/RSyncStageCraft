using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Core.Actors.Humans;

// One game-thread instance per viewer session, scene and shared human. A ticket
// is a capability local to this instance. Worker completions are marshalled back
// to the game thread with the original ticket, never located by native address.
internal sealed class HumanReplacement<T>(TimeProvider clock) where T : class, IDisposable
{
    internal sealed class Ticket(HumanActorState state)
    {
        public HumanActorState Input { get; } = state;
        public long Marker { get; init; }
    }

    private HumanActorState? desired;
    private Ticket? pending;
    private T? prepared;
    private Ticket? local;
    private long? staleSince;
    private long lastProgress;
    private long marker;
    // Keep the verified high-water across retries and weapon changes. Track
    // only one bundle. A different bundle can never extend the absolute cap.
    private string? progressBundle;
    private long verifiedHighWater;
    private bool retiring;
    private bool ended;
    private bool releaseFailed;

    public bool Stopped { get; private set; }
    public bool Visible { get; private set; }
    public bool NeedsRelease => !releaseFailed && local != null && retiring;
    public Ticket? Pending => pending;
    public HumanActorState? Desired => desired;

    private static bool Matches(HumanActorState a, HumanActorState b) =>
        a.AppearanceBundleId == b.AppearanceBundleId && a.WeaponVisibility == b.WeaponVisibility;

    // Called for both snapshots and ordered live state. Authority loss is
    // terminal for this instance, even if the object is later admitted again.
    public Ticket? Observe(HumanActorState state, long appearanceMarker = 1)
    {
        if (ended || Stopped) return null;
        if (!state.IsValid || state.SceneId is null || appearanceMarker < 1 ||
            (desired is { } d && (state.OwnerId != d.OwnerId || state.ObjectId != d.ObjectId ||
             state.SceneId != d.SceneId || (state.Revision == d.Revision && (state != d || marker != appearanceMarker)) ||
             (state.Revision.Value > d.Revision.Value && appearanceMarker < marker))))
        {
            End();
            Stopped = true;
            return null;
        }
        if (desired != null && state.Revision.Value <= desired.Revision.Value) return null;
        desired = state;
        marker = appearanceMarker;
        if (progressBundle != state.AppearanceBundleId)
        {
            progressBundle = state.AppearanceBundleId;
            verifiedHighWater = 0;
        }
        if (pending != null && pending.Marker == marker && Matches(pending.Input, state)) return null;
        Discard();
        if (local != null && !retiring)
        {
            if (local.Marker == marker && Matches(local.Input, state))
            {
                staleSince = null;
                return null;
            }
            if (!Visible) retiring = true;
            else if (staleSince == null) staleSince = lastProgress = clock.GetTimestamp();
        }
        return pending = new(state) { Marker = marker };
    }

    public void Progress(Ticket ticket, long verifiedBytes)
    {
        if (pending != ticket || verifiedBytes <= verifiedHighWater) return;
        Tick();
        verifiedHighWater = verifiedBytes;
        lastProgress = clock.GetTimestamp();
    }

    public void Tick()
    {
        if (Visible && staleSince is long start &&
            (clock.GetElapsedTime(start) >= TimeSpan.FromMinutes(5) ||
             clock.GetElapsedTime(lastProgress) >= TimeSpan.FromSeconds(60)))
            Retire();
    }

    // The payload includes its own independent storage lease. A superseded
    // completion never takes possession of the active actor's lease.
    public void Ready(Ticket ticket, T payload)
    {
        if (pending != ticket || prepared != null)
        {
            payload.Dispose();
            return;
        }
        prepared = payload;
        if (local != null) Retire();
    }

    public Ticket? Releasing => NeedsRelease ? local : null;

    public void Released(Ticket ticket, bool providersReleased, bool slotConfirmedEmpty)
    {
        if (!NeedsRelease || local != ticket || releaseFailed) return;
        if (!providersReleased || !slotConfirmedEmpty)
        {
            releaseFailed = true;
            Stopped = true;
            End();
            return;
        }
        local = null;
        retiring = false;
        staleSince = null;
    }

    // Only after acquiring the normal spawn budget. Ownership of payload
    // transfers exactly once to the new hidden pipeline.
    public T? Take(Ticket ticket)
    {
        if (pending != ticket || prepared == null || local != null || ended || Stopped) return null;
        local = ticket;
        pending = null;
        var payload = prepared;
        prepared = null;
        return payload;
    }

    public HumanActorState? Reveal(Ticket ticket)
    {
        if (local != ticket || retiring || Visible || ended || Stopped || desired == null ||
            ticket.Marker != marker || !Matches(ticket.Input, desired)) return null;
        Visible = true;
        return desired;
    }

    public void End()
    {
        ended = true;
        desired = null;
        Retire();
        Discard();
    }

    private void Retire()
    {
        Visible = false;
        retiring = local != null;
    }

    private void Discard()
    {
        pending = null;
        var obsolete = prepared;
        prepared = null;
        obsolete?.Dispose();
    }
}
