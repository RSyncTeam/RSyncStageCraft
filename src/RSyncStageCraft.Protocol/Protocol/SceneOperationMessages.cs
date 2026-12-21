namespace RSyncStageCraft.Core.Protocol;

public enum SceneOperationKind { Clear, Restore, ImportLayout }

/// <summary>Stable across transport retries, scoped by the server to the authenticated account.</summary>
public readonly record struct SceneOperationIdentity(Guid ServerIncarnation, Guid OperationId, long Sequence)
{
    public bool IsValid => ServerIncarnation != Guid.Empty && OperationId != Guid.Empty && Sequence > 0;
}

internal static class SceneOperationBounds
{
    internal static bool Counts(int furniture, int lights) =>
        ProtocolLimits.HasValidCombinedCount(furniture, lights, ProtocolLimits.MaximumObjectsPerSnapshot);
}

public readonly record struct PreviewClearRequest(Guid RequestId, SceneLocation Location,
    bool IncludeFurniture, bool IncludeLights)
{
    public bool IsValid => RequestId != Guid.Empty && Location.IsValid && (IncludeFurniture || IncludeLights);
}

public readonly record struct PreviewClearCompleted(Guid RequestId, Guid ServerIncarnation, Guid PreviewId,
    int FurnitureCount, int LightCount, bool ReplacesRecovery, int ExpiresInSeconds)
{
    public bool IsValid => RequestId != Guid.Empty && ServerIncarnation != Guid.Empty && PreviewId != Guid.Empty &&
        SceneOperationBounds.Counts(FurnitureCount, LightCount) && FurnitureCount + LightCount > 0 &&
        ExpiresInSeconds is > 0 and <= 60;
}

public readonly record struct CommitClearRequest(Guid RequestId, SceneOperationIdentity Operation,
    SceneLocation Location, Guid PreviewId, bool Confirmed)
{
    public bool IsValid => RequestId != Guid.Empty && Operation.IsValid && Location.IsValid &&
        PreviewId != Guid.Empty && Confirmed;
}

public readonly record struct GetRestoreStatusRequest(Guid RequestId, SceneLocation Location)
{
    public bool IsValid => RequestId != Guid.Empty && Location.IsValid;
}

public readonly record struct RestoreStatusCompleted(Guid RequestId, Guid ServerIncarnation,
    long NextOperationSequence, Guid? RecoveryId, int FurnitureCount, int LightCount, int AvailableSlots)
{
    public bool IsValid => RequestId != Guid.Empty && ServerIncarnation != Guid.Empty && NextOperationSequence > 0 &&
        AvailableSlots is >= 0 and <= ProtocolLimits.MaximumObjectsPerSnapshot &&
        SceneOperationBounds.Counts(FurnitureCount, LightCount) && RecoveryId != Guid.Empty &&
        RecoveryId.HasValue == (FurnitureCount + LightCount > 0);
}

public readonly record struct CommitRestoreRequest(Guid RequestId, SceneOperationIdentity Operation,
    SceneLocation Location, Guid RecoveryId, bool Confirmed)
{
    public bool IsValid => RequestId != Guid.Empty && Operation.IsValid && Location.IsValid &&
        RecoveryId != Guid.Empty && Confirmed;
}

public readonly record struct ImportLayoutRequest(Guid RequestId, SceneOperationIdentity Operation,
    SceneLocation Location, bool Confirmed, IReadOnlyList<ObjectCreatePayload> Objects)
{
    public bool IsValid => TryNormalize(out _);

    public bool TryNormalize(out ImportLayoutRequest result)
    {
        result = default;
        if (RequestId == Guid.Empty || !Operation.IsValid || !Location.IsValid || !Confirmed ||
            !ProtocolLimits.TryCopyBounded(Objects, ProtocolLimits.MaximumObjectsPerSnapshot, out var items) ||
            items.Length == 0)
            return false;
        foreach (var item in items)
            if (item is not (FurnitureCreatePayload or LightCreatePayload) || !item.IsValid ||
                item.Location != Location || item.SceneId != items[0].SceneId)
                return false;
        result = this with { Objects = Array.AsReadOnly(items) };
        return true;
    }
}

/// <summary>The watermark is informational. Only admission of ordered events advances the applied cursor.</summary>
public readonly record struct SceneOperationCompleted(Guid RequestId, SceneOperationIdentity Operation,
    SceneOperationKind OperationKind, ServerSequence Watermark, int FurnitureCount, int LightCount,
    Guid? RecoveryId, bool Replayed)
{
    public bool IsValid => RequestId != Guid.Empty && Operation.IsValid && Enum.IsDefined(OperationKind) &&
        Watermark.Value > 0 && SceneOperationBounds.Counts(FurnitureCount, LightCount) &&
        FurnitureCount + LightCount > 0 && RecoveryId != Guid.Empty &&
        RecoveryId.HasValue == (OperationKind == SceneOperationKind.Clear);
}

/// <summary>One indivisible ordered event. No operation mixes creation with deletion.</summary>
public readonly record struct SceneTransaction(ServerSequence Sequence, Guid TransactionId,
    IReadOnlyList<AuthoritativeObjectState> AddedObjects, IReadOnlyList<ObjectTombstone> Tombstones)
{
    public bool IsValid => TryNormalize(out _);

    public bool TryNormalize(out SceneTransaction result)
    {
        result = default;
        if (Sequence.Value <= 0 || TransactionId == Guid.Empty ||
            !ProtocolLimits.TryCopyBoundedPair(AddedObjects, Tombstones, ProtocolLimits.MaximumObjectsPerSnapshot,
                out var added, out var deleted) || (added.Length == 0) == (deleted.Length == 0))
            return false;
        var ids = new HashSet<RscObjectId>();
        RscUserId? owner = null;
        foreach (var item in added)
        {
            var creator = item switch
            {
                FurnitureState f => f.CreatorId,
                LightState l => l.CreatorId,
                _ => default,
            };
            if (!creator.IsValid || !item.IsValid || item.Revision.Value != 1 || !ids.Add(item.ObjectId) ||
                item.Location is null || item.Location != added[0].Location || item.SceneId != added[0].SceneId ||
                (owner ??= creator) != creator)
                return false;
        }
        foreach (var entry in deleted)
            if (!entry.IsValid || entry.Kind is not (RscObjectKind.Furniture or RscObjectKind.Light) ||
                entry.DeletionRevision.Value <= 1 || !ids.Add(entry.ObjectId))
                return false;
        result = this with { AddedObjects = Array.AsReadOnly(added), Tombstones = Array.AsReadOnly(deleted) };
        return true;
    }
}
