using RSyncStageCraft.Core.Location;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Core.Connection;

internal readonly record struct SceneSession(long Serial, string Endpoint, RscUserId Account);

/// <summary>Only a correlated event batch advances applied state. These results describe server decisions.</summary>
public sealed partial class SceneOperations
{
    private readonly Func<SceneSession?> current;
    private readonly Func<SceneSession, object, Guid, CancellationToken, Task<ServerCommandResult>> send;
    private readonly Furniture.FurnitureSupportResolver? furnishings;
    private int busy;
    private volatile Pending? pending;
    private sealed record Pending(SceneSession Session, SceneLocation Location, SceneOperationIdentity Operation,
        object Request, bool Review = false);

    internal SceneOperations(Func<SceneSession?> current,
        Func<SceneSession, object, Guid, CancellationToken, Task<ServerCommandResult>> send,
        Furniture.FurnitureSupportResolver? furnishings = null)
    {
        this.furnishings = furnishings;
        this.current = current;
        this.send = send;
    }

    public bool HasUncertainOperation => pending != null;
    public bool RequiresReview => pending is { Review: true };

    public Task<ServerCommandResult> PreviewAsync(SceneLocation location, bool furniture, bool lights,
        CancellationToken token = default)
    {
        var request = new PreviewClearRequest(Guid.NewGuid(), location, furniture, lights);
        return request.IsValid ? ReadAsync(request, request.RequestId, token) : Invalid();
    }

    public Task<ServerCommandResult> StatusAsync(SceneLocation location, CancellationToken token = default)
    {
        var request = new GetRestoreStatusRequest(Guid.NewGuid(), location);
        return request.IsValid ? ReadAsync(request, request.RequestId, token) : Invalid();
    }

    private Task<ServerCommandResult> ReadAsync(object request, Guid id, CancellationToken token) =>
        current() is { } session ? send(session, request, id, token) :
            Task.FromResult(new ServerCommandResult(ServerCommandStatus.NotConnected));

    private static Task<ServerCommandResult> Invalid() =>
        Task.FromResult(new ServerCommandResult(ServerCommandStatus.Invalid));

    public Task<ServerCommandResult> ClearAsync(SceneLocation location, PreviewClearCompleted preview,
        bool confirmed, CancellationToken token = default) =>
        ClearFromPreviewAsync(location, preview, confirmed, null, token);

    internal Task<ServerCommandResult> ClearFromPreviewAsync(SceneLocation location, PreviewClearCompleted preview,
        bool confirmed, long? expectedSerial, CancellationToken token = default) =>
        confirmed && preview.IsValid
            ? ExecuteAsync(location, (id, op, status) => status.ServerIncarnation == preview.ServerIncarnation
                ? new CommitClearRequest(id, op, location, preview.PreviewId, true) : null, false, token, stalePreview: true, expectedSerial: expectedSerial)
            : Invalid();

    public Task<ServerCommandResult> RestoreAsync(SceneLocation location, RestoreStatusCompleted recovery,
        bool confirmed, CancellationToken token = default) =>
        RestoreFromPreviewAsync(location, recovery, confirmed, null, token);

    internal Task<ServerCommandResult> RestoreFromPreviewAsync(SceneLocation location, RestoreStatusCompleted recovery,
        bool confirmed, long? expectedSerial, CancellationToken token = default) =>
        confirmed && recovery.IsValid && recovery.RecoveryId is { } generation
            ? ExecuteAsync(location, (id, op, status) => status.ServerIncarnation == recovery.ServerIncarnation &&
                status.RecoveryId == generation
                ? new CommitRestoreRequest(id, op, location, generation, true) : null, false, token, expectedSerial: expectedSerial)
            : Invalid();

    public Task<ServerCommandResult> ImportAsync(SceneLocation currentLocation, LayoutPreview? preview,
        bool confirmed, CancellationToken token = default) =>
        ImportFromPreviewAsync(currentLocation, preview, confirmed, null, token);

    internal Task<ServerCommandResult> ImportFromPreviewAsync(SceneLocation currentLocation, LayoutPreview? preview,
        bool confirmed, long? expectedSerial, CancellationToken token = default) =>
        confirmed && preview != null && currentLocation == preview.Destination
            ? DispatchImportAsync(currentLocation, preview.Objects, token, expectedSerial)
            : Invalid();

    // Existing in-assembly callers importing original, already location-tagged objects.
    internal Task<ServerCommandResult> ImportAsync(SceneLocation location, IReadOnlyList<ObjectCreatePayload> objects,
        bool confirmed, CancellationToken token = default)
        => ImportAsync(location, LayoutPreview.Original(location, objects), confirmed, token);

    private Task<ServerCommandResult> DispatchImportAsync(SceneLocation location,
        IReadOnlyList<ObjectCreatePayload> objects, CancellationToken token, long? expectedSerial)
    {
        // Freeze the caller's list before the first await, including for an explicit retry.
        var template = new ImportLayoutRequest(Guid.NewGuid(), new(Guid.NewGuid(), Guid.NewGuid(), 1),
            location, true, objects);
        if (!template.TryNormalize(out var copy) || LocationScenes.SceneFor(location) != copy.Objects[0].SceneId ||
            furnishings != null && !copy.Objects.All(furnishings.CanCreate))
            return Invalid();
        return ExecuteAsync(location, (id, op, _) => copy with { RequestId = id, Operation = op }, false, token, expectedSerial: expectedSerial);
    }

    internal string? PendingAction(SceneLocation location, long serial)
    {
        if (pending is not { } prior || current() is not { } session || session.Serial != serial ||
            prior.Location != location || session.Account != prior.Session.Account ||
            session.Endpoint != prior.Session.Endpoint || (prior.Review && session.Serial == prior.Session.Serial))
            return null;
        return prior.Request switch
        {
            CommitClearRequest => "clear",
            CommitRestoreRequest => "restore",
            ImportLayoutRequest import => $"import of {import.Objects.Count} objects",
            _ => null,
        };
    }

    internal Task<ServerCommandResult> ResolveFromSessionAsync(SceneLocation location, long serial,
        bool reviewed, CancellationToken token = default) =>
        ExecuteAsync(location, null, reviewed, token, expectedSerial: serial);

    public Task<ServerCommandResult> RetryAsync(SceneLocation location, CancellationToken token = default) =>
        ExecuteAsync(location, null, false, token);

    // Called only after the player has inspected a new authoritative snapshot.
    // Refresh recovery metadata too. This never submits the old mutation.
    public Task<ServerCommandResult> ReconcileAfterReviewAsync(SceneLocation location, CancellationToken token = default) =>
        ExecuteAsync(location, null, true, token);

    private static ServerCommandResult Uncertain(ProtocolRejectReason? reason = null) =>
        new(ServerCommandStatus.NotConnected, RejectReason: reason) { OutcomeUnknown = true };

    // A confirmed restore can initiate reclamation even at zero available slots.
    // Refresh once, never poll or resubmit. The next confirmation obtains a fresh
    // operation identity and rechecks the generation against the current status.
    private async Task<ServerCommandResult> RefreshCapacityAsync(SceneSession session, SceneLocation location,
        SceneOperationIdentity operation, ServerCommandResult rejection, CancellationToken token)
    {
        if (current() != session || token.IsCancellationRequested) return rejection;
        var probe = new GetRestoreStatusRequest(Guid.NewGuid(), location);
        try
        {
            var reply = await send(session, probe, probe.RequestId, token).ConfigureAwait(false);
            if (current() == session && reply.SceneReply is RestoreStatusCompleted status && status.IsValid &&
                status.RequestId == probe.RequestId && status.ServerIncarnation == operation.ServerIncarnation)
                return rejection with { RefreshedStatus = status };
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Cancellation of this read cannot change the definitive mutation result.
        }
        return rejection;
    }

    private async Task<ServerCommandResult> ExecuteAsync(SceneLocation location,
        Func<Guid, SceneOperationIdentity, RestoreStatusCompleted, object?>? create,
        bool review, CancellationToken token, bool stalePreview = false, long? expectedSerial = null)
    {
        if (!location.IsValid) return new(ServerCommandStatus.Invalid);
        if (Interlocked.CompareExchange(ref busy, 1, 0) != 0) return new(ServerCommandStatus.Busy);
        try
        {
            if (current() is not { } session) return new(ServerCommandStatus.NotConnected);
            if (expectedSerial.HasValue && session.Serial != expectedSerial.Value)
                return new(ServerCommandStatus.NotConnected);
            var prior = pending;
            if (prior is null && create is null) return new(ServerCommandStatus.Invalid);
            if (prior != null && (create != null || prior.Location != location ||
                prior.Session.Account != session.Account || prior.Session.Endpoint != session.Endpoint ||
                (review ? prior.Session.Serial == session.Serial : prior.Review)))
                return Uncertain();

            var probe = new GetRestoreStatusRequest(Guid.NewGuid(), location);
            var reply = await send(session, probe, probe.RequestId, token).ConfigureAwait(false);
            if (reply.SceneReply is not RestoreStatusCompleted status || !status.IsValid ||
                status.RequestId != probe.RequestId || current() != session)
                return prior != null ? Uncertain() : reply.Completed ? new(ServerCommandStatus.NotConnected) : reply;
            if (review)
            {
                if (status.ServerIncarnation == prior!.Operation.ServerIncarnation && !prior.Review)
                    return Uncertain(); // same server can still supply a definitive receipt
                pending = null;
                return reply;
            }

            var id = Guid.NewGuid();
            var operation = prior?.Operation ??
                new SceneOperationIdentity(status.ServerIncarnation, Guid.NewGuid(), status.NextOperationSequence);
            if (operation.ServerIncarnation != status.ServerIncarnation ||
                status.NextOperationSequence < operation.Sequence)
            {
                pending = prior! with { Review = true };
                return Uncertain(operation.ServerIncarnation != status.ServerIncarnation
                    ? ProtocolRejectReason.ServerIncarnationChanged : ProtocolRejectReason.OperationSequenceMismatch);
            }
            var request = prior?.Request switch
            {
                CommitClearRequest clear => clear with { RequestId = id },
                CommitRestoreRequest restore => restore with { RequestId = id },
                ImportLayoutRequest import => import with { RequestId = id },
                _ => create!(id, operation, status),
            };
            if (request is null)
                return new(ServerCommandStatus.Rejected, RejectReason: stalePreview
                    ? ProtocolRejectReason.PreviewStale : ProtocolRejectReason.RecoveryChanged);
            token.ThrowIfCancellationRequested();
            var attempt = new Pending(session, location, operation, request);
            pending = attempt;
            try
            {
                var result = await send(session, request, id, token).ConfigureAwait(false);
                if (result.OutcomeUnknown || result.RejectReason == ProtocolRejectReason.OperationInProgress ||
                    (prior != null && result.RejectReason is ProtocolRejectReason.NotReady or
                        ProtocolRejectReason.NotAuthenticated or ProtocolRejectReason.InvalidSession or
                        ProtocolRejectReason.SyncNotReady or ProtocolRejectReason.NotAuthorized))
                    return result with { OutcomeUnknown = true };
                if (result.RejectReason is ProtocolRejectReason.OperationExpired or
                    ProtocolRejectReason.ServerIncarnationChanged or ProtocolRejectReason.OperationSequenceMismatch or
                    ProtocolRejectReason.RequestConflict)
                {
                    pending = attempt with { Review = true };
                    return result with { OutcomeUnknown = true };
                }
                // The registry has matched the operation, kind and request ID.
                // A refusal before transport cannot resolve an earlier lost response.
                pending = result.Completed || result.Status == ServerCommandStatus.Rejected ? null : prior;
                if (result.RejectReason == ProtocolRejectReason.ReclamationPending && pending == null)
                    return await RefreshCapacityAsync(session, location, operation, result, token).ConfigureAwait(false);
                return pending == null ? result : result with { OutcomeUnknown = true };
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // The command queue cancels the task only before dispatch.
                pending = prior;
                throw;
            }
        }
        finally { Volatile.Write(ref busy, 0); }
    }
}
