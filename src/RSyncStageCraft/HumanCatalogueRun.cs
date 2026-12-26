using System.Diagnostics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using RSyncStageCraft.Adapters;
using RSyncStageCraft.Core.Actors;
using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Appearance;
using RSyncStageCraft.Core.Diagnostics;
using RSyncStageCraft.Core.Storage;
using RSyncStageCraft.Ui;

namespace RSyncStageCraft;

/// <summary>
/// Coordinates local catalogue operations and routes shared actions to <see cref="HumanSharedActorRun"/>
/// before checking local capture conditions. The Appearances tab queues work through
/// <see cref="RequestStep"/>. Only the Debug development probe exposes a separate console command.
/// <para>Read the local player on the framework thread and recheck identity after capture. Hash and copy
/// off-thread. Capture never writes to the game or uploads data. The basic form skips Customize+. The
/// required form stores the active normal profile in <c>hv5-local-2</c>. Save uses
/// <see cref="HumanCatalogueProfileMode.Current"/> and accepts only a profile or confirmed absence.</para>
/// <para>Rename, delete and list stay local. Omit paths from listings. Redraw requests one self-redraw
/// without retry or capture. A storage operation waits for a switch and uses the session current at
/// admission. Refuse if storage is unavailable.</para>
/// <para>A retention journal or marker belonging to this process blocks capture and shared rendering in that
/// session. Capture shares the five-second unload budget.</para>
/// </summary>
internal sealed partial class HumanCatalogueRun
{
    internal const string LogPrefix = "RSC HV-5 ";

    // The default location's folder; the location in use is chosen at load (StorageLocationRun) and passed in.
    internal const string CatalogueFolder = Core.Storage.StorageLayout.DefaultCatalogueFolder;

    private static readonly TimeSpan UnloadWait = TimeSpan.FromSeconds(5);

    private static readonly string[] PluginNames = ["Penumbra", "Glamourer", "CustomizePlus"];

    private readonly IDalamudPluginInterface pluginInterface;
    private readonly IFramework framework;
    private readonly IClientState clientState;
    private readonly ICondition condition;
    private readonly IObjectTable objects;
    private readonly Action<string> log;
    private readonly StorageSessionSource sessions;
    private readonly StorageOperations operations;
    private readonly DalamudAppearanceIpc appearance;
    private readonly DalamudAppearancePlayerLocator locator;
    private readonly HumanActorPenumbraIpc penumbra;
    private readonly HumanActorGlamourerIpc glamourer;
    private readonly HumanActorCustomizePlusIpc customizePlus;
    private readonly PlayerRedrawIpc redraw;
    // The one texture conversion call, used only by a save with the option.
    private readonly PenumbraTextureConverter textureConverter;
    // BC7: the running BC7 save's own cancellation (the Save popup's Cancel), and its progress for the popup.
    private CancellationTokenSource? bc7Cancel;
    private Bc7ProgressState? bc7Progress;
    // Coexistence (HV-6 only): the creature host's current places, counted as that host admits against them (owned plus unresolved).
    private readonly Func<int> creaturePlaces;
    private readonly HumanSharedActorRun? shared;
#if RSC_DEVELOPMENT
    // The weapon visibility probe: Debug only, composed only for a dev plugin.
    private readonly WeaponProbeRun? probe;
    // Its gate with the catalogue's capture, rename and delete: null when the probe is not composed.
    private readonly WeaponProbeAdmission? admission;
#endif
    private readonly object gate = new();
    private readonly CancellationTokenSource stopping = new();
    private string? pending;
    // The UI's save ticket for the pending step (0 when it is not a save the UI started).
    private long pendingTicket;
    // Live data root: the pending step is the UI's automatic list after Scan/Refresh or a data root
    // change; its refusals are neither logged nor reported (it is asked again later), and its run is followed.
    private bool pendingQuiet;
    private Task? quietList;
    private int listsDone;
    private readonly RepeatedLogLimit quietListLog = new();
    private Task? running;
    private volatile bool shutDown;

    internal AppearanceDebugState Debug { get; } = new();

    /// <summary>
    /// The saved looks' folder on this PC, for Settings, Storage (shown
    /// only; nothing is read here). Live data root: the current session's;
    /// null while storage is unavailable.
    /// </summary>
    internal string? CatalogueRoot => sessions.Current?.CatalogueRoot;

    /// <summary>Why saved looks and stored files cannot be used while no storage session is current.</summary>
    internal const string StorageUnavailable = "saved looks and downloads are unavailable; choose a data root in Settings, Storage";

    /// <summary>Live data root: the current session's refusal of spawn and capture, or why there is no session.</summary>
    private string? CurrentRefusal() => sessions.Current is { } session ? session.JournalRefusal : StorageUnavailable;

    internal HumanCatalogueRun(
        IDalamudPluginInterface pluginInterface,
        IFramework framework,
        IClientState clientState,
        ICondition condition,
        IObjectTable objects,
        IDataManager data,
        IPlayerState playerState,
        string configDirectory,
        StorageSessionSource sessions,
        StorageOperations operations,
        Func<int> creaturePlaces,
        Action<string> log,
        HumanSharedServices? sharedServices = null
#if RSC_DEVELOPMENT
        , ICommandManager? weaponProbeCommands = null
#endif
        )
    {
        this.pluginInterface = pluginInterface ?? throw new ArgumentNullException(nameof(pluginInterface));
        this.framework = framework ?? throw new ArgumentNullException(nameof(framework));
        this.clientState = clientState ?? throw new ArgumentNullException(nameof(clientState));
        this.condition = condition ?? throw new ArgumentNullException(nameof(condition));
        this.objects = objects ?? throw new ArgumentNullException(nameof(objects));
        this.creaturePlaces = creaturePlaces ?? throw new ArgumentNullException(nameof(creaturePlaces));
        ArgumentNullException.ThrowIfNull(log);
        // Every line is still recorded for the diagnostics view, and routine lines stay routine on the way to the game log.
        this.log = RscLog.Wrap(log, line => Debug.Record(line));
        ArgumentException.ThrowIfNullOrWhiteSpace(configDirectory);
        // Live data root: the saved looks' folder, store and refusal are the current session's; the shared humans' journal stays in
        // the settings folder. A session's data-root journal (retained.json) and the same-process marker are read when the session
        // is composed (StorageSessionRefusals.Probe), by the rules this constructor applied before.
        this.sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        this.operations = operations ?? throw new ArgumentNullException(nameof(operations));
        var process = CurrentProcess();
        var journalRefusal = CurrentRefusal();
        appearance = new DalamudAppearanceIpc(pluginInterface);
        locator = new DalamudAppearancePlayerLocator(objects);
        penumbra = new HumanActorPenumbraIpc(pluginInterface);
        // The generation is unused here: capture reads only the player's state.
        glamourer = new HumanActorGlamourerIpc(pluginInterface, () => 0);
        // The capture's Customize+ reads only (the gate, the active profile and its content, the fingerprint); the generation is unused here.
        customizePlus = new HumanActorCustomizePlusIpc(pluginInterface, () => 0);
        redraw = new PlayerRedrawIpc(pluginInterface);
        textureConverter = new PenumbraTextureConverter(pluginInterface, framework);
        if (sharedServices is not null)
        {
            // HV-6's holds keep their own journal beside the catalogue; one kept by an earlier load of this process refuses HV-6's drawing too.
            var sharedRoot = Path.Combine(configDirectory, HumanSharedActorRun.HoldFolder);
            var sharedRefusal = HumanCatalogueJournal.AtLoad(sharedRoot, process, StorageNative.JournalCleanup, out var sharedListed) switch
            {
                HumanCatalogueJournalState.Foreign =>
                    "shared files may still be held by another game process; shared humans are not drawn (" + StorageStartupResolver.ForeignJournalNote + ")",
                HumanCatalogueJournalState.SameProcess =>
                    $"an earlier load of this game process kept {sharedListed} shared file(s) held after an unconfirmed cleanup; shared humans are not drawn until the game restarts",
                HumanCatalogueJournalState.Unreadable => "the shared humans' retention journal could not be read or cleared; shared humans are not drawn",
                _ => null,
            };
            shared = new HumanSharedActorRun(pluginInterface, framework, data, playerState, SharedSceneExit, Store, CurrentVersions, sharedRoot, process,
                sharedServices, this.log, () => sharedRefusal ?? CurrentRefusal(), creaturePlaces);
        }
#if RSC_DEVELOPMENT
        // The probe's holds and journal are in its own folder in the settings folder; the load refusal above refuses it too
        // (Debug only: the refusal current when the probe is composed; a data root change is refused while the probe holds files).
        if (weaponProbeCommands is not null)
        {
            admission = new WeaponProbeAdmission();
            probe = new WeaponProbeRun(pluginInterface, weaponProbeCommands, framework, data, playerState, Store, CurrentVersions,
                GameStateExit, sharedServices, () => shared?.Busy == true, creaturePlaces, configDirectory, process, journalRefusal, admission, this.log);
        }
#endif
        log.Routine("RSC HV-5 runner loaded: human looks are available in Appearances." +
            (shared is null ? " Shared humans are unavailable." : string.Empty));
        if (journalRefusal is not null)
            log("RSC HV-5: " + journalRefusal + ".");
        // A switch's new session's refusal is logged when it becomes current.
        sessions.Changed += session =>
        {
            if (!shutDown && session.JournalRefusal is { } refusal)
                log("RSC HV-5: " + refusal + ".");
        };
#if RSC_DEVELOPMENT
        try
        {
            // Before the last step: the probe's command and plugin-list subscription (all or nothing), undone if anything after throws.
            probe?.Start();
            // Last: the shared run's plugin-list subscription, so a constructor that throws leaves none behind.
            shared?.Subscribe();
        }
        catch
        {
            probe?.AbandonStartup();
            throw;
        }
#else
        // Last: the shared run's plugin-list subscription, so a constructor that throws leaves none behind.
        shared?.Subscribe();
#endif
    }

#if RSC_DEVELOPMENT
    /// <summary>
    /// The connection could not finish composing after this run was built:
    /// the probe's command and subscription are undone (the probe draws
    /// nothing before its first command).
    /// </summary>
    internal void AbandonWeaponProbe() => probe?.AbandonStartup();

    /// <summary>A capture, rename or delete of a saved look: the steps that share the local saved-look gate with the probe.</summary>
    private static bool IsLocalLookWork(string step) =>
        HumanCatalogueCaptureCommand.TryParse(step, out _, out HumanCatalogueProfileMode _, out _) ||
        HumanCatalogueManageCommand.TryParseRename(step, out _, out _) || HumanCatalogueManageCommand.TryParseDelete(step, out _, out _);
#endif

    /// <summary>True while the Debug weapon probe holds saved-look files (a switch is then refused).</summary>
    internal bool ProbeHolding
    {
        get
        {
#if RSC_DEVELOPMENT
            return probe?.Busy == true;
#else
            return false;
#endif
        }
    }

    /// <summary>HV-6's shared human host, ticked by the connection with the desired shared humans; null when HV-6 is not composed.</summary>
    internal IHumanActorHostPort? SharedHost => shared;

    /// <summary>The same HV-6 run, for the Actors tab's senders and its status snapshot; null when HV-6 is not composed.</summary>
    internal HumanSharedActorRun? Shared => shared;

    private string? PlayerCaptureBlock => ProbeHolding
        ? "Wait for the local probe to finish before saving."
        : shared?.PlayerCaptureBlock;

    /// <summary>Game thread, every framework update: the pending step, if any, then the status when the UI asked for it.</summary>
    internal void Tick()
    {
        if (shutDown)
            return;
        TickWaiting();
        string? step;
        bool stepRunning;
        long ticket;
        bool quiet;
        lock (gate)
        {
            step = pending;
            pending = null;
            ticket = pendingTicket;
            pendingTicket = 0;
            quiet = pendingQuiet;
            pendingQuiet = false;
            stepRunning = running is { IsCompleted: false };
        }
        if (step is not null)
            Run(step, stepRunning, ticket, quiet);
#if RSC_DEVELOPMENT
        // The catalogue's hold on the local saved-look gate ends once no step is queued or running.
        if (admission is not null)
        {
            lock (gate)
                admission.ReleaseIfIdle(LocalLookWork.Catalogue, pending is not null || running is { IsCompleted: false });
        }
        probe?.Tick();
#endif
        if (!Debug.TakeStatusRequest())
            return;
        bool pendingAction;
        lock (gate)
            pendingAction = pending is not null || running is { IsCompleted: false };
        Debug.Publish(shared?.StatusText ?? "Shared host unavailable.", shared?.StopReason,
            pendingAction || shared?.CommandRunning == true, shared?.Busy == true, shared is not null, PlayerCaptureBlock);
    }

    /// <summary>
    /// Game thread: one step, refused while anything blocks it. A
    /// refusal of a save the UI started (<paramref name="ticket"/> not 0) is
    /// also reported as that save's outcome.
    /// </summary>
    private void Run(string chosen, bool stepRunning, long ticket, bool quiet = false)
    {
        void Refused(string line)
        {
            // The automatic list's refusal is silent: it is asked again later (RequestQuietList).
            if (quiet)
                return;
            log.Routine(line);
            Debug.SaveEnded(ticket, false, null, line);
        }

        // Before HV-5's scene rule (its own checks are in the run).
        if (shared is not null && HumanSharedCommand.TryParse(chosen, out _, out _) != HumanSharedStep.None)
        {
            shared.Step(chosen);
            return;
        }
        if (stepRunning)
        {
            Refused("RSC HV-5 refused: a step is still running.");
            return;
        }
        // The redraw runs here, on the framework thread, once, with its own gates.
        if (chosen == HumanCatalogueManageCommand.Redraw)
        {
            log.Routine(LogPrefix + HumanPlayerRedraw.Request(RedrawRefusal, () => locator.LocalPlayer() is { } player && locator.IsStill(player)
                ? player.ObjectIndex : null, index => redraw.Redraw(index)));
            return;
        }
        // A rename touches one entry file only, so it is allowed while files are held, even from an earlier load.
        var renaming = HumanCatalogueManageCommand.TryParseRename(chosen, out _, out _);
        if (sessions.Current is null)
        {
            Refused($"RSC HV-5 refused: {StorageUnavailable}.");
            return;
        }
        if (CurrentRefusal() is { } journalRefusal && chosen != "list" && !renaming)
        {
            Refused($"RSC HV-5 refused: {journalRefusal}.");
            return;
        }
        if (HumanCatalogueCaptureCommand.TryParse(chosen, out _, out HumanCatalogueProfileMode _, out _) &&
            PlayerCaptureBlock is { } captureBlock)
        {
            Refused("RSC HV-5 refused: " + captureBlock);
            return;
        }
        // Capture and list are local and may run while connected.
        if (CaptureSceneExit() is { } exit)
        {
            Refused($"RSC HV-5 refused: {exit}.");
            return;
        }
#if RSC_DEVELOPMENT
        // The final check before the task starts: the gate taken when the step was queued must still be the catalogue's.
        if (admission is not null && IsLocalLookWork(chosen) && !admission.IsHeldBy(LocalLookWork.Catalogue))
        {
            Refused("RSC HV-5 refused: the local saved-look gate is not held by this step.");
            return;
        }
#endif
        var token = stopping.Token;
        var refusable = chosen != "list" && !renaming;
        var task = chosen == "list" ? Task.Run(() => InSessionAsync(false, Refused, () =>
            {
                // Counted only when the shown list was replaced: a failed list is asked again by the automatic refresh.
                if (List(quiet))
                    Interlocked.Increment(ref listsDone);
                return Task.CompletedTask;
            }, token), token)
            : renaming || HumanCatalogueManageCommand.TryParseDelete(chosen, out _, out _)
                ? Task.Run(() => InSessionAsync(refusable, Refused, () => ManageAsync(chosen, token), token), token)
            : Task.Run(() => InSessionAsync(true, Refused, () => CaptureAsync(chosen, ticket, token), token), token);
        lock (gate)
        {
            running = task;
            if (quiet)
                quietList = task;
        }
    }

    /// <summary>How many list steps have read the saved looks (any list step, the UI's or the automatic one).</summary>
    internal int ListsDone => Volatile.Read(ref listsDone);

    /// <summary>True while the automatic list is queued or running.</summary>
    internal bool QuietListOutstanding
    {
        get
        {
            lock (gate)
                return pendingQuiet || quietList is { IsCompleted: false };
        }
    }

    /// <summary>
    /// The list
    /// step, queued only when nothing else is queued or running, and refused
    /// silently (no log line, no reported problem) wherever the list would be
    /// refused. The caller sees whether it ran through <see cref="ListsDone"/>
    /// and asks again once <see cref="QuietListOutstanding"/> is false.
    /// </summary>
    internal bool RequestQuietList()
    {
        if (shutDown)
            return false;
        lock (gate)
        {
            if (pending is not null || running is { IsCompleted: false })
                return false;
            pending = "list";
            pendingTicket = 0;
            pendingQuiet = true;
            return true;
        }
    }

    /// <summary>
    /// One top-level storage operation
    /// (it waits while a switch holds the latch; off the framework thread),
    /// then one use of the session current once it is let through, kept until
    /// <paramref name="work"/> ends. A switch cannot commit while it runs, so
    /// every store read inside it is that session's. The session's refusal is
    /// checked again here when <paramref name="refusable"/>.
    /// </summary>
    private async Task InSessionAsync(bool refusable, Action<string> refused, Func<Task> work, CancellationToken cancellationToken)
    {
        StorageOperations.StorageOperation operation;
        try
        {
            operation = await operations.EnterAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            refused("RSC HV-5 step cancelled; nothing was changed.");
            return;
        }
        using (operation)
        {
            using var use = sessions.Capture();
            if (use is null)
            {
                refused($"RSC HV-5 refused: {StorageUnavailable}.");
                return;
            }
            if (refusable && use.Session.JournalRefusal is { } refusal)
            {
                refused($"RSC HV-5 refused: {refusal}.");
                return;
            }
            await work().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Plugin unload: any running step is cancelled.
    /// Off the framework thread it is waited for within a bounded time; on
    /// the framework thread it is not waited for (its next read would need
    /// that thread), and it ends through the cancellation and the unloading
    /// checks. A cancelled copy leaves no partial file, an entry is written
    /// whole or not at all, and nothing is logged once unloading has begun.
    /// First the shared run is unloaded, then the step is waited for with what is left of the one 5 s bound.
    /// </summary>
    internal void Shutdown()
    {
        if (shutDown)
            return;
        shutDown = true;
        TickWaiting();
        stopping.Cancel();
        try
        {
            // One bound for the whole unload: the shared run's cleanup first (it changes the game), then the capture's step with what is left.
            var clock = Stopwatch.StartNew();
            TimeSpan Remaining() => UnloadWait - clock.Elapsed;
#if RSC_DEVELOPMENT
            // The probe first: its command, then its actor's cleanup, within the same bound.
            probe?.Shutdown(Remaining);
#endif
            shared?.Shutdown(Remaining);
            Task? task;
            lock (gate)
                task = running;
            CancelBc7();
            if (task is not null && !framework.IsInFrameworkUpdateThread)
            {
                try
                {
                    var left = Remaining();
                    if (!task.IsCompleted && (left <= TimeSpan.Zero || !task.Wait(left)))
                        log("RSC HV-5 unload did not finish its step within the 5 s bound; a leftover temporary file is removed at the next start on a managed data root, or by \"Remove leftover temporary files\".");
                }
                catch (AggregateException)
                {
                    // Cancelled or failed: reported by the step itself where it could be.
                }
            }
        }
        finally
        {
            // Always, even if a step above threw: otherwise the storage run's final release could close a root hold under a lease.
            // Unload: a lease still held (a Penumbra conversion still running, or a save still reading) is detached:
            // its lock and root hold stay open until the game exits, nothing is imported late, and BC7 is refused in this game
            // process until it restarts. Nothing is detached when no lease is held. A settlement already claimed is not detached:
            // the storage run's deferred release waits for it (HumanBc7Gate.UnloadKeeper) before it closes any root hold.
            switch (HumanBc7Gate.DetachAtUnload())
            {
                case HumanBc7DetachResult.Reserving:
                    log("RSC HV-5 unload: a texture conversion was starting; the storage holds are kept until it has stopped.");
                    break;
                case HumanBc7DetachResult.DetachedNotKept:
                    log("RSC HV-5 unload: a texture conversion's files could not be kept protected until the game exits; restart the game before saving with BC7.");
                    break;
                case HumanBc7DetachResult.Settling:
                    log("RSC HV-5 unload: a texture conversion's cleanup is finishing; the storage holds are kept until it has.");
                    break;
            }
        }
    }

    /// <summary>
    /// The UI queues one operation for the existing framework-thread
    /// dispatcher. <paramref name="saveTicket"/> (from
    /// <see cref="AppearanceDebugState.NextSaveTicket"/>) goes with a capture
    /// step only, and every end of that save, a refusal here included, is
    /// reported as its outcome. True when the step was queued.
    /// </summary>
    internal bool RequestStep(string arguments, long saveTicket = 0)
    {
        if (shutDown)
            return false;
        var text = arguments.Trim();
        string step;
        var ticket = 0L;
        if (text is "list")
            step = text;
        else if (HumanCatalogueCaptureCommand.TryParse(text, out _, out HumanCatalogueProfileMode _, out _))
        {
            step = text;
            ticket = saveTicket;
        }
        else if (HumanCatalogueManageCommand.IsManageStep(text))
            step = text;
        else if (shared is not null && HumanSharedCommand.TryParse(text, out _, out _) != HumanSharedStep.None)
            step = text;
        else
        {
            log("RSC HV-5 unknown step.");
            Debug.SaveEnded(saveTicket, false, null, "RSC HV-5 unknown step.");
            return false;
        }
#if RSC_DEVELOPMENT
        string? gated = null;
#endif
        lock (gate)
        {
            // A queued automatic list gives way to the owner's step (it is asked again, since it did not run).
            if (pending is null || pendingQuiet)
            {
#if RSC_DEVELOPMENT
                // A capture, rename or delete takes the local saved-look gate when it is queued, before anything runs.
                gated = admission is not null && IsLocalLookWork(step) ? admission.TryEnter(LocalLookWork.Catalogue) : null;
                if (gated is null)
#endif
                {
                    pending = step;
                    pendingTicket = ticket;
                    pendingQuiet = false;
                    return true;
                }
            }
        }
#if RSC_DEVELOPMENT
        var waiting = gated is not null ? $"RSC HV-5 refused: {gated}." : "RSC HV-5 refused: a step is already waiting for the next update.";
#else
        const string waiting = "RSC HV-5 refused: a step is already waiting for the next update.";
#endif
        log.Routine(waiting);
        Debug.SaveEnded(ticket, false, null, waiting);
        return false;
    }

    /// <summary>
    /// "Remove these saved looks", after the
    /// owner's confirmation: each look through the store's own removal, which
    /// keeps any file another look still names, then the list again. Refused
    /// as a delete step is (a retention record of this load, or unloading).
    /// Never retried. Returns one line per look.
    /// </summary>
    internal async Task<IReadOnlyList<string>> RemoveLooksAsync(RemovalPreview preview, StorageLocationRun storage)
    {
        if (shutDown)
            return ["Nothing was removed: the plugin is unloading."];
        var lines = new List<string>();
        await InSessionAsync(true, line => lines.Add(line), async () =>
        {
            var session = sessions.Current;
            if (session is null || !ReferenceEquals(session, preview.Session))
            {
                lines.Add("Nothing removed. Review the current storage location again.");
                return;
            }
            var outcome = await session.Store().RemoveConfirmedAsync(preview, session, storage.Layout, storage.RemovalLocks,
                storage.RemovalSlots, storage.OwnRemovalSlot, stopping.Token).ConfigureAwait(false);
            lines.AddRange(outcome.Lines);
            if (outcome.Complete && storage.AfterRemoval(preview) is { } warning)
                lines.Add(warning);
            List();
        }, stopping.Token).ConfigureAwait(false);
        return lines;
    }

    /// <summary>The current session's store (inside an operation, the session it captured); refused while storage is unavailable.</summary>
    private HumanCatalogueStore Store() =>
        sessions.Current?.Store() ?? throw new InvalidOperationException("No storage session is current.");

    /// <summary>The save's BC7 result for the Saved looks panel (compact line and full summary); null for a save without BC7.</summary>
    private static AppearanceBc7Outcome? Bc7Outcome(HumanCatalogueCaptureResult result) =>
        result.Bc7Summary is { } summary && result.Bc7Short is { } compact ? new AppearanceBc7Outcome(compact, summary) : null;

    /// <summary>
    /// Each kept texture's reason (bounded, path-free), in a Debug build only. A Release build keeps the save's one
    /// summary line, whose groups already say why textures were kept.
    /// </summary>
    private void SayBc7Details(HumanCatalogueCaptureResult result)
    {
#if RSC_DEVELOPMENT
        foreach (var line in result.Bc7Details)
            SayRoutine(LogPrefix + line);
#else
        _ = result;
#endif
    }

    /// <summary>Logs a line unless unloading has begun.</summary>
    private void Say(string line)
    {
        if (!shutDown)
            log(line);
    }

    /// <summary>A routine line (a listing, a save's own lines, a refusal the Save popup shows), unless unloading has begun.</summary>
    private void SayRoutine(string line)
    {
        if (!shutDown)
            log.Routine(line);
    }

    /// <summary>
    /// A rename's or delete's result, at the kind its outcome
    /// chose. A clean success is routine; a refusal, or a delete that left
    /// files it could not remove, stays a problem.
    /// </summary>
    private void SayManaged((string Line, HumanCatalogueManageLog Log) outcome)
    {
        if (outcome.Log == HumanCatalogueManageLog.Routine)
            SayRoutine(LogPrefix + outcome.Line);
        else
            Say(LogPrefix + outcome.Line);
    }

    /// <summary>
    /// Lists the store and publishes it; true once the shown list was
    /// replaced by this listing. <paramref name="quiet"/> (the automatic list
    /// after Scan/Refresh or a data root change; Release logging): the
    /// catalogue's lines are not logged, and a failure is logged once while it
    /// repeats, within <see cref="RepeatedLogLimit"/>'s cap.
    /// </summary>
    private bool List(bool quiet = false)
    {
        var listed = false;
        try
        {
            // One session for the listing and the record its use is bound to.
            var session = sessions.Current ?? throw new InvalidOperationException("No storage session is current.");
            var list = session.Store().List();
            Debug.Catalogue(list.Entries.Select(entry => new AppearanceDebugEntry(entry.Label, entry.Files, entry.ProfileBones is not null, entry.ShortId)),
                new AppearanceCatalogueUsage(list.UsedBytes, list.LimitBytes, session.Commit));
            listed = true;
            quietListLog.Clear();
            if (quiet)
                return true;
            SayRoutine($"RSC HV-5 catalogue: {list.Entries.Count} entr{(list.Entries.Count == 1 ? "y" : "ies")}, {list.UnreadableEntries} unreadable, " +
                $"{list.OrphanFiles} unreferenced file(s), {list.UsedBytes} of {list.LimitBytes} byte(s) used.");
            foreach (var entry in list.Entries)
            {
                SayRoutine($"RSC HV-5 \"{entry.Label}\" {entry.ShortId}: captured {entry.CapturedUtc:u}, {entry.GamePaths} game path(s), {entry.Files} file(s), " +
                    $"{entry.Bytes} byte(s), {entry.Outside} outside the mod folder left out, {(entry.Complete ? "complete" : "INCOMPLETE")}, " +
                    (entry.Skeleton is { } group ? $"skeleton c{group.RaceCode:D4} ({group.Members.Count}, deformer {(group.Deformer ? "yes" : "no")})" : "no skeleton group") +
                    $", game {entry.Versions.Game ?? "unknown"}, Penumbra {entry.Versions.Penumbra ?? "unknown"}, Glamourer {entry.Versions.Glamourer ?? "unknown"}, " +
                    $"Customize+ {entry.Versions.CustomizePlus ?? "not installed"}" +
                    // Only an entry with a profile gets this; an entry without one keeps its line exactly as before.
                    (entry.ProfileBones is { } bones ? $", profile owner-approved ({bones} bone(s))." : "."));
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Log only the exception type. Messages may expose local paths.
            var line = $"RSC HV-5 list failed ({exception.GetType().Name}).";
            if (!quiet)
                Say(line);
            else if (quietListLog.Line(line) is { } limited)
                Say(limited);
        }
        return listed;
    }

    /// <summary>
    /// The capture step. After a save, the list is read again so the new
    /// look is listed, and then the save's outcome (with the new look's short
    /// id) is reported under <paramref name="ticket"/>; a refusal,
    /// cancellation or failure is reported under it too. The outcome
    /// says whether that reload replaced the shown list.
    /// </summary>
    private async Task CaptureAsync(string step, long ticket, CancellationToken cancellationToken)
    {
        string ended;
        try
        {
            HumanCatalogueCaptureCommand.TryParse(step, out var label, out HumanCatalogueProfileMode mode, out var bc7);
            // The option, for this save only; its Cancel stops before the next file and never imports a late result.
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            HumanBc7Context? conversion = null;
            if (bc7 && sessions.Current is { } session)
            {
                Volatile.Write(ref bc7Cancel, cancel);
                conversion = new HumanBc7Context(textureConverter, session, session.CatalogueRoot, session.Commit.CatalogueId, CurrentProcess(),
                    HumanCatalogueHoldSet.DetachHandle, new Progress<HumanBc7Progress>(progress => Volatile.Write(ref bc7Progress, new Bc7ProgressState(cancel, progress))),
                    FreeBytes: FreeBytes);
            }
            HumanCatalogueCaptureResult result;
            try
            {
                result = await HumanCatalogueCapture.CaptureAsync(label, Store(), token => ReadAsync(mode, token), () => DateTimeOffset.UtcNow,
                    cancel.Token, mode == HumanCatalogueProfileMode.Required, mode == HumanCatalogueProfileMode.Current, conversion).ConfigureAwait(false);
            }
            finally
            {
                Volatile.Write(ref bc7Cancel, null);
                Volatile.Write(ref bc7Progress, null);
            }
            if (result.Entry is not { } entry)
            {
                ended = $"{AppearanceSaveOutcome.CaptureRefusedPrefix}{result.Refusal}. No entry was written.";
                // A refused BC7 save's workspace lines (bounded, path-free), once, before the outcome.
                foreach (var line in result.RefusalDiagnostics)
                    Say(LogPrefix + line);
                SayBc7Details(result);
                // The refusal itself is shown in the Save popup; its BC7 workspace lines above stay problems.
                SayRoutine(ended);
                Debug.SaveEnded(ticket, false, null, ended, bc7: Bc7Outcome(result));
                return;
            }
            foreach (var line in result.Lines)
                SayRoutine(LogPrefix + line);
            SayBc7Details(result);
            // The entry is written whatever the reload does; a failed reload is its own result, never "not saved".
            var listed = ticket != 0 && List();
            Debug.SaveEnded(ticket, true, entry.ShortId, AppearanceSaveOutcome.SavedText(entry.Label, entry.ShortId, listed), listed, Bc7Outcome(result));
            return;
        }
        catch (OperationCanceledException)
        {
            ended = "RSC HV-5 capture cancelled; no entry was written.";
            SayRoutine(ended);
            Debug.SaveEnded(ticket, false, null, ended);
            return;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ended = $"RSC HV-5 capture failed ({exception.GetType().Name}). No entry was written.";
        }
        Say(ended);
        Debug.SaveEnded(ticket, false, null, ended);
    }

    /// <summary>
    /// BC7: the running BC7 save's progress (the current file, and completed of total); null when none runs. A report
    /// the thread pool delivers after its save ended belongs to that save's token source, not the current one, and is not shown.
    /// </summary>
    internal HumanBc7Progress? Bc7Progress =>
        Volatile.Read(ref bc7Progress) is { } state && Volatile.Read(ref bc7Cancel) is { } current && ReferenceEquals(state.Owner, current)
            ? state.Value
            : null;

    /// <summary>One progress report, with the save (its token source) that made it.</summary>
    private sealed class Bc7ProgressState(CancellationTokenSource owner, HumanBc7Progress value)
    {
        public CancellationTokenSource Owner => owner;

        public HumanBc7Progress Value => value;
    }

    /// <summary>True while a BC7 save can still be cancelled.</summary>
    internal bool CanCancelBc7 => Volatile.Read(ref bc7Cancel) is not null;

    /// <summary>
    /// BC7: the Save popup's Cancel. The save stops before the next file and
    /// is refused; a conversion already running is not interrupted, and its
    /// result is never imported.
    /// </summary>
    internal void CancelBc7()
    {
        try
        {
            Volatile.Read(ref bc7Cancel)?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>The free bytes on <paramref name="folder"/>'s volume; null when unknown.</summary>
    private static long? FreeBytes(string folder)
    {
        try
        {
            return Path.GetPathRoot(Path.GetFullPath(folder)) is { Length: > 0 } root ? new DriveInfo(root).AvailableFreeSpace : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// A rename or a confirmed delete of one saved look, local
    /// only, then the list again so Appearances shows the result.
    /// </summary>
    private async Task ManageAsync(string step, CancellationToken cancellationToken)
    {
        try
        {
            if (HumanCatalogueManageCommand.TryParseRename(step, out var label, out var newLabel))
            {
                var (renamed, refusal) = await Store().RenameAsync(label, newLabel, cancellationToken).ConfigureAwait(false);
                SayManaged(HumanCatalogueManageCommand.RenameOutcome(label, newLabel, renamed, refusal));
            }
            else if (HumanCatalogueManageCommand.TryParseDelete(step, out var shortId, out var deleted))
            {
                var result = await Store().DeleteAsync(shortId, deleted, cancellationToken).ConfigureAwait(false);
                SayManaged(HumanCatalogueManageCommand.DeleteOutcome(deleted, shortId, result));
            }
        }
        catch (OperationCanceledException)
        {
            Say("RSC HV-5 rename or delete cancelled; nothing was changed.");
            return;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Say($"RSC HV-5 rename or delete failed ({exception.GetType().Name}).");
        }
        List();
    }

    /// <summary>Framework thread: why Redraw my character is refused now, or null.</summary>
    private string? RedrawRefusal()
    {
        if (shutDown)
            return "the plugin is unloading";
        if (shared?.Busy == true)
            return "a human actor is shown or being prepared, or stored files are held";
#if RSC_DEVELOPMENT
        if (probe?.Busy == true)
            return "a weapon visibility probe actor is shown or being prepared, or its files are held";
#endif
        if (CaptureSceneExit() is { } exit)
            return exit;
        if (appearance.PenumbraState() != AppearanceApiState.Ready)
            return "Penumbra is not available";
        return null;
    }

    /// <summary>One read, on the framework thread, in one framework call.</summary>
    private async Task<HumanCatalogueReadResult> ReadAsync(HumanCatalogueProfileMode mode, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (shutDown)
            return HumanCatalogueReadResult.Refused("the plugin is unloading");
        return await framework.RunOnFrameworkThread<HumanCatalogueReadResult>(() => ReadOnFramework(mode)).ConfigureAwait(false);
    }

    /// <summary>
    /// Framework thread. The player is re-checked as the exact same object
    /// before and after every read; any change refuses the read. Nothing is
    /// written to the game or to any plugin. With a profile
    /// <paramref name="mode"/>, the Customize+ profile is read last, in the
    /// same call, with the skeleton's bone names kept in memory. Read those names
    /// only after reading the contents of a profile.
    /// </summary>
    private HumanCatalogueReadResult ReadOnFramework(HumanCatalogueProfileMode mode)
    {
        if (shutDown)
            return HumanCatalogueReadResult.Refused("the plugin is unloading");
        try
        {
            if (CaptureSceneExit() is { } exit)
                return HumanCatalogueReadResult.Refused(exit);
            // The host may have changed since the button press or the previous capture read.
            if (PlayerCaptureBlock is { } captureBlock)
                return HumanCatalogueReadResult.Refused(captureBlock);
            if (appearance.PenumbraState() != AppearanceApiState.Ready)
                return HumanCatalogueReadResult.Refused("Penumbra is not available");
            if (appearance.GlamourerState() != AppearanceApiState.Ready)
                return HumanCatalogueReadResult.Refused("Glamourer is not available");
            if (locator.LocalPlayer() is not { } player)
                return HumanCatalogueReadResult.Refused("the player was not found");
            const string changed = "the player changed during the read";

            var modDirectory = appearance.GetModDirectory();
            if (!locator.IsStill(player))
                return HumanCatalogueReadResult.Refused(changed);
            if (appearance.GetGameObjectResourcePaths([player.ObjectIndex]) is not { Length: 1 } maps || maps[0] is not { } map)
                return HumanCatalogueReadResult.Refused("Penumbra's resource paths could not be read");
            var resources = new List<AppearanceResourceEntry>(map.Count);
            foreach (var (actual, gamePaths) in map)
            {
                if (actual is null || gamePaths is null)
                    return HumanCatalogueReadResult.Refused("Penumbra reported an incomplete resource entry");
                resources.Add(new AppearanceResourceEntry(actual, gamePaths.ToArray()));
            }
            if (!locator.IsStill(player))
                return HumanCatalogueReadResult.Refused(changed);
            if (penumbra.MetaManipulations(player.ObjectIndex) is not { } manipulations)
                return HumanCatalogueReadResult.Refused("Penumbra's manipulations could not be read");
            if (manipulations.Length > HumanCatalogueEntryCodec.MaximumEntryBytes / 4)
                return HumanCatalogueReadResult.Refused("Penumbra's manipulations are too large to store");
            if (!locator.IsStill(player))
                return HumanCatalogueReadResult.Refused(changed);
            var (stateCode, state) = appearance.GetStateBase64(player.ObjectIndex);
            if (stateCode != GameAppearanceCaptureReader.GlamourerSuccess || state is null ||
                state.Length > GameAppearanceCaptureReader.MaximumGlamourerTextLength)
                return HumanCatalogueReadResult.Refused($"Glamourer's state could not be read (code {stateCode})");
            if (!locator.IsStill(player))
                return HumanCatalogueReadResult.Refused(changed);
            var (referenceCode, reference) = glamourer.StateJson(player.ObjectIndex);
            if (referenceCode != GameAppearanceCaptureReader.GlamourerSuccess || reference is null ||
                reference.Length > HumanCatalogueEntryCodec.MaximumEntryBytes / 4)
                return HumanCatalogueReadResult.Refused($"Glamourer's structured state could not be read (code {referenceCode})");
            if (!locator.IsStill(player))
                return HumanCatalogueReadResult.Refused(changed);
            // The race, clan and gender bytes and the body-type byte only; nothing else is decoded.
            if (locator.CharacterRace(player) is not { } race || objects.LocalPlayer is not { } local ||
                local.Customize.Length <= (int)CustomizeIndex.ModelType)
                return HumanCatalogueReadResult.Refused("the character's race and body could not be read");
            // Customize index 2 (Dalamud's ModelType; the body type).
            var bodyType = local.Customize[(int)CustomizeIndex.ModelType];
            // The player's own skeleton summary, as T3-1 reads it, without its
            // hash of the resource file name (which can be a local path): bone
            // counts and hashes of the names, parents and reference pose only.
            var summary = HumanSkeletonNative.SkeletonSummary(player.Address, "player")
                .Select(fact => (fact.Key.StartsWith("player ", StringComparison.Ordinal) ? fact.Key["player ".Length..] : fact.Key) + ": " +
                    HumanCatalogueEntryCodec.WithoutFileHash(fact.Value))
                .ToList();
            if (!locator.IsStill(player))
                return HumanCatalogueReadResult.Refused(changed);
            HumanCatalogueProfileRead? profile = null;
            string? absent = null;
            if (mode != HumanCatalogueProfileMode.None)
            {
                // The active normal profile on this object, and only its content; the bone names classify it and are dropped.
                // Read bone names only after reading the profile. Check the player immediately before and after the read.
                // Skip the read during unload or if the local player no longer occupies the same table entry.
                var (profileRead, refusal) = HumanCatalogueProfileReader.Read(customizePlus, player.ObjectIndex,
                    HumanCatalogueProfileReader.SkeletonGate(() => shutDown, locator, player),
                    () => HumanSkeletonNative.SkeletonBoneNames(player.Address), summary, mode == HumanCatalogueProfileMode.Current, out absent);
                if (profileRead is null && absent is null)
                    return HumanCatalogueReadResult.Refused(refusal ?? "Customize+ profile: not read");
                if (!locator.IsStill(player))
                    return HumanCatalogueReadResult.Refused(changed);
                profile = profileRead;
            }
            var versions = CurrentVersions();
            return new HumanCatalogueReadResult(new HumanCatalogueRead(modDirectory, resources, state, reference, manipulations, race, bodyType,
                summary, versions, $"{player.ObjectIndex}:{player.Address}:{player.GameObjectId}", profile, absent) { CapturedJob = locator.JobOf(player) }, null);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // For provider errors, report only the reason. The exception can contain a private path.
            return HumanCatalogueReadResult.Refused($"a read failed ({exception.GetType().Name})");
        }
    }

    /// <summary>The loaded plugin's manifest version (Dalamud's plugin list, read only), or null.</summary>
    private string? LoadedVersion(string internalName)
    {
        if (!PluginNames.Contains(internalName, StringComparer.Ordinal))
            return null;
        try
        {
            return HumanCatalogueVersions.Bound(pluginInterface.InstalledPlugins
                .Take(DalamudOptionalHostMetadataProbe.MaximumInstalledPlugins)
                .FirstOrDefault(plugin => plugin.IsLoaded && string.Equals(plugin.InternalName, internalName, StringComparison.Ordinal))
                ?.Version.ToString());
        }
        catch
        {
            return null;
        }
    }

    /// <summary>The versions now, as the capture records them: game, Penumbra, Glamourer and Customize+ (read only).</summary>
    private HumanCatalogueVersions CurrentVersions() =>
        new(DalamudGameVersion.Read(), LoadedVersion("Penumbra"), LoadedVersion("Glamourer"), LoadedVersion("CustomizePlus"));

    /// <summary>The game process: its id and start time, for the retention journal (and the storage move lease).</summary>
    internal static HumanCatalogueProcess CurrentProcess()
    {
        using var process = Process.GetCurrentProcess();
        return new HumanCatalogueProcess(process.Id, process.StartTime.ToUniversalTime().Ticks);
    }

    /// <summary>
    /// The game-state checks (logged in, no GPose, cutscene or loading
    /// screen). A server session is required by the run itself.
    /// Coexistence: creatures are not counted here, so a drawn human is never
    /// dropped for one; they share the actor limit through the creature
    /// places given to the HV-6 run, which only a new human is checked against.
    /// </summary>
    private string? SharedSceneExit() => GameStateExit();

    /// <summary>
    /// The local capture's and list's scene checks. The game-state checks
    /// (logged in, no GPose, cutscene or loading screen) are kept; an RSC server
    /// session no longer refuses them. Capture
    /// checks the host separately at submission and at each read, and still
    /// re-checks the player around every provider call. Both
    /// stay local: nothing is uploaded or published. Total.
    /// </summary>
    private string? CaptureSceneExit() => GameStateExit();

    /// <summary>Logged in, and no GPose, cutscene or loading screen. Total.</summary>
    private string? GameStateExit()
    {
        try
        {
            if (!clientState.IsLoggedIn)
                return "not logged in";
            if (clientState.IsGPosing)
                return "GPose is active";
            if (condition[ConditionFlag.OccupiedInCutSceneEvent] || condition[ConditionFlag.WatchingCutscene] ||
                condition[ConditionFlag.WatchingCutscene78])
                return "a cutscene is active";
            if (condition[ConditionFlag.BetweenAreas] || condition[ConditionFlag.BetweenAreas51])
                return "a loading screen is active";
            return null;
        }
        catch (Exception exception)
        {
            return $"the scene could not be read ({exception.GetType().Name})";
        }
    }
}
