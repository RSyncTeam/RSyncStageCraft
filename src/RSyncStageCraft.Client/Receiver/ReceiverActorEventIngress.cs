using RSyncStageCraft.Core.Protocol;
using RSyncStageCraft.Core.Receiver.Ports;

namespace RSyncStageCraft.Core.Receiver;

public enum ReceiverActorIngressStatus
{
    Accepted,
    IgnoredUnsupportedKind,
    Invalid,
    InactiveSession,
    NotInitialized,
    StaleSequence,
    SequenceGap,
    StateRejected,
    AdmissionBackpressure,
}

public readonly record struct ReceiverActorIngressResult(
    ReceiverActorIngressStatus Status,
    ServerSequence CurrentSequence)
{
    public LocalObjectApplyToken LocalWorkToken { get; init; }

    public bool Accepted => Status is
        ReceiverActorIngressStatus.Accepted or
        ReceiverActorIngressStatus.IgnoredUnsupportedKind;
}

/// <summary>
/// Admits authoritative incremental object events only after a validated
/// snapshot watermark has initialized the sequence cursor. Sequence advances
/// only after desired state and bounded work admission both succeed, so
/// capacity pressure is retryable without losing an event.
/// </summary>
public sealed class ReceiverActorEventIngress
{
    private readonly object gate = new();
    private readonly ReceiverApplyAuthority authority;
    private readonly ReceiverLocalObjectIngress? localObjectIngress;
    private readonly IReceiverReadinessPort? readiness;
    private readonly IReceiverReadinessAdmissionFence? readinessAdmissionFence;
    private ReceiverSessionKey? session;
    private ServerSequence currentSequence;

    public ReceiverActorEventIngress(
        ReceiverApplyAuthority authority,
        ReceiverLocalObjectIngress? localObjectIngress = null,
        IReceiverReadinessPort? readiness = null)
    {
        ArgumentNullException.ThrowIfNull(authority);
        this.authority = authority;
        this.localObjectIngress = localObjectIngress;
        this.readiness = readiness;
        readinessAdmissionFence = readiness as IReceiverReadinessAdmissionFence;
    }

    public ServerSequence CurrentSequence
    {
        get
        {
            lock (gate)
                return currentSequence;
        }
    }

    public bool IsInitializedFor(
        ReceiverSessionKey receiverSession,
        ServerSequence watermark)
    {
        lock (gate)
            return session == receiverSession && currentSequence == watermark;
    }

    public bool IsInitializedForSession(ReceiverSessionKey receiverSession)
    {
        lock (gate)
            return session == receiverSession;
    }

    /// <summary>
    /// Initializes incremental intake only after the caller has validated and
    /// atomically staged the corresponding authoritative snapshot.
    /// </summary>
    internal bool InitializeFromSnapshotWatermark(
        ReceiverSessionKey receiverSession,
        ServerSequence watermark, HashSet<RscObjectId>? overflow = null)
    {
        if (!receiverSession.IsValid || !watermark.IsValid)
            return false;

        return authority.TryExecute(
            receiverSession,
            () =>
            {
                lock (gate)
                {
                    if (session == receiverSession)
                        return currentSequence == watermark;

                    // Transfer the staged queue under the same fence as the cursor.
                    if (overflow != null)
                    {
                        if (localObjectIngress is null || overflow.Count > ProtocolLimits.MaximumObjectsPerSnapshot)
                            return false;
                        deferred = overflow;
                    }
                    session = receiverSession;
                    currentSequence = watermark;
                    return true;
                }
            },
            out var initialized) && initialized;
    }

    public ReceiverActorIngressResult AcceptCreated(
        ReceiverSessionKey receiverSession,
        ObjectCreatedMessage message) =>
        AcceptState(receiverSession, message.Sequence, message.State, message.IsValid, update: false);

    public ReceiverActorIngressResult AcceptUpdated(
        ReceiverSessionKey receiverSession,
        ObjectUpdatedMessage message) =>
        AcceptState(receiverSession, message.Sequence, message.State, message.IsValid, update: true);

    public ReceiverActorIngressResult AcceptDeleted(
        ReceiverSessionKey receiverSession,
        ObjectDeletedMessage message)
    {
        if (!message.IsValid)
            return Result(ReceiverActorIngressStatus.Invalid);

        ReceiverActorIngressResult Commit()
        {
            var authorized = authority.TryExecute(
                receiverSession,
                () =>
                {
                    lock (gate)
                    {
                        var sequenceStatus = ValidateSequenceUnsafe(
                            receiverSession,
                            message.Sequence);
                        if (sequenceStatus is not null)
                            return ResultUnsafe(sequenceStatus.Value);

                        if (localObjectIngress is null)
                        {
                            currentSequence = message.Sequence;
                            return ResultUnsafe(
                                ReceiverActorIngressStatus.IgnoredUnsupportedKind);
                        }

                        if (!localObjectIngress.CanAdmit(receiverSession, message.Tombstone.ObjectId,
                            message.Tombstone.Kind, update: false))
                            return ResultUnsafe(ReceiverActorIngressStatus.StateRejected);
                        var local = localObjectIngress.AcceptRemoval(
                            receiverSession,
                            message.Tombstone);
                        local = CoalesceDuringDrainUnsafe(local);
                        if (!local.Accepted)
                            return FromLocalUnsafe(local);

                        currentSequence = message.Sequence;
                        return FromLocalUnsafe(local);
                    }
                },
                out var result);

            return authorized
                ? result
                : Result(ReceiverActorIngressStatus.InactiveSession);
        }

        return TryExecuteIfReady(Commit, out var admitted)
            ? admitted
            : Result(ReceiverActorIngressStatus.InactiveSession);
    }

    // One coalescing slot per retained identity, bounded by snapshot capacity.
    private HashSet<RscObjectId> deferred = [];

    public ReceiverActorIngressResult AcceptTransaction(ReceiverSessionKey receiverSession, SceneTransaction message)
    {
        if (localObjectIngress is null || !message.TryNormalize(out var tx))
            return Result(ReceiverActorIngressStatus.Invalid);
        lock (gate)
            if (ValidateSequenceUnsafe(receiverSession, tx.Sequence) is { } invalid)
                return ResultUnsafe(invalid);

        var added = new DesiredLocalObjectSnapshotState[tx.AddedObjects.Count];
        for (var i = 0; i < added.Length; i++)
        {
            var state = tx.AddedObjects[i];
            if (state.Location is not { } place || Location.LocationScenes.SceneFor(place) != state.SceneId ||
                !localObjectIngress.TryComputeFingerprint(state, out var fingerprint))
                return Result(ReceiverActorIngressStatus.StateRejected);
            added[i] = new(state, fingerprint);
        }

        ReceiverActorIngressResult Commit() =>
            authority.TryExecute(receiverSession, () =>
            {
                lock (gate)
                {
                    if (ValidateSequenceUnsafe(receiverSession, tx.Sequence) is { } status)
                        return ResultUnsafe(status);
                    deferred.EnsureCapacity(Math.Min(ProtocolLimits.MaximumObjectsPerSnapshot,
                        deferred.Count + added.Length + tx.Tombstones.Count));
                    if (!localObjectIngress.ApplyTransaction(receiverSession, added, tx.Tombstones))
                        return ResultUnsafe(ReceiverActorIngressStatus.StateRejected);
                    foreach (var item in added) deferred.Add(item.State.ObjectId);
                    foreach (var entry in tx.Tombstones) deferred.Add(entry.ObjectId);
                    currentSequence = tx.Sequence;
                    return ResultUnsafe(ReceiverActorIngressStatus.Accepted);
                }
            }, out var result) ? result : Result(ReceiverActorIngressStatus.InactiveSession);

        return TryExecuteIfReady(Commit, out var admitted)
            ? admitted : Result(ReceiverActorIngressStatus.InactiveSession);
    }

    private ReceiverLocalObjectIngressResult CoalesceDuringDrainUnsafe(ReceiverLocalObjectIngressResult local)
    {
        // A following update/delete can supersede work still waiting for the mailbox.
        if (local.Status == ReceiverLocalObjectIngressStatus.AdmissionBackpressure &&
            deferred.Count != 0 && local.WorkToken.IsValid && local.WorkToken.Session == session)
        {
            deferred.Add(local.WorkToken.ObjectId);
            return local with { Status = ReceiverLocalObjectIngressStatus.Accepted };
        }
        return local;
    }

    private readonly HashSet<RscObjectId> waitingForRetry = [];

    internal void DeferRetry(LocalObjectApplyToken token)
    {
        lock (gate)
        {
            if (session == token.Session)
            {
                deferred.Add(token.ObjectId);
                waitingForRetry.Add(token.ObjectId);
            }
        }
    }

    internal void DrainUnowned(ReceiverSessionKey key, int maximum, DesiredLocalObjectStore store,
        LocalObjectOwnershipLedger ledger, LocalObjectApplyCoordinator coordinator, LocalObjectApplyRetryQueue retries)
    {
        authority.TryExecute(key, () =>
        {
            lock (gate)
            {
                if (session != key) return false;
                store.CompleteUnowned(key, maximum, removal =>
                {
                    var id = removal.ObjectId;
                    if (ledger.TryGetObject(key, id, out _) || !coordinator.CancelQueuedIfInactive(key, id))
                        return false;
                    retries.TryRemoveSuperseded(removal.Token);
                    retries.TryRemove(removal.Token);
                    deferred.Remove(id);
                    waitingForRetry.Remove(id);
                    return true;
                });
                store.RetireCompleted(key, maximum, id => !deferred.Contains(id) &&
                    !coordinator.Tracks(key, id) && !retries.Tracks(key, id) && !ledger.TryGetObject(key, id, out _));
                return true;
            }
        }, out _);
    }

    internal void AdmitDeferred(ReceiverSessionKey receiverSession, int maximum,
        DesiredLocalObjectStore? store, int retrySlots, Func<RscObjectId, bool> idle)
    {
        authority.TryExecute(receiverSession, () =>
        {
            lock (gate)
            {
                if (session != receiverSession) return false;
                store?.RetireCompleted(receiverSession, maximum, id => !deferred.Contains(id) && idle(id));
                if (deferred.Count == 0) return false;
                foreach (var id in deferred.Where(id => !waitingForRetry.Contains(id) || retrySlots > 0)
                    .Take(maximum).ToArray())
                {
                    if (retrySlots == 0 && waitingForRetry.Contains(id)) continue;
                    if (!localObjectIngress!.AdmitLatest(receiverSession, id)) continue;
                    if (waitingForRetry.Remove(id)) retrySlots--;
                    deferred.Remove(id);
                }
                return true;
            }
        }, out _);
    }

    public bool ClearSession(ReceiverSessionKey receiverSession)
    {
        lock (gate)
        {
            if (session != receiverSession)
                return false;

            deferred.Clear();
            waitingForRetry.Clear();
            session = null;
            currentSequence = default;
            return true;
        }
    }

    private ReceiverActorIngressResult AcceptState(
        ReceiverSessionKey receiverSession,
        ServerSequence sequence,
        AuthoritativeObjectState state,
        bool messageIsValid, bool update)
    {
        if (!messageIsValid || state is null)
            return Result(ReceiverActorIngressStatus.Invalid);

        if (!authority.IsCurrent(receiverSession))
            return Result(ReceiverActorIngressStatus.InactiveSession);

        // Reject obviously stale/gapped work before the potentially
        // adapter-supplied fingerprint call. This is only a point-in-time
        // read; the sequence is checked again inside the final authority
        // transaction below.
        lock (gate)
        {
            var preliminaryStatus = ValidateSequenceUnsafe(
                receiverSession,
                sequence);
            if (preliminaryStatus is not null)
                return ResultUnsafe(preliminaryStatus.Value);
        }

        string? localFingerprint = null;
        try
        {
            if (state is ActorState or FurnitureState or LightState &&
                localObjectIngress is not null &&
                !localObjectIngress.TryComputeFingerprint(state, out localFingerprint))
            {
                return Result(ReceiverActorIngressStatus.StateRejected);
            }
        }
        catch
        {
            return Result(ReceiverActorIngressStatus.StateRejected);
        }

        ReceiverActorIngressResult Commit()
        {
            var authorized = authority.TryExecute(
                receiverSession,
                () =>
                {
                    lock (gate)
                    {
                        var sequenceStatus = ValidateSequenceUnsafe(
                            receiverSession,
                            sequence);
                        if (sequenceStatus is not null)
                            return ResultUnsafe(sequenceStatus.Value);

                        if (localObjectIngress is null)
                        {
                            currentSequence = sequence;
                            return ResultUnsafe(
                                ReceiverActorIngressStatus.IgnoredUnsupportedKind);
                        }

                        if (!localObjectIngress.CanAdmit(receiverSession, state.ObjectId, state.Kind, update))
                            return ResultUnsafe(ReceiverActorIngressStatus.StateRejected);

                        var local = localFingerprint is null
                            ? localObjectIngress.AcceptState(receiverSession, state)
                            : localObjectIngress.AcceptState(
                                receiverSession,
                                state,
                                localFingerprint);
                        local = CoalesceDuringDrainUnsafe(local);
                        if (!local.Accepted)
                            return FromLocalUnsafe(local);

                        currentSequence = sequence;
                        return FromLocalUnsafe(local);
                    }
                },
                out var result);

            return authorized
                ? result
                : Result(ReceiverActorIngressStatus.InactiveSession);
        }

        return TryExecuteIfReady(Commit, out var admitted)
            ? admitted
            : Result(ReceiverActorIngressStatus.InactiveSession);
    }

    private bool TryExecuteIfReady<T>(Func<T> operation, out T result)
    {
        ArgumentNullException.ThrowIfNull(operation);

        if (readinessAdmissionFence is not null)
            return readinessAdmissionFence.TryExecuteIfReady(operation, out result);

        if (readiness is not null)
        {
            try
            {
                if (!readiness.IsReady)
                {
                    result = default!;
                    return false;
                }
            }
            catch
            {
                result = default!;
                return false;
            }
        }

        result = operation();
        return true;
    }

    private ReceiverActorIngressStatus? ValidateSequenceUnsafe(
        ReceiverSessionKey receiverSession,
        ServerSequence sequence)
    {
        // Mutation callers hold the exact receiver authority boundary before
        // the event lock. Preparation may use this as a read-only preliminary
        // check after a separate point-in-time authority check; final mutation
        // always repeats it under authority. Snapshot initialization uses the
        // authority -> event ordering, avoiding a lock inversion on reconnect.
        if (!receiverSession.IsValid)
            return ReceiverActorIngressStatus.InactiveSession;
        if (session is null || session != receiverSession)
            return ReceiverActorIngressStatus.NotInitialized;
        if (sequence.Value <= currentSequence.Value)
            return ReceiverActorIngressStatus.StaleSequence;
        if (sequence.Value != currentSequence.Value + 1)
            return ReceiverActorIngressStatus.SequenceGap;

        return null;
    }

    private ReceiverActorIngressResult Result(ReceiverActorIngressStatus status)
    {
        lock (gate)
            return ResultUnsafe(status);
    }

    private ReceiverActorIngressResult ResultUnsafe(
        ReceiverActorIngressStatus status) =>
        new(status, currentSequence);

    private ReceiverActorIngressResult FromLocalUnsafe(
        ReceiverLocalObjectIngressResult local)
    {
        var status = local.Status switch
        {
            ReceiverLocalObjectIngressStatus.Accepted => ReceiverActorIngressStatus.Accepted,
            ReceiverLocalObjectIngressStatus.UnsupportedKind =>
                ReceiverActorIngressStatus.IgnoredUnsupportedKind,
            ReceiverLocalObjectIngressStatus.Invalid => ReceiverActorIngressStatus.Invalid,
            ReceiverLocalObjectIngressStatus.InactiveSession =>
                ReceiverActorIngressStatus.InactiveSession,
            ReceiverLocalObjectIngressStatus.AdmissionBackpressure =>
                ReceiverActorIngressStatus.AdmissionBackpressure,
            _ => ReceiverActorIngressStatus.StateRejected,
        };
        return ResultUnsafe(status) with { LocalWorkToken = local.WorkToken };
    }
}
