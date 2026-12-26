namespace RSyncStageCraft.Core.Protocol;

// Message IDs identify one exchange. Operation survives connection renewal.
// The server supplies the epoch, serial and writer. Never take owner from input.
public enum LookAction { Prepare=1, Commit, Resolve, Close, Inspect, InspectMissing }
public enum LookResult { Prepared=1, Committed, Closed, Conflict, Superseded, Fenced, Unresolved, Abandoned, Fresh, Reconciled }

public readonly record struct LookRequest(Guid RequestId, LookAction Action, Guid Operation,
    RscSceneId Scene, RscObjectId Target, ObjectRevision Expected, string Bundle,
    Guid? Epoch, long Serial, Guid? Writer)
{
    public bool IsValid => RequestId != Guid.Empty && Enum.IsDefined(Action) && Operation != Guid.Empty &&
        Scene.IsValid && Target.IsValid && Expected.IsValid && HumanActorLimits.IsValidBundleId(Bundle) &&
        // Prepare echoes the last reconciled grant, or an empty triple for a new owner.
        ((Action is LookAction.Prepare or LookAction.Inspect && Epoch is null && Serial == 0 && Writer is null)
            || Action!=LookAction.Inspect && Epoch is { } epoch && epoch != Guid.Empty && Serial is > 0 and <= 9007199254740991 && Writer is { } writer && writer != Guid.Empty);
}

public readonly record struct LookReply(Guid RequestId, Guid Operation, LookResult Result,
    Guid Epoch, long Serial, Guid Writer, long AppliedRevision)
{
    public bool IsValid => RequestId != Guid.Empty && Operation != Guid.Empty && Enum.IsDefined(Result) &&
        Epoch != Guid.Empty && Serial is > 0 and <= 9007199254740991 && Writer != Guid.Empty &&
        (Result == LookResult.Committed ? AppliedRevision > 1 : AppliedRevision == 0);
}
