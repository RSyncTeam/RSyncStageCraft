namespace RSyncStageCraft.Core.Storage;

/// <summary>
/// What <see cref="StoragePreferenceCoordinator"/>
/// needs from its load. The plugin's storage run implements it; the focused
/// regressions drive the same coordinator with a host of their own.
/// </summary>
public interface IStoragePreferenceHost
{
    StorageLayout Layout { get; }

    IStorageLocks Locks { get; }

    /// <summary>The committed location of this load's session; null when there is none or it cannot be read.</summary>
    StorageCommitRecord? Commit { get; }

    /// <summary>Whether foreground work is in or waiting for the gate (not an idle moment).</summary>
    bool ForegroundActive { get; }

    /// <summary>One top-level storage operation; null while a data root switch holds the latch (the step is retried).</summary>
    IDisposable? EnterOperation();

    /// <summary>
    /// The folder step for <paramref name="on"/>: <paramref name="stillCurrent"/>
    /// is called under the record lock before anything is changed. Busy when
    /// the record lock is held elsewhere, Superseded when the token is no
    /// longer current (nothing changed).
    /// </summary>
    StoragePreferenceStep ApplyFolders(bool on, bool logRepeatedNotes, Func<bool> stillCurrent);

    /// <summary>
    /// Shows <paramref name="text"/> as the storage status line (null clears
    /// it), only when <paramref name="onlyIf"/> (given the line shown now)
    /// allows it.
    /// </summary>
    void Show(string? text, Func<string?, bool>? onlyIf = null);

    /// <summary>A value was committed (the best-effort configuration mirror is written).</summary>
    void Saved();

    /// <summary>A Problem line for the game log (a delegate call, C2).</summary>
    void Problem(string line);
}

/// <summary>
/// A single preference coordinator handles cases where a
/// load commits and applies the compression preference. Every change is
/// queued on one latest-choice runner, off the framework thread:
/// <list type="bullet">
/// <item>an explicit choice (<see cref="Choose"/>) is committed to the authority, then applied;</item>
/// <item>"Decompress stored files" (<see cref="Decompress"/>) commits Off (or
/// takes the Off already committed), applies it, then records the request
/// bound to that exact Off token, so an older request never lands after a newer On;</item>
/// <item>a committed token this load did not apply yet (one read at load, or
/// a peer's commit seen by <see cref="Refresh"/>) is applied again: the folder
/// step and the state step are idempotent, so an application that a crash,
/// an unload or another game process left unfinished is resumed by whichever
/// load sees the token next.</item>
/// </list>
/// Each step checks the exact token under the record lock it already takes;
/// a superseded step changes nothing and is never reported as applied.
/// </summary>
public sealed class StoragePreferenceCoordinator
{
    public const string Saving = "Compression setting: saving…";
    public const string Applying = "Compression setting: saved; applying…";
    public const string LockWait = "Compression setting: waiting for another game process.";
    public const string SwitchWait = "Compression setting: waiting for the data root change to finish.";
    public const string RecordsUnreachable = "Compression setting: the storage records could not be reached; it is retried when RSC is idle.";
    public const string NoLocationRecord = "Stored-file work does not run: the storage location record could not be read.";
    public const string OnDone = "New files are compressed from now on.";
    public const string OffDone = "New files are no longer compressed. Nothing was decompressed.";
    public const string DecompressQueued = "Decompression: turning off \"Compress RSC files\" first…";
    public const string DecompressDone = "\"Compress RSC files\" was turned off; stored files are decompressed when RSC is idle.";
    public const string DecompressSuperseded = "Nothing was decompressed: " + StorageWork.Superseded + ".";
    public const string DecompressNotSaved =
        "Nothing was decompressed: \"Compress RSC files\" could not be turned off first";
    // A token check that could not read the setting is retried; only a different readable token supersedes.
    public const string Unconfirmed =
        "Compression setting: it could not be read back to confirm it is still current; it is retried when RSC is idle.";
    // A decompression is bound to the folder and session the owner confirmed it for.
    public const string DecompressScopeChanged =
        "\"Compress RSC files\" was turned off, but nothing was decompressed: the data root changed after the confirmation. Confirm it again there.";
    // An unload after the Off but before the request was recorded (the Off itself stays saved).
    public const string DecompressNotRecorded =
        "RSC storage: the confirmed decompression was not recorded before unload; nothing was decompressed. Confirm it again.";

    private readonly IStoragePreferenceHost host;
    private readonly CancellationToken stopping;
    private readonly Func<TimeSpan, CancellationToken, Task> delay;
    private readonly Func<DateTime> now;
    private readonly object sync = new();
    // Orders a commit against a newer choice's commit (and the Off a decompression takes) in this load.
    private readonly object commitGate = new();
    private StorageLatestChoice<StoragePreferenceRequest>? queue;
    // The last committed token this load queued for application (its own commit, the load's, or a peer's seen by Refresh), and
    // a count of those assignments, so a Refresh whose read began before a commit never queues the older token after it.
    private StoragePreferenceToken? queued;
    private long generation;
    // The request id of a confirmed decompression not yet ended (recorded, refused or superseded).
    private long? openDecompression;

    public StoragePreferenceCoordinator(IStoragePreferenceHost host, StoragePreferenceCache cache, CancellationToken stopping,
        Func<TimeSpan, CancellationToken, Task>? delay = null, Func<DateTime>? now = null)
    {
        this.host = host ?? throw new ArgumentNullException(nameof(host));
        Cache = cache ?? throw new ArgumentNullException(nameof(cache));
        this.stopping = stopping;
        this.delay = delay ?? Task.Delay;
        this.now = now ?? (() => DateTime.UnixEpoch.AddMilliseconds(Environment.TickCount64));
    }

    /// <summary>This load's preference cache and pending choice.</summary>
    public StoragePreferenceCache Cache { get; }

    /// <summary>The task applying queued changes now (unload waits for it), or null.</summary>
    public Task? Running => Volatile.Read(ref queue)?.Running;

    /// <summary>
    /// Test seam: called with a point name at each step of an application
    /// (and passed to the authority's own commit); a throw stops the
    /// application there, as a crash or an unload would.
    /// </summary>
    public Action<string>? Checkpoint { get; set; }

    /// <summary>
    /// Replaces the read the token checks make
    /// (<see cref="StoragePreferences.Current"/>), so a read that fails for a
    /// while can be simulated. Null in production.
    /// </summary>
    internal Func<StorageLayout, StoragePreferenceState>? ReadOverride { get; set; }

    /// <summary>
    /// The owner's explicit choice: pending until committed, then applied. Returns at once.
    /// Its pending line is shown before its task can start,
    /// so a fast ending is never overwritten by it.: it carries its own
    /// request id, so an older request never settles it.
    /// </summary>
    public void Choose(bool on)
    {
        host.Show(Saving);
        lock (sync)
        {
            var id = Cache.Choose(on);
            openDecompression = null;
            Queue().Set(new StoragePreferenceRequest(on, null, StoragePreferenceOrigin.Explicit, FoldersDone: false, Decompress: false, Announce: true)
                { Id = id });
        }
    }

    /// <summary>
    /// "Decompress stored files", after the
    /// owner's confirmation. Returns at once: Off is committed (or the Off
    /// already committed is taken), applied, and the request recorded with
    /// that token, all off the framework thread. Its status line says how it ended.
    /// <paramref name="confirmed"/> is the location the
    /// owner confirmed it for; after a data root switch the Off is still
    /// applied, but no request is recorded in the new location.
    /// </summary>
    public void Decompress(StorageCommitRecord? confirmed)
    {
        host.Show(DecompressQueued);
        lock (sync)
        {
            var id = Cache.Choose(false);
            openDecompression = id;
            Queue().Set(new StoragePreferenceRequest(false, null, StoragePreferenceOrigin.Explicit, FoldersDone: false, Decompress: true, Announce: true)
                { Id = id, Scope = confirmed });
        }
    }

    /// <summary>
    /// At unload: the one Problem line to log, or null. A choice still pending
    /// was not saved (the cache's line); a confirmed decompression
    /// whose request was not recorded says so, without claiming that an Off
    /// already committed was not saved.
    /// </summary>
    public string? AtUnload()
    {
        var unsaved = Cache.AtUnload();
        bool open;
        lock (sync)
        {
            open = openDecompression is not null;
            openDecompression = null;
        }
        if (!open)
            return unsaved;
        return unsaved is null ? DecompressNotRecorded : unsaved + " " + DecompressNotRecorded;
    }

    /// <summary>
    /// After the load's own folder step, the load's
    /// token is applied in full (the state step too), whether or not this
    /// load published it, so an application a crash or an unload left
    /// unfinished is completed. The steps write nothing that is already so.
    /// <paramref name="published"/>: the load itself adopted or migrated the
    /// value, and its result line is shown as before.
    /// </summary>
    public void ApplyLoaded(StoragePreferenceState state, StoragePreferenceStep folders, bool published)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (state.Token is not { } token || folders == StoragePreferenceStep.Superseded)
            return;
        lock (sync)
        {
            queued = token;
            generation++;
            Queue().Set(new StoragePreferenceRequest(state.On, token, state.Origin, FoldersDone: folders == StoragePreferenceStep.Applied, Decompress: false,
                Announce: published));
        }
    }

    /// <summary>
    /// One bounded read of the authority (the worker's admission check and
    /// the Storage section's view). A committed token
    /// this load has not queued yet, with no choice of its own pending, is
    /// applied: a peer's commit whose own process never finished applying it
    /// does not depend on that process returning.
    /// </summary>
    public StoragePreferenceState Refresh()
    {
        long seen;
        lock (sync)
            seen = generation;
        var state = Cache.Refresh();
        if (state.Token is { } token)
        {
            lock (sync)
            {
                if (generation == seen && queued != token && Cache.Pending is null && !stopping.IsCancellationRequested)
                {
                    queued = token;
                    generation++;
                    Queue().Set(new StoragePreferenceRequest(state.On, token, state.Origin, FoldersDone: false, Decompress: false, Announce: false));
                }
            }
        }
        return state;
    }

    private StorageLatestChoice<StoragePreferenceRequest> Queue() =>
        LazyInitializer.EnsureInitialized(ref queue, () => new StorageLatestChoice<StoragePreferenceRequest>(ApplyAsync, stopping,
            exception => host.Problem($"RSC storage: the compression setting could not be applied ({exception.GetType().Name}).")))!;

    private void Point(string name) => Checkpoint?.Invoke(name);

    /// <summary>The authority as it reads now (no lock taken): the token checks' one read.</summary>
    private StoragePreferenceState ReadAuthority()
    {
        var read = ReadOverride;
        return read is null ? StoragePreferences.Current(host.Layout) : read(host.Layout);
    }

    /// <summary>The same data root and session the owner confirmed (an absent confirmation never matches).</summary>
    internal static bool SameScope(StorageCommitRecord location, StorageCommitRecord? confirmed) =>
        confirmed is not null && string.Equals(location.CatalogueId, confirmed.CatalogueId, StringComparison.Ordinal) &&
        location.Generation == confirmed.Generation && StorageLayout.SameRoot(location.Root, confirmed.Root);

    /// <summary>
    /// A superseded application ends without a status of success, and its own
    /// waiting line is removed so it does not stand beside the newer choice.
    /// </summary>
    private void EndSuperseded() =>
        host.Show(null, shown => shown is Applying or LockWait or SwitchWait or RecordsUnreachable or Unconfirmed);

    private static string Sentence(string refusal) =>
        char.ToUpperInvariant(refusal[0]) + refusal[1..] + (refusal.EndsWith('.') ? string.Empty : ".");

    private async Task ApplyAsync(StoragePreferenceRequest request, Func<bool> superseded, CancellationToken cancellationToken)
    {
        // The change is the folder attribute and the location's state (and, for a decompression, its request); each part
        // is applied once, and the change stays pending while a part finds the record lock held by another game process.
        var on = request.On;
        var token = request.Token;
        var origin = request.Origin;
        var decompress = request.Decompress;
        var foldersApplied = request.FoldersDone;
        var stateDone = false;
        var requested = !decompress;
        var attempts = 0;
        string? cause = null;
        string? shown = null;
        string? loggedFailure = null;
        var ended = false;
        var scopeChanged = false;
        // Every way a newer choice ends this one (a check before a step, a stale token at a step, or the
        // retry loop itself) ends it the same way, after the loop: its waiting lines go, and a decompression says it did not happen.
        bool Stop()
        {
            ended = true;
            return true;
        }
        var outcome = await StorageSettingRetry.RunAsync(() =>
        {
            if (token is null)
            {
                // The explicit choice is committed first, under the record lock only (it touches no data root). Under
                // the commit gate a newer choice made meanwhile is seen, so an older choice is never committed after it.
                StoragePreferenceCommit? commit = null;
                StoragePreferenceState? committed = null;
                lock (commitGate)
                {
                    if (superseded())
                        return Stop();
                    // A decompression takes an Off already committed as it is (its token, read now).
                    if (decompress && Cache.Refresh() is { Available: true, Token.Value: StorageCompressionValue.Off } already)
                    {
                        committed = already;
                    }
                    else
                    {
                        Point("apply:commit");
                        commit = StoragePreferences.Choose(host.Layout, host.Locks, on, Checkpoint);
                        if (commit.Kind == StoragePreferenceCommitKind.Committed)
                            committed = commit.State!;
                    }
                    if (committed is not null)
                    {
                        // Queued before the choice is settled, so Refresh never queues this load's own commit a second time.
                        lock (sync)
                        {
                            queued = committed.Token;
                            generation++;
                        }
                    }
                }
                if (committed is null)
                {
                    if (commit!.Kind == StoragePreferenceCommitKind.Busy)
                    {
                        // "Not saved yet: waiting for another game process" is the Storage section's own line for it.
                        cause = null;
                        Cache.Wait(request.Id);
                        return false;
                    }
                    // Refused: clearly reported, never claimed as saved or applied.
                    Cache.Settled(request.Id);
                    // A refusal only the owner can repair by hand keeps the by-hand instruction shown.
                    if (commit.Repair == StoragePreferenceRepair.ByHand)
                        Cache.RefusedByHand(commit.Refusal!);
                    Cache.Refresh();
                    host.Show(decompress ? DecompressNotSaved + ": " + commit.Refusal + "." : Sentence(commit.Refusal!));
                    return true;
                }
                token = committed.Token;
                origin = committed.Origin;
                Cache.Set(committed);
                Cache.Settled(request.Id);
                if (commit is not null)
                    host.Saved();
                host.Show(Applying);
                Point("apply:committed");
            }
            // A newer choice made meanwhile is applied next instead (what is committed stays committed); nothing more is done here.
            if (superseded())
                return Stop();
            // Each attempt is one top-level storage operation, so it works in one data
            // root. While a switch holds the latch it only checks, and is retried like a held lock.
            using var operation = host.EnterOperation();
            if (operation is null)
            {
                cause = SwitchWait;
                return false;
            }
            cause = LockWait;
            // Each step re-checks the exact token under the record lock it already takes.
            var applying = token!.Value;
            bool StillCurrent() => ReadAuthority().Token is { } current && current == applying;
            // A step that changed nothing because its check did not read the token ends this application only
            // when the setting now reads a different token; a read that failed (nothing readable) is retried, not abandoned.
            bool NotCurrent()
            {
                if (ReadAuthority().Token is { } current && current != applying)
                    return Stop();
                cause = Unconfirmed;
                return false;
            }
            if (!foldersApplied)
            {
                var folders = host.ApplyFolders(on, attempts++ == 0, StillCurrent);
                if (folders == StoragePreferenceStep.Busy)
                    return false;
                if (folders == StoragePreferenceStep.Superseded)
                    return NotCurrent();
                foldersApplied = true;
                Point("apply:folders");
            }
            if (host.Commit is not { } location)
            {
                // The reason no stored-file work runs stays shown; only a waiting line of this change is replaced by it.
                if (shown is not null || decompress)
                    host.Show(NoLocationRecord);
                return true;
            }
            try
            {
                if (!stateDone)
                {
                    // A migrated On never confirms the existing files, so the legacy notice still asks.
                    var recorded = StorageWork.SettingChanged(host.Layout, host.Locks, location, on, StillCurrent,
                        confirms: origin != StoragePreferenceOrigin.Migrated);
                    if (recorded == StorageCompressionStates.Busy)
                        return false;
                    if (recorded == StorageWork.Superseded)
                        return NotCurrent();
                    stateDone = true;
                    Point("apply:state");
                    if (recorded is not null)
                    {
                        host.Show(Sentence(recorded));
                        return true;
                    }
                    if (!decompress && request.Announce)
                        host.Show(on ? OnDone : OffDone);
                    else if (!decompress && shown is not null)
                        host.Show(null, line => line == shown);
                }
                // Checked in each attempt, inside its operation (a switch cannot complete meanwhile), just before
                // the request. After a switch the Off is still applied (the setting is the same for every location), but the
                // request is not recorded; a refusal the state step showed is left as it is.
                if (!requested && !SameScope(location, request.Scope))
                {
                    requested = true;
                    scopeChanged = true;
                }
                if (!requested)
                {
                    if (superseded())
                        return Stop();
                    // The request is recorded only while the Off it follows is still the authority's.
                    var recorded = StorageWork.RequestDecompression(host.Layout, host.Locks, location, StillCurrent);
                    if (recorded == StorageCompressionStates.Busy)
                        return false;
                    if (recorded == StorageWork.Superseded)
                        return NotCurrent();
                    requested = true;
                    host.Show(recorded is null ? DecompressDone : Sentence(recorded));
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Retried like a held lock, under its own status line; the type only (a message may name a path), logged when it changes.
                cause = RecordsUnreachable;
                if (loggedFailure != exception.GetType().Name)
                {
                    loggedFailure = exception.GetType().Name;
                    host.Problem($"RSC storage: the compression setting is retried ({loggedFailure}).");
                }
                return false;
            }
            return true;
        }, superseded, () => host.ForegroundActive, () =>
        {
            // Shown once per cause, so a later message (another action's result) is not overwritten while this one waits.
            if (cause is null || cause == shown)
                return;
            shown = cause;
            host.Show(cause);
        }, delay, now, cancellationToken).ConfigureAwait(false);
        if (ended || outcome == StorageSettingOutcome.Superseded)
        {
            if (decompress)
                host.Show(DecompressSuperseded);
            else
                EndSuperseded();
        }
        else if (scopeChanged && outcome == StorageSettingOutcome.Applied)
        {
            host.Show(DecompressScopeChanged);
        }
        // A decompression that ended (recorded, refused, superseded or moved) is no longer open; an
        // unload that stopped it before it ended leaves it open, and AtUnload says once that it was not recorded.
        if (decompress && outcome != StorageSettingOutcome.Stopped)
        {
            lock (sync)
            {
                if (openDecompression == request.Id)
                    openDecompression = null;
            }
        }
    }
}

/// <summary>
/// One queued change. <see cref="Token"/> null: an explicit choice of
/// <see cref="On"/>, committed first. Otherwise a committed token applied as
/// it is. <see cref="Decompress"/>: the request recorded after Off.
/// <see cref="Announce"/>: its result line is shown (an explicit choice, a
/// decompression, a value the load itself published); a resumed or peer
/// application completes silently. <see cref="Id"/> is an
/// explicit choice's own request id, and <see cref="Scope"/> the
/// location a decompression was confirmed for.
/// </summary>
public readonly record struct StoragePreferenceRequest(bool On, StoragePreferenceToken? Token, StoragePreferenceOrigin Origin, bool FoldersDone,
    bool Decompress, bool Announce)
{
    public long Id { get; init; }

    public StorageCommitRecord? Scope { get; init; }
}
