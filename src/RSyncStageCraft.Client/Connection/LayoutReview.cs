using System.Numerics;
using RSyncStageCraft.Core.Furniture;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Core.Connection;

internal enum LayoutPivot { Center, Player, Member }

/// <summary>Freeze the identities as well as their values. Identical models can be different selections.</summary>
internal sealed class LayoutExport
{
    internal SharedLayout File { get; }
    internal IReadOnlyList<AuthoritativeObjectState> Members { get; }
    private readonly LayoutScope scope;
    private readonly Vector3? player;
    private readonly float radius;

    private LayoutExport(SharedLayout file, AuthoritativeObjectState[] members, LayoutScope scope,
        Vector3? player, float radius)
    {
        File = file;
        Members = Array.AsReadOnly(members);
        this.scope = scope;
        this.player = player;
        this.radius = radius;
    }

    internal static Vector3 Position(AuthoritativeObjectState state) =>
        FurnitureLocalObjectHost.ToVector(state switch
        {
            FurnitureState f => f.Position,
            LightState l => l.Position,
            _ => throw new ArgumentException("Only furnishings and point lights have layout positions."),
        });

    internal static bool Included(AuthoritativeObjectState state, SceneLocation here, LayoutScope scope,
        IReadOnlySet<RscObjectId> selection, Vector3? player, float radius) =>
        state.Location == here && state is FurnitureState or LightState && (scope switch
        {
            LayoutScope.Location => true,
            LayoutScope.Selection => selection.Contains(state.ObjectId),
            LayoutScope.Nearby => player.HasValue && Vector3.Distance(Position(state), player.Value) <= radius,
            _ => false,
        });

    internal static LayoutExport? Prepare(SceneLocation here, IReadOnlyList<AuthoritativeObjectState> snapshot,
        LayoutScope scope, IReadOnlySet<RscObjectId> selection, Vector3? player, float radius,
        LayoutPivot pivot, RscObjectId? member)
    {
        if (snapshot.Count > ProtocolLimits.MaximumObjectsPerSnapshot) return null;
        var members = snapshot.Where(s => Included(s, here, scope, selection, player, radius)).ToArray();
        if (members.Length == 0 || members.DistinctBy(s => s.ObjectId).Count() != members.Length) return null;
        Vector3? anchor = pivot switch
        {
            LayoutPivot.Center => LayoutGeometry.Bounds(members.Select(Position)).Center,
            LayoutPivot.Player => player,
            LayoutPivot.Member when members.FirstOrDefault(s => s.ObjectId == member) is { } row => Position(row),
            _ => null,
        };
        if (anchor is not { } point || !FurnitureTransforms.IsValidPosition(point)) return null;
        var file = SharedLayout.Capture(here, members, scope, selection, player, radius);
        return file == null ? null : new(file.WithAnchor(point), members, scope, player, radius);
    }

    // Player movement after preview never changes a reviewed Nearby region.
    internal bool Matches(IReadOnlyList<AuthoritativeObjectState> snapshot, IReadOnlySet<RscObjectId> selected)
    {
        if (snapshot.Count > ProtocolLimits.MaximumObjectsPerSnapshot) return false;
        var pending = Members.ToDictionary(m => m.ObjectId);
        foreach (var state in snapshot)
        {
            if (!Included(state, File.Original.Source, scope, selected, player, radius)) continue;
            if (!pending.Remove(state.ObjectId, out var expected) || state != expected) return false;
        }
        return pending.Count == 0 && (scope != LayoutScope.Selection || Members.Count == selected.Count);
    }
}

internal sealed record LayoutCompatibility(long Generation, int Furniture, int Lights, int Silent, int Unsupported,
    IReadOnlyList<string> Reasons)
{
    internal bool Ready(FurnitureSupportResolver resolver) => Unsupported == 0 && Generation == resolver.Generation;

    internal static LayoutCompatibility Inspect(LayoutPreview preview, FurnitureSupportResolver resolver, CancellationToken token)
    {
        var generation = resolver.Generation;
        var reasons = new List<string>();
        int furnishings = 0, silent = 0, rejected = 0;
        foreach (var item in preview.Objects)
        {
            token.ThrowIfCancellationRequested();
            if (item is not FurnitureCreatePayload f) continue;
            furnishings++;
            var result = resolver.Resolve(f.FurnitureIdentity, token, generation);
            if (result is not { IsSupported: true, Parts.Count: 1 } || !resolver.CanCreate(f))
            {
                rejected++;
                if (reasons.Count >= 3) continue;
                var issue = result.IsSupported ? "Compatibility check incomplete" : result.Describe();
                var reason = $"{result.Row?.Name ?? f.FurnitureIdentity} — {issue}";
                if (!reasons.Contains(reason)) reasons.Add(reason);
            }
            else if (result.SoundUnavailable) silent++;
        }
        token.ThrowIfCancellationRequested();
        return new(generation, furnishings, preview.Objects.Count - furnishings, silent, rejected, reasons.AsReadOnly());
    }
}

/// <summary>World-space geometry cached for one frozen preview. Bounds describe object origins only.</summary>
internal sealed class LayoutGeometry
{
    internal readonly record struct Marker(Vector3 Position, Vector3? Tip);
    internal readonly record struct Extents(Vector3 Minimum, Vector3 Maximum)
    {
        internal Vector3 Center => (Minimum + Maximum) * .5f;
    }

    internal static Extents Bounds(IEnumerable<Vector3> origins)
    {
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        foreach (var p in origins)
        {
            min = Vector3.Min(min, p);
            max = Vector3.Max(max, p);
        }
        return new(min, max);
    }

    internal static float Turn(float degrees, int quarterTurns) =>
        float.IsFinite(degrees) ? MathF.IEEERemainder(degrees % 360f + quarterTurns * 90f, 360f) : float.NaN;

    internal readonly Marker[] Markers;
    internal readonly Vector3[] Outline;
    internal readonly int Furniture;
    internal readonly Vector3 Pivot;

    internal LayoutGeometry(LayoutPreview preview, Vector3 pivot)
    {
        Pivot = pivot;
        Markers = new Marker[preview.Objects.Count];
        for (var i = 0; i < Markers.Length; i++)
        {
            var item = preview.Objects[i];
            var position = SharedLayout.Position(item);
            Vector3? tip = null;
            if (item is FurnitureCreatePayload f)
            {
                Furniture++;
                var r = f.Rotation;
                var orientation = Quaternion.Normalize(new(r.X, r.Y, r.Z, r.W));
                tip = position + Vector3.Transform(Vector3.UnitZ * .7f, orientation);
            }
            Markers[i] = new(position, tip);
        }
        var (min, max) = Bounds(Markers.Select(m => m.Position));
        Outline = [min, new(max.X, min.Y, min.Z), new(max.X, min.Y, max.Z), new(min.X, min.Y, max.Z),
            new(min.X, max.Y, min.Z), new(max.X, max.Y, min.Z), max, new(min.X, max.Y, max.Z)];
    }
}
