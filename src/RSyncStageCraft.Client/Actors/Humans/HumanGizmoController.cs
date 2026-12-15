using System.Numerics;
using RSyncStageCraft.Core.Connection;
using RSyncStageCraft.Core.Furniture;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Core.Actors.Humans;

public enum HumanGizmoPhase
{
    Idle,
    /// <summary>The gizmo is held; only its handle moves (only you see it).</summary>
    Dragging,
    /// <summary>One transform update was sent; editing is locked until the server's event or a refusal.</summary>
    Saving,
}

/// <summary>What the Actors tab and the overlay show for the selected human.</summary>
public sealed record HumanGizmoView(
    RscObjectId? Selected,
    FurnitureGizmoMode Mode,
    HumanGizmoPhase Phase,
    Vector3? HandlePosition,
    float? HandleYaw,
    string? Message)
{
    public bool CanEdit => Phase == HumanGizmoPhase.Idle;
}

/// <summary>
/// The gizmo, the typed Apply and Move to me for the owner's
/// shared human. Unlike furniture there is no local preview of the human:
/// the human host draws it, and this controller never touches it. A drag
/// moves only the gizmo's handle; releasing it sends exactly one human
/// transform update (Move keeps the yaw; Rotate keeps the position and takes
/// only the heading), based on the shown revision. Editing then stays locked
/// until the authoritative state shows a newer revision (the host follows that
/// event with its unchanged move) or the server refuses. A click without a
/// change sends nothing. A connection change during a drag discards it.
/// </summary>
public sealed class HumanGizmoController
{
    private readonly Func<HumanActorState, Vector3, float, Task<ServerCommandResult>> send;
    private readonly Func<RscObjectId, HumanActorState?> authoritative;
    private readonly Func<long> sessionSerial;
    private readonly object gate = new();
    private RscObjectId? selected;
    private FurnitureGizmoMode mode;
    private HumanGizmoPhase phase;
    private HumanActorState? basis;
    private long basisSession;
    private Vector3? handlePosition;
    private float? handleYaw;
    private Task<ServerCommandResult>? commit;
    private bool accepted;
    private string? message;

    // The operation's own context, captured when the UI begins it
    // (a drag, typed fields, Move to me, Undo or Redo).
    private readonly Func<long> generation;
    private EditOrigin origin;
    private long operationSession;
    private long operationGeneration;

    /// <param name="send">One human transform update (the HV-6 host's sender).</param>
    /// <param name="authoritative">The human's current desired state on this client, or null when it is gone.</param>
    /// <param name="sessionSerial">The signed-in connection's serial, 0 while not connected.</param>
    /// <param name="generation">The transform history's generation, captured when each operation begins.</param>
    public HumanGizmoController(
        Func<HumanActorState, Vector3, float, Task<ServerCommandResult>> send,
        Func<RscObjectId, HumanActorState?> authoritative,
        Func<long> sessionSerial,
        Func<long>? generation = null)
    {
        this.send = send ?? throw new ArgumentNullException(nameof(send));
        this.authoritative = authoritative ?? throw new ArgumentNullException(nameof(authoritative));
        this.sessionSerial = sessionSerial ?? throw new ArgumentNullException(nameof(sessionSerial));
        this.generation = generation ?? (() => 0);
    }

    /// <summary>
    /// Raised once per update this controller sent, on the game
    /// thread, when the server's completion for exactly that request arrives
    /// (the same human at a newer revision than the sent basis, in the session
    /// the operation began in). Never for a rejection, a dropped connection,
    /// a cancelled drag or the return to idle itself.
    /// </summary>
    public Action<TransformReceipt>? Confirmed { get; set; }

    public HumanGizmoView View
    {
        get
        {
            lock (gate)
                return new(selected, mode, phase, handlePosition, handleYaw, message);
        }
    }

    /// <summary>Selecting another human (or none) discards a drag; a sent update keeps its outcome.</summary>
    public void Select(RscObjectId? objectId)
    {
        lock (gate)
        {
            if (selected == objectId)
                return;
            selected = objectId;
            if (phase == HumanGizmoPhase.Dragging)
                ResetUnsafe(null);
        }
    }

    public void SetMode(FurnitureGizmoMode next)
    {
        lock (gate)
        {
            if (mode == next || !Enum.IsDefined(next))
                return;
            mode = next;
            if (phase == HumanGizmoPhase.Dragging)
                ResetUnsafe(null);
        }
    }

    /// <summary>The gizmo was grabbed on <paramref name="state"/> (the state the UI shows).</summary>
    public void BeginDrag(HumanActorState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        lock (gate)
        {
            if (phase != HumanGizmoPhase.Idle || selected != state.ObjectId)
                return;
            var session = sessionSerial();
            if (session == 0)
            {
                message = "Not connected.";
                return;
            }
            phase = HumanGizmoPhase.Dragging;
            basis = state;
            basisSession = session;
            CaptureUnsafe(EditOrigin.Edit);
            handlePosition = PositionOf(state);
            handleYaw = state.Yaw;
            message = null;
        }
    }

    /// <summary>The gizmo's current transform; only the part the mode allows is kept. Invalid values are ignored.</summary>
    public void Drag(Vector3 position, Quaternion rotation)
    {
        lock (gate)
        {
            if (phase != HumanGizmoPhase.Dragging || basis is not { } start)
                return;
            if (mode == FurnitureGizmoMode.Move)
            {
                if (!ActorLimits.IsValidPosition(new Vector3State(position.X, position.Y, position.Z)))
                    return;
                handlePosition = position;
                handleYaw = start.Yaw;
            }
            else if (mode == FurnitureGizmoMode.MoveAndTurn)
            {
                // Both parts; each keeps its start value unless the gizmo really changed it.
                if (!ActorLimits.IsValidPosition(new Vector3State(position.X, position.Y, position.Z)) || !FurnitureTransforms.TryNormalize(rotation, out var turned))
                    return;
                var startPosition = PositionOf(start);
                handlePosition = Vector3.Distance(position, startPosition) < FurnitureTransforms.PositionEpsilon ? startPosition : position;
                var yaw = ActorLocalObjectHost.YawOf(turned);
                handleYaw = MathF.Abs(FurnitureTransforms.WrapAngle(yaw - start.Yaw)) < FurnitureTransforms.AngleEpsilon ? start.Yaw : yaw;
            }
            else
            {
                if (!FurnitureTransforms.TryNormalize(rotation, out var normalized))
                    return;
                handlePosition = PositionOf(start);
                handleYaw = ActorLocalObjectHost.YawOf(normalized);
            }
        }
    }

    /// <summary>The gizmo was released: one update when it changed, nothing for a click.</summary>
    public void EndDrag()
    {
        lock (gate)
        {
            if (phase != HumanGizmoPhase.Dragging || basis is not { } start || handlePosition is not { } position || handleYaw is not { } yaw)
                return;
            if (basisSession == 0 || sessionSerial() != basisSession)
            {
                ResetUnsafe("The connection changed; the move was discarded.");
                return;
            }
            if (Unchanged(start, position, yaw))
            {
                ResetUnsafe(null);
                return;
            }
            CommitUnsafe(start, position, yaw);
        }
    }

    /// <summary>
    /// The typed fields' Apply, or Move to me: the same single update as a
    /// released drag. Refused (false) while a drag or an update is in
    /// progress, for another human than the selected one, or when nothing
    /// changed (then nothing is sent).
    /// </summary>
    public bool Apply(HumanActorState state, Vector3 position, float yaw, EditOrigin origin = EditOrigin.Edit)
    {
        ArgumentNullException.ThrowIfNull(state);
        lock (gate)
        {
            if (phase != HumanGizmoPhase.Idle || selected != state.ObjectId ||
                !ActorLimits.IsValidPosition(new Vector3State(position.X, position.Y, position.Z)) || !float.IsFinite(yaw))
                return false;
            if (Unchanged(state, position, yaw))
            {
                message = "Nothing to change.";
                return false;
            }
            CaptureUnsafe(origin);
            CommitUnsafe(state, position, yaw);
            return true;
        }
    }

    /// <summary>Discards a drag (window closed, unload, location change, ...). A sent update keeps its outcome.</summary>
    public void Cancel(string? reason = null)
    {
        lock (gate)
        {
            if (phase == HumanGizmoPhase.Dragging)
                ResetUnsafe(reason);
        }
    }

    /// <summary>Every frame: a drag whose connection changed is discarded; a sent update is followed to its end.</summary>
    public void Pump()
    {
        lock (gate)
        {
            if (phase == HumanGizmoPhase.Dragging && (basisSession == 0 || sessionSerial() != basisSession))
            {
                ResetUnsafe("The connection changed; the move was discarded.");
                return;
            }
            if (phase != HumanGizmoPhase.Saving || basis is not { } start)
                return;
            if (!accepted)
            {
                if (commit is not { IsCompleted: true } done)
                    return;
                var result = done.IsCompletedSuccessfully ? done.Result : new ServerCommandResult(ServerCommandStatus.NotConnected);
                if (!result.Completed)
                {
                    ResetUnsafe(result.Status switch
                    {
                        ServerCommandStatus.Rejected when result.RejectReason == ProtocolRejectReason.StaleRevision =>
                            "Someone else changed it first; it was not moved.",
                        ServerCommandStatus.NotConnected => "The connection dropped before the server answered; showing the shared state.",
                        _ => $"Not moved. {result.Describe()}",
                    });
                    return;
                }
                // Accepted, but a reply is not authority: wait for the event.
                accepted = true;
                ConfirmUnsafe(start, result);
            }
            var current = authoritative(start.ObjectId);
            if (current is null || current.Revision.Value > start.Revision.Value)
                ResetUnsafe(null);
        }
    }

    private static Vector3 PositionOf(HumanActorState state) => new(state.Position.X, state.Position.Y, state.Position.Z);

    // The editor's own thresholds: below them it would send nothing.
    private static bool Unchanged(HumanActorState state, Vector3 position, float yaw) =>
        Vector3.Distance(position, PositionOf(state)) < FurnitureTransforms.PositionEpsilon &&
        MathF.Abs(ActorLimits.NormalizeYaw(ActorLimits.NormalizeYaw(yaw) - state.Yaw)) < FurnitureTransforms.AngleEpsilon;

    private void CommitUnsafe(HumanActorState start, Vector3 position, float yaw)
    {
        phase = HumanGizmoPhase.Saving;
        basis = start;
        accepted = false;
        message = null;
        handlePosition = position;
        handleYaw = ActorLimits.NormalizeYaw(yaw);
        try
        {
            commit = send(start, position, ActorLimits.NormalizeYaw(yaw));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            commit = Task.FromResult(new ServerCommandResult(ServerCommandStatus.NotConnected));
        }
    }

    /// <summary>The operation's own context, when the UI begins it.</summary>
    private void CaptureUnsafe(EditOrigin next)
    {
        origin = next;
        operationSession = sessionSerial();
        operationGeneration = generation();
    }

    /// <summary>The completion receipt for exactly the update sent from <paramref name="sent"/>, or nothing.</summary>
    private void ConfirmUnsafe(HumanActorState sent, ServerCommandResult result)
    {
        if (Confirmed is not { } confirmed || operationSession == 0 || operationSession != sessionSerial())
            return;
        if (result.Completion is not { Kind: ObjectMutationCompletionKind.Update, State: HumanActorState after } ||
            after.ObjectId != sent.ObjectId || after.Revision.Value <= sent.Revision.Value)
            return;
        // Under the gate: the history sees the receipt before the controller can be seen idle.
        confirmed(new TransformReceipt(origin, operationGeneration, sent, after));
    }

    private void ResetUnsafe(string? reason)
    {
        phase = HumanGizmoPhase.Idle;
        origin = EditOrigin.Edit;
        operationSession = 0;
        operationGeneration = 0;
        basis = null;
        basisSession = 0;
        handlePosition = null;
        handleYaw = null;
        commit = null;
        accepted = false;
        message = reason;
    }
}
