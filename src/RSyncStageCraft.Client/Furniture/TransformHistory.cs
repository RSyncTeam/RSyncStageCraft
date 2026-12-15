using System.Numerics;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Core.Furniture;

/// <summary>Why an update was sent. Only the history reads it; the command is the same.</summary>
public enum EditOrigin
{
    /// <summary>An ordinary completed edit (a released drag, a completed field, Move to me, a light value or a dye).</summary>
    Edit,
    /// <summary>Undo of the selected object's last confirmed transform edit.</summary>
    Undo,
    /// <summary>Redo of the selected object's last undone transform edit.</summary>
    Redo,
}

/// <summary>
/// The server's own completion for one update this client sent,
/// raised by a gizmo controller exactly once, when the command completes.
/// <see cref="Result"/> is the completion's state for that request (the
/// request id was matched by the connection), never a newer authoritative
/// state that merely ended the operation. <see cref="Generation"/> is the
/// history generation captured when the operation began.
/// </summary>
public sealed record TransformReceipt(
    EditOrigin Origin,
    long Generation,
    AuthoritativeObjectState Basis,
    AuthoritativeObjectState Result);

/// <summary>
/// The transform part of an object, by kind: furniture position and
/// rotation, a light's position, a creature's position, facing and scale, a
/// human's position and facing. Every other property is not part of it.
/// </summary>
public readonly record struct ObjectTransform(Vector3 Position, Quaternion Rotation, float Yaw, float Scale)
{
    /// <summary>Scale differences below this are the same (the bar shows three decimals).</summary>
    public const float ScaleEpsilon = 1e-4f;

    public static bool TryOf(AuthoritativeObjectState? state, out ObjectTransform transform)
    {
        switch (state)
        {
            case FurnitureState furniture:
                transform = new(FurnitureLocalObjectHost.ToVector(furniture.Position),
                    FurnitureLocalObjectHost.ToQuaternion(furniture.Rotation), 0f, 1f);
                return true;
            case LightState light:
                transform = new(FurnitureLocalObjectHost.ToVector(light.Position), Quaternion.Identity, 0f, 1f);
                return true;
            case ActorState actor:
                transform = new(FurnitureLocalObjectHost.ToVector(actor.Position), Quaternion.Identity, actor.Yaw, actor.Scale);
                return true;
            case HumanActorState human:
                transform = new(new Vector3(human.Position.X, human.Position.Y, human.Position.Z), Quaternion.Identity, human.Yaw, 1f);
                return true;
            default:
                transform = default;
                return false;
        }
    }

    /// <summary>The same transform within the editor's own thresholds (below them it would send nothing).</summary>
    public bool Same(ObjectTransform other) =>
        Vector3.Distance(Position, other.Position) < FurnitureTransforms.PositionEpsilon &&
        FurnitureTransforms.AngleBetween(Rotation, other.Rotation) < FurnitureTransforms.AngleEpsilon &&
        MathF.Abs(ActorLimits.NormalizeYaw(Yaw - other.Yaw)) < FurnitureTransforms.AngleEpsilon &&
        MathF.Abs(Scale - other.Scale) < ScaleEpsilon;
}

/// <summary>Undo and Redo availability for the selected object.</summary>
public readonly record struct HistoryOffer(bool CanUndo, bool CanRedo);

/// <summary>
/// Track confirmed local transforms per object for the session. Editors send Undo and Redo and report
/// completions through <see cref="Record"/>. Keep up to <see cref="MaximumSteps"/> transform pairs on each of
/// <see cref="MaximumObjects"/> objects.
/// <para>Only the expected head has a revision. Undo and Redo advance that head without creating edits. A new
/// confirmed edit clears Redo. Other changes or removal invalidate that object. <see cref="Clear"/> advances
/// <see cref="Generation"/> so late replies cannot restore history after scene, connection or session changes
/// or unload.</para>
/// </summary>
public sealed class TransformHistory
{
    public const int MaximumSteps = 10;
    public const int MaximumObjects = 32;
    public const string StaleText = "This changed since; it can't be undone.";

    private readonly object gate = new();
    private readonly Dictionary<RscObjectId, Entry> objects = new();
    private long generation = 1;
    private long order;
    private (RscObjectId Id, EditOrigin Origin)? pending;
    private (RscObjectId Id, string Text)? notice;
    private (long Session, SceneLocation? Scene)? context;

    /// <summary>The current generation; an operation captures it when it begins.</summary>
    public long Generation
    {
        get
        {
            lock (gate)
                return generation;
        }
    }

    /// <summary>The number of objects with history (tests and diagnostics).</summary>
    public int Count
    {
        get
        {
            lock (gate)
                return objects.Count;
        }
    }

    /// <summary>The undo and redo step counts for an object (tests and diagnostics).</summary>
    public (int Undo, int Redo) Steps(RscObjectId id)
    {
        lock (gate)
            return objects.TryGetValue(id, out var entry) ? (entry.Undo.Count, entry.Redo.Count) : (0, 0);
    }

    /// <summary>Drops all history and starts a new generation. Sends nothing.</summary>
    public void Clear()
    {
        lock (gate)
            ClearUnsafe();
    }

    /// <summary>
    /// Every frame: the signed-in connection's serial (0 when not connected)
    /// and the current scene. Any change from the last call clears the history.
    /// </summary>
    public void ObserveContext(long session, SceneLocation? scene)
    {
        lock (gate)
        {
            if (context is { } last && (last.Session != session || last.Scene != scene))
                ClearUnsafe();
            context = (session, scene);
        }
    }

    /// <summary>
    /// Every frame, while no own operation is in flight (<paramref name="busy"/>
    /// false): an Undo or Redo that ended without its completion drops that
    /// object's history; an object that is gone, at a newer revision, or at
    /// the expected revision with another transform, drops its history. An
    /// object whose newer state has not arrived yet (an older revision than
    /// expected) keeps it, and Undo and Redo stay unavailable meanwhile.
    /// Sends nothing.
    /// </summary>
    public void Observe(Func<RscObjectId, AuthoritativeObjectState?> current, bool busy)
    {
        ArgumentNullException.ThrowIfNull(current);
        lock (gate)
        {
            if (busy)
                return;
            if (pending is { } failed)
            {
                pending = null;
                Drop(failed.Id, stale: true);
            }
            if (objects.Count == 0)
                return;
            foreach (var (id, entry) in objects.ToArray())
            {
                var state = current(id);
                if (state is null || !ObjectTransform.TryOf(state, out var shown) ||
                    state.Revision.Value > entry.HeadRevision.Value ||
                    (state.Revision == entry.HeadRevision && !shown.Same(entry.Head)))
                    Drop(id, stale: state is not null);
            }
        }
    }

    /// <summary>Undo and Redo for <paramref name="current"/>: only at exactly the expected head.</summary>
    public HistoryOffer Offer(AuthoritativeObjectState? current)
    {
        lock (gate)
        {
            if (!AtHeadUnsafe(current, out var entry))
                return default;
            return new(entry.Undo.Count > 0, entry.Redo.Count > 0);
        }
    }

    /// <summary>
    /// The transform to send for an Undo or Redo of <paramref name="current"/>,
    /// when it is offered. The caller then sends it through the existing apply
    /// call with this origin and the current state as its basis, and calls
    /// <see cref="NotSent"/> when that call refuses it.
    /// </summary>
    public bool TryBegin(EditOrigin origin, AuthoritativeObjectState current, out ObjectTransform target)
    {
        ArgumentNullException.ThrowIfNull(current);
        target = default;
        if (origin == EditOrigin.Edit)
            return false;
        lock (gate)
        {
            if (pending is not null || !AtHeadUnsafe(current, out var entry))
                return false;
            var steps = origin == EditOrigin.Undo ? entry.Undo : entry.Redo;
            if (steps.Count == 0)
                return false;
            var step = steps[^1];
            target = origin == EditOrigin.Undo ? step.Before : step.After;
            pending = (current.ObjectId, origin);
            notice = null;
            return true;
        }
    }

    /// <summary>The apply call refused the Undo or Redo: nothing was sent and the history is unchanged.</summary>
    public void NotSent()
    {
        lock (gate)
            pending = null;
    }

    /// <summary>The reason an object's history was just dropped, while it is the one asked about.</summary>
    public string? NoticeFor(RscObjectId? id)
    {
        lock (gate)
            return notice is { } shown && shown.Id == id ? shown.Text : null;
    }

    /// <summary>
    /// A controller's completion receipt. Returns whether it changed the
    /// history. Ignored for another generation (begun before a clear).
    /// </summary>
    public bool Record(TransformReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        lock (gate)
        {
            if (receipt.Generation != generation)
                return false;
            var id = receipt.Basis.ObjectId;
            if (pending is { } sent && sent.Id == id && sent.Origin == receipt.Origin)
                pending = null;
            if (receipt.Result.ObjectId != id || receipt.Result.GetType() != receipt.Basis.GetType() ||
                receipt.Result.Revision.Value <= receipt.Basis.Revision.Value ||
                !ObjectTransform.TryOf(receipt.Basis, out var before) ||
                !ObjectTransform.TryOf(receipt.Result, out var after))
            {
                Drop(id, stale: false);
                return false;
            }
            objects.TryGetValue(id, out var entry);
            var atHead = entry is not null && receipt.Basis.Revision == entry.HeadRevision && before.Same(entry.Head);
            switch (receipt.Origin)
            {
                case EditOrigin.Edit when before.Same(after):
                    // A confirmed own non-transform edit (light colour, brightness, range, dye): rebase.
                    if (entry is null)
                        return false;
                    if (!atHead)
                    {
                        Drop(id, stale: true);
                        return true;
                    }
                    entry.HeadRevision = receipt.Result.Revision;
                    return true;
                case EditOrigin.Edit:
                    if (entry is not null && !atHead)
                        Drop(id, stale: false);
                    if (!atHead || entry is null)
                        entry = Add(id);
                    entry.Undo.Add(new Step(before, after));
                    if (entry.Undo.Count > MaximumSteps)
                        entry.Undo.RemoveAt(0);
                    entry.Redo.Clear();
                    break;
                case EditOrigin.Undo:
                case EditOrigin.Redo:
                    var from = receipt.Origin == EditOrigin.Undo ? entry?.Undo : entry?.Redo;
                    var to = receipt.Origin == EditOrigin.Undo ? entry?.Redo : entry?.Undo;
                    if (entry is null || !atHead || from is not { Count: > 0 } || to is null ||
                        !after.Same(receipt.Origin == EditOrigin.Undo ? from[^1].Before : from[^1].After))
                    {
                        Drop(id, stale: true);
                        return true;
                    }
                    var step = from[^1];
                    from.RemoveAt(from.Count - 1);
                    to.Add(step);
                    if (to.Count > MaximumSteps)
                        to.RemoveAt(0);
                    break;
                default:
                    return false;
            }
            entry.Head = after;
            entry.HeadRevision = receipt.Result.Revision;
            entry.Order = ++order;
            notice = null;
            return true;
        }
    }

    private bool AtHeadUnsafe(AuthoritativeObjectState? current, out Entry entry)
    {
        entry = null!;
        if (current is null || !objects.TryGetValue(current.ObjectId, out var found) ||
            !ObjectTransform.TryOf(current, out var shown) ||
            current.Revision != found.HeadRevision || !shown.Same(found.Head))
            return false;
        entry = found;
        return true;
    }

    private Entry Add(RscObjectId id)
    {
        if (objects.Count >= MaximumObjects)
        {
            var oldest = objects.MinBy(pair => pair.Value.Order).Key;
            objects.Remove(oldest);
        }
        var entry = new Entry();
        objects[id] = entry;
        return entry;
    }

    private void Drop(RscObjectId id, bool stale)
    {
        if (objects.Remove(id, out var entry) && stale && (entry.Undo.Count > 0 || entry.Redo.Count > 0))
            notice = (id, StaleText);
    }

    private void ClearUnsafe()
    {
        objects.Clear();
        pending = null;
        notice = null;
        generation++;
    }

    private readonly record struct Step(ObjectTransform Before, ObjectTransform After);

    private sealed class Entry
    {
        internal List<Step> Undo { get; } = new();
        internal List<Step> Redo { get; } = new();
        internal ObjectTransform Head { get; set; }
        internal ObjectRevision HeadRevision { get; set; }
        internal long Order { get; set; }
    }
}
