using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Core.Connection;

public enum ServerCommandStatus
{
    Completed,
    Rejected,
    /// <summary>Not signed in, or the connection ended before a reply.</summary>
    NotConnected,
    /// <summary>Too many commands are already waiting.</summary>
    Busy,
    Invalid,
    Cancelled,
}

/// <summary>Result of one create, update or delete sent to the server.</summary>
public sealed record ServerCommandResult(
    ServerCommandStatus Status,
    ObjectMutationCompletion? Completion = null,
    ProtocolRejectReason? RejectReason = null,
    string? Detail = null)
{
    // Advisory only. A pending reclamation remains a rejected mutation.
    public RestoreStatusCompleted? RefreshedStatus { get; init; }
    public object? SceneReply { get; init; }
    public bool OutcomeUnknown { get; init; }

    public bool Completed => Status == ServerCommandStatus.Completed && (Completion is not null || SceneReply is not null);

    /// <summary>Refused for an unknown reason, and the fallback for any undefined status.</summary>
    public const string RefusedByServer = "Refused by the server.";

    /// <summary>The command task itself failed, so nothing is known about the change.</summary>
    public const string NotSentText = "The change could not be sent; check the connection and try again.";

    /// <summary>
    /// What the player sees. Every
    /// rejection reason has its own text; the five texts that existed before
    /// are kept word for word. No enum name is ever shown.
    /// </summary>
    public string Describe() => Status switch
    {
        ServerCommandStatus.Completed => "Done.",
        ServerCommandStatus.Rejected => DescribeRejection(RejectReason),
        ServerCommandStatus.NotConnected when OutcomeUnknown =>
            "No reply received. Check the shared state after reconnecting before editing again.",
        ServerCommandStatus.NotConnected when !string.IsNullOrWhiteSpace(Detail) => Detail,
        ServerCommandStatus.NotConnected => "Not connected to the server.",
        ServerCommandStatus.Busy => "Still sending earlier changes; try again.",
        // The editor's own reason when it gave one (FurnitureEditor details).
        ServerCommandStatus.Invalid => string.IsNullOrWhiteSpace(Detail) ? "The change is not valid." : Detail,
        ServerCommandStatus.Cancelled => "Cancelled.",
        _ => RefusedByServer,
    };

    public static string DescribeRejection(ProtocolRejectReason? reason) => reason switch
    {
        ProtocolRejectReason.PreviewExpired or ProtocolRejectReason.PreviewStale =>
            "The preview expired or changed. Preview again before clearing.",
        ProtocolRejectReason.RecoveryUnavailable or ProtocolRejectReason.RecoveryChanged =>
            "The saved selection changed or expired. Check what is available to restore.",
        ProtocolRejectReason.OperationExpired or ProtocolRejectReason.OperationSequenceMismatch or ProtocolRejectReason.ServerIncarnationChanged =>
            "The previous result is uncertain. Refresh the scene and check it before trying again.",
        ProtocolRejectReason.RecoveryCapacityExceeded => "There is no room for another recovery. Nothing was cleared.",
        ProtocolRejectReason.ReclamationPending => "Waiting for deleted objects to release space. Check capacity again shortly.",
        ProtocolRejectReason.PersistenceFailed => "The server could not save the scene. Ask the host to check storage.",
        ProtocolRejectReason.SceneTooLarge => "The scene would be too large. Try fewer objects.",
        ProtocolRejectReason.InvalidLayout => "The layout is invalid. Check its contents.",
        ProtocolRejectReason.ConfirmationRequired => "Review and confirm the selection first.",
        ProtocolRejectReason.OperationInProgress => "Wait for the current scene change to finish.",
        ProtocolRejectReason.NothingEligible => "No matching objects were found here.",
        ProtocolRejectReason.LocationMismatch => "Refused: this scene belongs to another place.",
        ProtocolRejectReason.LocationRequired => "Refused: the scene has no location.",
        ProtocolRejectReason.InvalidModelIdentity => "Refused: not a valid furniture item or light.",
        ProtocolRejectReason.NotOwner => "Refused: only its owner can change it.",
        ProtocolRejectReason.CapacityExceeded => "Refused: the scene is full (actor or object limit reached).",
        ProtocolRejectReason.StaleRevision or ProtocolRejectReason.RequestConflict =>
            "Refused: someone changed it first. The current state is shown; try again.",
        ProtocolRejectReason.NotReady or ProtocolRejectReason.SyncNotReady =>
            "Refused: the scene is still loading. Try again in a moment.",
        ProtocolRejectReason.InvalidSession or ProtocolRejectReason.NotAuthenticated =>
            "Refused: you are not signed in. Press Reconnect.",
        ProtocolRejectReason.UnknownObject or ProtocolRejectReason.Deleted => "Refused: it no longer exists.",
        ProtocolRejectReason.WrongObjectKind => "Refused: that does not apply to this kind of object.",
        ProtocolRejectReason.MessageTooLarge => "Refused: the change is too large.",
        ProtocolRejectReason.InvalidPatch => "Refused: the change is not valid.",
        ProtocolRejectReason.NotAuthorized => "Refused: the server does not allow that scene action.",
        ProtocolRejectReason.UnsupportedFeature =>
            "Refused: this server does not support that. Ask the host to update the server.",
        ProtocolRejectReason.IncompatibleProtocol or ProtocolRejectReason.ProtocolMismatch =>
            "Refused: the plugin and server versions do not match. Update the plugin, or ask the host to update the server.",
        _ => RefusedByServer,
    };
}

internal sealed class PendingServerCommand(object request, Guid requestId, CancellationToken caller)
{
    internal bool Claimed { get; set; }
    internal CancellationToken Caller { get; } = caller;
    internal object Request { get; } = request;
    internal Guid RequestId { get; } = requestId;
    internal TaskCompletionSource<ServerCommandResult> Completion { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
}

public static class ServerCommandRequests
{
    /// <summary>The request ID the server echoes in its reply, or empty for an unsupported or invalid request.</summary>
    public static Guid RequestIdOf(object request) => request switch
    {
        CreateObjectRequest create when create.IsValid => create.ClientRequestId,
        UpdateObjectRequest update when update.IsValid => update.RequestId,
        DeleteObjectRequest delete when delete.IsValid => delete.RequestId,
        _ => Guid.Empty,
    };
}
