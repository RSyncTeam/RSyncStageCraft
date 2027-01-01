using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using RSyncStageCraft.Adapters;
using RSyncStageCraft.Core;
using RSyncStageCraft.Core.Actors;
using RSyncStageCraft.Core.Appearance;
using RSyncStageCraft.Core.Authentication;
using RSyncStageCraft.Core.Connection;
using RSyncStageCraft.Core.Dependencies;
using RSyncStageCraft.Core.Diagnostics;
using RSyncStageCraft.Core.Furniture;
using RSyncStageCraft.Core.Lights;
using RSyncStageCraft.Core.Location;
using RSyncStageCraft.Core.Protocol;
using RSyncStageCraft.Core.Receiver.Ports;
using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Storage;

namespace RSyncStageCraft;

/// <summary>
/// Owns the plugin's connection to the RSC server: settings, the protected
/// access key, the client runtime, the connection service and the furniture
/// host that draws server furniture as client-only objects. Its only network
/// peer is the configured RSC endpoint.
/// </summary>
internal sealed class PluginConnection
{
    private static readonly TimeSpan ShutdownWait = TimeSpan.FromSeconds(5);
    private readonly IDalamudPluginInterface pluginInterface;
    private readonly ProtectedAccessKeyStore keyStore;
    private readonly DalamudLocationProvider location;
    private readonly IFramework framework;
    private readonly UnloadAwareDispatcher dispatcher;
    private readonly SceneChangeWatcher scenes;
    private readonly Func<ActorSuppression> actorsSuppressed;
    private readonly ITargetManager targets;
    private readonly Action<string> log;
    // Written on the game thread: GPose or a cutscene was active at the last frame.
    private volatile bool actorsWereSuppressed;
    private readonly object gate = new();
    private string accessKey;
    private string? keyOrigin;
    internal bool KeyNeedsReview { get; private set; }
    // Protocol 7: the shared human host: HV-6's host, or UnavailableHumanActorHost (draws nothing) when it could not be composed.
    private readonly IHumanActorHostPort humanHost;
    // The human looks (capture, list and the shared human run): null only when they could not be composed.
    private readonly HumanCatalogueRun? hv5;
    // Coexistence (game thread): the shared human's places at the last frame, so a creature refused for the limit is tried again once it frees.
    private int humanPlaces;

    internal HumanCatalogueRun? HumanAppearanceDebug => hv5;

    /// <summary>HV-6's run (senders and status), null unless composed.</summary>
    internal HumanSharedActorRun? HumanShared => hv5?.Shared;

    /// <summary>The human actors' gizmo, Apply and Move to me; null unless HV-6 is composed.</summary>
    internal HumanGizmoController? HumanGizmo { get; }

    /// <summary>The classified catalogue rows the Appearances and Actors tabs share (UI state only).</summary>
    internal Ui.HumanLookChoice HumanLooks { get; } = new();

    internal PluginConnection(
        IDalamudPluginInterface pluginInterface,
        IFramework framework,
        DependencyRegistry dependencies,
        DalamudPluginDataPaths paths,
        DalamudLocationProvider location,
        IDataManager data,
        IClientState clientState,
        ICondition condition,
        ITargetManager targets,
        IObjectTable objects,
        IPlayerState playerState,
#if RSC_DEVELOPMENT
        ICommandManager? weaponProbeCommands,
#endif
        Action<string> log)
    {
        ArgumentNullException.ThrowIfNull(objects);
        ArgumentNullException.ThrowIfNull(pluginInterface);
        ArgumentNullException.ThrowIfNull(framework);
        ArgumentNullException.ThrowIfNull(dependencies);
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(location);
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(clientState);
        ArgumentNullException.ThrowIfNull(condition);
        ArgumentNullException.ThrowIfNull(targets);
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(playerState);
        this.targets = targets;
        // Entering GPose or a cutscene is treated like leaving the place for
        // actors only: they are freed and drawn again on return.
        actorsSuppressed = () => new ActorSuppression(
            clientState.IsGPosing,
            condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.OccupiedInCutSceneEvent],
            condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.WatchingCutscene],
            condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.WatchingCutscene78]);
        this.pluginInterface = pluginInterface;
        this.location = location;
        this.framework = framework;
        this.log = log;
        Configuration = pluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        keyStore = new ProtectedAccessKeyStore(paths.ConfigDirectory);
        keyOrigin = ProtectedAccessKeyStore.Origin(Configuration.ServerEndpoint);
        accessKey = keyStore.LoadFor(Configuration.ServerEndpoint) ?? string.Empty;
        KeyNeedsReview = keyStore.Exists && accessKey.Length == 0;
        if (KeyNeedsReview)
            Configuration.ConnectEnabled = false;

        dispatcher = new UnloadAwareDispatcher(new DalamudGameThreadDispatcher(framework));
        // Only a change of the normalized scene location wipes and respawns
        // furniture; walking across plots outdoors does not.
        scenes = new SceneChangeWatcher(OnSceneChanged);
        // Furniture, lights and protocol 6 base-game actors are drawn by the
        // local-object host below.
        Resolver = new FurnitureSupportResolver(LoadCatalog(data, log), new DalamudFurnitureAssets(data), FurnitureVisualBackend.Verified);
        Stains = LoadStains(data, log);
        Furniture = new FurnitureLocalObjectHost(Resolver, new BgObjectFurnitureBackend(), Stains, new FurnitureVisualBackend());
        // Actors: base-game monsters and demihumans, resolved from the
        // player's own game data; BNpcBaseId is the only identity sent.
        var actorData = new DalamudActorData(data);
        ActorResolver = new ActorAppearanceResolver(actorData);
        ActorCatalog = LoadActorCatalog(actorData, ActorResolver, log);
        var actorBackend = new BattleCharaActorBackend();
        // Controls (typed ClientStructs members only). Until a
        // path passes its in-game check (ActorControlVerification.Current),
        // synchronized actors asking for it are not drawn.
        // Animation: only the curated, game-version-pinned allowlist; a
        // different game version disables animation only.
        GameVersion = DalamudGameVersion.Read();
        // The production composition (verified paths, shipped allowlist);
        // development diagnostics exist only in a Debug build loaded as a dev
        // plugin: a Release build never enables them.
        var actors = ActorHostComposition.Create(actorBackend, ActorResolver.Resolve,
            new TimelineActorControlBackend(), actorData, GameVersion,
            developmentTools: DevelopmentBuild.ToolsEnabled(pluginInterface.IsDev),
            // Coexistence: a shared human (drawn, pending or unresolved) holds actor places a new creature is admitted against.
            otherActors: () => hv5?.Shared?.Occupied ?? 0);
        // Lights and actors have their own hosts and native backends; the
        // composite host only dispatches by object kind.
        Objects = new LocalObjectHost(Furniture, new LightLocalObjectHost(new SceneLightBackend()), actors);
        Runtime = new RSyncStageCraftRuntime(
            dispatcher,
            Objects,
            // The longest allowed request-ID budget per connection: at one
            // poll a second that is several hours before a fresh connection.
            controlSendLimits: ClientControlSendLimits.Default with
            {
                Requests = new(
                    ClientControlRequestLimits.Default.MaximumPending,
                    ClientControlRequestLimits.MaximumRetainedIdsHardLimit),
            },
            localObjectVisibility: new ActorSuppressingVisibility(
                new CurrentLocationVisibility(() => scenes.Current),
                () => actorsWereSuppressed));
        var health = new DependencyHealthMonitor(dependencies);
        Service = new ServerConnectionService(
            Runtime,
            CurrentSettings,
            token => dispatcher.IsUnloading
                ? Task.FromResult(default(Core.Receiver.ReceiverDependencySnapshot))
                : dispatcher
                .InvokeAsync(() => ConnectionDependencies.ForCurrentPlace(
                    health.Snapshot(),
                    // Scene objects and actors are drawn only where the place is fully known.
                    sceneKnown: scenes.Current is not null), token)
                .WaitAsync(token),
            log: log, furnishings: Resolver) { AppearanceRecoveryDirectory=paths.ConfigDirectory };
        Editor = new FurnitureEditor((request, token) => Service.SubmitAsync(request, token));
        Gizmo = new FurnitureGizmoController(
            Objects,
            Editor,
            () => Service.SessionSerial,
            Runtime.DesiredLocalObject,
            () => History.Generation);
        // A shown gizmo always offers the arrows and the facing ring together (a light still only moves).
        Gizmo.SetMode(Ui.GizmoModes.ComposedMode);
        // The server's completion for each update this client sent goes to the session-only history.
        Gizmo.Confirmed = receipt => History.Record(receipt);
        // A native fault retired an instance: release its receipt and respawn
        // it. An actor fault redraws actors only (furniture and lights keep theirs).
        Objects.Furniture.InstanceRetired += Runtime.ResetLocalObjects;
        Objects.Lights.InstanceRetired += Runtime.ResetLocalObjects;
        actors.InstanceRetired += () => Runtime.ResetLocalObjects(RscObjectKind.Actor);
        // An actor slot freed up while another was refused for the actor
        // limit: draw the actors again so the refused one gets its turn.
        actors.CapacityFreed += () => Runtime.ResetLocalObjects(RscObjectKind.Actor);
        // Appearances: the owner's entries over HTTPS to the RSC server. The
        // human looks' capture (below) only reads, through the approved
        // read-only Penumbra, Glamourer and Customize+ calls on the framework thread.
        // If the disposable cache folder cannot be prepared, only appearances
        // are unavailable; the rest of the plugin loads.
        humanHost = new UnavailableHumanActorHost(log);
        // The appearance-data location first, before the cache, the saved looks' store or the human runner is built.
        // Only Ready composes appearances; a move starting or an unavailable location leaves them unavailable for this load.
        Storage = new StorageLocationRun(new StorageLayout(paths.ConfigDirectory), HumanCatalogueRun.CurrentProcess(),
            StorageLocationRun.ForbiddenRoots(pluginInterface, paths.ConfigDirectory), StorageLocationRun.PenumbraModFolder(pluginInterface), log);
        var storage = Storage.Startup;
        // A session's cache and transfer client are composed with this connection's
        // settings; a Ready load composes its first session now, and a switch composes later ones in the running load.
        Storage.UseTransfer(cache => new AppearanceTransferClient(CurrentSettings, cache));
        StorageSession? session = null;
        // The compatibility mirror is written after every committed choice, also in a load that is not Ready.
        Storage.PreferenceSaved = SaveConfiguration;
        if (storage.Kind == StorageStartupKind.Ready)
        {
            session = Storage.ComposeAtLoad(out var sessionRefusal);
            if (session is null)
                log($"RSC appearances are unavailable: {sessionRefusal}.");
            else
            {
                // The folder attribute, after the cache's constructor created its folders and before any RSC write.
                // With the setting on, this also creates the saved-look store's blobs folder before the store is made,
                // so a fresh install's first saves are compressed at this load.
                // The value comes from the preference authority, loaded first (the saved configuration is
                // read only as the one-time migration input); an unavailable preference applies nothing.
                var preference = Storage.LoadPreference(ConfigurationFile(pluginInterface));
                if (preference.Token is { } loaded)
                {
                    var folders = Storage.ApplyFolderCompression(preference.On, stillCurrent: () => Storage.PreferenceCache.IsCurrent(loaded));
                    Storage.ApplyAfterLoad(preference, folders);
                }
                // Then, on a managed root, the store is made and its own leftover temporary names removed.
                Storage.PrepareStoreAtLoad(session);
            }
        }
        else
        {
            log(storage.Kind switch
            {
                StorageStartupKind.MoveStarting =>
                    "RSC appearances are unavailable for this load: saved looks are being moved; reload the plugin when the move has finished.",
                StorageStartupKind.CompressionStarting =>
                    "RSC appearances are unavailable for this load: saved looks and downloads are being compressed; reload the plugin when it has finished.",
                _ => "RSC appearances are unavailable for this load: the storage location is unavailable (see Settings, Storage, to choose a data root).",
            });
        }
        // The human looks: the local catalogue's capture and list, and the shared human host and its steps, composed inside
        // the catalogue's run. Both builds; no dev-plugin condition. Live data root: composed at every load except while a move or
        // a compression pass owns the storage, with the session source (empty while storage is unavailable, until a switch).
        if (storage.Kind is not (StorageStartupKind.MoveStarting or StorageStartupKind.CompressionStarting))
        {
            try
            {
                var sharedServices = new HumanSharedServices(Storage.Sessions, Editor, () => Service.SelfUserId, () => location.Current?.Scene,
                    () => Service.Status.State, HumanLooks, () => Service.SessionSerial, Storage.Operations, Runtime.HumanActors.Read,
                    () => framework.IsInFrameworkUpdateThread && !condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.Unconscious]);
                hv5 = new HumanCatalogueRun(pluginInterface, framework, clientState, condition, objects, data, playerState,
                    paths.ConfigDirectory, Storage.Sessions, Storage.Operations,
                    // Coexistence: the shared human shares the actor limit with creatures, counted exactly as the creature host admits
                    // against it: its owned actors plus its unresolved objects (current and dropped abandoned records; never the
                    // lifetime AbandonedCount).
                    () => actors.OwnedCount + actors.UnresolvedPlaces,
                    log,
                    sharedServices
#if RSC_DEVELOPMENT
                    // The weapon visibility probe: Debug only, and only for a dev plugin.
                    , DevelopmentBuild.ToolsEnabled(pluginInterface.IsDev) ? weaponProbeCommands : null
#endif
                    );
                if (hv5.SharedHost is { } sharedHost)
                    humanHost = sharedHost;
                else
                    log("RSC HV-6 not composed: appearances are unavailable.");
                // A session drains while a hold set tagged with it holds a file.
                var shared = hv5.Shared;
                var run = hv5;
                Storage.Holding = drained => shared?.Holding(drained) == true;
                Storage.ProbeHolding = () => run.ProbeHolding;
                // The human gizmo sends only through HV-6's run.
                if (hv5.Shared is { } sharedRun)
                {
                    HumanGizmo = new HumanGizmoController(sharedRun.SendTransformAsync,
                        objectId => Runtime.HumanActors.Read().Humans.FirstOrDefault(human => human.ObjectId == objectId),
                        () => Service.SessionSerial,
                        () => History.Generation);
                    HumanGizmo.SetMode(Ui.GizmoModes.ComposedMode);
                    HumanGizmo.Confirmed = receipt => History.Record(receipt);
                }
            }
            catch (Exception exception)
            {
#if RSC_DEVELOPMENT
                // The probe's command and subscription are not left behind by a later step that threw.
                hv5?.AbandonWeaponProbe();
#endif
                hv5 = null;
                log($"RSC HV-5 runner not loaded ({exception.GetType().Name}).");
            }
            // The background worker starts once the cache, the store and the runner are composed (live data
            // root: for the current session, and for each later session at its switch).
            Storage.StartBackground(() => Storage.PreferenceCache.State.On);
        }
        framework.Update += OnFrameworkUpdate;
        location.Changed += OnLocationChanged;
        scenes.Observe(location.Current?.Location);
        Service.Start();
    }

    internal Configuration Configuration { get; }
    internal FurnitureSupportResolver Resolver { get; }

    /// <summary>The local actor resolver: BNpcBase row to draw plan or not-drawn reason.</summary>
    internal ActorAppearanceResolver ActorResolver { get; }

    /// <summary>The creatures the player can place.</summary>
    internal ActorCatalog ActorCatalog { get; }

    /// <summary>The housing stains this client can draw (Default excluded).</summary>
    internal FurnitureStainPalette Stains { get; }
    internal FurnitureLocalObjectHost Furniture { get; }

    /// <summary>Furniture, lights and actors: the receiver's local-object host (dispatches by kind).</summary>
    internal LocalObjectHost Objects { get; }
    internal FurnitureEditor Editor { get; }
    internal FurnitureGizmoController Gizmo { get; }

    /// <summary>The one Show gizmo toggle every editor and both overlays share (UI state only).</summary>
    internal Ui.GizmoToggle ShowGizmo { get; } = new();
    internal SceneLocation? CurrentScene => scenes.Current;

    /// <summary>This session's own confirmed transform edits, for Undo and Redo (never persisted).</summary>
    internal TransformHistory History { get; } = new();

    /// <summary>An object's current authoritative state on this client, of any kind, or null when it is gone.</summary>
    internal AuthoritativeObjectState? Current(RscObjectId objectId) =>
        Runtime.DesiredLocalObject(objectId)
        // Shared humans are edited (and so have history) too.
        ?? (AuthoritativeObjectState?)Runtime.HumanActors.Read().Humans.FirstOrDefault(human => human.ObjectId == objectId)
        ;

    /// <summary>Whether either gizmo controller has an operation queued or in flight.</summary>
    internal bool EditInFlight =>
        !Gizmo.View.CanEdit
        || HumanGizmo is { View.CanEdit: false }
        ;
    internal RSyncStageCraftRuntime Runtime { get; }
    internal Ui.PlayerNotices Notices { get; } = new();
    internal ServerConnectionService Service { get; }

    /// <summary>
    /// The owner's appearance capture and catalogue. Live data root: the
    /// current storage session's; null while storage is unavailable.
    /// </summary>
    internal AppearanceAuthoring? Appearance => Storage.Sessions.Current?.Authoring;

    /// <summary>This load's appearance-data location, its pending choice and any move worker, for Settings, Storage.</summary>
    internal StorageLocationRun Storage { get; }

    /// <summary>The download cache, for Settings, Storage (its root and in-memory use only). Live data root: the current session's.</summary>
    internal AppearanceBlobCache? AppearanceCache => Storage.Sessions.Current?.Cache;

    /// <summary>
    /// One top-level storage operation
    /// for an authoring call started from the UI, off the framework thread.
    /// It waits while a switch holds the latch, then keeps one use of the
    /// session current at that moment. Refused (an exception) when the
    /// session changed since <paramref name="captured"/> was read, or there is none.
    /// </summary>
    internal async Task<IDisposable> EnterAppearanceAsync(AppearanceAuthoring? captured, CancellationToken cancellationToken)
    {
        var operation = await Storage.Operations.EnterAsync(cancellationToken).ConfigureAwait(false);
        var use = Storage.Sessions.Capture();
        if (use is null || !ReferenceEquals(use.Session.Authoring, captured))
        {
            use?.Dispose();
            operation.Dispose();
            throw new StorageSessionChangedException();
        }
        return new AppearanceUse(operation, use);
    }

    private sealed class AppearanceUse(StorageOperations.StorageOperation operation, StorageSessionUse use) : IDisposable
    {
        public void Dispose()
        {
            use.Dispose();
            operation.Dispose();
        }
    }

    internal bool HasStoredKey
    {
        get
        {
            lock (gate)
                return accessKey.Length != 0;
        }
    }

    internal string? SaveSettings(string endpoint, string? newAccessKey)
    {
        endpoint = ServerConnectionSettings.DisplayAddress(endpoint);
        if (ProtectedAccessKeyStore.Origin(endpoint) is not { } origin)
            return "Enter a valid server address. Settings were not changed.";
        string? failure = null;
        var key = newAccessKey?.Trim() ?? string.Empty;
        lock (gate)
        {
            if (key.Length != 0 && !new ServerConnectionSettings(endpoint, key, true).HasWellFormedAccessKey)
                return "Check the access key. Settings were not changed.";
            if (key.Length != 0 && !keyStore.SaveFor(endpoint, key))
                return "Could not protect the new key. Settings were not changed.";

            // A change of authority must never authenticate silently. CurrentSettings
            // supplies the same endpoint-bound pair to the socket and HTTP clients.
            if (origin != keyOrigin)
            {
                Configuration.ConnectEnabled = false;
                accessKey = string.Empty;
            }
            if (key.Length != 0)
                accessKey = key;
            keyOrigin = origin;
            KeyNeedsReview = accessKey.Length == 0 && keyStore.Exists;
            Configuration.ServerEndpoint = endpoint;
            try
            {
                SaveConfiguration();
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                Configuration.ConnectEnabled = false;
                failure = "Could not save the address. Connection disabled. Review the address and key before reconnecting.";
            }
        }
        Service.Wake();
        return failure;
    }

    /// <summary>
    /// Forgets the key for this session and deletes the saved copy. Returns
    /// false if the saved file could not be deleted (it would load again on
    /// the next start).
    /// </summary>
    internal bool ForgetKey()
    {
        bool deleted;
        lock (gate)
        {
            accessKey = string.Empty;
            deleted = keyStore.Save(null) && !keyStore.Exists;
            KeyNeedsReview = !deleted;
        }
        Service.Wake();
        return deleted;
    }

    /// <summary>
    /// "Compress RSC files", saved now and applied to the folders at once, with no reload.
    /// Saved to the preference authority (the configuration's copy is written after the commit).
    /// </summary>
    internal void SetCompressNewFiles(bool on) => Storage.ApplyCompressionNow(on);

    /// <summary>
    /// This build's one whole-configuration save (the server
    /// settings, Connect, and the compression mirror). The mirror is set from
    /// the preference authority's last-read value first, so this build never
    /// writes a copy that contradicts it. Best effort: another process or an
    /// older build can still save its own whole configuration.
    /// </summary>
    internal bool SaveBuildingPreferences()
    {
        try
        {
            SaveConfiguration();
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    internal void SetConfirmLookReplacement(bool enabled)
    {
        Configuration.ConfirmLookReplacement=enabled;
        SaveConfiguration();
    }

    internal void SetConfirmPropDeletion(bool enabled)
    {
        Configuration.ConfirmPropDeletion=enabled;
        SaveConfiguration();
    }

    internal void SetShareBc7(bool enabled)
    {
        Configuration.ShareBc7=enabled;
        SaveConfiguration();
    }

    internal void ToggleCreatureFavorite(uint id)
    {
        if(id==0) return;
        var saved=Configuration.FavoriteCreatures ??= [];
        if(!saved.Remove(id)) saved.Add(id);
        SaveConfiguration();
    }

    internal void SaveScenePreferences(string? tab=null,int? sort=null)
    {
        if (tab!=null) Configuration.LastMainTab=tab;
        if (sort is >=0 and <=2) Configuration.SceneSort=sort.Value;
        SaveConfiguration();
    }

    internal void SetTransferWarning(int mb)
    {
        if(mb is <1 or >10000) return;
        Configuration.TransferWarningMb=mb;
        SaveConfiguration();
    }

    internal void SaveBodyPreferences() => SaveConfiguration();

    private void SaveConfiguration()
    {
        lock (gate)
        {
            if (Storage?.PreferenceCache.State.Token?.Value is StorageCompressionValue.On or StorageCompressionValue.Off)
                Configuration.CompressNewFiles = Storage.PreferenceCache.State.On;
            pluginInterface.SavePluginConfig(Configuration);
        }
    }

    /// <summary>The saved Dalamud configuration file, read once as the migration input; null when it cannot be named.</summary>
    private static string? ConfigurationFile(IDalamudPluginInterface pluginInterface)
    {
        try
        {
            return pluginInterface.ConfigFile.FullName;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>
    /// "Reload now". A plugin cannot reload
    /// itself through Dalamud's interface, so this opens Dalamud's plugin
    /// list at this plugin, where the owner turns it off and on (or the game
    /// is restarted). False when the list could not be opened.
    /// </summary>
    internal bool OpenReload()
    {
        try
        {
            return pluginInterface.OpenPluginInstallerTo(searchText: pluginInterface.InternalName);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            log($"RSC storage: the plugin list could not be opened ({exception.GetType().Name}).");
            return false;
        }
    }

    /// <summary>
    /// "Decompress stored files", after the owner's
    /// confirmation. "Compress RSC files" is turned off first, so the two never
    /// run against each other. Queue the request immediately.
    /// The preference coordinator commits
    /// Off off the framework thread and records the request with that exact
    /// Off token. Null when queued, otherwise why not.
    /// </summary>
    internal string? DecompressStoredFiles() => Storage.DecompressStoredFiles();

    /// <summary>
    /// "Remove these saved looks", after the
    /// owner's confirmation, through the store's own removal; then the STOP
    /// goes once its file is gone. Runs off the framework thread.
    /// </summary>
    internal Task<RemovalPreview?> PreviewStopLooks(StorageStopMarker stop) =>
        Task.Run(() => Storage.PreviewRemoval(stop));

    internal void RemoveStopLooks(RemovalPreview preview)
    {
        if (hv5 is not { } run)
        {
            log("RSC storage: the saved looks are not available at this load; nothing was removed.");
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                foreach (var line in await run.RemoveLooksAsync(preview, Storage).ConfigureAwait(false))
                    log("RSC storage: " + line);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // Log only the exception type. Messages may expose local paths.
                log($"RSC storage: removing the saved looks failed ({exception.GetType().Name}).");
            }
        });
    }

    internal void SetEnabled(bool enabled)
    {
        lock (gate)
        {
            Configuration.ConnectEnabled = enabled;
            SaveConfiguration();
        }
        if (enabled)
            Service.Reconnect();
        else
            Service.Wake();
    }

    internal void Reconnect() => Service.Reconnect();

    internal void DependenciesChanged() => Service.Wake();

    /// <summary>
    /// "Use my target": reads the current target, never sets, clears or
    /// changes it. Accepts only a battle NPC whose nonzero BNpcBase row
    /// resolves to a supported monster or demihuman. Game thread (UI draw).
    /// </summary>
    internal ActorDrawPlanResult ReadTargetCreature()
    {
        var target = targets.Target;
        return ActorTargetSelection.FromTarget(
            target is not null,
            target?.ObjectKind == Dalamud.Game.ClientState.Objects.Enums.ObjectKind.BattleNpc,
            target?.BaseId ?? 0,
            ActorResolver);
    }

    internal void Shutdown()
    {
        try
        {
            // Unload drops the history first; a late completion carries an older generation and is ignored.
            History.Clear();
            // A storage move worker is cancelled and waited for within its 5 s bound (appearances are not composed while one runs).
            Storage.Shutdown();
            // The human looks' run first (its shared humans), before the framework update and the actor host stop.
            hv5?.Shutdown();
            // Protocol 7: idempotent (HV-6's host was already unloaded by HV-5's runner above); bounded like every other unload step.
            var humanClock = System.Diagnostics.Stopwatch.StartNew();
            humanHost.Shutdown(() => ShutdownWait - humanClock.Elapsed);
            location.Changed -= OnLocationChanged;
            framework.Update -= OnFrameworkUpdate;
            // Unload ends any drag; freeing the furniture below ends its preview.
            Gizmo.Cancel();

            // First free every furniture object, on the framework thread, and
            // refuse spawns still queued, so nothing outlives the plugin.
            int ShutdownObjects() => Objects.Shutdown();
            int freed;
            if (framework.IsInFrameworkUpdateThread)
            {
                freed = ShutdownObjects();
            }
            else
            {
                var onFramework = framework.RunOnFrameworkThread<int>(ShutdownObjects);
                freed = onFramework.Wait(ShutdownWait) ? onFramework.Result : 0;
            }
            if (freed > 0)
                log.Routine($"RSC freed {freed} scene object(s) on unload.");
            ReportAbandonedActors();

            // Dalamud disposes on the framework thread, which the bounded wait
            // below blocks. The receiver's remaining cleanup only releases
            // receipts the closed host no longer holds, so it may run inline
            // instead of waiting for that thread; dependency probes stop.
            if (Objects.IsShutDown)
                dispatcher.RunInline();
            var stopping = Task.Run(async () =>
            {
                await Service.DisposeAsync().ConfigureAwait(false);
                await Runtime.ShutdownAsync().ConfigureAwait(false);
            });
            try
            {
                stopping.Wait(ShutdownWait);
            }
            catch (AggregateException)
            {
            }
        }
        finally
        {
            // Last, after the human hosts detached any retained files (or failed to): the shared storage in-use lock.
            Storage.ReleaseInUse();
        }
    }

    private void OnLocationChanged(ClientPlace? place) => scenes.Observe(place?.Location);

    /// <summary>
    /// On the framework thread, right after the scene location changed:
    /// objects of the old place must not be drawn in the new one. Free them
    /// now, then let the receiver release its receipts and respawn what
    /// belongs here.
    /// </summary>
    /// <summary>Game thread, every frame: applies gizmo drags through the furniture host.</summary>
    private void OnFrameworkUpdate(IFramework _)
    {
        WatchActorSuppression();
        try
        {
            Gizmo.Pump();
        }
        catch (Exception exception)
        {
            log($"RSC gizmo error ({exception.GetType().Name}); the move was discarded.");
            Gizmo.Cancel("The gizmo hit an error; the move was discarded.");
        }
        PruneUnsupportedReports();
        // Release logging: each of these checks runs every update, so an error is logged when it first happens, a repeat of it
        // is not, and each check logs at most RepeatedLogLimit.DefaultCap lines per load (RepeatedLogLimit). The calls stay in
        // this method itself (the release checks name it as their caller).
        try
        {
            // Per-frame drawing steps and loop checks for RSC's own puppets.
            Objects.Actors?.Tick();
            actorControlsLog.Clear();
        }
        catch (Exception exception)
        {
            Failed(actorControlsLog, "RSC actor controls error", exception);
        }
        ReportAbandonedActors();
        try
        {
            // Protocol 7: the shared human host converges on the desired shared humans (Release: reports each once as not drawn).
            humanHost.Tick(Runtime.HumanActors.Read());
            sharedHostLog.Clear();
        }
        catch (Exception exception)
        {
            Failed(sharedHostLog, "RSC shared human host error", exception);
        }
        try
        {
            // Coexistence: the shared human gave up a place (never on an unconfirmed deletion, which keeps it); a creature
            // refused for the actor limit gets its turn (the existing path).
            var places = hv5?.Shared?.Occupied ?? 0;
            var freed = HumanCoexistence.PlacesFreed(humanPlaces, places);
            humanPlaces = places;
            if (freed)
                Objects.Actors?.OtherActorReleased();
            placeCheckLog.Clear();
        }
        catch (Exception exception)
        {
            Failed(placeCheckLog, "RSC shared human place check error", exception);
        }
        try
        {
            hv5?.Tick();
            hv5TickLog.Clear();
        }
        catch (Exception exception)
        {
            Failed(hv5TickLog, "RSC HV-5 tick error", exception);
        }
        try
        {
            // Live data root: old sessions that nothing uses or holds any more are disposed.
            Storage.Sweep();
            sweepLog.Clear();
        }
        catch (Exception exception)
        {
            Failed(sweepLog, "RSC storage session check error", exception);
        }
    }

    // One limit per per-update check (Release logging).
    private readonly RepeatedLogLimit actorControlsLog = new();
    private readonly RepeatedLogLimit sharedHostLog = new();
    private readonly RepeatedLogLimit placeCheckLog = new();
    private readonly RepeatedLogLimit hv5TickLog = new();
    private readonly RepeatedLogLimit sweepLog = new();

    /// <summary>A per-update check failed: logged by type (never its message, which may name a path) within its limit.</summary>
    private void Failed(RepeatedLogLimit limit, string what, Exception exception)
    {
        if (limit.Line($"{what} ({exception.GetType().Name}).") is { } line)
            log(line);
    }

    /// <summary>The last GPose/cutscene observation (game thread), shown in the Actors window.</summary>
    internal ActorSuppression CurrentSuppression { get; private set; } = ActorSuppression.None;

    private long abandonedLogged;
    private long abandonedDroppedLogged;
    private long creationAttemptsLogged;
    private long controlFailuresLogged;
    private long nextAbandonedPrune;

    /// <summary>
    /// Logs each actor record RSC retired because it could no longer prove the
    /// object was its own (deleted, replaced, or its tag lost or changed). RSC
    /// stopped writing to that object and did not delete it. About once a
    /// second it also forgets (read-only) records whose object is gone.
    /// </summary>
    private void ReportAbandonedActors()
    {
        if (Objects.Actors is not { } actors)
            return;
        var total = actors.AbandonedCount;
        if (total != abandonedLogged)
        {
            var logged = 0;
            foreach (var item in actors.Abandoned.Where(item => item.Sequence > abandonedLogged))
            {
                log($"RSC stopped managing actor {item.ObjectId.Value:N} (global index {item.GlobalIndex}): {item.Reason}" +
                    (item.ProofFailure is { } proof ? $" ({proof})" : "") + ". The object was not deleted, hidden or otherwise touched.");
                logged++;
            }
            var unseen = total - abandonedLogged - logged;
            if (unseen > 0)
                log($"RSC stopped managing {unseen} more actor object(s) whose records are no longer kept " +
                    "(already gone, or over the record limit). None was deleted.");
            abandonedLogged = total;
        }
        var dropped = actors.DroppedAbandonedRecords;
        if (dropped != abandonedDroppedLogged)
        {
            log($"RSC dropped {dropped - abandonedDroppedLogged} abandoned-actor record(s) at the limit of " +
                $"{ActorLocalObjectHost.MaximumAbandoned}; their objects were not touched.");
            abandonedDroppedLogged = dropped;
        }
        // Every native creation attempt: in full with the development tools
        // (dev plugin only), otherwise the failed gate of each failed attempt
        // (the gate is not in the player text).
        foreach (var attempt in actors.CreationAttempts.Where(item => item.Sequence > creationAttemptsLogged))
        {
            if (attempt.LogLine(actors.DevelopmentToolsEnabled) is { } line)
                log(line);
            creationAttemptsLogged = attempt.Sequence;
        }
        // Every build: why an actor's synchronized loop could not be
        // applied on this client (ids, numbers and flags only).
        foreach (var failure in actors.ControlFailures.Where(item => item.Sequence > controlFailuresLogged))
        {
            log("RSC actor controls not applied " + failure.Describe());
            controlFailuresLogged = failure.Sequence;
        }
        var now = Environment.TickCount64;
        if (now >= nextAbandonedPrune)
        {
            nextAbandonedPrune = now + 1000;
            if (actors.Abandoned.Count > 0)
                actors.PruneAbandoned();
        }
    }

    /// <summary>This client's game version (local only), matched against the animation allowlist.</summary>
    internal string? GameVersion { get; }

    private long nextReportPrune;

    /// <summary>
    /// About once a second: drop "not drawn" reports of objects that were
    /// deleted or are otherwise no longer wanted. Reports of objects that
    /// draw are cleared by the host itself.
    /// </summary>
    private void PruneUnsupportedReports()
    {
        var now = Environment.TickCount64;
        if (now < nextReportPrune)
            return;
        nextReportPrune = now + 1000;
        if (Objects.Unsupported.Count == 0 && Furniture.TerminalCount == 0)
            return;
        var wanted = Runtime.DesiredLocalObjects().Select(state => state.ObjectId).ToHashSet();
        Objects.RetainUnsupported(wanted.Contains);
    }

    /// <summary>
    /// Game thread, every frame: entering or leaving GPose or a cutscene frees
    /// every RSC actor at once and redraws the actors (only them) through the
    /// receiver; while suppressed, actors are not visible here, so nothing is
    /// spawned. RSC puppets are never added to GPose. Furniture and lights are
    /// unaffected.
    /// </summary>
    private void WatchActorSuppression()
    {
        ActorSuppression state;
        try
        {
            state = actorsSuppressed();
        }
        catch (Exception exception)
        {
            state = ActorSuppression.Failed(exception.GetType().Name);
        }
        CurrentSuppression = state;
        var suppressed = state.Suppressed;
        if (suppressed == actorsWereSuppressed)
            return;
        actorsWereSuppressed = suppressed;
        log.Routine(suppressed
            ? $"RSC actors hidden on this client: {state.Describe()}."
            : "RSC actors shown again (no GPose or cutscene).");
        if (suppressed)
            Gizmo.Cancel("GPose or a cutscene started; the move was discarded.");
        Objects.Actors?.DestroyAll();
        Objects.Actors?.ClearUnsupported();
        Runtime.ResetLocalObjects(RscObjectKind.Actor);
    }

    private void OnSceneChanged(SceneLocation? scene)
    {
        Gizmo.Cancel("You moved to another place; the move was discarded.");
        Objects.DestroyAll();
        Objects.ClearUnsupported();
        Runtime.ResetLocalObjects();
        // Furniture readiness follows the known place; re-check it now, not
        // on the next periodic check (up to 5 s later), so arriving at a place
        // draws its furniture without that delay.
        Service.RecheckDependencies();
    }

    /// <summary>
    /// "Retry all scene objects": the established whole-domain reset, exactly
    /// as on a location change. Every furniture item and light at this place
    /// is released and drawn again (a fresh round of attempts for each), not
    /// only failed ones. Runs on the framework thread.
    /// </summary>
    internal void RetryAllSceneObjects()
    {
        _ = framework.RunOnFrameworkThread(() =>
        {
            Gizmo.Cancel("Scene objects are being drawn again.");
            Objects.DestroyAll();
            Objects.ClearUnsupported();
            Runtime.ResetLocalObjects();
            Service.RecheckDependencies();
        });
    }

    private static FurnitureCatalog LoadCatalog(IDataManager data, Action<string> log)
    {
        try
        {
            var catalog = DalamudFurnitureData.LoadCatalog(data);
            log.Routine($"RSC furniture catalogue: {catalog.Count} items.");
            return catalog;
        }
        catch (Exception exception)
        {
            // Without a catalogue every item fails closed as unknown.
            log($"RSC could not read the furniture catalogue ({exception.GetType().Name}).");
            return new FurnitureCatalog([]);
        }
    }

    private static ActorCatalog LoadActorCatalog(DalamudActorData data, ActorAppearanceResolver resolver, Action<string> log)
    {
        try
        {
            var links = DalamudActorData.LoadNameLinks();
            var catalog = ActorCatalog.Build(data, resolver, links, data.NameOf);
            log.Routine($"RSC actor catalogue: {catalog.Count} creatures ({links.BaseCount} named rows linked).");
            return catalog;
        }
        catch (Exception exception)
        {
            // Without a catalogue nothing can be placed; actors placed by
            // others still resolve and draw on their own.
            log($"RSC could not read the actor catalogue ({exception.GetType().Name}).");
            return ActorCatalog.Empty;
        }
    }

    private static FurnitureStainPalette LoadStains(IDataManager data, Action<string> log)
    {
        try
        {
            var stains = DalamudFurnitureData.LoadStains(data);
            log.Routine($"RSC housing stains: {stains.Entries.Count}.");
            return stains;
        }
        catch (Exception exception)
        {
            // Without stains every dyed item fails closed (not drawn); Default still draws.
            log($"RSC could not read the housing stains ({exception.GetType().Name}).");
            return FurnitureStainPalette.Empty;
        }
    }

    private ServerConnectionSettings CurrentSettings()
    {
        lock (gate)
        {
            var address = Configuration.ServerEndpoint;
            var matches = keyOrigin is not null && keyOrigin == ProtectedAccessKeyStore.Origin(address);
            return new(address, matches ? accessKey : string.Empty, Configuration.ConnectEnabled && matches);
        }
    }
}

/// <summary>Live data root: the storage session changed (a data root switch) between the UI's read and the operation's start; try again.</summary>
internal sealed class StorageSessionChangedException : InvalidOperationException
{
    public StorageSessionChangedException()
        : base("The data root changed; try again.")
    {
    }
}
