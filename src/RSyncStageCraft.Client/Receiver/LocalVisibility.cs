using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Core.Receiver;

// Keep presentation intent under the same lock as membership. None of these sets
// can outlive an ID or change its authoritative revision, fingerprint or ACK.
public sealed partial class DesiredLocalObjectStore
{
    private readonly HashSet<RscObjectId> hidden = [];
    private readonly HashSet<RscObjectId> visibilityChanges = [];
    private readonly HashSet<RscObjectId> uncertainReleases = [];

    private void ForgetVisibility(RscObjectId id)
    {
        hidden.Remove(id);
        visibilityChanges.Remove(id);
        uncertainReleases.Remove(id);
    }

    internal bool IsHidden(RscObjectId id)
    {
        lock (gate) return hidden.Contains(id);
    }

    internal bool RetirementUncertain(RscObjectId id)
    {
        lock (gate) return uncertainReleases.Contains(id);
    }

    internal (int Hidden, int Uncertain) VisibilityCounts
    {
        get { lock (gate) return (hidden.Count, uncertainReleases.Count); }
    }

    internal bool ToggleLocalVisibility(AuthoritativeObjectState displayed)
    {
        if (displayed is not (FurnitureState or LightState)) return false;
        lock (gate)
        {
            var id = displayed.ObjectId;
            if (!states.TryGetValue(id, out var current) || !ReferenceEquals(current.State, displayed)
                || uncertainReleases.Contains(id)) return false;
            if (!hidden.Remove(id)) hidden.Add(id);
            visibilityChanges.Add(id);
            return true;
        }
    }

    internal void RevealAll()
    {
        lock (gate)
        {
            foreach (var id in hidden)
                if (!uncertainReleases.Contains(id)) visibilityChanges.Add(id);
            hidden.IntersectWith(uncertainReleases);
        }
    }

    internal void BlockUncertainRelease(LocalObjectApplyToken token)
    {
        lock (gate)
        {
            if (!states.TryGetValue(token.ObjectId, out var state) || state.Session != token.Session)
                return;
            hidden.Add(token.ObjectId);
            uncertainReleases.Add(token.ObjectId);
        }
    }

    // Only the serialized pump drains these dirty bits, between worker batches.
    // A toggle during an active apply therefore always gets a later pass, even
    // when the network token is unchanged. Keep overflow until a slot opens.
    internal void AdmitVisibilityChanges(ReceiverSessionKey session, int maximum, LocalObjectApplyCoordinator coordinator)
    {
        if (maximum <= 0) return;
        lock (gate)
            if (visibilityChanges.Count == 0) return;
        authority.TryExecute(session, () =>
        {
            lock (gate)
            {
                foreach (var id in visibilityChanges.Take(maximum).ToArray())
                {
                    if (!coordinator.TryAdmit(session, id)) break;
                    visibilityChanges.Remove(id);
                }
            }
            return true;
        }, out _);
    }
}
