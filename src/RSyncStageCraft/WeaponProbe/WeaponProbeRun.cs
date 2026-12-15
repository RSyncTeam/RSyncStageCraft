#if RSC_DEVELOPMENT
using Dalamud.Game.Command;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using RSyncStageCraft.Adapters;
using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Connection;

namespace RSyncStageCraft;

/// <summary>
/// The weapon visibility probe, Debug only and
/// composed only for a Debug build loaded as a dev plugin: one local human
/// actor at a time, drawn from a saved look in the local store, offline.
/// <list type="bullet">
/// <item>Use the same stages as local playback. Compose the
/// native backend, the Penumbra stage (split,
/// releasing by deletion, its own tag and collection name), the Glamourer
/// stage, the Customize+ stage, the baseline, the hold set and the spawn
/// session, and HV-5's local-store preparation. Its holds and journal are in
/// its own <see cref="HoldFolder"/> in the plugin's settings folder, never in
/// the saved-looks store.</item>
/// <item><c>/rscwv spawn &lt;saved look&gt; saved|hidden|shown</c>: Saved draws
/// the stored state unchanged; Hidden and Shown draw the visibility edit's temporary copy
/// (<see cref="WeaponVisibilityEdit"/>), with the reference edited the same
/// way. The choice is for that one spawn, held in memory only.
/// <c>/rscwv status</c> reports memory only and calls no plugin.
/// <c>/rscwv remove</c> removes the actor.</item>
/// <item>A spawn takes the local saved-look gate
/// (<see cref="WeaponProbeAdmission"/>) when it is queued and keeps it until
/// its actor is gone, its check has ended and no hold is left, so it never
/// overlaps a saved-look capture, rename or delete in either order.</item>
/// <item>Refused while RSC is signed in or connected (or that cannot be
/// read), while a shared human or a creature actor exists, while the load
/// found held files of this game process, while holds are retained, after a
/// STOP, and while a spawn is being prepared or an actor exists. The same
/// connection and other-actor checks are the baseline's scene rule, so a
/// sign-in removes the actor.</item>
/// </list>
/// It sends nothing to the server and stores nothing. Its records go to the
/// Dalamud log under <see cref="LogPrefix"/> with no name, address, path, key
/// or full hash: stored data by the first 8 hex characters of its hash.
/// </summary>
internal sealed class WeaponProbeRun
{
    internal const string LogPrefix = "RSC WV ";

    /// <summary>The probe's own temporary mod tag and collection name.</summary>
    internal const string PenumbraName = "RSC WV probe";

    /// <summary>The probe's hold and journal folder, in the plugin's settings folder (never in the saved-looks store).</summary>
    internal const string HoldFolder = "wv-probe";

    private readonly IDalamudPluginInterface pluginInterface;
    private readonly IFramework framework;
    private readonly Func<HumanCatalogueStore> store;
    private readonly Func<HumanCatalogueVersions> versions;
    private readonly Func<string?> gameStateExit;
    private readonly HumanSharedServices? connection;
    private readonly Func<bool> sharedBusy;
    private readonly Func<int> creaturePlaces;
    private readonly string? loadRefusal;
    private readonly Action<string> log;
    private readonly WeaponProbeAdmission admission;
    private readonly WeaponProbeRegistration registration;
    private readonly HumanActorNativeBackend backend = new();
    private readonly HumanActorPenumbraIpc penumbraIpc;
    private readonly HumanActorBaseline baseline;
    private readonly HumanCatalogueHoldSet holds;
    private readonly HumanCatalogueSpawnSession session;
    private readonly object gate = new();
    private readonly CancellationTokenSource stopping = new();
    private string? pendingStep;
    private Task? preparing;
    private Prepared? prepared;
    private Task? checking;
    // Game thread: the spawn that was started, until its after-removal check is begun.
    private Prepared? spawned;
    private volatile bool shutDown;
    private long generation;

    /// <summary>A prepared spawn: the ready entry, the mode, The visibility probe's copy (null for Saved) and the hashes read before the spawn.</summary>
    private sealed record Prepared(
        HumanCatalogueSpawnReady Ready,
        string Label,
        WeaponProbeMode Mode,
        WeaponVisibilityCopy? Copy,
        string StateHash,
        string ReferenceHash)
    {
        public override string ToString() => $"prepared probe spawn ({Mode})";
    }

    internal WeaponProbeRun(
        IDalamudPluginInterface pluginInterface,
        ICommandManager commands,
        IFramework framework,
        IDataManager data,
        IPlayerState playerState,
        Func<HumanCatalogueStore> store,
        Func<HumanCatalogueVersions> versions,
        Func<string?> gameStateExit,
        HumanSharedServices? connection,
        Func<bool> sharedBusy,
        Func<int> creaturePlaces,
        string configDirectory,
        HumanCatalogueProcess process,
        string? loadRefusal,
        WeaponProbeAdmission admission,
        Action<string> log)
    {
        this.pluginInterface = pluginInterface ?? throw new ArgumentNullException(nameof(pluginInterface));
        ArgumentNullException.ThrowIfNull(commands);
        this.framework = framework ?? throw new ArgumentNullException(nameof(framework));
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(playerState);
        this.store = store ?? throw new ArgumentNullException(nameof(store));
        this.versions = versions ?? throw new ArgumentNullException(nameof(versions));
        this.gameStateExit = gameStateExit ?? throw new ArgumentNullException(nameof(gameStateExit));
        this.connection = connection;
        this.sharedBusy = sharedBusy ?? throw new ArgumentNullException(nameof(sharedBusy));
        this.creaturePlaces = creaturePlaces ?? throw new ArgumentNullException(nameof(creaturePlaces));
        ArgumentException.ThrowIfNullOrWhiteSpace(configDirectory);
        this.loadRefusal = loadRefusal;
        this.admission = admission ?? throw new ArgumentNullException(nameof(admission));
        this.log = log ?? throw new ArgumentNullException(nameof(log));
        registration = new WeaponProbeRegistration(
            () => commands.AddHandler(WeaponProbeCommand.Command, new CommandInfo(OnCommand)
            {
                HelpMessage = "Weapon visibility probe (Debug only).",
                ShowInHelp = false,
            }),
            () => commands.RemoveHandler(WeaponProbeCommand.Command),
            () => pluginInterface.ActivePluginsChanged += OnActivePluginsChanged,
            () => pluginInterface.ActivePluginsChanged -= OnActivePluginsChanged,
            line => log(LogPrefix + line + "."));
        penumbraIpc = new HumanActorPenumbraIpc(pluginInterface);
        var glamourerIpc = new HumanActorGlamourerIpc(pluginInterface, () => Interlocked.Read(ref generation));
        var customizePlusIpc = new HumanActorCustomizePlusIpc(pluginInterface, () => Interlocked.Read(ref generation));
        var penumbra = new HumanActorPenumbraStage(penumbraIpc, StageLog, LogPrefix)
        {
            ReleaseByDeletion = true,
            ModTag = PenumbraName,
            TemporaryCollectionName = PenumbraName,
            Split = true,
            PackageSource = CurrentPackage,
        };
        var glamourer = new HumanActorGlamourerStage(glamourerIpc, StageLog, LogPrefix);
        var customizePlus = new HumanActorCustomizePlusStage(customizePlusIpc, StageLog, LogPrefix) { AllowAbsent = true };
        // As the shared run's pipelines: the identity checks around the split Penumbra steps. No step gate: one actor.
        baseline = new HumanActorBaseline(backend, SceneExit, StageLog, penumbra, glamourer, customizePlus, new HumanActorWorldData(data, playerState),
            LogPrefix)
        {
            RecheckIdentityAroundAssignment = true,
        };
        holds = new HumanCatalogueHoldSet(Path.Combine(configDirectory, HoldFolder), process, log, LogPrefix);
        session = new HumanCatalogueSpawnSession(baseline, penumbra, holds);
    }

    /// <summary>
    /// The console command, then the plugin-list subscription, all or nothing
    /// (<see cref="WeaponProbeRegistration"/>): called by
    /// <see cref="HumanCatalogueRun"/>'s constructor just before its last
    /// step, which calls <see cref="AbandonStartup"/> if that step throws.
    /// If this throws, nothing is left registered.
    /// </summary>
    internal void Start()
    {
        var added = registration.Start();
        log(added
            ? LogPrefix + $"probe loaded (Debug only, offline, local actors only): {WeaponProbeCommand.Usage}."
            : LogPrefix + "probe loaded without its console command; nothing can be drawn.");
        if (loadRefusal is not null)
            log(LogPrefix + $"spawns are refused: {loadRefusal}.");
    }

    /// <summary>
    /// A later step of the composing constructor failed (or the connection
    /// that holds the catalogue run did not finish): the command and the
    /// subscription are undone and nothing more is accepted. Nothing was
    /// drawn yet, so there is nothing else to clean up.
    /// </summary>
    internal void AbandonStartup()
    {
        lock (gate)
        {
            shutDown = true;
            pendingStep = null;
        }
        stopping.Cancel();
        registration.Undo();
        admission.ReleaseIfIdle(LocalLookWork.Probe, false);
    }

    /// <summary>True while a spawn is being prepared, an actor exists, a check runs, or any hold is active or retained.</summary>
    internal bool Busy
    {
        get
        {
            lock (gate)
            {
                if (preparing is { IsCompleted: false } || prepared is not null || checking is { IsCompleted: false })
                    return true;
            }
            return baseline.LiveCount != 0 || holds.Active + holds.Retained > 0;
        }
    }

    /// <summary>Game thread, every framework update: the console step, a prepared spawn, the draw steps, the holds, then the after-removal check.</summary>
    internal void Tick()
    {
        if (shutDown)
            return;
        string? step;
        Prepared? next;
        lock (gate)
        {
            step = pendingStep;
            pendingStep = null;
            next = prepared;
            prepared = null;
        }
        if (step is not null)
            Step(step);
        if (next is not null)
            Begin(next);
        baseline.OnFrameworkUpdate();
        session.Settle();
        if (spawned is { } done && baseline.LiveCount == 0 && session.Current is null)
        {
            spawned = null;
            AfterRemoval(done);
        }
        // The gate is released only once nothing of a spawn is left: no step queued, no preparation, no actor, no check, no hold.
        // The game-thread parts are read first; the queued parts under the lock the command handler queues under.
        var drawn = spawned is not null || session.Current is not null || baseline.LiveCount != 0 || holds.Active + holds.Retained > 0;
        lock (gate)
        {
            var busy = drawn || pendingStep is not null || preparing is { IsCompleted: false } || prepared is not null ||
                checking is { IsCompleted: false };
            admission.ReleaseIfIdle(LocalLookWork.Probe, busy);
        }
    }

    /// <summary>
    /// Plugin unload, within the caller's one 5-second bound
    /// (<paramref name="remaining"/>): the command first; any preparation is
    /// cancelled and a prepared spawn's holds are closed; then the baseline's
    /// unload (Customize+, the Glamourer revert, the collection and the actor)
    /// on the game thread; then the holds: released if both confirmations
    /// hold, otherwise retained and detached.
    /// </summary>
    internal void Shutdown(Func<TimeSpan> remaining)
    {
        ArgumentNullException.ThrowIfNull(remaining);
        if (shutDown)
        {
            // After AbandonStartup: anything still registered is undone (idempotent).
            registration.Undo();
            return;
        }
        // The command first (the subscription is kept until the end of the unload).
        registration.UndoCommand();
        lock (gate)
        {
            shutDown = true;
            prepared?.Ready.Abandon();
            prepared = null;
            pendingStep = null;
        }
        stopping.Cancel();
        var finished = false;
        try
        {
            Task unload;
            if (framework.IsInFrameworkUpdateThread)
            {
                UnloadOnFramework();
                unload = Task.CompletedTask;
            }
            else
            {
                unload = framework.RunOnFrameworkThread(new Action(UnloadOnFramework));
            }
            var left = remaining();
            finished = unload.IsCompletedSuccessfully || (left > TimeSpan.Zero && unload.Wait(left));
            if (!finished)
                log(LogPrefix + "unload did not finish within the 5 s bound; any actor, collection, Glamourer state or Customize+ profile left is residue; " +
                    "CLEANUP FAILURE.");
        }
        catch (Exception exception)
        {
            log(LogPrefix + $"unload failed ({exception.GetType().Name}); any actor, collection, Glamourer state or Customize+ profile left is residue; " +
                "CLEANUP FAILURE.");
        }
        finally
        {
            if (!finished)
                holds.Retain("the unload did not finish");
            // Anything still held is unconfirmed: detached, so it stays open until the game exits.
            holds.DetachAll();
            registration.Undo();
        }
    }

    private void UnloadOnFramework()
    {
        baseline.Unload();
        session.Settle();
    }

    /// <summary>The command handler: the step waits for the next framework update.</summary>
    private void OnCommand(string command, string arguments)
    {
        if (shutDown)
            return;
        var step = WeaponProbeCommand.TryParse(arguments, out _, out _);
        if (step == WeaponProbeStep.None)
        {
            log(LogPrefix + $"unknown step; use {WeaponProbeCommand.Usage}.");
            return;
        }
        string? refused = null;
        lock (gate)
        {
            if (pendingStep is null)
            {
                // A spawn takes the local saved-look gate when it is queued, before anything runs.
                refused = step == WeaponProbeStep.Spawn ? admission.TryEnter(LocalLookWork.Probe) : null;
                if (refused is null)
                {
                    pendingStep = arguments.Trim();
                    return;
                }
            }
        }
        log(LogPrefix + (refused is null
            ? "refused: a step is already waiting for the next update."
            : $"spawn refused: {refused}. Nothing was created."));
    }

    /// <summary>Game thread: one console step.</summary>
    private void Step(string text)
    {
        switch (WeaponProbeCommand.TryParse(text, out var label, out var mode))
        {
            case WeaponProbeStep.Status:
                Status();
                return;
            case WeaponProbeStep.Remove:
                baseline.Remove();
                session.Settle();
                return;
            case WeaponProbeStep.Spawn:
                Request(label, mode);
                return;
        }
    }

    /// <summary>Game thread: memory only, no plugin is called.</summary>
    private void Status()
    {
        bool waiting;
        lock (gate)
            waiting = preparing is { IsCompleted: false } || prepared is not null;
        log(baseline.Status() + $" Probe: {(baseline.LiveCount == 0 ? "no actor" : $"one actor, {spawned?.Mode.ToString() ?? "mode unknown"}")}" +
            $"{(waiting ? ", a spawn is being prepared" : string.Empty)}; holds {holds.Active} active, {holds.Retained} retained; " +
            $"reverted Glamourer states and residue as in the status above.");
    }

    /// <summary>Game thread: the refusals, then one framework read, then the preparation off the framework thread.</summary>
    private void Request(string label, WeaponProbeMode mode)
    {
        lock (gate)
        {
            if (preparing is { IsCompleted: false } || prepared is not null)
            {
                log(LogPrefix + "spawn refused: a spawn is already being prepared.");
                return;
            }
            if (checking is { IsCompleted: false })
            {
                log(LogPrefix + "spawn refused: the stored data of the last spawn is still being checked.");
                return;
            }
        }
        if (Refusal() is { } refused)
        {
            log(LogPrefix + $"spawn refused: {refused}. Nothing was created.");
            return;
        }
        if (ReadNow() is not { } read)
        {
            log(LogPrefix + "spawn refused: the versions or the player's resources could not be read. Nothing was created.");
            return;
        }
        var token = stopping.Token;
        lock (gate)
            preparing = Task.Run(() => PrepareAsync(label, mode, read, token), token);
    }

    /// <summary>
    /// Why a spawn is refused now, or null (game thread). The connection,
    /// shared-human and creature checks are <see cref="SceneExit"/>'s too.
    /// </summary>
    private string? Refusal()
    {
        if (shutDown)
            return "the plugin is unloading";
        if (loadRefusal is not null)
            return loadRefusal;
        // Checked again here, so at the spawn itself (Begin): the gate taken when the spawn was queued must still be the probe's.
        if (!admission.IsHeldBy(LocalLookWork.Probe))
            return "the local saved-look gate is not held by this spawn";
        if (baseline.LiveCount != 0)
            return "an actor already exists; remove it first";
        if (holds.Active + holds.Retained > 0)
            return $"{holds.Active + holds.Retained} hold(s) are active or retained after an unconfirmed cleanup; no probe spawn until unload";
        if (baseline.Stop is not null)
            return "an earlier step stopped; nothing is retried until unload";
        return SceneExit();
    }

    /// <summary>
    /// The baseline's scene rule (game thread): the game-state checks, then
    /// not signed in or connected, then no shared human and no creature actor.
    /// Total.
    /// </summary>
    private string? SceneExit()
    {
        try
        {
            if (gameStateExit() is { } exit)
                return exit;
            if (ConnectionRefusal() is { } connected)
                return connected;
            if (sharedBusy())
                return "a shared human is shown or being prepared, or its files are held";
            if (creaturePlaces() != 0)
                return "a creature actor exists";
            return null;
        }
        catch (Exception exception)
        {
            return $"the scene could not be read ({exception.GetType().Name})";
        }
    }

    /// <summary>Signed in or connected (or unknown): the probe runs offline only.</summary>
    private string? ConnectionRefusal()
    {
        if (connection?.State is not { } state)
            return "the connection state cannot be read";
        if (state() is not (ServerConnectionState.Disabled or ServerConnectionState.NotConfigured))
            return "RSC is signed in or connected (or connecting); the probe runs offline only";
        if (connection.Self() is not null)
            return "RSC is signed in; the probe runs offline only";
        return null;
    }

    private async Task PrepareAsync(string label, WeaponProbeMode mode, HumanCatalogueSpawnRead read, CancellationToken cancellationToken)
    {
        HumanCatalogueSpawnReady? ready = null;
        try
        {
            string? refusal;
            (ready, refusal) = await HumanCatalogueSpawnPreparation.PrepareAsync(label, false, store(), read, cancellationToken).ConfigureAwait(false);
            if (ready is null)
            {
                Say($"spawn refused: {refusal}. Nothing was created.");
                return;
            }
            var entry = ready.Entry;
            var stateHash = HumanCatalogueEntry.HashOf(entry.GlamourerState);
            var referenceHash = HumanCatalogueEntry.HashOf(entry.GlamourerReference);
            Say($"saved look {entry.ShortId}: stored state {stateHash[..8]}, stored reference {referenceHash[..8]}; " +
                $"each equals the hash recorded in its entry: {YesNo(stateHash == entry.GlamourerStateHash)}, {YesNo(referenceHash == entry.GlamourerReferenceHash)}.");
            if (stateHash != entry.GlamourerStateHash || referenceHash != entry.GlamourerReferenceHash)
            {
                Say("spawn refused: the stored data does not equal its recorded hashes. Nothing was created.");
                return;
            }
            WeaponVisibilityCopy? copy = null;
            if (mode == WeaponProbeMode.Saved)
            {
                Say("mode Saved: the stored state and reference are applied unchanged.");
            }
            else
            {
                copy = WeaponVisibilityEdit.Edit(entry.GlamourerState, entry.GlamourerReference, mode == WeaponProbeMode.Shown, out var editRefusal);
                if (copy is null)
                {
                    Say($"spawn refused: M1a: {editRefusal}. Nothing was created.");
                    return;
                }
                Say($"mode {mode}: M1a self-check passed: nothing outside Equipment.Weapon differs; Equipment.Weapon changed: " +
                    $"{YesNo(copy.StateChanged)} in the state, {YesNo(copy.ReferenceChanged)} in the reference; " +
                    $"{copy.DecompressedBytes} decompressed byte(s). The copy is in memory only.");
            }
            lock (gate)
            {
                if (!shutDown && !cancellationToken.IsCancellationRequested)
                {
                    prepared = new Prepared(ready, label, mode, copy, stateHash, referenceHash);
                    ready = null;
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            Say("spawn cancelled before anything was created.");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Log only the exception type. Messages may expose local paths.
            Say($"spawn preparation failed ({exception.GetType().Name}); nothing was created.");
        }
        finally
        {
            ready?.Abandon();
        }
    }

    /// <summary>Game thread: the refusals again, then the holds are taken and the baseline spawns with the plan.</summary>
    private void Begin(Prepared next)
    {
        var ready = next.Ready;
        if (Refusal() is { } refused)
        {
            ready.Abandon();
            log(LogPrefix + $"spawn refused: {refused}. Nothing was created.");
            return;
        }
        var entry = ready.Entry;
        var profile = HumanCatalogueSpawnPreparation.ProfilePayload(entry, false, out var profileRefusal);
        if (profileRefusal is not null)
        {
            ready.Abandon();
            log(LogPrefix + $"spawn refused: {profileRefusal}. Nothing was created.");
            return;
        }
        // The visibility edit replaces only the Glamourer payload: the same flags (0x06), the copy's state and its edited reference.
        var payload = next.Copy is { } copy
            ? new HumanGlamourerPayload(copy.State, HumanActorGlamourerStage.EquipmentAndCustomization, copy.Reference)
            : new HumanGlamourerPayload(entry.GlamourerState, HumanActorGlamourerStage.EquipmentAndCustomization, entry.GlamourerReference);
        var plan = new HumanActorSpawnPlan(entry.Race, entry.Tribe, entry.Sex, entry.BodyType, ready.PhaseOneRequired,
            address => HumanCatalogueSkeletonSummary.BaseMismatch(entry.SkeletonSummary, ActorSkeleton(address)),
            address => HumanCatalogueSkeletonSummary.Mismatch(entry.SkeletonSummary, ActorSkeleton(address)),
            payload, ready.Deformer, TestScale: false, new HumanCatalogueDeformerRecheck(entry, ReadNow, stopping.Token), HumanSkeletonNative.HumanDrawObject,
            profile,
            SkeletonDiagnostic: halted => HumanSkeletonDiagnostic.Collect(halted, entry.SkeletonSummary, new HumanSkeletonDiagnosticRead(backend, penumbraIpc)),
            NonBaseSkeletonDifference: address => HumanCatalogueSkeletonSummary.NonBaseOnly(entry.SkeletonSummary, ActorSkeleton(address)));
        var counts = entry.Counts;
        log(LogPrefix + $"spawning saved look {entry.ShortId}, mode {next.Mode}: versions as recorded; {ready.Holds.Count} stored file(s) held and verified; " +
            $"package {ready.Package.Redirects} redirect(s), {ready.Package.Swaps} swap(s); skeleton group " +
            (entry.Skeleton is { } group ? $"c{group.RaceCode:D4} ({group.Members.Count}, deformer {(group.Deformer ? "yes" : "no")})" : "none") +
            $"; deformer {(ready.Deformer ? "equal to the player's current one" : "none, on the entry or the player")}; " +
            $"by role: skeleton {counts.Skeleton}, physics {counts.Physics}, deformer {counts.Deformer}, other {counts.Other}; " +
            $"Customize+ {(profile is not null ? $"entry profile, {profile.Description}" : "detach only")}.");
        // The final check, at the spawn itself.
        if (!admission.IsHeldBy(LocalLookWork.Probe))
        {
            ready.Abandon();
            log(LogPrefix + "spawn refused: the local saved-look gate is not held by this spawn. Nothing was created.");
            return;
        }
        spawned = next;
        session.Start(ready, plan);
    }

    /// <summary>
    /// Every stage and baseline line, then, right after the Glamourer
    /// stage's readback line of an entry apply, the probe's own line on the
    /// weapon setting. It is derived from the readback's equality with the
    /// reference the stage compared, never from the screen.
    /// </summary>
    private void StageLog(string line)
    {
        log(line);
        if (spawned is not { } current || !line.StartsWith(LogPrefix + "glamourer: API ", StringComparison.Ordinal) ||
            !line.Contains("readback equal to the stored reference in every applied field", StringComparison.Ordinal))
            return;
        log(LogPrefix + WeaponLine(current));
    }

    /// <summary>The probe's line after the readback line (no data, only the weapon setting's booleans).</summary>
    internal static string WeaponLine(WeaponProbeMode mode, (bool? Show, bool Apply)? stored, bool referenceChanged)
    {
        if (mode != WeaponProbeMode.Saved)
            return $"Glamourer reports Show {(mode == WeaponProbeMode.Shown ? "true" : "false")} for Equipment.Weapon (the readback equals the reference in it); " +
                "this is not a visual check. " + (referenceChanged
                    ? "The stored reference in the line above was the edited copy, with only Equipment.Weapon changed."
                    : "The stored reference in the line above was the edited copy; its Equipment.Weapon already held this value, so the edit changed nothing in it.");
        if (stored is not { } weapon)
            return "the stored reference's Equipment.Weapon could not be read, so Glamourer's Show is not reported; this is not a visual check.";
        if (!weapon.Apply)
            return "the saved look does not apply Equipment.Weapon, so Glamourer's Show was not compared; this is not a visual check.";
        if (weapon.Show is not { } show)
            return "the saved look's Equipment.Weapon has no Show value, so Glamourer's Show is not reported; this is not a visual check.";
        return $"Glamourer reports Show {(show ? "true" : "false")} for Equipment.Weapon, as saved (the readback equals the reference in it); " +
            "this is not a visual check.";
    }

    private static string WeaponLine(Prepared current) =>
        WeaponLine(current.Mode, current.Mode == WeaponProbeMode.Saved ? WeaponVisibilityEdit.StoredWeapon(current.Ready.Entry.GlamourerReference) : null,
            current.Copy?.ReferenceChanged == true);

    /// <summary>Game thread: the actor is gone and the session settled; the stored data is read again off the framework thread.</summary>
    private void AfterRemoval(Prepared done)
    {
        var token = stopping.Token;
        lock (gate)
            checking = Task.Run(() => CheckStored(done, token), token);
    }

    /// <summary>The saved look found again by its label, read only, and its stored state and reference compared with the hashes read before the spawn.</summary>
    private void CheckStored(Prepared done, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = store().FindEntry(done.Label, out var refusal);
            if (entry is null)
            {
                Say($"after the removal: the saved look could not be read again ({refusal}); stored data unchanged: no.");
                return;
            }
            var stateHash = HumanCatalogueEntry.HashOf(entry.GlamourerState);
            var referenceHash = HumanCatalogueEntry.HashOf(entry.GlamourerReference);
            var same = entry.EntryId == done.Ready.Entry.EntryId && stateHash == done.StateHash && referenceHash == done.ReferenceHash &&
                entry.GlamourerStateHash == done.StateHash && entry.GlamourerReferenceHash == done.ReferenceHash;
            Say($"after the removal: saved look {entry.ShortId}: stored state {stateHash[..8]}, stored reference {referenceHash[..8]}; " +
                $"stored data unchanged: {YesNo(same)}.");
        }
        catch (OperationCanceledException)
        {
            Say("after the removal: the stored data check was cancelled.");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Say($"after the removal: the stored data check failed ({exception.GetType().Name}); stored data unchanged: not confirmed.");
        }
    }

    /// <summary>The versions, the mod root and the player's resolved resources now (game thread); null when they could not be read.</summary>
    private HumanCatalogueSpawnRead? ReadNow()
    {
        try
        {
            var player = backend.LocalPlayer;
            var index = player == 0 ? -1 : backend.ReadFacts(player).GlobalIndex;
            return new HumanCatalogueSpawnRead(versions(), index < 0 ? null : penumbraIpc.ModDirectory(), index < 0 ? null : penumbraIpc.ResourcePaths(index));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>The Penumbra stage's package source: the session's current spawn.</summary>
    private (HumanActorPenumbraPackage? Package, string? Meta, string? Refusal) CurrentPackage() => session.CurrentPackage();

    /// <summary>The actor's skeleton summary as the capture stored the player's.</summary>
    private static IReadOnlyList<string> ActorSkeleton(nint address) =>
        HumanCatalogueSkeletonSummary.Normalize(HumanSkeletonNative.SkeletonSummary(address, "actor"), "actor");

    /// <summary>Any plugin load or unload moves the generation; nothing else happens here.</summary>
    private void OnActivePluginsChanged(IActivePluginsChangedEventArgs args) => Interlocked.Increment(ref generation);

    private static string YesNo(bool value) => value ? "yes" : "no";

    /// <summary>Logs a line unless unloading has begun.</summary>
    private void Say(string line)
    {
        if (!shutDown)
            log(LogPrefix + line);
    }
}
#endif
