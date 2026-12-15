using RSyncStageCraft.Core.Appearance;
using RSyncStageCraft.Core.Connection;
using RSyncStageCraft.Core.Location;
using RSyncStageCraft.Core.Protocol;
using RSyncStageCraft.Core.Receiver;

namespace RSyncStageCraft.Core.Actors.Humans;

// What the Actors tab needs to list, place and describe
// shared human actors. Plain values only: nothing here reads the game, a
// provider or the network, and nothing changes the human host's sequence.

/// <summary>
/// The client-side coexistence checks. They only save a request and
/// show a reason; the server's serialized refusals are authoritative.
/// Coexistence: humans share a scene with creatures, furniture and
/// lights, in any mix and with no separate human cap; humans and creatures
/// together hold at most
/// <see cref="ActorCapacityPolicy.ActiveMaximumActorsPerScene"/> places.
/// </summary>
public static class HumanCoexistence
{
    /// <summary>The existing actor-limit text, for a scene whose actor places are all taken.</summary>
    public const string SceneFull = ActorLocalObjectHost.LimitReason;

    /// <summary>Return a local refusal for a full scene, or null to allow the placement request.</summary>
    public static string? HumanPlaceRefusal(int humansHere, int creaturesHere) =>
        Full(humansHere, creaturesHere) ? SceneFull : null;

    /// <summary>
    /// Why a creature place is refused here before anything is sent; null when
    /// the existing rules decide. Only a scene holding a human is checked, so
    /// a scene of creatures alone behaves as before.
    /// </summary>
    public static string? CreaturePlaceRefusal(int humansHere, int creaturesHere) =>
        humansHere > 0 && Full(humansHere, creaturesHere) ? SceneFull : null;

    /// <summary>
    /// Coexistence: how the shared human host tracks one human (
    /// each human pipeline has its own tracking state).
    /// <see cref="Pending"/>: followed but not yet spawned (fetching or
    /// preparing, its allocation pending). <see cref="Started"/>: spawned; after
    /// a successful spawn its actor is represented only by the baseline, live or
    /// as unresolved evidence, never by the tracking record itself. (A spawn that
    /// fails inside creation clears the record in the same tick; see L-C4.)
    /// </summary>
    public enum HumanTracking
    {
        None,
        Pending,
        Started,
    }

    /// <summary>Coexistence: the tracking state of the host's followed human.</summary>
    public static HumanTracking TrackingOf(bool followed, bool started) =>
        !followed ? HumanTracking.None : started ? HumanTracking.Started : HumanTracking.Pending;

    /// <summary>
    /// Coexistence: the actor places a shared human host holds now. One while
    /// a human's allocation is pending (followed but not yet spawned, or
    /// prepared) or the baseline holds it in any phase; plus one for each human
    /// object whose native occupancy is unresolved (<paramref name="unresolved"/>:
    /// the baseline's unconfirmed deletions and residue, the existing
    /// actor-deletion evidence). Those are never cleared before unload, so their
    /// places stay reserved. A spawned human's tracking record adds no place of
    /// its own, so an actor that fails while still tracked is counted once, by
    /// its evidence, before and after the record is cleared. A confirmed
    /// deletion frees the place.
    /// </summary>
    public static int HumanPlaces(HumanTracking tracking, bool prepared, int baselineLive, int unresolved = 0) =>
        (tracking == HumanTracking.Pending || prepared || baselineLive != 0 ? 1 : 0) +
        Math.Clamp(unresolved, 0, ActorCapacityPolicy.ActiveMaximumActorsPerScene);

    /// <summary>
    /// The client admission ledger's human side: the sum of each human
    /// pipeline's places by <see cref="HumanPlaces"/> (one from admission while
    /// pending, prepared or held by its baseline, plus its own unresolved
    /// objects), bounded by the actor limit. Each pipeline counts only its own
    /// baseline's evidence, so no failure is attributed to another human or
    /// counted twice.
    /// </summary>
    public static int HumanPlaces(IEnumerable<HumanPipelinePlaces> pipelines)
    {
        ArgumentNullException.ThrowIfNull(pipelines);
        long total = 0;
        foreach (var pipeline in pipelines)
            total += HumanPlaces(pipeline.Tracking, pipeline.Prepared, pipeline.BaselineLive, pipeline.Unresolved);
        return (int)Math.Min(total, ActorCapacityPolicy.ActiveMaximumActorsPerScene);
    }

    /// <summary>
    /// Coexistence: whether the human host's places dropped, so a creature
    /// refused for the limit may be tried again. Only an actual drop is: an
    /// unconfirmed deletion keeps its place and announces nothing.
    /// </summary>
    public static bool PlacesFreed(int before, int now) => now < before;

    /// <summary>
    /// Coexistence: whether the desired human is checked against the shared
    /// limit now. Only one not yet followed is; a followed, prepared or drawn
    /// human keeps its place and is never re-checked (admission, not occupancy).
    /// </summary>
    public static bool NeedsAdmission(bool hasTarget, bool followed) => hasTarget && !followed;

    /// <summary>
    /// Coexistence: why a new human waits, given the creature host's current
    /// places (its owned actors plus its unresolved objects, the same count it
    /// admits against) and the human host's places (every pipeline's
    /// places by <see cref="HumanPlaces(IEnumerable{HumanPipelinePlaces})"/>,
    /// which include its unresolved objects); null when a place is free. An
    /// unusable count waits. Admission is checked once: an admitted human keeps
    /// its place and is never evicted.
    /// </summary>
    public static string? HumanAdmissionRefusal(int creaturePlaces, int humanPlaces = 0) =>
        creaturePlaces < 0 || humanPlaces < 0 ||
        (long)creaturePlaces + humanPlaces >= ActorCapacityPolicy.ActiveMaximumActorsPerScene ? SceneFull : null;

    private static bool Full(int humansHere, int creaturesHere) =>
        (long)Math.Max(0, humansHere) + Math.Max(0, creaturesHere) >= ActorCapacityPolicy.ActiveMaximumActorsPerScene;
}

/// <summary>One human pipeline's tracking state, as the admission ledger counts it.</summary>
public readonly record struct HumanPipelinePlaces(HumanCoexistence.HumanTracking Tracking, bool Prepared, int BaselineLive, int Unresolved);

/// <summary>The shared humans of one scene, and who may edit them.</summary>
public static class HumanActorsHere
{
    /// <summary>The desired humans in the scene of <paramref name="here"/>, in object-id order (the host's own scene rule); none when the place is unknown.</summary>
    public static IReadOnlyList<HumanActorState> In(HumanActorDesiredView desired, SceneLocation? here)
    {
        ArgumentNullException.ThrowIfNull(desired);
        if (here is not { IsValid: true } place || LocationScenes.SceneFor(place) is not { } scene)
            return [];
        return desired.Humans.Where(human => human.SceneId == scene).OrderBy(human => human.ObjectId.Value).ToArray();
    }

    /// <summary>Editable strictly by stable id: only the owner.</summary>
    public static bool IsEditableBy(HumanActorState human, RscUserId? self) =>
        self is { } me && me.IsValid && human.OwnerId == me;

    /// <summary>Label the owner with the stable ID. Human actors do not use display name annotations.</summary>
    public static string OwnerLabel(HumanActorState human)
    {
        ArgumentNullException.ThrowIfNull(human);
        return human.OwnerId.Value;
    }
}

public enum HumanHostStatusKind
{
    /// <summary>Not being drawn yet, with the host's reason.</summary>
    Waiting,
    /// <summary>Fetching and checking the look; nothing is created yet.</summary>
    Preparing,
    /// <summary>Spawned and being confirmed, hidden.</summary>
    Confirming,
    Visible,
    /// <summary>The host latched a STOP for it.</summary>
    Stopped,
    /// <summary>It was drawn and the host's per-tick scene check removed it.</summary>
    Removed,
}

/// <summary>
/// One desired human's host status. TP: <paramref name="Download"/> while
/// it is being prepared (rounded, see <see cref="HumanDownloadStatus"/>);
/// <paramref name="Queue"/> while it is in one of the host's queues, from the
/// host's admission state; <paramref name="Refused"/> when the host refused it
/// (a block or a failed preparation, never a queue).
/// </summary>
public sealed record HumanHostObjectStatus(
    RscObjectId ObjectId, HumanHostStatusKind Kind, string? Reason,
    HumanDownloadStatus? Download = null, HumanQueuePosition? Queue = null, bool Refused = false);

/// <summary>
/// One immutable observation of the human host, published whole by the
/// host on its tick and read by the UI (never a native or provider read).
/// </summary>
public sealed record HumanHostStatusSnapshot(
    IReadOnlyList<HumanHostObjectStatus> Objects,
    string? PlaceBlock = null,
    IReadOnlyList<string>? LooksHere = null)
{
    public static readonly HumanHostStatusSnapshot Empty = new([]);

    /// <summary>
    /// The bundle ids the current scene's desired humans name, as the
    /// host saw them on its tick (ordinal order, no duplicates).
    /// </summary>
    public IReadOnlyList<string> Looks => LooksHere ?? [];

    public HumanHostObjectStatus? Find(RscObjectId objectId) => Objects.FirstOrDefault(status => status.ObjectId == objectId);

    /// <summary>True when a human in the current scene names <paramref name="bundleId"/>.</summary>
    public bool UsedHere(ContentHash bundleId) => Looks.Contains(bundleId.Value, StringComparer.OrdinalIgnoreCase);

    public bool Same(HumanHostStatusSnapshot other) =>
        other is not null && Objects.SequenceEqual(other.Objects) && PlaceBlock == other.PlaceBlock && Looks.SequenceEqual(other.Looks);
}

/// <summary>
/// The host's existing state at the end of one tick, as values. Every
/// member is state the host already keeps; nothing is read for it.
/// </summary>
public sealed record HumanHostStatusInputs(
    IReadOnlyList<RscObjectId> DesiredHere,
    string? SceneExit,
    RscObjectId? Target,
    RscObjectId? Followed,
    bool FollowedStarted,
    HumanActorPhase Phase,
    IReadOnlyDictionary<RscObjectId, string> Refused,
    IReadOnlyDictionary<RscObjectId, string> Removed,
    string? Stop,
    bool CleanupPending,
    string? LoadRefusal = null,
    int RetainedHolds = 0,
    IReadOnlyList<string>? BundlesHere = null,
    IReadOnlyDictionary<RscObjectId, HumanPipelineStatus>? Pipelines = null,
    IReadOnlyDictionary<RscObjectId, string>? Waiting = null,
    IReadOnlyDictionary<RscObjectId, HumanQueuePosition>? Queues = null);

/// <summary>
/// One human pipeline's own state at the end of a tick: whether its
/// actor was spawned, its baseline's phase and that baseline's latched STOP.
/// <paramref name="AwaitingPreparation"/> while it is admitted (its
/// place held) and waits for one of the client's preparation slots; that wait
/// is never a failure.
/// </summary>
/// <remarks><paramref name="Download"/> is its preparation's last download report, rounded.</remarks>
public readonly record struct HumanPipelineStatus(
    bool Started, HumanActorPhase Phase, string? Stop, bool AwaitingPreparation = false, HumanDownloadStatus? Download = null);

/// <summary>
/// The host's lasting conditions under which no human can be drawn on
/// this client (a load-time journal refusal, a latched STOP, retained holds).
/// While one holds, a human place is refused before anything is sent, with
/// the cached reason and that condition's own lifetime.
/// </summary>
public static class HumanPlaceGuard
{
    public const string AfterLoadRefusal = "No human actor can be placed: this client's human host refused at load";
    public const string AfterStop = "No human actor can be placed: this client's human host is stopped";
    public const string WhileHeld = "No human actor can be placed: hold(s) are retained after an unconfirmed cleanup on this client";
    public const string NothingSent = "Nothing was sent.";
    // Each condition's own lifetime: a load refusal says its own; a STOP lasts until unload;
    // retained holds last until unload and then refuse the next load in this game process.
    public const string LoadRefusalTail = NothingSent + " The reason above says how long it lasts; copy the test report.";
    public const string StopTail = NothingSent + " It stays so until the plugin is unloaded; copy the test report.";
    public const string HeldTail = NothingSent + " It stays so until the plugin is unloaded, and the next load in this game process is refused too; copy the test report.";

    /// <summary>The reason, from the host's own state; null when none of the three holds.</summary>
    public static string? Reason(string? loadRefusal, string? stop, int retainedHolds)
    {
        if (loadRefusal is { Length: > 0 })
            return $"{AfterLoadRefusal} ({loadRefusal.TrimEnd('.')}). {LoadRefusalTail}";
        if (stop is { Length: > 0 })
            return $"{AfterStop} ({stop.TrimEnd('.')}). {StopTail}";
        return retainedHolds > 0 ? $"{WhileHeld} ({retainedHolds}). {HeldTail}" : null;
    }

    /// <summary>
    /// The block for a place now: the load refusal (fixed for the host's
    /// life) first, otherwise the last published snapshot's cached reason.
    /// </summary>
    public static string? Block(string? loadRefusal, HumanHostStatusSnapshot? status) =>
        Reason(loadRefusal, null, 0) ?? status?.PlaceBlock;

    /// <summary>The result of a place refused here: never sent.</summary>
    public static ServerCommandResult Refused(string block) => new(ServerCommandStatus.Invalid, Detail: block);

    /// <summary>
    /// One human place: with a block, <paramref name="create"/> is never
    /// called and nothing is sent; otherwise the one create is sent.
    /// </summary>
    public static async Task<ServerCommandResult> PlaceAsync(string? block, Func<Task<ServerCommandResult>> create)
    {
        ArgumentNullException.ThrowIfNull(create);
        return block is { } reason ? Refused(reason) : await create().ConfigureAwait(false);
    }
}

/// <summary>The host's status, per desired human of the current scene, and its notice.</summary>
public static class HumanHostStatus
{
    public const string StoppedPrefix = "stopped at ";
    public const string AnotherFirst = "another shared human in this scene is drawn first";
    public const string CleanupFinishing = "the previous shared human's cleanup is finishing";
    public const string AboutToPrepare = "it is about to be prepared";

    /// <summary>A desired human not yet admitted, while every actor place is taken or an earlier human is admitted first.</summary>
    public const string WaitingForPlace = "it waits for a free actor place, in object-id order";

    /// <summary>Admitted, with its place held; its download and preparation wait for a free slot, in admission order.</summary>
    public const string WaitingForPreparation = "it is admitted and waits for a download slot, in admission order";
    public const string NoStatus = "Waiting for this client's human host status.";
    public const string HostUnavailable = "Human actors are not drawn on this client: the human host is unavailable.";

    public static HumanHostStatusSnapshot Build(HumanHostStatusInputs inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        var objects = new HumanHostObjectStatus[inputs.DesiredHere.Count];
        for (var i = 0; i < objects.Length; i++)
            objects[i] = WithQueue(inputs, Of(inputs, inputs.DesiredHere[i]));
        string[] looks = inputs.BundlesHere is { Count: > 0 } bundles
            ? bundles.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToArray()
            : [];
        return new(objects, HumanPlaceGuard.Reason(inputs.LoadRefusal, inputs.Stop, inputs.RetainedHolds), looks);
    }

    /// <summary>
    /// The queue position, only from the host's own
    /// queues and only for a Waiting human that is not refused (the refused
    /// branches above flag it). The reason text is never matched.
    /// </summary>
    private static HumanHostObjectStatus WithQueue(HumanHostStatusInputs inputs, HumanHostObjectStatus status)
    {
        if (status.Kind != HumanHostStatusKind.Waiting || status.Refused)
            return status;
        return inputs.Queues?.TryGetValue(status.ObjectId, out var queue) == true ? status with { Queue = queue } : status;
    }

    private static HumanHostObjectStatus Of(HumanHostStatusInputs inputs, RscObjectId id)
    {
        if (inputs.Pipelines is { } pipelines)
            return OfPipeline(inputs, pipelines, id);
        if (inputs.Followed == id)
        {
            // A STOP latched on the drawn human is reported at once, before the host's next tick ends it.
            if (inputs.FollowedStarted && inputs.Stop is { } latched)
                return new(id, HumanHostStatusKind.Stopped, latched);
            if (!inputs.FollowedStarted)
                return new(id, HumanHostStatusKind.Preparing, null);
            return new(id, inputs.Phase == HumanActorPhase.Visible ? HumanHostStatusKind.Visible : HumanHostStatusKind.Confirming, null);
        }
        if (inputs.Refused.TryGetValue(id, out var refusal))
            return refusal.StartsWith(StoppedPrefix, StringComparison.Ordinal)
                ? new(id, HumanHostStatusKind.Stopped, inputs.Stop ?? refusal[StoppedPrefix.Length..])
                : new(id, HumanHostStatusKind.Waiting, refusal, Refused: true);
        if (inputs.SceneExit is { } exit)
            return inputs.Removed.TryGetValue(id, out var removed)
                ? new(id, HumanHostStatusKind.Removed, removed)
                : new(id, HumanHostStatusKind.Waiting, exit);
        if (inputs.Target != id)
            return new(id, HumanHostStatusKind.Waiting, AnotherFirst);
        return new(id, HumanHostStatusKind.Waiting, inputs.CleanupPending ? CleanupFinishing : AboutToPrepare);
    }

    /// <summary>
    /// The multi-human host's status of one desired human, from its own
    /// pipeline only: a pipeline's STOP is reported for that human alone.
    /// </summary>
    private static HumanHostObjectStatus OfPipeline(HumanHostStatusInputs inputs, IReadOnlyDictionary<RscObjectId, HumanPipelineStatus> pipelines,
        RscObjectId id)
    {
        if (pipelines.TryGetValue(id, out var pipeline))
        {
            if (pipeline.Started && pipeline.Stop is { } latched)
                return new(id, HumanHostStatusKind.Stopped, latched);
            if (!pipeline.Started)
                return pipeline.AwaitingPreparation
                    ? new(id, HumanHostStatusKind.Waiting, WaitingForPreparation)
                    : new(id, HumanHostStatusKind.Preparing, null, pipeline.Download);
            return new(id, pipeline.Phase == HumanActorPhase.Visible ? HumanHostStatusKind.Visible : HumanHostStatusKind.Confirming, null);
        }
        if (inputs.Refused.TryGetValue(id, out var refusal))
            return refusal.StartsWith(StoppedPrefix, StringComparison.Ordinal)
                ? new(id, HumanHostStatusKind.Stopped, refusal[StoppedPrefix.Length..])
                : new(id, HumanHostStatusKind.Waiting, refusal, Refused: true);
        if (inputs.SceneExit is { } exit)
            return inputs.Removed.TryGetValue(id, out var removed)
                ? new(id, HumanHostStatusKind.Removed, removed)
                : new(id, HumanHostStatusKind.Waiting, exit);
        if (inputs.Waiting?.TryGetValue(id, out var waiting) == true)
            return new(id, HumanHostStatusKind.Waiting, waiting);
        return new(id, HumanHostStatusKind.Waiting, AboutToPrepare);
    }

    /// <summary>
    /// The notice on a human row: what the host reported, and nothing else. A
    /// human absent from the snapshot is waiting for the host's status; it is
    /// never shown as not drawn on that account alone.
    /// </summary>
    public static string Notice(HumanHostObjectStatus? status) => status is null ? NoStatus : status.Kind switch
    {
        HumanHostStatusKind.Waiting when status.Refused => $"Not drawn: {Trim(status.Reason) ?? "no reason reported"}.",
        HumanHostStatusKind.Waiting => $"Waiting: {Trim(status.Reason) ?? "no reason reported"}.{Position(status.Queue)}",
        HumanHostStatusKind.Preparing when status.Download is { } download => "Preparing: " + download.Full,
        HumanHostStatusKind.Preparing => "Preparing: fetching and checking the look (nothing is drawn yet).",
        HumanHostStatusKind.Confirming => "Spawning and confirming (hidden until every check holds).",
        HumanHostStatusKind.Visible => "Visible on this client.",
        HumanHostStatusKind.Stopped => $"Stopped: {Trim(status.Reason) ?? "a STOP was latched"}. Nothing is retried until unload; copy the test report.",
        HumanHostStatusKind.Removed => $"Removed by this client's scene check: {Trim(status.Reason) ?? "no reason reported"}.",
        _ => NoStatus,
    };

    private static string? Trim(string? text) => text is { Length: > 0 } ? text.TrimEnd('.') : null;

    private static string Position(HumanQueuePosition? queue) => queue switch
    {
        { Kind: HumanQueueKind.Place } place => $" {place.Position} of {place.Count} waiting for an actor place.",
        { Kind: HumanQueueKind.Slot } slot => $" {slot.Position} of {slot.Count} admitted and waiting for a preparation slot.",
        _ => string.Empty,
    };

    /// <summary>
    /// A row's compact stage text, or null when the status dot says it
    /// (Visible). Queue wording only for a human in one of the host's queues;
    /// a refused human is "not drawn".
    /// </summary>
    public static string? Short(HumanHostObjectStatus? status) => status is null ? "waiting" : status.Kind switch
    {
        HumanHostStatusKind.Waiting when status.Refused => "not drawn",
        HumanHostStatusKind.Waiting => status.Queue switch
        {
            { Kind: HumanQueueKind.Place } place => $"queued (place) {place.Position}/{place.Count}",
            { Kind: HumanQueueKind.Slot } slot => $"queued (download) {slot.Position}/{slot.Count}",
            _ => "waiting",
        },
        HumanHostStatusKind.Preparing => status.Download?.Short ?? "preparing",
        HumanHostStatusKind.Confirming => "confirming",
        HumanHostStatusKind.Visible => null,
        HumanHostStatusKind.Stopped => "stopped",
        HumanHostStatusKind.Removed => "removed",
        _ => "waiting",
    };
}
