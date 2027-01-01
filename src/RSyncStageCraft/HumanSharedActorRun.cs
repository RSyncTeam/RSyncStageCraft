using System.Collections.Concurrent;
using System.Numerics;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using RSyncStageCraft.Adapters;
using RSyncStageCraft.Core.Actors;
using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Appearance;
using RSyncStageCraft.Core.Connection;
using RSyncStageCraft.Core.Furniture;
using RSyncStageCraft.Core.Location;
using RSyncStageCraft.Core.Protocol;
using RSyncStageCraft.Core.Receiver;
using RSyncStageCraft.Core.Storage;
using RSyncStageCraft.Core.Diagnostics;

namespace RSyncStageCraft;

/// <summary>
/// What HV-6 needs from the connection: the storage sessions (each with its appearance transfer, cache and store), the object
/// sends, the account and the place.
/// The connection state, for the Upload entry gate (SyncReady); unknown is treated as not SyncReady.
/// Upload &amp; Publish: the human-look selection Actors reads, and the synced connection's serial
/// (<c>ServerConnectionService.SessionSerial</c>), which ties the action's completion to the connection it started on.
/// Each preparation, share, unshare and editor send is one top-level storage operation
/// (<paramref name="Operations"/>), and works in the one session it captured at its start (<paramref name="Sessions"/>).
/// Null sessions only under the host test seam, whose ports download nothing.
/// </summary>
internal sealed record HumanSharedServices(
    StorageSessionSource? Sessions,
    FurnitureEditor Editor,
    Func<RscUserId?> Self,
    Func<SceneLocation?> Here,
    Func<ServerConnectionState>? State = null,
    HumanLookSelection? Looks = null,
    Func<long>? Session = null,
    StorageOperations? Operations = null,
    Func<HumanActorDesiredView>? CurrentView = null, Func<bool>? PoseReady = null);

/// <summary>
/// Runs one pipeline per admitted human in the current scene. <see cref="HumanCatalogueRun"/> composes this
/// host. Bind <see cref="UnavailableHumanActorHost"/> only if composition fails. Suppress rendering during
/// GPose, cutscenes and loading.
/// <para>Admit in object ID order against the shared 20-actor limit. Each actor keeps its slot, verified
/// cache holds and separate provider state. Rebuild <c>hv6-shared-1</c> in memory without writing the local
/// catalogue. Run safety checks every update even though <see cref="HumanStepScheduler"/> advances only one
/// scheduled step across all pipelines.</para>
/// <para>Remove on deletion, scene change, suppression or session end. Release holds only after confirming
/// both actor deletion and collection removal. Otherwise <see cref="HumanRetentionCoordinator"/> journals the
/// union of retained holds, blocks admission until unload and detaches the handles at unload.</para>
/// <para>Upload sends a format 3 package without changing publication. New bundles start private. The server
/// enforces owner-only placement, edits and removal. Publish an immutable <see cref="HostStatus"/> at the end
/// of the tick.</para>
/// <para>Keep visibility fixed for the lifetime of a pipeline. Use the stored state unchanged or prepare a
/// temporary <see cref="HumanWeaponDisplay.Payload"/> for Hidden or Shown. A changed setting clears refusal
/// and readmits the actor at the same transform. Ignore late results from retired pipelines.</para>
/// <para>Log only eight hex digits for object and bundle IDs. Omit names, addresses, paths, keys, full hashes
/// and receipts.</para>
/// </summary>
internal sealed class HumanSharedActorRun : IHumanActorHostPort
{
    internal const string LogPrefix = "RSC HV-6 ";

    /// <summary>
    /// HV-6's own temporary mod tag and collection name. Each human
    /// pipeline uses it with its own suffix (<see cref="PenumbraNameFor"/>), so
    /// no two pipelines share a name.
    /// </summary>
    internal const string PenumbraName = "RSC HV-6";

    /// <summary>HV-6's retention journal folder, beside the HV-5 catalogue (never inside it).</summary>
    internal const string HoldFolder = "hv6-shared";

    // The plugin interface for the plugin-list subscription (null under the host test seam).
    private readonly IDalamudPluginInterface? pluginInterface;
    // The host's native, provider, framework and preparation calls (production: NativePorts, built in the constructor).
    private readonly IHumanSharedHostPorts ports;
    private readonly IHumanPosePort? poses;
    private readonly Func<long> poseClock = static () => Environment.TickCount64;
    internal (string Name, uint Icon) PoseDetails(string key) =>
        poses is HumanPosePort adapter && adapter.Details.TryGetValue(key, out var detail) ? detail : ("", 0);
    internal bool HasPose(string key) => poses?.Resolve(key) is > 0;
    internal string? PoseHeightNote(HumanActorState shown)
    {
        lock (gate)
            return pipelines.TryGetValue(shown.ObjectId, out var pipe) && pipe.State == shown &&
                pipe.Leaving == null && pipe.Baseline.Phase == HumanActorPhase.Visible
                ? pipe.Baseline.PoseHeightNote : null;
    }

    internal string? PoseNotice(RscObjectId id)
    {
        if (!HasPose(HumanBodyPose.Idle)) return "Animation playback is unavailable on this game build.";
        lock (gate) return pipelines.TryGetValue(id, out var pipe) ? pipe.Baseline.PoseNotice : null;
    }
    private readonly Func<string?> sceneExit;
    // Coexistence: the creature host's current places (owned plus unresolved); read only before a new shared human is admitted.
    private readonly Func<int>? creaturePlaces;
    private readonly Func<HumanCatalogueStore> store;
    private readonly Func<HumanCatalogueVersions> versions;
    private readonly HumanSharedServices services;
    private readonly Action<string> log;
    // Live data root: the current session's refusal (with the shared journal's), read when it is needed.
    private readonly Func<string?> loadRefusal;
    // One retention coordinator for the hold root, one scheduler token for every human pipeline.
    private readonly HumanRetentionCoordinator retention;
    private readonly HumanStepScheduler scheduler = new();
    private readonly object gate = new();
    private readonly CancellationTokenSource stopping = new();
    // One pipeline per human object id; written on the game thread under the gate.
    private readonly Dictionary<RscObjectId, Pipeline> pipelines = [];
    // Preparation only. No baseline, native identity, hold set or scheduler
    // entitlement until the old pipeline retires and normal admission succeeds.
    private readonly Dictionary<RscObjectId, Pipeline> incoming = [];
    private readonly record struct Display(string Bundle, HumanWeaponVisibility Weapon, long Marker, RscUserId Owner, RscSceneId? Scene)
    {
        public static Display Of(HumanActorState human) => new(human.AppearanceBundleId, human.WeaponVisibility, human.AppearanceRevision, human.OwnerId, human.SceneId);
    }
    private readonly Dictionary<RscObjectId, string> refused = [];
    private HumanActorState? retryTarget;
    internal static bool TransientDownload(AppearanceTransferStatus status) =>
        status is AppearanceTransferStatus.ServerBusy or AppearanceTransferStatus.ConnectionInterrupted or AppearanceTransferStatus.TimedOut;

    internal static bool CanRetryDownload(string reason) => reason is
        "the bundle could not be fetched (ServerBusy)" or
        "the bundle could not be fetched (ConnectionInterrupted)" or
        "the bundle could not be fetched (TimedOut)";

    internal void RequestLocalRetry(HumanActorState target) => Interlocked.Exchange(ref retryTarget,target);
    // Protocol 8: the weapon visibility each refusal was latched for; a desired human with another value is tried again.
    private readonly Dictionary<RscObjectId, Display> refusedFor = [];

    /// <summary>
    /// Protocol 8 (game thread): humans whose pipeline left for a new weapon
    /// setting and that are not admitted again yet. Admission considers them
    /// first, so a redraw takes back the place it held instead of losing it to
    /// a human that was waiting.
    /// </summary>
    private readonly HashSet<RscObjectId> redrawing = [];
    // Protocol 8: each bundle's saved weapon setting, read from its reference in a preparation (bundles are immutable); for the UI only.
    private readonly ConcurrentDictionary<string, HumanSavedWeapon> savedWeapons = new(StringComparer.Ordinal);
    // Humans this host drew and removed for the scene rule, while that rule still holds (status only).
    private readonly Dictionary<RscObjectId, string> removed = [];
    // Desired humans of this scene not yet admitted, with the reason (status only).
    private readonly Dictionary<RscObjectId, string> waiting = [];
    // This tick's place queue, in the planner's order; cleared with waiting (status only).
    private readonly List<RscObjectId> placeQueue = [];
    private HumanHostStatusSnapshot hostStatus = HumanHostStatusSnapshot.Empty;
    private bool statusFailed;
    private int uploadsEnded;
    private volatile Ui.LookHandoff? publishedLook;
    internal Ui.LookHandoff? PublishedLook => publishedLook;
    // The running upload's stage and the last outcome line, one immutable record.
    private readonly HumanUploadView uploadView = new();
    private HumanActorDesiredView latest = HumanActorDesiredView.Empty;
    private Task? command;
    private string? waitingReason;
    private volatile bool shutDown;
    private long generation;
    private long admissions;
    private bool subscribed;
    // The first STOP any pipeline latched (the existing path: no new human until unload), and the
    // unresolved objects of pipelines that ended (their places stay reserved until unload).
    private string? hostStop;
    private long endedUnresolved;
    // Preparations in flight on this client, counted from the grant of a slot until the preparation task
    // ends (a cancelled one keeps its slot until it has actually ended), under the gate.
    private int preparing;

    /// <summary>
    /// At most this many shared-human preparations (bundle
    /// download and verification, then the spawn preparation) run at once on
    /// this client. Two clients therefore send at most four concurrent
    /// appearance requests, within the unchanged server's eight. A human
    /// waiting for a slot keeps its admission and its place; the wait is
    /// never a failure and has no deadline. Nothing is retried.
    /// </summary>
    internal const int PreparationSlots = 2;

    /// <summary>Protocol 8: at most this many bundles' saved weapon settings are kept for the UI in one load.</summary>
    internal const int SavedWeaponEntries = 256;

    /// <summary>Protocol 8: why a drawn human leaves for its redraw.</summary>
    internal const string DisplayChanged = "its weapon setting changed; it is drawn again";

    /// <summary>
    /// One shared human's own pipeline: its preparation and cancellation,
    /// its baseline (puppet and slot), its Penumbra stage (collection and mod),
    /// its Glamourer stage (key and lock), its Customize+ stage (receipt), its
    /// hold set (opened by the coordinator) and its spawn session. No pipeline
    /// reads or writes another's. A preparation result is matched by object id
    /// and admission number, so a late one is never applied to another human.
    /// </summary>
    private sealed class Pipeline(HumanActorState state, long admission, CancellationTokenSource cancel)
    {
        public HumanActorState State { get; set; } = state;
        public long Admission { get; } = admission;
        public ReceiverSessionKey? Receiver { get; init; }
        public Display InitialDisplay { get; } = Display.Of(state);
        public long? StaleSince;
        public long LastProgress;
        public Dictionary<string,(int Finished, long Received)>? DownloadHighWater;

        /// <summary>
        /// Protocol 8: the weapon visibility this pipeline was admitted, prepared
        /// and spawned with. It never changes: <see cref="State"/> follows later
        /// revisions, so it cannot hold the applied value.
        /// </summary>
        public HumanWeaponVisibility Visibility { get; } = state.WeaponVisibility;
        public CancellationTokenSource Cancel { get; } = cancel;
        public bool Started { get; set; }

        /// <summary>No longer wanted here; its removal waits for a release step.</summary>
        public string? Leaving { get; set; }

        /// <summary>Set by the preparation, under the host's gate.</summary>
        public HumanCatalogueSpawnReady? Prepared { get; set; }

        /// <summary>Protocol 8: the Glamourer payload for <see cref="Visibility"/>, set and cleared with <see cref="Prepared"/>.</summary>
        public HumanGlamourerPayload? PreparedGlamourer { get; set; }

        public string? PreparationRefused { get; set; }

        private StorageSessionUse? storageUse;

        /// <summary>
        /// Live data root: the session the preparation captured, kept with its
        /// result until the hold set is tagged and has taken the files.
        /// </summary>
        public StorageSessionUse? StorageUse => Volatile.Read(ref storageUse);

        public void KeepStorageUse(StorageSessionUse? use) => Interlocked.Exchange(ref storageUse, use)?.Dispose();

        public void DropStorageUse() => Interlocked.Exchange(ref storageUse, null)?.Dispose();

        /// <summary>Admitted, waiting for a preparation slot (game thread).</summary>
        public bool AwaitingSlot { get; set; } = true;

        private AppearanceDownloadProgress? download;

        /// <summary>
        /// This pipeline's own last download report (display only). It is
        /// written only by this pipeline's preparation, through a sink that
        /// holds this instance, so a later pipeline for the same id never sees
        /// an older preparation's figures; it leaves with the pipeline.
        /// </summary>
        public AppearanceDownloadProgress? Download => Volatile.Read(ref download);

        public void Report(AppearanceDownloadProgress progress) => Volatile.Write(ref download, progress);

        public HumanActorBaseline Baseline { get; set; } = null!;
        public HumanActorPenumbraStage Penumbra { get; set; } = null!;
        public HumanCatalogueHoldSet Holds { get; set; } = null!;
        public HumanCatalogueSpawnSession Session { get; set; } = null!;
        public RscObjectId ObjectId => State.ObjectId;
        public string Short => ShortId(State.ObjectId);

        /// <summary>The pipeline's own unresolved objects: its baseline's unconfirmed deletions and residue.</summary>
        public int Unresolved => (int)Math.Min((long)Baseline.UnconfirmedDeletions + Baseline.Residue, int.MaxValue);
    }

    /// <summary>A pipeline's gate on the shared token; a leaving pipeline takes no progress step.</summary>
    private sealed class PipelineGate(HumanStepScheduler scheduler, Pipeline pipeline) : IHumanActorStepGate
    {
        public bool Request(HumanStepClass stepClass) =>
            (stepClass != HumanStepClass.Progress || pipeline.Leaving is null) && scheduler.Request(pipeline.ObjectId.Value, stepClass);
    }

    internal HumanSharedActorRun(
        IDalamudPluginInterface pluginInterface,
        IFramework framework,
        IDataManager data,
        IPlayerState playerState,
        Func<string?> sceneExit,
        Func<HumanCatalogueStore> store,
        Func<HumanCatalogueVersions> versions,
        string holdRoot,
        HumanCatalogueProcess process,
        HumanSharedServices services,
        Action<string> log,
        Func<string?>? loadRefusal = null,
        Func<int>? creaturePlaces = null)
    {
        ArgumentNullException.ThrowIfNull(framework);
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(playerState);
        this.creaturePlaces = creaturePlaces;
        this.pluginInterface = pluginInterface ?? throw new ArgumentNullException(nameof(pluginInterface));
        this.sceneExit = sceneExit ?? throw new ArgumentNullException(nameof(sceneExit));
        this.store = store ?? throw new ArgumentNullException(nameof(store));
        this.versions = versions ?? throw new ArgumentNullException(nameof(versions));
        this.services = services ?? throw new ArgumentNullException(nameof(services));
        this.log = log ?? throw new ArgumentNullException(nameof(log));
        this.loadRefusal = loadRefusal ?? (() => null);
        ArgumentException.ThrowIfNullOrWhiteSpace(holdRoot);
        // The native backend, the three adapters and the world data: built here only, shared by every pipeline.
        var backend = new HumanActorNativeBackend();
        poses = new HumanPosePort(data);
        var penumbraIpc = new HumanActorPenumbraIpc(pluginInterface);
        var glamourerIpc = new HumanActorGlamourerIpc(pluginInterface, () => Interlocked.Read(ref generation));
        var customizePlusIpc = new HumanActorCustomizePlusIpc(pluginInterface, () => Interlocked.Read(ref generation));
        ports = new NativePorts(framework, backend, penumbraIpc, glamourerIpc, customizePlusIpc, new HumanActorWorldData(data, playerState), versions);
        retention = new HumanRetentionCoordinator(holdRoot, process, log, LogPrefix);
    }

    /// <summary>
    /// The host test seam. The same host, with
    /// <paramref name="ports"/> in place of the native backend, the provider
    /// adapters, the framework and the bundle download; no plugin-list
    /// subscription. Every coordination path (Tick, admission, the preparation
    /// queue, Leave, Retire, PrepareAsync, Shutdown, the senders) is the
    /// production code. Tests only.
    /// </summary>
    internal HumanSharedActorRun(
        IHumanSharedHostPorts ports,
        Func<string?> sceneExit,
        Func<HumanCatalogueStore> store,
        Func<HumanCatalogueVersions> versions,
        HumanRetentionCoordinator retention,
        HumanSharedServices services,
        Action<string> log,
        Func<string?>? loadRefusal = null,
        Func<int>? creaturePlaces = null,
        IHumanPosePort? posePort = null, Func<long>? testClock = null)
    {
        poses = posePort;
        if (testClock != null) poseClock = testClock;
        this.ports = ports ?? throw new ArgumentNullException(nameof(ports));
        this.creaturePlaces = creaturePlaces;
        this.sceneExit = sceneExit ?? throw new ArgumentNullException(nameof(sceneExit));
        this.store = store ?? throw new ArgumentNullException(nameof(store));
        this.versions = versions ?? throw new ArgumentNullException(nameof(versions));
        this.retention = retention ?? throw new ArgumentNullException(nameof(retention));
        this.services = services ?? throw new ArgumentNullException(nameof(services));
        this.log = log ?? throw new ArgumentNullException(nameof(log));
        this.loadRefusal = loadRefusal ?? (() => null);
    }

    /// <summary>
    /// The temporary mod tag and collection name of the
    /// <paramref name="admission"/>-th pipeline of this load: the HV-6 name with
    /// its own number, never shared by two pipelines.
    /// </summary>
    internal static string PenumbraNameFor(long admission) => FormattableString.Invariant($"{PenumbraName} {admission}");

    /// <summary>
    /// On the game thread: one pipeline's own stages, baseline, hold set and
    /// session, composed exactly as the single shared human's were, with the
    /// per-pipeline name, the shared token, the other puppets' surname
    /// initials and the identity checks around the split Penumbra steps.
    /// </summary>
    private void Compose(Pipeline pipeline)
    {
        var name = PenumbraNameFor(pipeline.Admission);
        var prefix = LogPrefix + $"{pipeline.Short}: ";
        var penumbra = new HumanActorPenumbraStage(ports.Penumbra, log, prefix)
        {
            ReleaseByDeletion = true,
            ModTag = name,
            TemporaryCollectionName = name,
            Split = true,
            PackageSource = () => pipeline.Session.CurrentPackage(),
        };
        var glamourer = new HumanActorGlamourerStage(ports.Glamourer, log, prefix);
        var customizePlus = new HumanActorCustomizePlusStage(ports.CustomizePlus, log, prefix) { AllowAbsent = true };
        // The scene rule here is the host's own (GPose, cutscene, loading screen, other RSC actors); a server session is required, not refused.
        var baseline = new HumanActorBaseline(ports.Backend, sceneExit, log, penumbra, glamourer, customizePlus, ports.World, prefix)
        {
            PoseClock = poseClock,
            RestoreSharedPlacement = true,
            StepGate = new PipelineGate(scheduler, pipeline),
            RecheckIdentityAroundAssignment = true,
            InitialsInUse = () => InitialsBesides(pipeline),
        };
        pipeline.Penumbra = penumbra;
        pipeline.Baseline = baseline;
        pipeline.Holds = retention.Open(prefix);
        pipeline.Session = new HumanCatalogueSpawnSession(baseline, penumbra, pipeline.Holds);
    }

    /// <summary>The surname initials the other live pipelines' puppets carry.</summary>
    private IReadOnlySet<char> InitialsBesides(Pipeline self)
    {
        var used = new HashSet<char>();
        foreach (var other in Ordered())
        {
            if (!ReferenceEquals(other, self) && other.Baseline.SurnameInitial is { } initial)
                used.Add(initial);
        }
        return used;
    }

    /// <summary>The plugin-list subscription, called last by <see cref="HumanCatalogueRun"/>'s constructor.</summary>
    internal void Subscribe()
    {
        if (subscribed || pluginInterface is null)
            return;
        pluginInterface.ActivePluginsChanged += OnActivePluginsChanged;
        subscribed = true;
    }

    /// <summary>The human actors every pipeline's baseline holds (any phase); read by the other runners' scene checks.</summary>
    public int LiveCount
    {
        get
        {
            lock (gate)
                return pipelines.Values.Sum(pipeline => pipeline.Baseline.LiveCount);
        }
    }

    /// <summary>
    /// Track the human side of scene admission on the game thread.
    /// Count the slots held by each pipeline using
    /// <see cref="HumanCoexistence.HumanPlaces(IEnumerable{HumanPipelinePlaces})"/>
    /// (one while its human is pending, prepared or held by its baseline, plus
    /// its own unresolved objects), plus the unresolved objects of pipelines
    /// that ended, kept until unload. The creature host counts it before
    /// admitting a new creature.
    /// </summary>
    internal int Occupied
    {
        get
        {
            List<HumanPipelinePlaces> places;
            long ended;
            lock (gate)
            {
                places = pipelines.Values.Select(pipeline => new HumanPipelinePlaces(
                    HumanCoexistence.TrackingOf(true, pipeline.Started), pipeline.Prepared is not null, pipeline.Baseline.LiveCount, pipeline.Unresolved)).ToList();
                ended = endedUnresolved;
            }
            places.Add(new HumanPipelinePlaces(HumanCoexistence.HumanTracking.None, false, 0, (int)Math.Min(ended, int.MaxValue)));
            return HumanCoexistence.HumanPlaces(places);
        }
    }

    /// <summary>The first STOP any pipeline latched; no new human is admitted until unload (the existing path).</summary>
    internal string? StopReason
    {
        get
        {
            lock (gate)
                return hostStop ?? pipelines.Values.Select(pipeline => pipeline.Baseline.Stop).FirstOrDefault(stop => stop is not null);
        }
    }

    /// <summary>The last published per-object status (any thread; an immutable snapshot, never a native or provider read).</summary>
    internal HumanHostStatusSnapshot HostStatus => Volatile.Read(ref hostStatus);

    /// <summary>
    /// On any thread, why no human may be placed from this client now (a
    /// load-time journal refusal, a latched STOP or retained holds), from the
    /// load refusal and the last published snapshot only; null when none holds.
    /// </summary>
    internal bool StillHere(SceneLocation location) => !shutDown && services.Here() == location;
    internal string? PlaceBlock => HumanPlaceGuard.Block(loadRefusal(), HostStatus);

    /// <summary>On any thread, counts each Upload entry that ended (any outcome), so Appearances refreshes once after it.</summary>
    internal int UploadsEnded => Volatile.Read(ref uploadsEnded);

    /// <summary>On any thread, the last Upload entry's outcome line, without the log prefix.</summary>
    internal string? LastUpload => uploadView.Last;

    /// <summary>TP (any thread): the running Upload entry's stage (null when none runs) and the last outcome, read as one record.</summary>
    internal HumanUploadState Upload => uploadView.Current;
    internal bool CommandRunning { get { lock (gate) return command is { IsCompleted: false }; } }

    /// <summary>
    /// Live data root, any thread: true while a hold set
    /// tagged with <paramref name="session"/> holds a file (active, or retained
    /// until the game exits). That session is then not disposed.
    /// </summary>
    internal bool Holding(StorageSession session) => retention.Holding(session);

    /// <summary>Redraw and the local probe still require an idle host, including all file holds.</summary>
    internal bool Busy
    {
        get
        {
            lock (gate)
            {
                if (pipelines.Count != 0)
                    return true;
            }
            return retention.Active + retention.Retained > 0;
        }
    }

    /// <summary>
    /// Framework thread only. Reading the local player can coexist with fully drawn humans.
    /// Their file handles belong to the shared cache. A transition, orphan or uncertain
    /// cleanup must still block the read, even if another actor is already visible.
    /// </summary>
    internal string? PlayerCaptureBlock
    {
        get
        {
            const string cleanup = "A human actor has unresolved cleanup. Check the actor status before saving.";
            int visible;
            lock (gate)
            {
                if (shutDown)
                    return "The human actor host is shutting down.";
                if (hostStop is not null || endedUnresolved != 0)
                    return cleanup;
                if (preparing != 0 || incoming.Count != 0)
                    return "Wait for human actors to finish preparing before saving.";
                foreach (var pipeline in pipelines.Values)
                {
                    if (pipeline.Baseline.Stop is not null || pipeline.Unresolved != 0)
                        return cleanup;
                    if (!pipeline.Started || pipeline.Leaving is not null || pipeline.Baseline.Phase != HumanActorPhase.Visible)
                        return "Wait for human actors to finish drawing or leaving before saving.";
                }
                visible = pipelines.Count;
            }
            // One registered hold set per live pipeline. A retired set with any holds stays registered.
            return retention.Detached || retention.Retained != 0 || retention.Registered != visible ? cleanup : null;
        }
    }

    /// <summary>
    /// Game thread, every framework update: every pipeline's per-update
    /// work, then the admissions, then the status. In object-id order each
    /// pipeline: leaves when its human is no longer wanted here (its removal
    /// waits for a release step); spawns once prepared (a progress step);
    /// follows a later revision (a progress step); and runs its baseline's
    /// update, whose ownership checks and read-only waits never wait for the
    /// token. Then, while no scene exit holds, new humans are admitted in
    /// object-id order while the ledger has a free place.
    /// </summary>
    internal async Task<ServerCommandResult> SendPoseAsync(HumanActorState basis, string key)
    {
        if (shutDown || services.Self() != basis.OwnerId || services.State?.Invoke() != ServerConnectionState.SyncReady ||
            services.CurrentView?.Invoke().Humans.Contains(basis) != true || services.Here() is not { } here ||
            here != basis.Location || LocationScenes.SceneFor(here) != basis.SceneId || (key != HumanBodyPose.Idle && !HasPose(key)))
            return new ServerCommandResult(ServerCommandStatus.Invalid);
        return await CountedAsync(() => services.Editor.SetHumanPoseAsync(basis, key, stopping.Token)).ConfigureAwait(false);
    }

    private void ApplyBody(Pipeline pipeline, HumanActorState target, HumanActorDesiredView view)
    {
        bool Current() => !shutDown && pipeline.Leaving == null && SafeSceneExit() == null &&
            services.PoseReady?.Invoke() == true && view.Session != null &&
            services.CurrentView?.Invoke() is { } live && live.Session == view.Session &&
            (ReferenceEquals(live, view) || live.Humans.Contains(target)) &&
            pipeline.Receiver == view.Session && services.State?.Invoke() == ServerConnectionState.SyncReady &&
            services.Here() is { } here && here == target.Location && LocationScenes.SceneFor(here) == target.SceneId;
        if (Current() && HasPose(HumanBodyPose.Idle))
            pipeline.Baseline.FollowPose(poses!, target.BodyPose, PlacementOf(target), Current);
    }

    public void Tick(HumanActorDesiredView desired)
    {
        ArgumentNullException.ThrowIfNull(desired);
        if (shutDown)
            return;
        lock (gate)
        {
            if (latest.Session != desired.Session)
            {
                Interlocked.Exchange(ref retryTarget,null);
                refused.Clear();
                refusedFor.Clear();
                redrawing.Clear();
            }
            latest = desired;
        }
        scheduler.BeginUpdate();
        var exit = SafeSceneExit();
        IReadOnlyList<HumanActorState> here = exit is null ? HumanActorsHere.In(desired, services.Here()) : [];
        var wanted = here.ToDictionary(human => human.ObjectId);
        // Strict release priority while the host is leaving (a scene exit, a suppression or the session's end).
        scheduler.Leaving = exit is not null;
        lock (gate)
        {
            foreach (var pair in incoming.ToArray())
                if (pair.Value.Receiver != desired.Session || !wanted.TryGetValue(pair.Key, out var next) || pair.Value.InitialDisplay != Display.Of(next)
                    || pair.Value.State.OwnerId != next.OwnerId || pair.Value.State.SceneId != next.SceneId)
                    DiscardIncoming(pair.Key);
        }
        // Retry only local preparation for this exact, still wanted revision.
        if(Interlocked.Exchange(ref retryTarget,null) is { } retry && exit==null && hostStop==null &&
            wanted.TryGetValue(retry.ObjectId,out var actual) && retry==actual &&
            refusedFor.TryGetValue(retry.ObjectId,out var display) && display==Display.Of(retry) &&
            refused.TryGetValue(retry.ObjectId,out var reason) &&
            CanRetryDownload(reason))
        {
            refused.Remove(retry.ObjectId);
            refusedFor.Remove(retry.ObjectId);
        }
        // A refusal holds only while its human stays desired here: leaving the scene (or GPose, a cutscene, a loading
        // screen) and coming back tries again, so a transient failure is not permanent.
        foreach (var gone in refused.Keys.Where(id => !wanted.ContainsKey(id)).ToArray())
        {
            refused.Remove(gone);
            refusedFor.Remove(gone);
        }
        redrawing.RemoveWhere(id => !wanted.ContainsKey(id));
        // Protocol 8: a display change clears that human's refusal, so it is tried again with the new value.
        foreach (var (id, value) in refusedFor.ToArray())
        {
            if (wanted.TryGetValue(id, out var now) && Display.Of(now) != value)
            {
                refused.Remove(id);
                refusedFor.Remove(id);
            }
        }
        Report(exit);
        if (exit is null)
            removed.Clear();

        foreach (var pipeline in Ordered())
        {
            HumanCatalogueSpawnReady? ready;
            HumanGlamourerPayload? glamourer;
            string? refusal;
            lock (gate)
            {
                ready = pipeline.Prepared;
                glamourer = pipeline.PreparedGlamourer;
                pipeline.Prepared = null;
                pipeline.PreparedGlamourer = null;
                refusal = pipeline.PreparationRefused;
                pipeline.PreparationRefused = null;
            }
            wanted.TryGetValue(pipeline.ObjectId, out var target);
            if (pipeline.Leaving is null && target is null)
            {
                // I1, status only: a drawn human removed by the scene rule is reported as removed while the rule holds.
                if (pipeline.Started && exit is not null)
                    removed[pipeline.ObjectId] = exit;
                pipeline.Leaving = exit ?? "it is no longer shared in this scene";
            }
            // Protocol 8: another weapon visibility, at any stage: this pipeline leaves by the existing removal path
            // (a release step once spawned) and the human is admitted again, with a fresh preparation, on a later tick.
            // Its prepared result or refusal, if any, is stale and is dropped below.
            if (pipeline.Leaving is null && target is not null)
            {
                if (pipeline.Receiver != desired.Session || pipeline.InitialDisplay.Owner != target.OwnerId ||
                    pipeline.InitialDisplay.Scene != target.SceneId)
                    pipeline.Leaving = "the owning session or actor identity changed";
                else if (pipeline.InitialDisplay.Bundle != target.AppearanceBundleId ||
                         pipeline.InitialDisplay.Marker != target.AppearanceRevision)
                {
                    // Never allow an obsolete hidden pipeline to reach its first reveal.
                    if (!pipeline.Started || pipeline.Baseline.Phase != HumanActorPhase.Visible ||
                        ReleaseForReplacement(pipeline, target))
                        pipeline.Leaving = DisplayChanged;
                }
                else
                {
                    pipeline.StaleSince = null;
                    pipeline.DownloadHighWater = default;
                    if (target.WeaponVisibility != pipeline.Visibility)
                        pipeline.Leaving = DisplayChanged;
                }
            }
            if (pipeline.Leaving is not null)
            {
                ready?.Abandon();
                pipeline.DropStorageUse();
                Leave(pipeline);
                continue;
            }
            if (refusal is not null && !pipeline.Started)
            {
                ready?.Abandon();
                pipeline.DropStorageUse();
                End(pipeline, refusal, "no longer prepared");
                continue;
            }
            if (ready is not null && glamourer is null && !pipeline.Started)
            {
                // Never set apart from its payload; refused rather than left waiting.
                ready.Abandon();
                pipeline.DropStorageUse();
                End(pipeline, "its weapon setting could not be applied", "no longer prepared");
                continue;
            }
            if (ready is not null)
            {
                if (pipeline.Started)
                {
                    ready.Abandon();
                    pipeline.DropStorageUse();
                }
                else if (scheduler.Request(pipeline.ObjectId.Value, HumanStepClass.Progress))
                {
                    Start(pipeline, ready, glamourer!, target!);
                    if (!pipelines.ContainsKey(pipeline.ObjectId))
                        continue;
                }
                else
                {
                    lock (gate)
                    {
                        pipeline.Prepared = ready;
                        pipeline.PreparedGlamourer = glamourer;
                    }
                }
            }
            if (pipeline.Started && pipeline.Baseline.LiveCount == 0)
            {
                EndedByItself(pipeline);
                continue;
            }
            if (pipeline.Started && target!.Revision.Value > pipeline.State.Revision.Value)
                Follow(pipeline, target);
            pipeline.Baseline.OnFrameworkUpdate();
            if (poses != null && pipeline.Started && pipeline.State == target && target != null &&
                pipeline.InitialDisplay == Display.Of(target!) && pipeline.Baseline.NeedsPose(target!.BodyPose))
                ApplyBody(pipeline, target, desired);
            pipeline.Session.Settle();
        }

        waiting.Clear();
        placeQueue.Clear();
        if (exit is null)
        {
            AdmitNew(here);
            lock (gate)
                foreach (var id in incoming.Keys.ToArray())
                    if (!pipelines.ContainsKey(id) || refused.ContainsKey(id))
                        DiscardIncoming(id);
            StartPreparations();
        }
        scheduler.EndUpdate();
        // I1, status only and last: a failure here never touches the steps above; it is logged once.
        try
        {
            // During cleanup no actor is wanted, but actors in this location still need
            // their removed/waiting status. On a normal tick reuse the admission view.
            if (exit is not null)
                here = HumanActorsHere.In(desired, services.Here());
            PublishStatus(here, exit);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (!statusFailed)
                log(LogPrefix + $"status snapshot failed ({exception.GetType().Name}); the Actors tab shows the last published status.");
            statusFailed = true;
        }
    }

    /// <summary>The pipelines in object-id order (game thread; a copy, so a pipeline may end while iterating).</summary>
    private Pipeline[] Ordered()
    {
        lock (gate)
            return pipelines.Values.OrderBy(pipeline => pipeline.ObjectId.Value).ToArray();
    }

    /// <summary>
    /// On the game thread: the admissions of this tick, from the planner. A
    /// lasting block (the load refusal, a latched STOP, or holds retained after
    /// an unconfirmed cleanup) refuses every new human; otherwise humans are
    /// admitted in object-id order while a place is free.
    /// </summary>
    private void AdmitNew(IReadOnlyList<HumanActorState> here)
    {
        HashSet<RscObjectId> followed;
        lock (gate)
            followed = new HashSet<RscObjectId>(pipelines.Keys);
        var plan = HumanSharedAdmission.Decide(here.Select(human => human.ObjectId).ToArray(), followed, refused.Keys.ToHashSet(),
            AdmissionBlock(), SafeCreaturePlaces(out var unreadable), Occupied, redrawing);
        if (unreadable is not null)
        {
            foreach (var human in here.Where(human => !followed.Contains(human.ObjectId) && !refused.ContainsKey(human.ObjectId)))
                waiting[human.ObjectId] = unreadable;
            return;
        }
        foreach (var (id, why) in plan.Refuse)
        {
            if (here.FirstOrDefault(human => human.ObjectId == id) is { } human)
                Refuse(id, why, Display.Of(human));
        }
        foreach (var (id, why) in plan.Waiting)
            waiting[id] = why;
        // Only when the planner's decision is used (never on an unreadable scene count, which returned above).
        placeQueue.AddRange(plan.WaitingOrder);
        foreach (var id in plan.Admit)
        {
            redrawing.Remove(id);
            if (here.FirstOrDefault(human => human.ObjectId == id) is { } human)
                Admit(human);
        }
    }

    /// <summary>
    /// The lasting conditions under which no new human is admitted: the
    /// load refusal, a latched STOP (the existing path), and holds retained
    /// after a genuinely uncertain cleanup (the owner's conservative rule).
    /// Existing pipelines continue and clean up normally.
    /// </summary>
    private string? AdmissionBlock()
    {
        if (loadRefusal() is { } refusal)
            return refusal;
        if (StopReason is not null)
            return "an earlier step stopped; nothing is retried until unload";
        return retention.Retained is var held and > 0
            ? $"{held} hold(s) are retained after an unconfirmed cleanup; no new shared human until unload"
            : null;
    }

    private RscObjectId[] WaitingForPlace(RscObjectId[] ids, Dictionary<RscObjectId, HumanPipelineStatus> states)
    {
        if (placeQueue.Count == 0)
            return [];
        var present = ids.ToHashSet();
        return placeQueue.Where(id => present.Contains(id) && !states.ContainsKey(id)).ToArray();
    }

    // Publish one coherent scene after all pipelines have advanced for this frame.
    private void PublishStatus(IReadOnlyList<HumanActorState> here, string? exit)
    {
        var ids = new RscObjectId[here.Count];
        var bundles = new string[here.Count];
        for (var i = 0; i < here.Count; i++)
        {
            ids[i] = here[i].ObjectId;
            bundles[i] = here[i].AppearanceBundleId;
        }

        // Both collections are normally empty. Avoid allocating a set on every frame.
        if (removed.Count > 0)
        {
            var present = ids.ToHashSet();
            foreach (var gone in removed.Keys.Where(id => !present.Contains(id)).ToArray())
                removed.Remove(gone);
        }
        Dictionary<RscObjectId, HumanPipelineStatus> states;
        var queues = new Dictionary<RscObjectId, HumanQueuePosition>();
        lock (gate)
        {
            states = pipelines.Values.Where(pipeline => pipeline.Leaving is null)
                .ToDictionary(pipeline => pipeline.ObjectId, pipeline =>
                    incoming.TryGetValue(pipeline.ObjectId, out var next)
                        ? new HumanPipelineStatus(false, HumanActorPhase.None, null, next.AwaitingSlot,
                            next.Download is { } staged ? HumanDownloadStatus.Of(staged) : null)
                        : new HumanPipelineStatus(pipeline.Started, pipeline.Baseline.Phase, pipeline.Baseline.Stop,
                    pipeline.AwaitingSlot, pipeline.Download is { } download ? HumanDownloadStatus.Of(download) : null));
            // The slot queue, in the order StartPreparations grants slots.
            var slots = pipelines.Values.Where(pipeline => pipeline.AwaitingSlot && pipeline.Leaving is null).OrderBy(pipeline => pipeline.Admission).ToArray();
            for (var index = 0; index < slots.Length; index++)
                queues[slots[index].ObjectId] = new HumanQueuePosition(HumanQueueKind.Slot, index + 1, slots.Length);
        }
        // The place queue, in the planner's order (redrawing humans first), as this tick's AdmitNew left it.
        var places = WaitingForPlace(ids, states);
        for (var index = 0; index < places.Length; index++)
            queues[places[index]] = new HumanQueuePosition(HumanQueueKind.Place, index + 1, places.Length);
        // Built synchronously here: the snapshot keeps none of these collections.
        var built = HumanHostStatus.Build(new HumanHostStatusInputs(
            ids, exit, null, null, false,
            HumanActorPhase.None, refused, removed, StopReason,
            retention.Active > 0 || LiveCount != 0,
            loadRefusal(), retention.Retained, bundles, states, waiting, queues));
        if (!built.Same(Volatile.Read(ref hostStatus)))
            Volatile.Write(ref hostStatus, built);
    }

    /// <summary>Game thread: one HV-6 step, routed here by the catalogue run's step queue.</summary>
    internal void Step(string text)
    {
        if (shutDown)
            return;
        var step = HumanSharedCommand.TryParse(text, out var label, out var withProfile);
        if (step == HumanSharedStep.None)
            return;
        if (step == HumanSharedStep.Status)
        {
            Status();
            return;
        }
        lock (gate)
        {
            if (command is { IsCompleted: false })
            {
                log(LogPrefix + "refused: an HV-6 step is still running.");
                return;
            }
        }
        // Upload entry is gated on SyncReady and a signed-in account, before any request (Upload & Publish too).
        if ((step is HumanSharedStep.Upload or HumanSharedStep.UploadPublish) &&
            HumanUploadGate.Refusal(services.State?.Invoke() ?? ServerConnectionState.Disabled, services.Self()) is { } gateRefusal)
        {
            Uploaded($"upload refused: {gateRefusal}. Nothing was uploaded.");
            return;
        }
        if (services.Self() is not { } self)
        {
            log(LogPrefix + "refused: not signed in to the RSC server.");
            return;
        }
        var token = stopping.Token;
        Task? task = null;
        switch (step)
        {
            case HumanSharedStep.Upload:
            {
                var running = versions();
                task = Task.Run(() => UploadAsync(label, withProfile, self, running, token), token);
                break;
            }
            case HumanSharedStep.UploadPublish:
            {
                // The connection this action started on: its completion chooses a look only while it is still the current one.
                var serial = services.Session?.Invoke() ?? 0;
                if (services.Looks is not { } looks || serial == 0)
                {
                    Uploaded("upload refused: Upload & Publish is unavailable on this connection. Nothing was uploaded.");
                    return;
                }
                var running = versions();
                task = Task.Run(() => UploadPublishAsync(label, withProfile, self, running, looks, serial,
                    () => services.Session!.Invoke() == serial && services.Self() == self, token), token);
                break;
            }
            case HumanSharedStep.Share:
            case HumanSharedStep.Unshare:
            {
                var running = versions();
                task = Task.Run(() => step == HumanSharedStep.Share
                    ? ShareAsync(label, withProfile, self, running, token)
                    : UnshareAsync(label, withProfile, self, running, token), token);
                break;
            }
            case HumanSharedStep.Place:
            {
                if (OwnPlacementNow(out var here, out var refusal) is not { } placement)
                {
                    log(LogPrefix + $"place refused: {refusal}.");
                    return;
                }
                var running = versions();
                task = Task.Run(() => PlaceAsync(label, withProfile, self, running, here, placement, token), token);
                break;
            }
            case HumanSharedStep.Move:
            case HumanSharedStep.Remove:
            {
                // The console step acts only on an unambiguous object; with several own humans the Actors tab chooses one.
                var owned = OwnHumans(self);
                if (owned is not [var own])
                {
                    log(LogPrefix + $"{(step == HumanSharedStep.Move ? "move" : "remove")} refused: " + (owned.Count == 0
                        ? "you have no shared human in this scene."
                        : $"you have {owned.Count} shared humans in this scene; choose one in the Actors tab. Nothing was sent."));
                    return;
                }
                if (step == HumanSharedStep.Remove)
                {
                    task = Report("remove", CountedAsync(() => services.Editor.DeleteAsync(own, token)), own.ObjectId);
                    break;
                }
                if (OwnPlacementNow(out _, out var refusal) is not { } placement)
                {
                    log(LogPrefix + $"move refused: {refusal}.");
                    return;
                }
                task = Report("move", CountedAsync(() => services.Editor.SetHumanTransformAsync(own, placement.Position, placement.Rotation, token)), own.ObjectId);
                break;
            }
        }
        lock (gate)
            command = task;
    }

    /// <summary>
    /// Unload after the last tick, within the shared five-second deadline.
    /// Admissions, preparations and the scheduler stop
    /// and every pending preparation is cancelled (a preparation that finishes
    /// later closes its own holds); every prepared spawn's holds are closed;
    /// then, on the game thread, in object-id order with the leaving ones
    /// first, each pipeline's existing unload sequence (the actor and its
    /// provider state, by its baseline) until the bound is spent; then its
    /// holds, released if both confirmations hold, otherwise retained through
    /// the coordinator. A pipeline not reached keeps its objects as residue and
    /// its holds retained. The coordinator then writes the union once and
    /// detaches every handle left. A provider call already running is never
    /// interrupted: it finishes, however long it takes. Nothing is sent to the
    /// server.
    /// </summary>
    public void Shutdown(Func<TimeSpan> remaining)
    {
        ArgumentNullException.ThrowIfNull(remaining);
        if (shutDown)
            return;
        lock (gate)
        {
            shutDown = true;
            foreach (var id in incoming.Keys.ToArray())
                DiscardIncoming(id);
            foreach (var pipeline in pipelines.Values)
            {
                pipeline.Prepared?.Abandon();
                pipeline.Prepared = null;
                pipeline.PreparedGlamourer = null;
                pipeline.DropStorageUse();
                pipeline.Cancel.Cancel();
            }
        }
        stopping.Cancel();
        var finished = false;
        try
        {
            Task unload;
            if (ports.OnFrameworkThread)
            {
                UnloadOnFramework(remaining);
                unload = Task.CompletedTask;
            }
            else
            {
                unload = ports.RunOnFramework(() => UnloadOnFramework(remaining));
            }
            var left = remaining();
            finished = unload.IsCompletedSuccessfully || (left > TimeSpan.Zero && unload.Wait(left));
            if (finished)
            {
                lock (gate)
                    finished = pipelines.Count == 0;
            }
            if (!finished)
                log(LogPrefix + "unload did not finish within the 5 s bound; any actor, collection, Glamourer state or Customize+ profile left is residue; " +
                    "CLEANUP FAILURE.");
            // A cancelled step (share, unshare, place, move, remove) is waited for
            // within what is left of the same bound, so it does not outlive the
            // transfer client and cache it uses. Its own errors are its own.
            Task? step;
            lock (gate)
                step = command;
            if (step is { IsCompleted: false } && remaining() is var wait && wait > TimeSpan.Zero)
            {
                try
                {
                    if (!step.Wait(wait))
                        log(LogPrefix + "a cancelled HV-6 step did not end within the bound; it is abandoned.");
                }
                catch (AggregateException)
                {
                }
            }
        }
        catch (Exception exception)
        {
            log(LogPrefix + $"unload failed ({exception.GetType().Name}); any actor, collection, Glamourer state or Customize+ profile left is residue; CLEANUP FAILURE.");
        }
        finally
        {
            if (!finished)
                retention.RetainAll("the unload did not finish");
            retention.DetachAll();
            if (subscribed && pluginInterface is not null)
                pluginInterface.ActivePluginsChanged -= OnActivePluginsChanged;
            subscribed = false;
            Volatile.Write(ref hostStatus, HumanHostStatusSnapshot.Empty);
        }
    }

    /// <summary>
    /// On the game thread: each pipeline's existing unload sequence, the leaving
    /// ones first, then by object id, while the bound lasts. One that is not
    /// reached is left as it is: its actor, if any, is residue, and its holds
    /// are retained by <see cref="Shutdown"/>.
    /// </summary>
    private void UnloadOnFramework(Func<TimeSpan> remaining)
    {
        var order = Ordered().OrderBy(pipeline => pipeline.Leaving is null ? 1 : 0).ToArray();
        var reached = 0;
        foreach (var pipeline in order)
        {
            if (remaining() <= TimeSpan.Zero)
                break;
            pipeline.Baseline.Unload();
            pipeline.Session.Settle();
            Retire(pipeline);
            reached++;
        }
        if (reached < order.Length)
            log(LogPrefix + $"unload: {order.Length - reached} of {order.Length} shared human(s) not reached within the bound; their actors, collections, " +
                "Glamourer states and Customize+ profiles are residue; their holds are retained.");
    }

    /// <summary>Logs once each time the reason the desired humans wait changes (never per frame).</summary>
    private void Report(string? exit)
    {
        string? reason = null;
        if (exit is not null && latest.Humans.Count != 0)
            reason = exit;
        if (reason == waitingReason)
            return;
        waitingReason = reason;
        if (reason is not null)
            log.Routine(LogPrefix + $"shared humans wait: {reason}.");
    }

    private Pipeline NewPipeline(HumanActorState state) =>
        new(state, ++admissions, CancellationTokenSource.CreateLinkedTokenSource(stopping.Token)) { Receiver = latest.Session };

    // Caller holds gate. Workers publish only into an exact still-owned instance.
    private void DiscardIncoming(RscObjectId id)
    {
        if (!incoming.Remove(id, out var obsolete)) return;
        obsolete.Cancel.Cancel();
        obsolete.Prepared?.Abandon();
        obsolete.DropStorageUse();
    }

    private bool ReleaseForReplacement(Pipeline old, HumanActorState target)
    {
        var now = Environment.TickCount64;
        old.StaleSince ??= old.LastProgress = now;
        lock (gate)
        {
            if (shutDown) return true;
            if (!incoming.TryGetValue(old.ObjectId, out var next))
                incoming.Add(old.ObjectId, next = NewPipeline(target));
            if (next.Prepared != null || next.PreparationRefused != null) return true;
            var progress = next.Download;
            var highWater = (progress?.Finished ?? 0, progress?.ReceivedBytes ?? 0L);
            var expired = now - old.StaleSince.Value >= 300_000 || now - old.LastProgress >= 60_000;
            var seen = old.DownloadHighWater ??= new(StringComparer.Ordinal);
            var identity = target.AppearanceBundleId;
            if (!expired && (seen.Count < 64 || seen.ContainsKey(identity)) &&
                highWater.CompareTo(seen.GetValueOrDefault(identity)) > 0)
            {
                seen[identity] = highWater;
                old.LastProgress = now;
            }
            return expired;
        }
    }

    /// <summary>
    /// Game thread: a new human is admitted. Its pipeline is composed and holds
    /// its place at once; its download and preparation wait for a slot
    /// (<see cref="StartPreparations"/>), in admission order.
    /// </summary>
    private void Admit(HumanActorState target)
    {
        Pipeline pipeline;
        int count;
        lock (gate)
        {
            if (shutDown) return;
            pipeline = incoming.Remove(target.ObjectId, out var staged)
                ? staged : NewPipeline(target);
            pipeline.State = target;
            Compose(pipeline);
            pipelines[target.ObjectId] = pipeline;
            count = pipelines.Count;
        }
        log.Routine(LogPrefix + $"shared human {pipeline.Short} (bundle {ShortBundle(target.AppearanceBundleId)}): admitted ({count} human pipeline(s)), " +
            $"weapon {Weapon(pipeline.Visibility)}; waiting for a download slot.");
    }

    /// <summary>
    /// Game thread, after the admissions: grants free
    /// preparation slots to the admitted pipelines still waiting, in admission
    /// order (the admission number; within one tick that is object-id order).
    /// At a grant the one framework read is taken, then the download and
    /// preparation run off the framework thread. A pipeline that left before
    /// its grant never starts one. A slot is freed only when its preparation
    /// task has ended, whatever became of its pipeline.
    /// </summary>
    private void StartPreparations()
    {
        while (true)
        {
            Pipeline? next;
            lock (gate)
            {
                if (preparing >= PreparationSlots)
                    return;
                next = pipelines.Values.Concat(incoming.Values).Where(pipeline => pipeline.AwaitingSlot && pipeline.Leaving is null)
                    .OrderBy(pipeline => pipeline.Admission).FirstOrDefault();
                if (next is null)
                    return;
                next.AwaitingSlot = false;
            }
            if (ReadNow() is not { } read)
            {
                lock (gate)
                {
                    if (incoming.TryGetValue(next.ObjectId, out var staged) && staged == next)
                    {
                        next.PreparationRefused = "the versions or the player's resources could not be read";
                        continue;
                    }
                }
                End(next, "the versions or the player's resources could not be read", "not prepared");
                continue;
            }
            lock (gate)
                preparing++;
            log.Routine(LogPrefix + $"shared human {next.Short}: fetching and preparing ({PreparationSlots} at a time).");
            var pipeline = next;
            var token = pipeline.Cancel.Token;
            ports.Background(() => PrepareAsync(pipeline, pipeline.State, pipeline.Visibility, read, token));
        }
    }

    /// <summary>Preparations in flight now (tests and the status).</summary>
    internal int Preparing
    {
        get
        {
            lock (gate)
                return preparing;
        }
    }

    /// <summary>
    /// Off the framework thread, in one of the preparation slots: the bundle's
    /// download and spawn preparation, then (protocol 8) the Glamourer payload
    /// for <paramref name="visibility"/>, the value the pipeline was admitted
    /// with. The visibility edit's bounded decompression and self-check run here, never on the
    /// game thread. The result reaches only the same pipeline while it is still
    /// wanted; a stale success or failure is dropped and its holds closed.
    /// </summary>
    private async Task PrepareAsync(Pipeline pipeline, HumanActorState target, HumanWeaponVisibility visibility, HumanCatalogueSpawnRead read,
        CancellationToken cancellationToken)
    {
        string? refusal = null;
        HumanCatalogueSpawnReady? ready = null;
        HumanGlamourerPayload? glamourer = null;
        // One top-level storage operation from the download to the hold, in the one
        // session captured once the switch's latch let it through; the session's use stays with a stored result.
        StorageWork? storage = null;
        try
        {
            try
            {
                storage = await EnterStorageAsync(cancellationToken).ConfigureAwait(false);
                if (storage is null)
                    refusal = StorageUnavailable;
                else if (storage.Session?.JournalRefusal is { } sessionRefusal)
                    // Live data root: the refusal of the session captured now (a switch may have committed while this waited).
                    refusal = sessionRefusal;
                else
                    // The sink holds this pipeline instance, never the object id.
                    (ready, refusal) = await ports.PrepareAsync(target, storage.Session, read, pipeline.Report, cancellationToken).ConfigureAwait(false);
                if (ready is not null)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    RememberSavedWeapon(target.AppearanceBundleId, ready.Entry.GlamourerReference);
                    glamourer = HumanWeaponDisplay.Payload(ready.Entry.GlamourerState, ready.Entry.GlamourerReference, visibility, out var weaponRefusal);
                    if (glamourer is null)
                    {
                        ready.Abandon();
                        ready = null;
                        refusal = weaponRefusal;
                    }
                    else if (pipeline.Download is { Stage: AppearanceDownloadStage.Done } download)
                    {
                        // Progress supplies the counts only. Verification requires the re-hash of every held file above.
                        SayResult(false, $"shared human {pipeline.Short}: bundle verified, {download.FileCount - download.Cached} of " +
                            $"{download.FileCount} blob(s) downloaded (the rest came from the cache).");
                    }
                }
            }
            catch (OperationCanceledException)
            {
                ready?.Abandon();
                return;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // Log only the exception type. Messages may expose local paths.
                ready?.Abandon();
                refusal = $"its preparation failed ({exception.GetType().Name})";
                ready = null;
            }
            lock (gate)
            {
                // Applied only to the same pipeline (object id and admission), never to another human or a later admission.
                // Protocol 8: a pipeline is admitted with one fixed weapon value and leaves (Leaving set) when the setting
                // changes, so a result for an earlier value finds its pipeline leaving or replaced and is dropped.
                if (!shutDown && !cancellationToken.IsCancellationRequested &&
                    pipeline.Leaving is null &&
                    (pipelines.GetValueOrDefault(target.ObjectId) == pipeline || incoming.GetValueOrDefault(target.ObjectId) == pipeline))
                {
                    if (ready is not null && glamourer is not null)
                    {
                        pipeline.Prepared = ready;
                        pipeline.PreparedGlamourer = glamourer;
                        pipeline.KeepStorageUse(storage?.TakeUse());
                    }
                    else
                    {
                        pipeline.PreparationRefused = refusal ?? "it could not be prepared";
                    }
                    return;
                }
            }
            // A stale result: its holds are closed; nothing reaches the pipeline that replaced it.
            ready?.Abandon();
        }
        finally
        {
            storage?.Dispose();
            lock (gate)
                preparing--;
        }
    }

    internal const string StorageUnavailable = "saved looks and downloads are unavailable (see Settings, Storage)";

    /// <summary>Download and check a shared bundle, including the final hash checks under cache leases.</summary>
    internal static async Task<(HumanCatalogueSpawnReady? Ready, string? Refusal)> PrepareBundleAsync(HumanActorState target, StorageSession? session,
        HumanCatalogueSpawnRead read, Action<AppearanceDownloadProgress> progress, CancellationToken cancellationToken)
    {
        if (!ContentHash.TryParse(target.AppearanceBundleId, out var bundleId))
            return (null, "its bundle id is not valid");
        if (session is null)
            return (null, StorageUnavailable);
        var download = await session.Transfer.DownloadBundleAsync(bundleId, cancellationToken, AppearanceManifestReadOptions.AllowHumanPackages, progress)
            .ConfigureAwait(false);
        for(int retry=0; retry<2 && download.Manifest==null &&
            TransientDownload(download.Result.Status);retry++)
        {
            await Task.Delay(retry==0 ? 1000 : 3000,cancellationToken).ConfigureAwait(false);
            download=await session.Transfer.DownloadBundleAsync(bundleId,cancellationToken,
                AppearanceManifestReadOptions.AllowHumanPackages,progress).ConfigureAwait(false);
        }
        if (download.Manifest is not { } manifest)
            return (null, $"the bundle could not be fetched ({download.Result.Status})");
        if (manifest.OwnerId != target.OwnerId)
            return (null, "the bundle's owner is not the shared human's owner");
        return await HumanSharedSpawnPreparation.PrepareAsync(manifest, session.Cache, read, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// One top-level storage operation,
    /// counted where it starts (it waits, asynchronously, while a switch holds
    /// the latch), then one use of the session current at that moment. Null
    /// when no session is current. Under the host test seam (no session
    /// source) only the operation is counted.
    /// </summary>
    private async Task<StorageWork?> EnterStorageAsync(CancellationToken cancellationToken)
    {
        var operation = services.Operations is { } operations ? await operations.EnterAsync(cancellationToken).ConfigureAwait(false) : null;
        if (services.Sessions is not { } sessions)
            return new StorageWork(operation, null);
        if (sessions.Capture() is { } use)
            return new StorageWork(operation, use);
        operation?.Dispose();
        return null;
    }

    /// <summary>An editor send: one top-level operation around it (no session: it writes no stored file).</summary>
    private async Task<T> CountedAsync<T>(Func<Task<T>> send)
    {
        using var storage = await EnterStorageAsync(stopping.Token).ConfigureAwait(false);
        return await send().ConfigureAwait(false);
    }

    /// <summary>The store a step reads: the captured session's (the test seam's own store otherwise).</summary>
    private HumanCatalogueStore StoreOf(StorageWork storage) => storage.Session?.Store() ?? store();

    /// <summary>A counted operation and the session use it captured; disposing ends both (a use taken out stays).</summary>
    private sealed class StorageWork(StorageOperations.StorageOperation? operation, StorageSessionUse? use) : IDisposable
    {
        private StorageSessionUse? use = use;

        public StorageSession? Session { get; } = use?.Session;

        /// <summary>The use, handed to a stored preparation result; it is no longer ended here.</summary>
        public StorageSessionUse? TakeUse() => Interlocked.Exchange(ref use, null);

        public void Dispose()
        {
            Interlocked.Exchange(ref use, null)?.Dispose();
            operation?.Dispose();
        }
    }

    /// <summary>
    /// Game thread, a granted progress step: the holds are taken, then the
    /// baseline spawns with the received entry's plan at the shared placement,
    /// applying <paramref name="glamourer"/> (protocol 8: the payload for the
    /// pipeline's own weapon visibility) in its one keyed apply.
    /// </summary>
    private void Start(Pipeline pipeline, HumanCatalogueSpawnReady ready, HumanGlamourerPayload glamourer, HumanActorState target)
    {
        var baseline = pipeline.Baseline;
        // Holds retained by any pipeline since this one was admitted block its spawn too (the owner's conservative rule).
        if (AdmissionBlock() is { } blocked)
        {
            ready.Abandon();
            pipeline.DropStorageUse();
            End(pipeline, blocked, "no longer prepared");
            return;
        }
        var entry = ready.Entry;
        var profile = HumanCatalogueSpawnPreparation.ProfilePayload(entry, false, out var profileRefusal);
        if (profileRefusal is not null)
        {
            ready.Abandon();
            pipeline.DropStorageUse();
            End(pipeline, profileRefusal, "no longer prepared");
            return;
        }
        var plan = ports.Plan(ready, glamourer, PlacementOf(target), profile, ReadNow, pipeline.Cancel.Token);
        var counts = entry.Counts;
        log.Routine(LogPrefix + $"spawning shared human {pipeline.Short}: versions as recorded; {ready.Holds.Count} file(s) held and verified in the cache; " +
            $"package {ready.Package.Redirects} redirect(s); skeleton group " +
            (entry.Skeleton is { } group ? $"c{group.RaceCode:D4} ({group.Members.Count}, deformer {(group.Deformer ? "yes" : "no")})" : "none") +
            $"; deformer {(ready.Deformer ? "equal to the player's current one" : "none, on the bundle or the player")}; " +
            $"by role: skeleton {counts.Skeleton}, physics {counts.Physics}, deformer {counts.Deformer}, other {counts.Other}; " +
            $"Customize+ {(profile is not null ? $"the owner's profile, {profile.Description}" : "detach only")}; " +
            $"weapon {Weapon(pipeline.Visibility)}.");
        pipeline.State = target;
        pipeline.Started = true;
        // The hold set is tagged with the session its files come from before it
        // takes them, so that session drains until they are released; the preparation's use then ends.
        retention.Tag(pipeline.Holds, pipeline.StorageUse?.Session);
        var started = pipeline.Session.Start(ready, plan);
        pipeline.DropStorageUse();
        if (!started && baseline.LiveCount == 0)
            EndedByItself(pipeline);
    }

    /// <summary>Game thread: a later revision of the shown human, a progress step: moved, read back.</summary>
    private void Follow(Pipeline pipeline, HumanActorState target)
    {
        var before = pipeline.State;
        if (before.Position == target.Position && before.Yaw == target.Yaw)
        {
            pipeline.State = target;
            return;
        }
        // Waits for the token; the newer revision is followed on a later update.
        if (!scheduler.Request(pipeline.ObjectId.Value, HumanStepClass.Progress))
            return;
        pipeline.State = target;
        if (pipeline.Baseline.Move(PlacementOf(target)))
            log.Routine(LogPrefix + $"shared human {pipeline.Short} moved to revision {target.Revision.Value}.");
    }

    /// <summary>
    /// Game thread: the human is no longer wanted here. One not yet spawned
    /// ends at once (nothing was created). A spawned one waits for a release
    /// step, then is removed, and its holds follow its session.
    /// </summary>
    private void Leave(Pipeline pipeline)
    {
        pipeline.Cancel.Cancel();
        if (!pipeline.Started || pipeline.Baseline.LiveCount == 0)
        {
            pipeline.Session.Settle();
            Retire(pipeline);
            Redraw(pipeline);
            log.Routine(LogPrefix + $"shared human {pipeline.Short} {(pipeline.Started ? "removed" : "no longer prepared")}: {pipeline.Leaving}.");
            return;
        }
        if (!scheduler.Request(pipeline.ObjectId.Value, HumanStepClass.Release))
        {
            pipeline.Baseline.HidePendingRelease();
            pipeline.Session.Settle();
            return;
        }
        pipeline.Baseline.Remove();
        pipeline.Session.Settle();
        Retire(pipeline);
        Redraw(pipeline);
        log.Routine(LogPrefix + $"shared human {pipeline.Short} removed: {pipeline.Leaving}.");
    }

    /// <summary>Protocol 8, game thread: a pipeline that left for a new weapon setting is admitted again first.</summary>
    private void Redraw(Pipeline pipeline)
    {
        if (pipeline.Leaving == DisplayChanged)
            redrawing.Add(pipeline.ObjectId);
    }

    /// <summary>Game thread: the actor ended without a drop (a stop or a refused spawn): the object is not retried until it is shared again.</summary>
    private void EndedByItself(Pipeline pipeline)
    {
        var baseline = pipeline.Baseline;
        End(pipeline, baseline.Stop is { } stop ? HumanHostStatus.StoppedPrefix + stop
            : baseline.LastSpawnRefusal is { } refusal ? "the spawn was refused: " + refusal : "the spawn was refused", null);
    }

    /// <summary>Game thread: a pipeline ends with a refusal latched for its object (logged once).</summary>
    private void End(Pipeline pipeline, string why, string? ended)
    {
        pipeline.Cancel.Cancel();
        pipeline.Session.Settle();
        Retire(pipeline);
        if (ended is not null)
            log(LogPrefix + $"shared human {pipeline.Short} {ended}.");
        Refuse(pipeline.ObjectId, why, pipeline.InitialDisplay);
    }

    /// <summary>
    /// Game thread: a pipeline leaves the host. Its unresolved objects stay
    /// counted until unload and its STOP, if any, latches for the host (no new
    /// human until unload, the existing path). Its hold set stays with the
    /// coordinator: closed if released, retained otherwise.
    /// </summary>
    private void Retire(Pipeline pipeline)
    {
        scheduler.Forget(pipeline.ObjectId.Value);
        lock (gate)
        {
            if (!pipelines.TryGetValue(pipeline.ObjectId, out var now) || !ReferenceEquals(now, pipeline))
                return;
            pipelines.Remove(pipeline.ObjectId);
            endedUnresolved += pipeline.Unresolved;
            hostStop ??= pipeline.Baseline.Stop;
            // Protocol 8: a result stored after Tick last looked (a weapon change can retire a pipeline mid-preparation)
            // is released here, never left holding its cache files.
            pipeline.Prepared?.Abandon();
            pipeline.Prepared = null;
            pipeline.PreparedGlamourer = null;
        }
        pipeline.DropStorageUse();
        // Its hold set refuses every later take; an empty one is unregistered, one still holding stays.
        retention.Retire(pipeline.Holds);
    }

    /// <summary>
    /// Latches a refusal for one object (logged once) while it stays desired
    /// here with the same weapon visibility (protocol 8: another value clears it).
    /// </summary>
    private void Refuse(RscObjectId objectId, string why, Display visibility)
    {
        redrawing.Remove(objectId);
        if (refused.TryAdd(objectId, why))
        {
            refusedFor[objectId] = visibility;
            log(LogPrefix + $"shared human {ShortId(objectId)} is not drawn: {why}. Nothing was created.");
        }
    }

    /// <summary>
    /// Protocol 8 (any thread): the saved weapon setting of
    /// <paramref name="bundleId"/>'s look, once one of its preparations on this
    /// client has read it; <see cref="HumanSavedWeapon.NotYetKnown"/> before.
    /// </summary>
    internal HumanSavedWeapon SavedWeaponOf(string bundleId) =>
        bundleId is not null && savedWeapons.TryGetValue(bundleId, out var saved) ? saved : HumanSavedWeapon.NotYetKnown;

    /// <summary>Protocol 8, off the framework thread: the bundle's saved weapon setting, kept for the UI (bounded).</summary>
    private void RememberSavedWeapon(string bundleId, string reference)
    {
        if (savedWeapons.ContainsKey(bundleId) || savedWeapons.Count >= SavedWeaponEntries)
            return;
        savedWeapons.TryAdd(bundleId, HumanWeaponDisplay.SavedOf(reference));
    }

    private static string Weapon(HumanWeaponVisibility visibility) => visibility switch
    {
        HumanWeaponVisibility.Hidden => "hidden",
        HumanWeaponVisibility.Shown => "shown",
        _ => "as saved look",
    };

    internal string StatusText
    {
        get
        {
            string followed;
            string baselines;
            lock (gate)
            {
                followed = pipelines.Count == 0 ? "none" : string.Join(", ", pipelines.Values.OrderBy(pipeline => pipeline.ObjectId.Value)
                    .Select(pipeline => $"{pipeline.Short} ({(pipeline.Leaving is not null ? "leaving" : pipeline.Started ? "spawned" : "preparing")})"));
                baselines = string.Join(" ", pipelines.Values.OrderBy(pipeline => pipeline.ObjectId.Value).Select(pipeline => pipeline.Baseline.Status()));
            }
            return baselines + $" Shared humans desired: {latest.Humans.Count}; followed: {followed}; not drawn: {refused.Count}; " +
                $"token: {scheduler.Waiting(HumanStepClass.Release)} release and {scheduler.Waiting(HumanStepClass.Progress)} progress step(s) waiting. " +
                $"Holds: {retention.Active} active, {retention.Retained} retained.";
        }
    }

    private void Status() => log.Routine(StatusText);

    /// <summary>The caller's own shared humans in the player's current scene (from the latest desired view), in object-id order.</summary>
    private IReadOnlyList<HumanActorState> OwnHumans(RscUserId self)
    {
        if (services.Here() is not { IsValid: true } here || LocationScenes.SceneFor(here) is not { } scene)
            return [];
        HumanActorDesiredView view;
        lock (gate)
            view = latest;
        return view.Humans.Where(human => human.OwnerId == self && human.SceneId == scene).OrderBy(human => human.ObjectId.Value).ToArray();
    }

    /// <summary>Game thread: in front of the player, facing them, and the place now; null with the refusal.</summary>
    private HumanActorPlacement? OwnPlacementNow(out SceneLocation? here, out string? refusal)
    {
        here = services.Here();
        refusal = null;
        if (here is not { IsValid: true })
        {
            refusal = "your location is not known";
            return null;
        }
        if (SafeSceneExit() is { } exit)
        {
            refusal = exit;
            return null;
        }
        var player = ports.Backend.LocalPlayer;
        if (player == 0 || ports.Backend.ReadPlacement(player) is not { } beside)
        {
            refusal = "the local player cannot be read";
            return null;
        }
        return HumanActorBaseline.InFrontOf(beside);
    }

    /// <summary>Off the framework thread: the local entry (read only) and its format-3 package, by label.</summary>
    private static HumanSharedPackage? Package(HumanCatalogueStore store, string labelText, bool withProfile, RscUserId self, HumanCatalogueVersions running,
        out string? refusal)
    {
        if (HumanCatalogueLabel.Normalize(labelText, out var labelRefusal) is not { } label)
        {
            refusal = labelRefusal;
            return null;
        }
        if (store.FindEntry(label, out var unknown) is not { } entry)
        {
            refusal = "the label is unknown: " + unknown;
            return null;
        }
        return HumanSharedPackageBuilder.Build(entry, self, withProfile, running.Bounded(), out refusal);
    }

    private async Task ShareAsync(string label, bool withProfile, RscUserId self, HumanCatalogueVersions running, CancellationToken cancellationToken)
    {
        try
        {
            using var storage = await EnterStorageAsync(cancellationToken).ConfigureAwait(false);
            if (storage?.Session is not { } session)
            {
                Say($"share refused: {StorageUnavailable}. Nothing was uploaded.");
                return;
            }
            var looks = session.Store();
            // One use of the local store from the package build until its holds are released, so a saved-look delete waits or is refused.
            using var use = await looks.UseAsync(cancellationToken).ConfigureAwait(false);
            if (Package(looks, label, withProfile, self, running, out var refusal) is not { } package)
            {
                Say($"share refused: {refusal}. Nothing was uploaded.");
                return;
            }
            var shared = await HumanSharedPublisher.ShareAsync(package, looks, session.Cache, session.Transfer, cancellationToken).ConfigureAwait(false);
            SayResult(!shared.Shared, shared.Line);
        }
        catch (OperationCanceledException)
        {
            SayResult(false, "share cancelled; nothing was published.");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Say($"share failed ({exception.GetType().Name}); nothing was published.");
        }
    }

    /// <summary>Upload entry: the entry's package as an own bundle; no publication edit (new: private; identical existing: unchanged).</summary>
    private async Task UploadAsync(string label, bool withProfile, RscUserId self, HumanCatalogueVersions running, CancellationToken cancellationToken)
    {
        try
        {
            publishedLook = null;
            var progress = uploadView.Begin();
            using var storage = await EnterStorageAsync(cancellationToken).ConfigureAwait(false);
            if (storage?.Session is not { } session)
            {
                Uploaded($"upload refused: {StorageUnavailable}. Nothing was uploaded.");
                return;
            }
            var looks = session.Store();
            using var use = await looks.UseAsync(cancellationToken).ConfigureAwait(false);
            if (Package(looks, label, withProfile, self, running, out var refusal) is not { } package)
            {
                Uploaded($"upload refused: {refusal}. Nothing was uploaded.");
                return;
            }
            var name = HumanCatalogueLabel.Normalize(label, out _) ?? label.Trim();
            Uploaded((await HumanLookCatalogue.UploadAsync(package, name, self, looks, session.Cache, session.Transfer, cancellationToken, progress)
                .ConfigureAwait(false)).Line);
        }
        catch (OperationCanceledException)
        {
            Uploaded("upload cancelled; no publication edit was sent.");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The failure could follow a sent commit, so it is never reported as "nothing was committed".
            Uploaded($"upload failed ({exception.GetType().Name}); if a commit request was already sent, the bundle may have been committed " +
                "(a new bundle starts private; an identical existing one keeps its published state). No publication edit was sent; nothing is retried or deleted. Press Refresh in My appearances to see.");
        }
    }

    /// <summary>
    /// Upload &amp; Publish: the same package and upload as <see cref="UploadAsync"/>,
    /// then <see cref="HumanLookUploadPublish"/> (publication only after a
    /// confirmed upload, then the reload and the choice for Actors). Its
    /// outcome is reported like an upload's, so Appearances refreshes once.
    /// Nothing is retried, unpublished, deleted or placed.
    /// </summary>
    private async Task UploadPublishAsync(string label, bool withProfile, RscUserId self, HumanCatalogueVersions running, HumanLookSelection looks, long serial,
        Func<bool> current, CancellationToken cancellationToken)
    {
        try
        {
            publishedLook = null;
            var progress = uploadView.Begin();
            using var storage = await EnterStorageAsync(cancellationToken).ConfigureAwait(false);
            if (storage?.Session is not { } session)
            {
                Uploaded($"upload refused: {StorageUnavailable}. Nothing was uploaded or published.");
                return;
            }
            var saved = session.Store();
            using var use = await saved.UseAsync(cancellationToken).ConfigureAwait(false);
            if (Package(saved, label, withProfile, self, running, out var refusal) is not { } package)
            {
                Uploaded($"upload refused: {refusal}. Nothing was uploaded or published.");
                return;
            }
            var name = HumanCatalogueLabel.Normalize(label, out _) ?? label.Trim();
            var outcome = await HumanLookUploadPublish.RunAsync(
                    token => HumanLookCatalogue.UploadAsync(package, name, self, saved, session.Cache, session.Transfer, token, progress),
                    self, session.Transfer, looks, current, cancellationToken, progress)
                .ConfigureAwait(false);
            Uploaded(outcome.Line, Ui.LookHandoff.FromUpload(outcome, self, serial));
        }
        catch (OperationCanceledException)
        {
            Uploaded("upload & publish cancelled; if a request was in flight, its result is unknown. Nothing was chosen for Actors; " +
                "nothing is retried or undone. Press Refresh in My appearances to see.");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Uploaded($"upload & publish failed ({exception.GetType().Name}); a commit or publication may already have happened. " +
                "Nothing was chosen for Actors; nothing is retried or undone. Press Refresh in My appearances to see.");
        }
    }

    /// <summary>Logs an Upload entry's outcome and publishes it for Appearances (which then refreshes once).</summary>
    private void Uploaded(string line, Ui.LookHandoff? published = null)
    {
        // The outcome is shown in the upload view (uploadView.End), so its line is routine here.
        SayResult(false, line);
        // The stage is cleared and the outcome set in one write; the count follows, as before.
        publishedLook = published;
        uploadView.End(line);
        Interlocked.Increment(ref uploadsEnded);
    }

    /// <summary>
    /// I1, the Actors tab's place: one human create from an own, published,
    /// format-3 bundle (the server checks the bundle, the capacity and the
    /// scene's mixing rule). Logged like the console steps.
    /// </summary>
    internal async Task<ServerCommandResult> PlaceLookAsync(SceneLocation? here, string bundleId, Vector3 position, float yaw)
    {
        if (shutDown)
            return new ServerCommandResult(ServerCommandStatus.Invalid, Detail: "The plugin is unloading.");
        // No create is sent while the host could not draw any human here (load refusal, latched STOP, retained holds).
        var block = PlaceBlock;
        var serial = services.Session?.Invoke();
        var result = await HumanPlaceGuard.PlaceAsync(block, () => CountedAsync(() =>
            // Acquiring storage can yield while the player changes location or reconnects.
            here is { IsValid: true } && here == services.Here() && serial == services.Session?.Invoke()
                ? services.Editor.PlaceHumanAsync(here, bundleId, position, yaw, stopping.Token)
                : Task.FromResult(new ServerCommandResult(ServerCommandStatus.Invalid,
                    Detail: "Location or connection changed. Choose Place again."))))
            .ConfigureAwait(false);
        if (block is not null)
        {
            Say($"place (Actors) refused before sending: {block}");
            return result;
        }
        var bundle = bundleId is { Length: >= 8 } ? bundleId[..8] : "?";
        SayResult(!result.Completed, result.Completed ? $"place (Actors): placed a shared human from bundle {bundle}." : $"place (Actors) refused: {Describe(result)}.");
        return result;
    }

    /// <summary>I1, the Actors tab's Apply, Move to me and gizmo: one human transform update from the shown revision.</summary>
    internal async Task<ServerCommandResult> SendTransformAsync(HumanActorState basis, Vector3 position, float yaw)
    {
        ArgumentNullException.ThrowIfNull(basis);
        if (shutDown)
            return new ServerCommandResult(ServerCommandStatus.Invalid, Detail: "The plugin is unloading.");
        var result = await CountedAsync(() => services.Editor.SetHumanTransformAsync(basis, position, yaw, stopping.Token)).ConfigureAwait(false);
        SayResult(!result.Completed, result.Completed ? $"move (Actors): shared human {ShortId(basis.ObjectId)} done." : $"move (Actors) refused: {Describe(result)}.");
        return result;
    }

    /// <summary>
    /// Protocol 8, the selected actor's settings: one human display update
    /// (the weapon visibility only) from the shown revision. Every client,
    /// this one included, redraws the human when the new revision arrives.
    /// </summary>
    internal async Task<ServerCommandResult> SendDisplayAsync(HumanActorState basis, HumanWeaponVisibility visibility)
    {
        ArgumentNullException.ThrowIfNull(basis);
        if (shutDown)
            return new ServerCommandResult(ServerCommandStatus.Invalid, Detail: "The plugin is unloading.");
        var result = await CountedAsync(() => services.Editor.SetHumanDisplayAsync(basis, visibility, stopping.Token)).ConfigureAwait(false);
        SayResult(!result.Completed, result.Completed
            ? $"weapon (Actors): shared human {ShortId(basis.ObjectId)} set to {Weapon(visibility)}."
            : $"weapon (Actors) refused: {Describe(result)}.");
        return result;
    }

    /// <summary>I1, the Actors tab's Delete: the human actor only (its look stays in the catalogue).</summary>
    internal async Task<ServerCommandResult> DeleteHumanAsync(HumanActorState human)
    {
        ArgumentNullException.ThrowIfNull(human);
        if (shutDown)
            return new ServerCommandResult(ServerCommandStatus.Invalid, Detail: "The plugin is unloading.");
        var result = await CountedAsync(() => services.Editor.DeleteAsync(human, stopping.Token)).ConfigureAwait(false);
        SayResult(!result.Completed, result.Completed ? $"remove (Actors): shared human {ShortId(human.ObjectId)} done." : $"remove (Actors) refused: {Describe(result)}.");
        return result;
    }

    private async Task UnshareAsync(string label, bool withProfile, RscUserId self, HumanCatalogueVersions running, CancellationToken cancellationToken)
    {
        try
        {
            using var storage = await EnterStorageAsync(cancellationToken).ConfigureAwait(false);
            if (storage?.Session is not { } session)
            {
                Say($"unshare refused: {StorageUnavailable}.");
                return;
            }
            if (Package(session.Store(), label, withProfile, self, running, out var refusal) is not { } package)
            {
                Say($"unshare refused: {refusal}.");
                return;
            }
            var unshared = await HumanSharedPublisher.UnshareAsync(package.Manifest.BundleId, session.Transfer, cancellationToken).ConfigureAwait(false);
            SayResult(!unshared.Unshared, unshared.Line);
        }
        catch (OperationCanceledException)
        {
            SayResult(false, "unshare cancelled.");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Say($"unshare failed ({exception.GetType().Name}).");
        }
    }

    private async Task PlaceAsync(string label, bool withProfile, RscUserId self, HumanCatalogueVersions running, SceneLocation? here,
        HumanActorPlacement placement, CancellationToken cancellationToken)
    {
        try
        {
            using var storage = await EnterStorageAsync(cancellationToken).ConfigureAwait(false);
            if (storage is null)
            {
                Say($"place refused: {StorageUnavailable}.");
                return;
            }
            if (Package(StoreOf(storage), label, withProfile, self, running, out var refusal) is not { } package)
            {
                Say($"place refused: {refusal}.");
                return;
            }
            var result = await services.Editor.PlaceHumanAsync(here, package.Manifest.BundleId.Value, placement.Position, placement.Rotation, cancellationToken)
                .ConfigureAwait(false);
            SayResult(!result.Completed, result.Completed
                ? $"placed a shared human from bundle {package.Manifest.BundleId.Value[..8]}."
                : $"place refused: {Describe(result)}.");
        }
        catch (OperationCanceledException)
        {
            SayResult(false, "place cancelled.");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Say($"place failed ({exception.GetType().Name}).");
        }
    }

    private async Task Report(string what, Task<ServerCommandResult> send, RscObjectId objectId)
    {
        try
        {
            var result = await send.ConfigureAwait(false);
            SayResult(!result.Completed, result.Completed ? $"{what}: shared human {ShortId(objectId)} done." : $"{what} refused: {Describe(result)}.");
        }
        catch (OperationCanceledException)
        {
            SayResult(false, $"{what} cancelled.");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Say($"{what} failed ({exception.GetType().Name}).");
        }
    }

    private static string Describe(ServerCommandResult result) =>
        result.RejectReason is { } reason ? $"{result.Status}, {reason}" : result.Detail is { Length: > 0 } detail ? $"{result.Status}, {detail.TrimEnd('.')}" : result.Status.ToString();

    /// <summary>
    /// Coexistence: the creature host's current places (owned plus unresolved),
    /// read only before new shared humans are admitted; 0 when no creature host
    /// is composed. A read that throws leaves every new human waiting, with
    /// <paramref name="unreadable"/> as the reason.
    /// </summary>
    private int SafeCreaturePlaces(out string? unreadable)
    {
        unreadable = null;
        if (creaturePlaces is null)
            return 0;
        try
        {
            return creaturePlaces();
        }
        catch (Exception exception)
        {
            unreadable = $"the scene could not be read ({exception.GetType().Name})";
            return -1;
        }
    }

    private string? SafeSceneExit()
    {
        try
        {
            return sceneExit();
        }
        catch (Exception exception)
        {
            return $"the scene could not be read ({exception.GetType().Name})";
        }
    }

    /// <summary>The versions, the mod root and the player's resolved resources now (game thread); null when they could not be read.</summary>
    private HumanCatalogueSpawnRead? ReadNow()
    {
        try
        {
            return ports.ReadNow();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null;
        }
    }

    private static HumanActorPlacement PlacementOf(HumanActorState state) => new(FurnitureLocalObjectHost.ToVector(state.Position), state.Yaw);

    private static string ShortId(RscObjectId objectId) => objectId.Value.ToString("N")[..8];

    private static string ShortBundle(string bundleId) => bundleId is { Length: >= 8 } ? bundleId[..8] : "?";

    private void OnActivePluginsChanged(IActivePluginsChangedEventArgs args) => Interlocked.Increment(ref generation);

    private void Say(string line)
    {
        if (!shutDown)
            log(LogPrefix + line);
    }

    /// <summary>A step's outcome: routine when it completed (or was cancelled by the owner), a problem otherwise.</summary>
    private void SayResult(bool problem, string line)
    {
        if (!shutDown)
            log.Report(problem, LogPrefix + line);
    }

    /// <summary>
    /// The production ports, built only by the constructor: the native
    /// backend, the three provider adapters and the world data it built, the
    /// framework, the bundle download and verification through the appearance
    /// cache, the spawn preparation, and the spawn plan with its native reads.
    /// Each pipeline uses these shared operations through its host.
    /// </summary>
    private sealed class NativePorts(
        IFramework framework,
        HumanActorNativeBackend backend,
        HumanActorPenumbraIpc penumbra,
        HumanActorGlamourerIpc glamourer,
        HumanActorCustomizePlusIpc customizePlus,
        HumanActorWorldData world,
        Func<HumanCatalogueVersions> versions) : IHumanSharedHostPorts
    {
        public IHumanActorBackend Backend => backend;
        public IHumanActorPenumbra Penumbra => penumbra;
        public IHumanActorGlamourer Glamourer => glamourer;
        public IHumanActorCustomizePlus CustomizePlus => customizePlus;
        public IHumanActorWorldSource World => world;
        public bool OnFrameworkThread => framework.IsInFrameworkUpdateThread;

        public Task RunOnFramework(Action action) => framework.RunOnFrameworkThread(action);

        public void Background(Func<Task> work) => _ = Task.Run(work);

        public HumanCatalogueSpawnRead? ReadNow()
        {
            var player = backend.LocalPlayer;
            var index = player == 0 ? -1 : backend.ReadFacts(player).GlobalIndex;
            return new HumanCatalogueSpawnRead(versions(), index < 0 ? null : penumbra.ModDirectory(), index < 0 ? null : penumbra.ResourcePaths(index));
        }

        public Task<(HumanCatalogueSpawnReady? Ready, string? Refusal)> PrepareAsync(HumanActorState target, StorageSession? session,
            HumanCatalogueSpawnRead read, Action<AppearanceDownloadProgress> progress, CancellationToken cancellationToken) =>
            PrepareBundleAsync(target, session, read, progress, cancellationToken);

        public HumanActorSpawnPlan Plan(HumanCatalogueSpawnReady ready, HumanGlamourerPayload glamourer, HumanActorPlacement placement,
            HumanCustomizePlusPayload? profile, Func<HumanCatalogueSpawnRead?> readNow, CancellationToken cancellationToken)
        {
            var entry = ready.Entry;
            return new HumanActorSpawnPlan(entry.Race, entry.Tribe, entry.Sex, entry.BodyType, ready.PhaseOneRequired,
                address => HumanCatalogueSkeletonSummary.BaseMismatch(entry.SkeletonSummary, ActorSkeleton(address)),
                address => HumanCatalogueSkeletonSummary.Mismatch(entry.SkeletonSummary, ActorSkeleton(address)),
                glamourer,
                ready.Deformer, TestScale: false, new HumanCatalogueDeformerRecheck(entry, readNow, cancellationToken), HumanSkeletonNative.HumanDrawObject,
                profile, placement,
                SkeletonDiagnostic: halted => HumanSkeletonDiagnostic.Collect(halted, entry.SkeletonSummary,
                    new HumanSkeletonDiagnosticRead(backend, penumbra)),
                NonBaseSkeletonDifference: address => HumanCatalogueSkeletonSummary.NonBaseOnly(entry.SkeletonSummary, ActorSkeleton(address)));
        }

        private static IReadOnlyList<string> ActorSkeleton(nint address) =>
            HumanCatalogueSkeletonSummary.Normalize(HumanSkeletonNative.SkeletonSummary(address, "actor"), "actor");
    }
}

/// <summary>
/// What the shared human host needs besides its own state: the
/// native backend, the three provider adapters and the world data that every
/// pipeline's stages use, the framework thread, the background run of a
/// preparation, the spawn read, the bundle download and spawn preparation,
/// and the spawn plan. Production: the host's own NativePorts. A host test
/// gives fakes, so the production coordination (Tick, admission, the
/// preparation queue, Leave, Retire, PrepareAsync, Shutdown) runs unchanged.
/// </summary>
internal interface IHumanSharedHostPorts
{
    IHumanActorBackend Backend { get; }
    IHumanActorPenumbra Penumbra { get; }
    IHumanActorGlamourer Glamourer { get; }
    IHumanActorCustomizePlus CustomizePlus { get; }
    IHumanActorWorldSource World { get; }

    bool OnFrameworkThread { get; }

    Task RunOnFramework(Action action);

    /// <summary>Starts one preparation off the framework thread.</summary>
    void Background(Func<Task> work);

    /// <summary>Game thread: the versions, the mod root and the player's resolved resources now; null when they could not be read.</summary>
    HumanCatalogueSpawnRead? ReadNow();

    /// <summary>
    /// Off the framework thread: the bundle's download and verification, then
    /// the spawn preparation, in <paramref name="session"/>'s download cache
    /// (live data root: the session the preparation captured; null only under
    /// the host test seam, or refused).
    /// </summary>
    /// <remarks><paramref name="progress"/> is told the download's progress (display only; it never changes the preparation).</remarks>
    Task<(HumanCatalogueSpawnReady? Ready, string? Refusal)> PrepareAsync(HumanActorState target, StorageSession? session, HumanCatalogueSpawnRead read,
        Action<AppearanceDownloadProgress> progress, CancellationToken cancellationToken);

    /// <summary>
    /// Game thread: the spawn plan of a prepared entry at
    /// <paramref name="placement"/>, applying <paramref name="glamourer"/>
    /// (protocol 8: the stored state, or The visibility probe's copy for the human's weapon
    /// visibility, made in the preparation).
    /// </summary>
    HumanActorSpawnPlan Plan(HumanCatalogueSpawnReady ready, HumanGlamourerPayload glamourer, HumanActorPlacement placement,
        HumanCustomizePlusPayload? profile, Func<HumanCatalogueSpawnRead?> readNow, CancellationToken cancellationToken);
}
