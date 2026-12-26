using System.Numerics;
using RSyncStageCraft.Core.Furniture;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Ui;

/// <summary>Cache only ranks across draws. Always show current revisions, even during a menu interaction.</summary>
internal sealed class DistanceOrder<T>(Func<T, AuthoritativeObjectState?> resolve)
{
    private readonly Dictionary<RscObjectId, int> ranks = [];
    private T[] sorted = [];
    private IReadOnlyList<T>? previous;
    private Vector3 origin;
    private long nextRefresh;
    private bool pending;
    private bool byName;
    internal bool PendingMembership { get; private set; }

    private static int Category(AuthoritativeObjectState? state) => state is LightState or ActorState ? 1 : 0;

    internal IReadOnlyList<T> Apply(IReadOnlyList<T> items, Vector3? player, long now, bool hold, Func<T,string>? label=null)
    {
        if(byName!=(label!=null)) { previous=null; byName=label!=null; }
        if(byName) player=Vector3.Zero;
        if (player is not { } at || !float.IsFinite(at.LengthSquared()) || items.Count < 2)
        {
            previous = null;
            ranks.Clear();
            sorted = [];
            PendingMembership = pending = false;
            return items;
        }

        var changed = !ReferenceEquals(previous, items);
        var update = previous == null || (!hold && now >= nextRefresh &&
            (pending || changed || Vector3.DistanceSquared(origin, at) >= .0625f));
        if (!update && !changed) return sorted;

        if (update)
        {
            var order = label!=null
                ? items.OrderBy(item=>Category(resolve(item))).ThenBy(label,StringComparer.OrdinalIgnoreCase)
                    .Select(resolve).Where(s=>s!=null)
                : items.Select(resolve).Where(s => s != null).OrderBy(Category)
                .ThenBy(s => ObjectTransform.TryOf(s, out var pose)
                    ? Vector3.DistanceSquared(at, pose.Position) : float.PositiveInfinity)
                .ThenBy(s => s!.ObjectId.Value);
            PendingMembership = false;
            ranks.Clear();
            foreach (var state in order) ranks[state!.ObjectId] = ranks.Count;
            origin = at;
            nextRefresh = now + 250;
        }
        pending = !update;
        previous = items;
        // During movement a replacement snapshot often has identical membership.
        // Refill the cached slots in linear time without re-sorting.
        if (sorted.Length != items.Count) sorted = new T[items.Count];
        if (ranks.Count == items.Count)
        {
            var complete = true;
            for (int i = 0; i < items.Count; ++i)
            {
                if (resolve(items[i]) is not { } state || !ranks.TryGetValue(state.ObjectId, out var rank))
                {
                    complete = false;
                    break;
                }
                sorted[rank] = items[i];
            }
            if (complete) return sorted;
        }
        PendingMembership = true;
        sorted = items.OrderBy(item => Category(resolve(item)))
            .ThenBy(item => resolve(item) is { } state ? ranks.GetValueOrDefault(state.ObjectId, int.MaxValue) : int.MaxValue)
            .ToArray();
        ranks.Clear();
        for (var i = 0; i < sorted.Length; ++i)
            if (resolve(sorted[i]) is { } state) ranks[state.ObjectId] = i;
        return sorted;
    }
}
