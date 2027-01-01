using System.Security.Cryptography;
using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Storage;

namespace RSyncStageCraft.Tests;

/// <summary>
/// Root coordination between two installations, the
/// activity gate, the slot protocol, the background worker's transition
/// table, a STOP kept by location, retention failing closed, held files
/// skipped, the legacy mirror and pass withdrawal, the migration refusal, and
/// the 256 MiB cases. A fake <see cref="IFileCompression"/> over real files
/// (no native call), fake slots, and the real record lock file.
/// </summary>
public sealed class StorageR6Tests : IDisposable
{
    private static readonly HumanCatalogueProcess GameA = new(4300, 638_000_000_000_000_011);
    private static readonly HumanCatalogueProcess GameB = new(4400, 638_000_000_000_000_012);
    private const long MiB = 1024 * 1024;

    private readonly string root = Path.Combine(Path.GetTempPath(), "rsc-r6-storage", Guid.NewGuid().ToString("N"));
    private readonly StorageLayout layout;
    private readonly FakeLease lease = new();
    private readonly FakeCompression compression = new();
    private readonly FakeSlots slots = new();
    private HumanCatalogueFixture? fixture;

    public StorageR6Tests()
    {
        layout = new StorageLayout(Path.Combine(root, "config"));
        Directory.CreateDirectory(layout.ConfigDirectory);
    }

    public void Dispose()
    {
        foreach (var folder in new[] { root, fixture?.Folder })
        {
            try
            {
                if (folder is not null)
                    Directory.Delete(folder, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    [Fact]
    public void TwoInstallationsNeverUseOneDataRootAndATakeOverNeedsTheExclusiveHold()
    {
        var shared = Path.Combine(root, "data-root");
        var (layoutA, rootsA, idA) = Installation("settings-a", shared);
        var (layoutB, rootsB, idB) = Installation("settings-b", shared);
        var notes = new List<string>();

        Assert.Null(StorageRootAccess.Claim(layoutA, rootsA, idA, shared, takeOver: false, "test", notes));
        var useA = StorageRootAccess.UseAtLoad(layoutA, rootsA, idA, shared, notes);
        Assert.NotNull(useA.Hold);
        Assert.True(useA.Owned);

        // B is refused, and offered the take-over; the take-over fails while A holds the root.
        var useB = StorageRootAccess.UseAtLoad(layoutB, rootsB, idB, shared, notes);
        Assert.Null(useB.Hold);
        Assert.Equal(StorageRootOffer.TakeOver, useB.Offer);
        Assert.Equal(StorageRootAccess.InUseByAnother, StorageRootAccess.Claim(layoutB, rootsB, idB, shared, takeOver: true, "take-over", notes));
        Assert.Equal(StorageReadStatus.Read, StorageRootAccess.ReadOwner(shared, out var owner));
        Assert.Equal(idA, owner);

        // A stops; the take-over succeeds; A is refused at its next load.
        useA.Hold!.Dispose();
        Assert.Null(StorageRootAccess.Claim(layoutB, rootsB, idB, shared, takeOver: true, "take-over", notes));
        var again = StorageRootAccess.UseAtLoad(layoutA, rootsA, idA, shared, notes);
        Assert.Null(again.Hold);
        Assert.Equal(StorageRootAccess.OwnedByAnother, again.Refusal);
        var nowB = StorageRootAccess.UseAtLoad(layoutB, rootsB, idB, shared, notes);
        Assert.True(nowB.Owned);
        nowB.Hold!.Dispose();
    }

    [Fact]
    public async Task TheGateGivesForegroundWorkPriorityAndQueuesItBehindOneFileWithoutBlocking()
    {
        var gate = new StorageActivityGate();
        using (var entered = gate.TryEnter())
        {
            Assert.NotNull(entered);
            // The worker never takes a file while foreground work is in the gate.
            Assert.Null(gate.TryTakeFile());
        }
        var turn = gate.TryTakeFile();
        Assert.NotNull(turn);
        // Foreground entry is tried and never blocks; the awaited entry waits only for that one file.
        Assert.Null(gate.TryEnter());
        var queued = gate.EnterAsync();
        Assert.False(queued.IsCompleted);
        turn!.Dispose();
        using var step = await queued.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, gate.Foreground);
        Assert.Null(gate.TryTakeFile());
    }

    [Fact]
    public void AStartingLoadTakesASlotThenPassesTheMaintenanceByteOrFailsClosedAfterThirtySeconds()
    {
        var clock = new DateTime(2026, 12, 4, 0, 0, 0, DateTimeKind.Utc);
        var waited = TimeSpan.Zero;
        void Wait(TimeSpan span)
        {
            waited += span;
            clock += span;
        }

        var taken = StorageSlotUse.Begin(slots, Wait, () => clock, out var refusal);
        Assert.NotNull(taken);
        Assert.Null(refusal);
        Assert.Equal(1, slots.MaintenanceTaken);
        Assert.False(slots.MaintenanceHeld);

        slots.Full = true;
        Assert.Null(StorageSlotUse.Begin(slots, Wait, () => clock, out refusal));
        Assert.Equal(StorageSlotUse.NoSlot, refusal);
        Assert.True(waited >= StorageSlotUse.Bound);

        // The worker of another process holds the maintenance byte: the slot is given back.
        slots.Full = false;
        slots.MaintenanceElsewhere = true;
        Assert.Null(StorageSlotUse.Begin(slots, Wait, () => clock, out refusal));
        Assert.Equal(StorageSlotUse.MaintenanceBusy, refusal);
        Assert.Equal(1, slots.SlotsReleased);
    }

    [Fact]
    public void TheSlotFileUsesByteRangeLocksOnWindowsAndRefusesSafelyWhereTheyAreUnsupported()
    {
        // FileStream.Lock and Unlock run on Windows only, behind an operating-system check.
        var clock = new DateTime(2026, 12, 5, 0, 0, 0, DateTimeKind.Utc);
        void Wait(TimeSpan span) => clock += span;

        // Unsupported, as on any operating system but Windows: nothing is locked or opened, other slots count as in use,
        // and a starting load fails closed at once, without polling.
        var refused = new FileStorageSlots(layout, lockingAllowed: false);
        Assert.False(refused.LockingSupported);
        Assert.Null(refused.TryTakeSlot());
        Assert.Null(refused.TryMaintenance());
        Assert.True(refused.OtherSlotsInUse(0));
        var before = clock;
        Assert.Null(StorageSlotUse.Begin(refused, Wait, () => clock, out var refusal));
        Assert.Equal(StorageSlotUse.Unsupported, refusal);
        Assert.Equal(before, clock);
        Assert.False(File.Exists(layout.SlotsPath));

        var real = new FileStorageSlots(layout);
        var other = new FileStorageSlots(layout);
        if (!OperatingSystem.IsWindows())
        {
            // The same refusal from the public constructor, so this test never passes vacuously elsewhere.
            Assert.False(real.LockingSupported);
            Assert.Null(real.TryTakeSlot());
            Assert.True(real.OtherSlotsInUse(0));
            return;
        }

        // Windows: real byte-range locks, one handle per hold.
        Assert.True(real.LockingSupported);
        using var first = StorageSlotUse.Begin(real, Wait, () => clock, out refusal);
        Assert.NotNull(first);
        Assert.Null(refusal);
        Assert.Equal(0, first!.Slot);
        var second = other.TryTakeSlot();
        Assert.NotNull(second);
        Assert.Equal(1, second!.Slot);
        Assert.True(real.OtherSlotsInUse(first.Slot));
        using (var maintenance = other.TryMaintenance())
        {
            Assert.NotNull(maintenance);
            Assert.Null(real.TryMaintenance());
        }
        second.Dispose();
        Assert.False(real.OtherSlotsInUse(first.Slot));
        using var again = real.TryMaintenance();
        Assert.NotNull(again);
    }

    [Fact]
    public void TheWorkerPausesWhileAnotherSlotIsHeldOrTheMaintenanceByteIsTaken()
    {
        var files = Prepare(2);
        slots.OthersInUse = true;
        var worker = Worker();
        Drain(worker);
        Assert.DoesNotContain(compression.Log, line => line.StartsWith("open-write", StringComparison.Ordinal));
        slots.OthersInUse = false;
        slots.MaintenanceElsewhere = true;
        Drain(worker);
        Assert.DoesNotContain(compression.Log, line => line.StartsWith("open-write", StringComparison.Ordinal));
        slots.MaintenanceElsewhere = false;
        Drain(worker);
        Assert.All(files, file => Assert.Contains(file, compression.Compressed));
    }

    private int Opens() => compression.Log.Count(line => line.StartsWith("open-", StringComparison.Ordinal));

    /// <summary>A new cache file in the same (RSC's) shard folder as <paramref name="beside"/>.</summary>
    private string SeedBeside(string beside) =>
        SeedFileIn(StorageCompressionFolders.ShardPrefix + Path.GetFileName(Path.GetDirectoryName(beside)!), userFolder: false);

    [Fact]
    public void AfterACleanRoundTheWorkerListsAndOpensNothingUntilSomethingChanges()
    {
        var files = Prepare(2);
        long changes = 0;
        var worker = Worker(changes: () => changes);
        Drain(worker);
        Assert.All(files, file => Assert.Contains(file, compression.Compressed));
        compression.Log.Clear();
        // Many idle polls: no listing round, so no file is opened.
        Drain(worker);
        Assert.Equal(0, Opens());

        // One commit: exactly one round, which includes the new file; then idle again.
        var added = SeedBeside(files[0]);
        changes++;
        Drain(worker);
        Assert.Contains(added, compression.Compressed);
        var afterOne = Opens();
        Assert.True(afterOne > 0);
        Drain(worker);
        Assert.Equal(afterOne, Opens());
    }

    [Fact]
    public void AChangeDuringARoundIsNotMarkedCoveredAndCausesOneMoreRound()
    {
        var files = Prepare(2);
        long changes = 0;
        var worker = Worker(changes: () => changes);
        // The round lists its files at its first step; a commit lands while it runs.
        worker.Step();
        var added = SeedBeside(files[0]);
        changes++;
        Drain(worker);
        // The round that was running did not cover the new file; the next round did.
        Assert.Contains(added, compression.Compressed);
        compression.Log.Clear();
        Drain(worker);
        Assert.Equal(0, Opens());
    }

    [Fact]
    public void SeveralCommitsMakeOneRoundAndAWorkerWithoutASignalBehavesAsBefore()
    {
        var files = Prepare(1);
        long changes = 0;
        var worker = Worker(changes: () => changes);
        Drain(worker);
        var first = SeedBeside(files[0]);
        var second = SeedBeside(files[0]);
        changes += 2;
        compression.Log.Clear();
        Drain(worker);
        Assert.Contains(first, compression.Compressed);
        Assert.Contains(second, compression.Compressed);
        // Each file is probed once by the one round that covered both commits (plus its own compression).
        Assert.Equal(1, compression.Log.Count(line => line == "open-read " + files[0]));

        // No change signal (an older composition): every idle step may start a round, as before C3.
        compression.Log.Clear();
        Drain(Worker());
        Assert.True(Opens() > 0);
    }

    [Fact]
    public void TheSafetyRoundRunsOnMonotonicTimeAndCheapPollsDoNotPostponeIt()
    {
        var files = Prepare(1);
        long now = 0;
        var worker = Worker(changes: () => 0, clock: () => now);
        Drain(worker);
        compression.Log.Clear();
        // Polls before the deadline never move it.
        for (var minute = 1; minute < 30; minute++)
        {
            now = minute * 60_000L;
            Drain(worker);
        }
        Assert.Equal(0, Opens());
        now = (long)StorageBackgroundWorker.SafetyRound.TotalMilliseconds;
        Drain(worker);
        Assert.True(Opens() > 0);
        Assert.Contains(files[0], compression.Compressed);
    }

    [Fact]
    public void TurningTheSettingOffAndOnAgainRunsARoundAndACheckStillRunsWhileClean()
    {
        var files = Prepare(1);
        var on = true;
        var worker = Worker(settingOn: () => on, changes: () => 0);
        Drain(worker);
        on = false;
        Drain(worker);
        compression.Log.Clear();
        on = true;
        Drain(worker);
        Assert.True(Opens() > 0);
        // A Check request runs although nothing changed.
        var checkedFiles = 0;
        worker.Checkpoint = (point, _) =>
        {
            if (point == "checked")
                checkedFiles++;
        };
        Assert.Null(StorageWork.RequestCheck(layout, Locks(), Commit()));
        Drain(worker);
        Assert.True(checkedFiles > 0);
        Assert.False(State().CheckRequested);
    }

    private static readonly StoragePreferenceState UnreadablePreference =
        StoragePreferenceState.Unavailable(StoragePreferences.UnreadableReason, StoragePreferenceRepair.Choose);

    private static StoragePreferenceState Preference(bool on) =>
        StoragePreferenceState.Of(new StoragePreferenceToken(new string('a', 32), 1, on ? StorageCompressionValue.On : StorageCompressionValue.Off),
            StoragePreferenceOrigin.Explicit);

    private static bool Transforms(string line) =>
        line.StartsWith("set-", StringComparison.Ordinal) || line.StartsWith("open-write", StringComparison.Ordinal);

    [Fact]
    public void AnUnavailablePreferenceKeepsAPendingDecompressionAndItsEntriesAndChangesNothingUntilAChoice()
    {
        var files = Prepare(2);
        Drain(Worker());
        Assert.All(files, file => Assert.Contains(file, compression.Compressed));
        StorageCompressionFolders.Apply(layout, false, compression, Locks(), isLocalFixed: _ => true, perLocation: true);
        Assert.Null(StorageWork.SettingChanged(layout, Locks(), Commit(), on: false));
        Assert.Null(StorageWork.RequestDecompression(layout, Locks(), Commit()));
        var before = File.ReadAllBytes(layout.CompressionStatePath);
        compression.Log.Clear();

        var current = UnreadablePreference;
        var worker = Worker(settingOn: () => false, preference: () => current);
        Drain(worker);

        // Zero transformation calls, no folder change, and the request (and its entries) kept exactly as recorded.
        Assert.DoesNotContain(compression.Log, Transforms);
        Assert.DoesNotContain(compression.Log, line => line.StartsWith("folder-", StringComparison.Ordinal));
        Assert.All(files, file => Assert.Contains(file, compression.Compressed));
        Assert.Equal(StorageWorkMode.Decompress, State().Wanted);
        Assert.Equal(before, File.ReadAllBytes(layout.CompressionStatePath));
        Assert.Equal("Stored-file work is paused: " + StoragePreferences.UnreadableReason + ".", worker.Progress);

        // Resumption: once a valid choice of Off is read, the next admission follows it, and the kept request runs.
        current = Preference(on: false);
        Drain(worker);
        Assert.All(files, file => Assert.DoesNotContain(file, compression.Compressed));
        Assert.Equal(StorageWorkMode.None, State().Wanted);
    }

    [Fact]
    public void AnUnavailablePreferenceAdmitsNoNewFileWhileTheFileInProgressFinishesAndRecordsOnce()
    {
        var files = Prepare(3);
        var current = Preference(on: true);
        var worker = Worker(preference: () => current);
        // The preference becomes unreadable while the first file's change runs: that file finishes at its safe boundary.
        worker.Checkpoint = (point, _) =>
        {
            if (point == "set")
                current = UnreadablePreference;
        };
        Drain(worker);

        Assert.Single(compression.Log, line => line.StartsWith("set-on ", StringComparison.Ordinal));
        var changed = compression.Log.Single(line => line.StartsWith("set-on ", StringComparison.Ordinal))["set-on ".Length..];
        Assert.Contains(changed, compression.Compressed);
        Assert.DoesNotContain(State().Entries, entry => entry.Open || entry.NeedsHash);
        // Only the file in progress was changed; no later file was admitted.
        Assert.True(files.Count(compression.Compressed.Contains) <= 1);
    }

    [Fact]
    public void AnOpenEntryThatNeedsATransformationStaysOpenWhilePausedAndItsInterruptCountDoesNotRise()
    {
        var files = Prepare(1);
        var target = Path.GetFileName(files[0]);
        var crashing = Worker();
        crashing.Checkpoint = (point, hash) =>
        {
            if (point == "set" && hash == target)
                throw new Crash();
        };
        Assert.Throws<Crash>(() => Drain(crashing));
        Assert.True(State().Entry(target)!.Open);
        Assert.Equal(0, State().Entry(target)!.Interrupted);
        compression.Log.Clear();

        Drain(Worker(preference: () => UnreadablePreference));

        var entry = State().Entry(target)!;
        Assert.True(entry.Open);
        Assert.Equal(0, entry.Interrupted);
        Assert.DoesNotContain(compression.Log, line => line.EndsWith(" " + files[0], StringComparison.Ordinal));

        // Available again: recovery runs, counting the one interrupted attempt, and the file completes.
        Drain(Worker(preference: () => Preference(on: true)));
        Assert.Null(State().Entry(target));
        Assert.Contains(files[0], compression.Compressed);
    }

    [Fact]
    public void CheckStoredFilesStillHashesAndRecordsWhileThePreferenceIsUnavailable()
    {
        Prepare(1);
        Drain(Worker());
        Assert.Null(StorageWork.RequestCheck(layout, Locks(), Commit()));
        compression.Log.Clear();
        var worker = Worker(preference: () => UnreadablePreference);
        var checkedFiles = 0;
        worker.Checkpoint = (point, _) =>
        {
            if (point == "checked")
                checkedFiles++;
        };
        Drain(worker);
        Assert.True(checkedFiles > 0);
        Assert.False(State().CheckRequested);
        Assert.NotNull(State().LastCheck);
        Assert.DoesNotContain(compression.Log, Transforms);
    }

    [Fact]
    public void ADelayedOnAfterANewerOffIsSupersededAtBothStepsAndTheWorkerStartsNoFile()
    {
        var files = Prepare(1);
        // Prepare turned compression on through the old path; B's Off below is the newest choice either way.
        var locks = Locks();
        var a = StoragePreferences.Choose(layout, locks, on: true);
        Assert.Equal(StoragePreferenceCommitKind.Committed, a.Kind);
        var tokenA = a.State!.Token!.Value;
        var b = StoragePreferences.Choose(layout, locks, on: false);
        Assert.Equal(StoragePreferenceCommitKind.Committed, b.Kind);
        var tokenB = b.State!.Token!.Value;
        Assert.Equal(tokenA.AuthorityId, tokenB.AuthorityId);
        Assert.Equal(tokenA.Revision + 1, tokenB.Revision);
        Assert.DoesNotContain(StorageCompressionFolders.Apply(layout, false, compression, locks, isLocalFixed: _ => true, perLocation: true,
            stillCurrent: () => StoragePreferences.IsCurrent(layout, tokenB)), note => note == StorageCompressionFolders.SupersededNote);
        Assert.Null(StorageWork.SettingChanged(layout, locks, Commit(), on: false, () => StoragePreferences.IsCurrent(layout, tokenB)));
        compression.Log.Clear();

        // A resumes: each step re-checks A's token under the lock and changes nothing.
        var notes = StorageCompressionFolders.Apply(layout, true, compression, locks, isLocalFixed: _ => true, perLocation: true,
            stillCurrent: () => StoragePreferences.IsCurrent(layout, tokenA));
        Assert.Equal(StoragePreferenceStep.Superseded, StorageCompressionFolders.Outcome(notes));
        Assert.DoesNotContain(compression.Log, line => line.StartsWith("folder-on", StringComparison.Ordinal));
        Assert.Equal(StorageWork.Superseded,
            StorageWork.SettingChanged(layout, locks, Commit(), on: true, () => StoragePreferences.IsCurrent(layout, tokenA)));
        Assert.NotEqual(StorageWorkMode.Compress, State().Wanted);

        // A's worker reads the authority (Off) at its next step and starts no file.
        var cache = new StoragePreferenceCache(layout, null);
        Drain(Worker(preference: cache.Refresh));
        Assert.DoesNotContain(compression.Log, Transforms);
        Assert.DoesNotContain(files[0], compression.Compressed);
        Assert.Equal<StoragePreferenceToken?>(tokenB, cache.State.Token);
    }

    [Fact]
    public void AStaleStateStepAfterItsFolderStepIsSupersededByANewerCommit()
    {
        Prepare(1);
        var locks = Locks();
        var tokenA = StoragePreferences.Choose(layout, locks, on: true).State!.Token!.Value;
        var folders = StorageCompressionFolders.Apply(layout, true, compression, locks, isLocalFixed: _ => true, perLocation: true,
            stillCurrent: () => StoragePreferences.IsCurrent(layout, tokenA));
        Assert.Equal(StoragePreferenceStep.Applied, StorageCompressionFolders.Outcome(folders));
        // While A's state step waits, B commits Off and applies it.
        var tokenB = StoragePreferences.Choose(layout, locks, on: false).State!.Token!.Value;
        Assert.Null(StorageWork.SettingChanged(layout, locks, Commit(), on: false, () => StoragePreferences.IsCurrent(layout, tokenB)));
        var before = File.ReadAllBytes(layout.CompressionStatePath);

        Assert.Equal(StorageWork.Superseded,
            StorageWork.SettingChanged(layout, locks, Commit(), on: true, () => StoragePreferences.IsCurrent(layout, tokenA)));
        Assert.Equal(before, File.ReadAllBytes(layout.CompressionStatePath));
        Assert.Equal(StorageWorkMode.None, State().Wanted);
        // A matching token is Current; the stale one is not.
        Assert.True(StoragePreferences.IsCurrent(layout, tokenB));
        Assert.False(StoragePreferences.IsCurrent(layout, tokenA));
    }

    [Fact]
    public void AMigratedOnNeverConfirmsTheExistingFilesWhileAnExplicitOnDoes()
    {
        Prepare(1);
        // A legacy state as before this build's own choice: nothing confirmed yet.
        Assert.Null(StorageCompressionStates.Change(layout, Locks(), record => record with { ExistingFilesConfirmed = false }, out _));
        Assert.Null(StorageWork.SettingChanged(layout, Locks(), Commit(), on: true, confirms: false));
        Assert.Equal(StorageReadStatus.Read, StorageCompressionStates.Read(layout, out var migrated));
        Assert.False(migrated!.ExistingFilesConfirmed);
        Assert.Equal(StorageWorkMode.Compress, State().Wanted);
        Assert.Null(StorageWork.SettingChanged(layout, Locks(), Commit(), on: true));
        Assert.Equal(StorageReadStatus.Read, StorageCompressionStates.Read(layout, out var chosen));
        Assert.True(chosen!.ExistingFilesConfirmed);
    }

    private const string AfterCommit = "apply:committed";
    private const string AfterFolders = "apply:folders";
    private const string AfterState = "apply:state";

    private StoragePreferenceCoordinator Coordinator(PreferenceHost host) =>
        new(host, new StoragePreferenceCache(layout, null), CancellationToken.None, delay: (_, _) => Task.CompletedTask);

    /// <summary>Waits until the coordinator has applied every queued change (its runner ends when none is left).</summary>
    private static async Task Settle(StoragePreferenceCoordinator coordinator)
    {
        for (var turn = 0; turn < 100 && coordinator.Running is { } running; turn++)
            await running.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Null(coordinator.Running);
    }

    /// <summary>The next load: the authority loaded, its folder step, then the coordinator's resumption (as the plugin's load does).</summary>
    private async Task<StoragePreferenceCoordinator> NextLoad(PreferenceHost host)
    {
        var next = Coordinator(host);
        var state = StoragePreferences.Load(layout, Locks(), () => StorageMigrationInput.Unset, out var published);
        next.Cache.Set(state);
        Assert.True(state.Available);
        Assert.False(published);
        var token = state.Token!.Value;
        var folders = ((IStoragePreferenceHost)host).ApplyFolders(state.On, true, () => next.Cache.IsCurrent(token));
        next.ApplyLoaded(state, folders, published);
        await Settle(next);
        return next;
    }

    private bool Confirmed()
    {
        Assert.Equal(StorageReadStatus.Read, StorageCompressionStates.Read(layout, out var record));
        return record!.ExistingFilesConfirmed;
    }

    [Theory]
    [InlineData(AfterCommit, true)]
    [InlineData(AfterFolders, true)]
    [InlineData(AfterCommit, false)]
    [InlineData(AfterFolders, false)]
    public async Task AChoiceLeftUnappliedByACrashIsCompletedByTheNextLoad(string point, bool on)
    {
        Prepare(1);
        // Before the choice: nothing confirmed, and the opposite request recorded.
        Assert.Null(StorageCompressionStates.Change(layout, Locks(), record => record with { ExistingFilesConfirmed = false }, out _));
        Assert.Null(StorageWork.SettingChanged(layout, Locks(), Commit(), on: !on, confirms: false));
        var host = new PreferenceHost(this);
        var crashing = Coordinator(host);
        crashing.Checkpoint = at =>
        {
            if (at == point)
                throw new Crash();
        };
        crashing.Choose(on);
        await Settle(crashing);
        // The authority holds the choice, but its state step never ran.
        Assert.Equal(on, StoragePreferences.Current(layout).On);
        Assert.False(Confirmed());
        Assert.Equal(on ? StorageWorkMode.None : StorageWorkMode.Compress, State().Wanted);
        Assert.Contains(host.Problems, line => line.Contains(nameof(Crash), StringComparison.Ordinal));

        await NextLoad(host);

        Assert.Equal(on, Confirmed());
        Assert.Equal(on ? StorageWorkMode.Compress : StorageWorkMode.None, State().Wanted);
        // A resumed application completes silently: no result line claims a choice made at this load.
        Assert.DoesNotContain(host.Lines, line => line is StoragePreferenceCoordinator.OnDone or StoragePreferenceCoordinator.OffDone);
    }

    [Fact]
    public async Task AResumedApplicationWritesNothingAlreadySoAndAMigratedOnStillNeverConfirms()
    {
        Prepare(1);
        Assert.Null(StorageCompressionStates.Change(layout, Locks(), record => record with { ExistingFilesConfirmed = false }, out _));
        var host = new PreferenceHost(this);
        var first = StoragePreferences.Load(layout, Locks(), () => StorageMigrationInput.On, out var published);
        Assert.True(published);
        Assert.Equal(StoragePreferenceOrigin.Migrated, first.Origin);
        var load = Coordinator(host);
        load.Cache.Set(first);
        load.ApplyLoaded(first, StoragePreferenceStep.Applied, published);
        await Settle(load);
        Assert.False(Confirmed());
        Assert.Equal(StorageWorkMode.Compress, State().Wanted);
        var before = File.ReadAllBytes(layout.CompressionStatePath);
        var written = File.GetLastWriteTimeUtc(layout.CompressionStatePath);

        await NextLoad(host);

        Assert.False(Confirmed());
        Assert.Equal(before, File.ReadAllBytes(layout.CompressionStatePath));
        Assert.Equal(written, File.GetLastWriteTimeUtc(layout.CompressionStatePath));
    }

    [Fact]
    public async Task APeerAppliesACommittedTokenItsPublisherNeverAppliedAndQueuesItOnce()
    {
        Prepare(1);
        Assert.Null(StorageCompressionStates.Change(layout, Locks(), record => record with { ExistingFilesConfirmed = false }, out _));
        Assert.Null(StorageWork.SettingChanged(layout, Locks(), Commit(), on: false, confirms: false));
        var publisher = Coordinator(new PreferenceHost(this));
        publisher.Checkpoint = at =>
        {
            if (at == AfterCommit)
                throw new Crash();
        };
        publisher.Choose(true);
        await Settle(publisher);
        Assert.False(Confirmed());

        // Another game process's load only reads the authority (the worker's admission check, or the Storage section).
        var peerHost = new PreferenceHost(this);
        var peer = Coordinator(peerHost);
        var seen = peer.Refresh();
        Assert.True(seen.On);
        await Settle(peer);
        Assert.True(Confirmed());
        Assert.Equal(StorageWorkMode.Compress, State().Wanted);

        // The same token is never queued again.
        var calls = peerHost.FolderSteps;
        peer.Refresh();
        Assert.Null(peer.Running);
        Assert.Equal(calls, peerHost.FolderSteps);
    }

    [Fact]
    public async Task AnOlderDecompressionRequestAdmitsNoFileUnderANewerOnAndItsApplicationWithdrawsIt()
    {
        var files = Prepare(1);
        Drain(Worker());
        Assert.Contains(files[0], compression.Compressed);
        // An older Decompress request is recorded; then a newer On is committed, and its process ends before applying it.
        Assert.Null(StorageWork.SettingChanged(layout, Locks(), Commit(), on: false));
        Assert.Null(StorageWork.RequestDecompression(layout, Locks(), Commit()));
        Assert.Equal(StoragePreferenceCommitKind.Committed, StoragePreferences.Choose(layout, Locks(), on: true).Kind);
        compression.Log.Clear();

        Drain(Worker(preference: () => StoragePreferences.Current(layout)));
        Assert.DoesNotContain(compression.Log, line => line.StartsWith("set-off ", StringComparison.Ordinal));
        Assert.Contains(files[0], compression.Compressed);

        await NextLoad(new PreferenceHost(this));
        Assert.Equal(StorageWorkMode.Compress, State().Wanted);
    }

    [Theory]
    [InlineData(AfterCommit, false)]
    [InlineData(AfterState, false)]
    [InlineData(AfterCommit, true)]
    [InlineData(AfterState, true)]
    public async Task AStaleDecompressionAfterANewerOnChangesNothingAndStartsNoDecompression(string point, bool alreadyOff)
    {
        var files = Prepare(1);
        Drain(Worker());
        Assert.Contains(files[0], compression.Compressed);
        if (alreadyOff)
        {
            // The Off is already committed and applied: the decompression takes that token as it is.
            var off = StoragePreferences.Choose(layout, Locks(), on: false).State!.Token!.Value;
            Assert.Null(StorageWork.SettingChanged(layout, Locks(), Commit(), on: false, () => StoragePreferences.IsCurrent(layout, off)));
        }
        var host = new PreferenceHost(this);
        var a = Coordinator(host);
        StoragePreferenceToken? newer = null;
        a.Checkpoint = at =>
        {
            if (at != point || newer is not null)
                return;
            // A is paused here holding its Off token; B publishes and applies a newer On.
            newer = StoragePreferences.Choose(layout, Locks(), on: true).State!.Token!.Value;
            var current = newer.Value;
            Assert.Equal(StoragePreferenceStep.Applied, StorageCompressionFolders.Outcome(StorageCompressionFolders.Apply(layout, true, compression, Locks(),
                isLocalFixed: _ => true, perLocation: true, stillCurrent: () => StoragePreferences.IsCurrent(layout, current))));
            Assert.Null(StorageWork.SettingChanged(layout, Locks(), Commit(), on: true, () => StoragePreferences.IsCurrent(layout, current)));
        };
        a.Decompress(Commit());
        await Settle(a);

        Assert.NotNull(newer);
        Assert.Equal<StoragePreferenceToken?>(newer, StoragePreferences.Current(layout).Token);
        Assert.Equal(StorageWorkMode.Compress, State().Wanted);
        Assert.DoesNotContain(host.Lines, line => line == StoragePreferenceCoordinator.DecompressDone);
        // The superseded decompression says it did not happen.
        Assert.Equal(StoragePreferenceCoordinator.DecompressSuperseded, host.Shown);
        compression.Log.Clear();
        Drain(Worker(preference: () => StoragePreferences.Current(layout)));
        Assert.DoesNotContain(compression.Log, line => line.StartsWith("set-off ", StringComparison.Ordinal));
        Assert.Contains(files[0], compression.Compressed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADecompressionCommitsOffAndRecordsTheRequestWithThatToken(bool alreadyOff)
    {
        var files = Prepare(1);
        Drain(Worker());
        if (alreadyOff)
            Assert.Equal(StoragePreferenceCommitKind.Committed, StoragePreferences.Choose(layout, Locks(), on: false).Kind);
        var revision = StoragePreferences.Current(layout).Token?.Revision;
        var host = new PreferenceHost(this);
        var coordinator = Coordinator(host);
        coordinator.Decompress(Commit());
        await Settle(coordinator);

        var off = StoragePreferences.Current(layout);
        Assert.Equal(StorageCompressionValue.Off, off.Token!.Value.Value);
        // The Off already committed is taken as it is (no new revision); otherwise one is committed.
        if (alreadyOff)
            Assert.Equal(revision, off.Token!.Value.Revision);
        Assert.Equal(StorageWorkMode.Decompress, State().Wanted);
        Assert.Equal(StoragePreferenceCoordinator.DecompressDone, host.Shown);
        Assert.Null(coordinator.Cache.Pending);
        Drain(Worker(preference: () => StoragePreferences.Current(layout)));
        Assert.DoesNotContain(files[0], compression.Compressed);
        Assert.Equal(StorageWorkMode.None, State().Wanted);
    }

    [Fact]
    public async Task DecompressReturnsAtOnceWhileItsCommitIsBlockedAndANewerChoiceThenWins()
    {
        Prepare(1);
        Drain(Worker());
        var host = new PreferenceHost(this);
        var coordinator = Coordinator(host);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        coordinator.Checkpoint = at =>
        {
            if (at != "apply:commit" || entered.IsSet)
                return;
            entered.Set();
            Assert.True(release.Wait(TimeSpan.FromSeconds(30)));
        };

        // The UI-facing call only queues: it returns while the commit itself is blocked.
        coordinator.Decompress(Commit());
        Assert.True(entered.Wait(TimeSpan.FromSeconds(30)));
        Assert.Equal(StoragePreferenceCoordinator.DecompressQueued, host.Shown);
        Assert.False(coordinator.Cache.Pending);
        Assert.NotEqual(StorageWorkMode.Decompress, State().Wanted);
        // A newer choice made meanwhile also returns at once, and is applied after the decompression's own steps.
        coordinator.Choose(true);
        Assert.True(coordinator.Cache.Pending);
        release.Set();
        await Settle(coordinator);

        Assert.True(StoragePreferences.Current(layout).On);
        Assert.Equal(StorageWorkMode.Compress, State().Wanted);
        Assert.Null(coordinator.Cache.Pending);
        Assert.Equal(StoragePreferenceCoordinator.OnDone, host.Shown);
        Assert.Empty(host.Problems);
    }

    [Theory]
    [InlineData("listed")]
    [InlineData("last-file")]
    [InlineData("round-end")]
    public void AFileCommittedDuringADecompressionRoundKeepsTheRequestUntilARoundCoversIt(string when)
    {
        var files = Prepare(2);
        Drain(Worker());
        Assert.All(files, file => Assert.Contains(file, compression.Compressed));
        StorageCompressionFolders.Apply(layout, false, compression, Locks(), isLocalFixed: _ => true, perLocation: true);
        Assert.Null(StorageWork.SettingChanged(layout, Locks(), Commit(), on: false));
        Assert.Null(StorageWork.RequestDecompression(layout, Locks(), Commit()));
        long changes = 0;
        var worker = Worker(changes: () => changes, preference: () => Preference(on: false));
        string? added = null;
        void Commit1()
        {
            // A compressed file committed after the round listed its files (a save that started before Off), counted by the session.
            added = SeedBeside(files[0]);
            compression.Compressed.Add(added);
            changes++;
        }
        if (when == "listed")
        {
            worker.Step();
            Commit1();
        }
        else
        {
            // "last-file": while the round's last file is closed; "round-end": after the round read the count as covered, just
            // before withdrawal. The "round-end" callback runs inside the worker's
            // gate. Reading the counter again there keeps the request pending.
            var closed = 0;
            worker.Checkpoint = (point, _) =>
            {
                if (added is null && (when == "last-file" ? point == "closed" && ++closed == files.Count : point == "round-end"))
                    Commit1();
            };
        }
        Drain(worker);

        Assert.NotNull(added);
        Assert.DoesNotContain(added, compression.Compressed);
        Assert.All(files, file => Assert.DoesNotContain(file, compression.Compressed));
        Assert.Equal(StorageWorkMode.None, State().Wanted);
    }

    private static StoragePreferenceState Unreadable() =>
        StoragePreferenceState.Unavailable(StoragePreferences.UnreadableReason, StoragePreferenceRepair.Choose);

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ThePendingLineIsShownBeforeItsTaskStartsAndNeverStandsAfterItsEnding(bool decompress, bool refused)
    {
        // The pending line is published before the task can start, so a fast ending is the last line.
        Prepare(1);
        Drain(Worker());
        if (refused)
            Directory.CreateDirectory(StoragePreferences.AuthorityPath(layout));
        var host = new PreferenceHost(this);
        var coordinator = Coordinator(host);
        var pending = decompress ? StoragePreferenceCoordinator.DecompressQueued : StoragePreferenceCoordinator.Saving;
        var pendingShown = 0;
        Task? runningWhenShown = null;
        host.BeforeShow = text =>
        {
            if (text == pending && pendingShown++ == 0)
                runningWhenShown = coordinator.Running;
        };
        if (decompress)
            coordinator.Decompress(Commit());
        else
            coordinator.Choose(true);
        await Settle(coordinator);

        Assert.Equal(1, pendingShown);
        Assert.Null(runningWhenShown);
        Assert.Equal(pending, host.Lines[0]);
        Assert.NotEqual(pending, host.Shown);
        Assert.DoesNotContain(pending, host.Lines.Skip(1));
        if (refused)
        {
            // The refusal is a sentence (its first letter capitalised), never a claim of success.
            Assert.Contains(StoragePreferences.NotAFileReason[1..], host.Shown, StringComparison.Ordinal);
            if (decompress)
                Assert.StartsWith(StoragePreferenceCoordinator.DecompressNotSaved, host.Shown, StringComparison.Ordinal);
            Assert.NotEqual(StorageWorkMode.Decompress, State().Wanted);
        }
        else
        {
            Assert.Equal(decompress ? StoragePreferenceCoordinator.DecompressDone : StoragePreferenceCoordinator.OnDone, host.Shown);
        }
        Assert.Null(coordinator.Cache.Pending);
    }

    [Fact]
    public async Task AnOlderRequestNeverSettlesANewerChoiceOfTheSameValueAndAPeerRefreshCannotReplaceIt()
    {
        // Request identity, not the boolean, settles a pending choice.
        Prepare(1);
        Drain(Worker());
        Assert.Equal(StoragePreferenceCommitKind.Committed, StoragePreferences.Choose(layout, Locks(), on: false).Kind);
        var host = new PreferenceHost(this);
        var coordinator = Coordinator(host);
        var chosenAgain = false;
        var peerCommitted = false;
        bool? pendingAfterOlderSettled = null;
        coordinator.Checkpoint = at =>
        {
            if (at == "apply:commit" && !chosenAgain)
            {
                // While the first On is being committed, the owner chooses On once more (a newer request, the same value).
                chosenAgain = true;
                coordinator.Choose(true);
            }
            else if (at == AfterCommit && !peerCommitted)
            {
                // The first request has settled its own id. A peer commits Off, and this load's admission check reads it.
                peerCommitted = true;
                pendingAfterOlderSettled = coordinator.Cache.Pending;
                Assert.Equal(StoragePreferenceCommitKind.Committed, StoragePreferences.Choose(layout, Locks(), on: false).Kind);
                coordinator.Refresh();
            }
        };
        coordinator.Choose(true);
        await Settle(coordinator);

        Assert.True(chosenAgain);
        Assert.True(peerCommitted);
        Assert.True(pendingAfterOlderSettled);
        // The newest choice (On) was committed after the peer's Off and applied; the peer's token never replaced it.
        Assert.True(StoragePreferences.Current(layout).On);
        Assert.Equal(StorageWorkMode.Compress, State().Wanted);
        Assert.Equal(StoragePreferenceCoordinator.OnDone, host.Shown);
        Assert.Null(coordinator.Cache.Pending);
    }

    [Theory]
    [InlineData(AfterCommit, false)]
    [InlineData(AfterFolders, false)]
    [InlineData(AfterCommit, true)]
    [InlineData(AfterFolders, true)]
    [InlineData(AfterState, true)]
    public async Task ATokenCheckThatCannotReadTheSettingIsRetriedAndTheApplicationCompletesInTheSameLoad(string point, bool decompress)
    {
        // An unreadable read is not a newer token; the step is retried, not abandoned until reload.
        Prepare(1);
        Drain(Worker());
        Assert.Null(StorageCompressionStates.Change(layout, Locks(), record => record with { ExistingFilesConfirmed = false }, out _));
        var host = new PreferenceHost(this);
        var coordinator = Coordinator(host);
        var failing = 0;
        var failed = 0;
        coordinator.ReadOverride = at =>
        {
            if (failing <= 0)
                return StoragePreferences.Current(at);
            failing--;
            failed++;
            return Unreadable();
        };
        var armed = false;
        coordinator.Checkpoint = at =>
        {
            if (at == point && !armed)
            {
                armed = true;
                failing = 4;
            }
        };
        if (decompress)
            coordinator.Decompress(Commit());
        else
            coordinator.Choose(true);
        await Settle(coordinator);

        Assert.True(armed);
        Assert.Equal(4, failed);
        Assert.Contains(StoragePreferenceCoordinator.Unconfirmed, host.Lines);
        Assert.Equal(!decompress, StoragePreferences.Current(layout).On);
        if (decompress)
        {
            Assert.Equal(StorageWorkMode.Decompress, State().Wanted);
            Assert.Equal(StoragePreferenceCoordinator.DecompressDone, host.Shown);
        }
        else
        {
            Assert.Equal(StorageWorkMode.Compress, State().Wanted);
            Assert.True(Confirmed());
            Assert.Equal(StoragePreferenceCoordinator.OnDone, host.Shown);
        }
        Assert.Empty(host.Problems);
    }

    [Fact]
    public async Task AnUnreadableCheckFollowedByANewerTokenStillEndsTheOlderApplication()
    {
        // Only a different readable token supersedes; once one is read, the older application ends unapplied.
        Prepare(1);
        Drain(Worker());
        var host = new PreferenceHost(this);
        var coordinator = Coordinator(host);
        var failing = 0;
        coordinator.ReadOverride = at =>
        {
            if (failing <= 0)
                return StoragePreferences.Current(at);
            if (--failing == 0)
                Assert.Equal(StoragePreferenceCommitKind.Committed, StoragePreferences.Choose(layout, Locks(), on: true).Kind);
            return Unreadable();
        };
        var armed = false;
        coordinator.Checkpoint = at =>
        {
            if (at == AfterFolders && !armed)
            {
                armed = true;
                failing = 2;
            }
        };
        coordinator.Decompress(Commit());
        await Settle(coordinator);

        Assert.True(armed);
        Assert.True(StoragePreferences.Current(layout).On);
        Assert.NotEqual(StorageWorkMode.Decompress, State().Wanted);
        Assert.DoesNotContain(StoragePreferenceCoordinator.DecompressDone, host.Lines);
        Assert.Equal(StoragePreferenceCoordinator.DecompressSuperseded, host.Shown);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AQueuedDecompressionIsNotRedirectedToTheSessionADataRootSwitchStarted(bool duringRetry, bool afterState)
    {
        // The request stays bound to the location the owner confirmed; after a switch nothing is requested.
        var files = Prepare(1);
        Drain(Worker());
        var confirmed = Commit();
        var switched = confirmed with { Generation = confirmed.Generation + 1 };
        var host = new PreferenceHost(this);
        var coordinator = Coordinator(host);
        IDisposable? held = null;
        if (afterState)
        {
            // The Off is applied at the confirmed location; the request meets a held record lock, and the
            // switch completes while the next attempt waits for the latch (the steps already done are carried).
            coordinator.Checkpoint = at =>
            {
                if (at != AfterState || held is not null)
                    return;
                held = Locks().TryRecord();
                Assert.NotNull(held);
                host.RefuseOperations = 1;
                host.WhileRefused = () =>
                {
                    host.CommitOverride = switched;
                    held?.Dispose();
                };
            };
        }
        else if (duringRetry)
        {
            // The switch holds the latch at the first attempt and completes meanwhile.
            host.RefuseOperations = 1;
            host.WhileRefused = () => host.CommitOverride = switched;
        }
        else
        {
            coordinator.Checkpoint = at =>
            {
                if (at == AfterCommit)
                    host.CommitOverride = switched;
            };
        }
        coordinator.Decompress(confirmed);
        await Settle(coordinator);
        Assert.Equal(afterState, held is not null);
        if (afterState)
            Assert.Contains(StoragePreferenceCoordinator.SwitchWait, host.Lines);

        // The Off is saved and applied; no decompression was requested at the new session's location.
        Assert.False(StoragePreferences.Current(layout).On);
        Assert.Equal(StorageCompressionValue.Off, StoragePreferences.Current(layout).Token!.Value.Value);
        Assert.NotEqual(StorageWorkMode.Decompress, State().Wanted);
        Assert.Equal(StoragePreferenceCoordinator.DecompressScopeChanged, host.Shown);
        Assert.DoesNotContain(StoragePreferenceCoordinator.DecompressDone, host.Lines);
        Assert.Null(coordinator.AtUnload());
        compression.Log.Clear();
        Drain(Worker(preference: () => StoragePreferences.Current(layout)));
        Assert.DoesNotContain(compression.Log, line => line.StartsWith("set-off ", StringComparison.Ordinal));
        Assert.Contains(files[0], compression.Compressed);

        // Without a switch the same confirmation is recorded as before.
        var again = Coordinator(new PreferenceHost(this));
        again.Decompress(Commit());
        await Settle(again);
        Assert.Equal(StorageWorkMode.Decompress, State().Wanted);
        Assert.Null(again.AtUnload());
    }

    [Fact]
    public async Task AnUnloadAfterTheOffButBeforeTheRequestSaysOnceThatTheDecompressionWasNotRecorded()
    {
        // The Off stays saved (no "not saved" line for it); the decompression is reported once as not recorded.
        Prepare(1);
        Drain(Worker());
        var host = new PreferenceHost(this);
        using var stopping = new CancellationTokenSource();
        var coordinator = new StoragePreferenceCoordinator(host, new StoragePreferenceCache(layout, null), stopping.Token,
            delay: (_, _) => Task.CompletedTask);
        var unreadable = false;
        coordinator.ReadOverride = at => Volatile.Read(ref unreadable) ? Unreadable() : StoragePreferences.Current(at);
        coordinator.Checkpoint = at =>
        {
            if (at == AfterState)
                Volatile.Write(ref unreadable, true);
        };
        coordinator.Decompress(Commit());
        Assert.True(SpinWait.SpinUntil(() => host.Shown == StoragePreferenceCoordinator.Unconfirmed, TimeSpan.FromSeconds(30)));
        stopping.Cancel();
        await Settle(coordinator);

        Assert.Equal(StorageCompressionValue.Off, StoragePreferences.Current(layout).Token!.Value.Value);
        Assert.NotEqual(StorageWorkMode.Decompress, State().Wanted);
        Assert.Null(coordinator.Cache.Pending);
        Assert.Equal(StoragePreferenceCoordinator.DecompressNotRecorded, coordinator.AtUnload());
        Assert.Null(coordinator.AtUnload());
    }

    [Fact]
    public void ARoundEndsOnlyAfterEveryWriterAlreadyAdmittedHasPublishedAndCounted()
    {
        // A writer admitted before the round's end (inside the gate) holds the end back; its file is covered.
        var files = Prepare(2);
        Drain(Worker());
        Assert.All(files, file => Assert.Contains(file, compression.Compressed));
        StorageCompressionFolders.Apply(layout, false, compression, Locks(), isLocalFixed: _ => true, perLocation: true);
        Assert.Null(StorageWork.SettingChanged(layout, Locks(), Commit(), on: false));
        Assert.Null(StorageWork.RequestDecompression(layout, Locks(), Commit()));
        long changes = 0;
        var gate = new StorageActivityGate();
        var worker = Worker(changes: () => Volatile.Read(ref changes), preference: () => Preference(on: false), gate: gate);
        var roundEnds = 0;
        var admittedAtAnEnd = 0;
        worker.Checkpoint = (point, _) =>
        {
            if (point == "round-end")
            {
                // No foreground step can be inside the gate, or enter it, while the round ends.
                roundEnds++;
                using var probe = gate.TryEnter();
                if (probe is not null)
                    admittedAtAnEnd++;
            }
        };
        for (var step = 0; step < 400 && files.Any(compression.Compressed.Contains); step++)
            worker.Step();
        Assert.All(files, file => Assert.DoesNotContain(file, compression.Compressed));
        Assert.Equal(StorageWorkMode.Decompress, State().Wanted);

        // A writer is admitted (a cache publish began before Off): it publishes a compressed file, then counts it, inside its entry.
        var entry = gate.TryEnter();
        Assert.NotNull(entry);
        var added = SeedBeside(files[0]);
        compression.Compressed.Add(added);
        for (var step = 0; step < 20; step++)
            worker.Step();
        // The round did not end while the writer was inside: the request stands, and the end waits for the gate.
        Assert.Equal(StorageWorkMode.Decompress, State().Wanted);
        Assert.Equal("Stored-file work is paused while appearances are in use.", worker.Progress);
        Interlocked.Increment(ref changes);
        entry!.Dispose();

        Drain(worker);
        // The round that missed the writer's file never reached its end (its count
        // had changed); only the next round, which covered that file, ended.
        Assert.Equal(1, roundEnds);
        Assert.Equal(0, admittedAtAnEnd);
        Assert.DoesNotContain(added, compression.Compressed);
        Assert.Equal(StorageWorkMode.None, State().Wanted);
    }

    /// <summary>The coordinator's host over this fixture: the real record lock, folder step and state record.</summary>
    private sealed class PreferenceHost(StorageR6Tests owner) : IStoragePreferenceHost
    {
        private readonly object sync = new();
        private int folderSteps;

        public List<string?> Lines { get; } = [];

        public List<string> Problems { get; } = [];

        public string? Shown { get; private set; }

        public int FolderSteps => Volatile.Read(ref folderSteps);

        public StorageLayout Layout => owner.layout;

        public IStorageLocks Locks => owner.Locks();

        public StorageCommitRecord? Commit => CommitOverride ?? owner.Commit();

        /// <summary>The load's location after a data root switch (null: the fixture's own).</summary>
        public StorageCommitRecord? CommitOverride { get; set; }

        /// <summary>This many operations are refused (a switch holds the latch); <see cref="WhileRefused"/> runs at each.</summary>
        public int RefuseOperations { get; set; }

        public Action? WhileRefused { get; set; }

        public Action<string?>? BeforeShow { get; set; }

        public bool ForegroundActive => false;

        public IDisposable? EnterOperation()
        {
            if (RefuseOperations > 0)
            {
                RefuseOperations--;
                WhileRefused?.Invoke();
                return null;
            }
            return new Scope();
        }

        public StoragePreferenceStep ApplyFolders(bool on, bool logRepeatedNotes, Func<bool> stillCurrent)
        {
            Interlocked.Increment(ref folderSteps);
            return StorageCompressionFolders.Outcome(StorageCompressionFolders.Apply(owner.layout, on, owner.compression, owner.Locks(),
                isLocalFixed: _ => true, perLocation: true, stillCurrent: stillCurrent));
        }

        public void Show(string? text, Func<string?, bool>? onlyIf = null)
        {
            BeforeShow?.Invoke(text);
            lock (sync)
            {
                if (onlyIf is not null && !onlyIf(Shown))
                    return;
                Shown = text;
                Lines.Add(text);
            }
        }

        public void Saved()
        {
        }

        public void Problem(string line)
        {
            lock (sync)
                Problems.Add(line);
        }

        private sealed class Scope : IDisposable
        {
            public void Dispose()
            {
            }
        }
    }

    [Fact]
    public void ExistingFilesInRscFoldersAreCompressedAndVerifiedWhileOthersAreNeverTouched()
    {
        var files = Prepare(3);
        // A folder the user compressed before: its files are never touched.
        var userFile = SeedUserFileOutside(files);

        Drain(Worker());

        Assert.All(files, file => Assert.Contains(file, compression.Compressed));
        Assert.DoesNotContain(userFile, compression.Compressed);
        Assert.DoesNotContain(compression.Log, line => line.EndsWith(userFile, StringComparison.Ordinal) && !line.StartsWith("folder", StringComparison.Ordinal));
        var state = State();
        Assert.Empty(state.Entries);
        Assert.Null(state.Stop);
        Assert.NotNull(state.LastResult);
        Assert.All(files, file => Assert.Equal(Hash(file), Path.GetFileName(file)));
    }

    [Fact]
    public void NothingIsDecompressedAutomaticallyWhenTheSettingIsTurnedOff()
    {
        var files = Prepare(2);
        Drain(Worker());
        Assert.All(files, file => Assert.Contains(file, compression.Compressed));
        compression.Log.Clear();

        Drain(Worker(settingOn: () => false));

        Assert.All(files, file => Assert.Contains(file, compression.Compressed));
        Assert.DoesNotContain(compression.Log, line => line.StartsWith("set-off", StringComparison.Ordinal));
    }

    [Fact]
    public void ExplicitDecompressionCoversOnlyRscFoldersAndEndsItsRequest()
    {
        var files = Prepare(2);
        var userFile = SeedUserFileOutside(files);
        compression.Compressed.Add(userFile);
        Drain(Worker());
        // As in Settings: the setting is turned off first, which clears RSC's folders' attribute (the legacy record drops them).
        StorageCompressionFolders.Apply(layout, false, compression, Locks(), isLocalFixed: _ => true, perLocation: true);
        Assert.Null(StorageWork.SettingChanged(layout, Locks(), Commit(), on: false));
        Assert.Empty(StorageCompressionLocations.RscFolders(layout, Commit().CatalogueId, Commit().Root));
        Assert.NotEmpty(StorageCompressionLocations.RscFolders(layout, Commit().CatalogueId, Commit().Root, decompression: true));

        Assert.Null(StorageWork.RequestDecompression(layout, Locks(), Commit()));
        Drain(Worker(settingOn: () => false));

        Assert.All(files, file => Assert.DoesNotContain(file, compression.Compressed));
        Assert.Contains(userFile, compression.Compressed);
        Assert.Equal(StorageWorkMode.None, State().Wanted);
    }

    [Fact]
    public void RowsOneAndFiveToEightThreeCrashesBeforeAnyChangeRaiseTheInterruptStopWithoutOpeningTheFile()
    {
        var files = Prepare(1);
        var target = Path.GetFileName(files[0]);
        for (var crash = 0; crash < 3; crash++)
        {
            var worker = Worker();
            worker.Checkpoint = (point, hash) =>
            {
                if (point == "begun" && hash == target)
                    throw new Crash();
            };
            Assert.Throws<Crash>(() => Drain(worker));
            var entry = State().Entry(target);
            Assert.NotNull(entry);
            Assert.True(entry!.Open);
            Assert.Equal(crash, entry.Interrupted);
        }

        Drain(Worker());

        var state = State();
        Assert.Equal(StorageStopKind.Interrupt, state.Stop!.Kind);
        Assert.Equal(target, state.Stop.Hash);
        Assert.Equal(3, state.Entry(target)!.Interrupted);
        // Never opened for writing and never changed: every crash came before the write open, and the fourth start stopped instead.
        // Only the round's one read-only probe (step 1, before the attempt was recorded) touched it.
        AssertOnlyTheProbe(files[0]);
        // A check does not clear an interrupt STOP, and skips its file.
        Assert.Null(StorageWork.RequestCheck(layout, Locks(), Commit()));
        Drain(Worker());
        Assert.Equal(StorageStopKind.Interrupt, State().Stop!.Kind);
        AssertOnlyTheProbe(files[0]);
        // The owner's reset removes the entry and the STOP.
        Assert.Null(StorageWork.ResetInterrupt(layout, Locks(), Commit()));
        Assert.Null(State().Stop);
        Assert.Null(State().Entry(target));
    }

    /// <summary>
    /// The file's only log lines are the single read-only probe, opened and then closed when disposed:
    /// no write open, no content read, no compression change.
    /// </summary>
    private void AssertOnlyTheProbe(string path)
    {
        Assert.Equal(["open-read " + path, "close " + path], compression.Log.Where(line => line.EndsWith(" " + path, StringComparison.Ordinal)).ToList());
        Assert.DoesNotContain(path, compression.Compressed);
    }

    [Fact]
    public void RowsThreeAAndFourADiskFullAfterTheChangeIsHashedFirstThenCompletedWithoutCounting()
    {
        var files = Prepare(1);
        var target = Path.GetFileName(files[0]);
        var full = true;
        // Only the selected cache file meets the full disk; the saved looks' stored files listed before it complete normally.
        compression.SetResult = path => full && Path.GetFileName(path) == target ? CompressionCall.DiskFull : CompressionCall.Done;

        // Step until the selected file's change has been attempted (one file per step), then read its recovery entry.
        var worker = Worker();
        for (var step = 0; step < 400 && !compression.Log.Contains("set-on " + files[0]); step++)
            worker.Step();
        Assert.Contains("set-on " + files[0], compression.Log);
        var entry = State().Entry(target);
        Assert.NotNull(entry);
        Assert.False(entry!.Open);
        Assert.True(entry.NeedsHash);
        Assert.Equal(0, entry.Interrupted);

        full = false;
        compression.Log.Clear();
        Drain(Worker());

        Assert.Null(State().Entry(target));
        Assert.Contains(files[0], compression.Compressed);
        // Hashed first (a read), then changed.
        var read = compression.Log.FindIndex(line => line == "read " + files[0]);
        var set = compression.Log.FindIndex(line => line == "set-on " + files[0]);
        Assert.True(read >= 0 && set > read);
    }

    [Fact]
    public void RowTenARecoveryHashMismatchRaisesTheHashStopAndKeepsTheFileAsFound()
    {
        var files = Prepare(1);
        var target = Path.GetFileName(files[0]);
        var worker = Worker();
        worker.Checkpoint = (point, hash) =>
        {
            if (point == "set" && hash == target)
                throw new Crash();
        };
        Assert.Throws<Crash>(() => Drain(worker));
        File.AppendAllText(files[0], "x");
        var damaged = File.ReadAllBytes(files[0]);

        Drain(Worker());

        var state = State();
        Assert.Equal(StorageStopKind.Hash, state.Stop!.Kind);
        var entry = state.Entry(target)!;
        Assert.False(entry.Open);
        Assert.True(entry.NeedsHash);
        Assert.Equal(1, entry.Interrupted);
        Assert.Equal(damaged, File.ReadAllBytes(files[0]));
        // Migration and "Clear old downloads" are refused at a location with a STOP.
        Assert.NotNull(StorageWork.Refusal(layout, Commit().CatalogueId, Commit().Root, entriesToo: false));
    }

    [Fact]
    public void RowTwelveCompressionSwitchedOffBeforeRecoveryCancelsAndKeepsTheCrashHistory()
    {
        var files = Prepare(1);
        var target = Path.GetFileName(files[0]);
        var worker = Worker();
        worker.Checkpoint = (point, hash) =>
        {
            if (point == "set" && hash == target)
                throw new Crash();
        };
        Assert.Throws<Crash>(() => Drain(worker));

        Drain(Worker(settingOn: () => false));

        var entry = State().Entry(target);
        Assert.NotNull(entry);
        Assert.False(entry!.Open);
        Assert.Equal(StorageFileOperation.None, entry.Operation);
        Assert.Equal(1, entry.Interrupted);
        Assert.Null(State().Stop);

        // Row 19: a later operation continues from that count.
        Drain(Worker());
        Assert.Null(State().Entry(target));
        Assert.Contains(files[0], compression.Compressed);
    }

    [Fact]
    public void RowSixteenAGoneFileIsRemovedWithItsHistoryAndNeverStops()
    {
        var files = Prepare(1);
        var target = Path.GetFileName(files[0]);
        // Three crashes leave the entry open with two counted; the next start would be the third, which for a present file is the STOP.
        for (var crash = 0; crash < 3; crash++)
        {
            var worker = Worker();
            worker.Checkpoint = (point, hash) =>
            {
                if (point == "begun" && hash == target)
                    throw new Crash();
            };
            Assert.Throws<Crash>(() => Drain(worker));
        }
        Assert.Equal(2, State().Entry(target)!.Interrupted);
        File.Delete(files[0]);

        Drain(Worker());

        Assert.Null(State().Entry(target));
        Assert.Null(State().Stop);
    }

    [Theory]
    [InlineData(false, CompressionOpen.Busy)]
    [InlineData(false, CompressionOpen.Failed)]
    [InlineData(true, CompressionOpen.Busy)]
    [InlineData(true, CompressionOpen.Failed)]
    public void ARecoveryWhoseFileCannotBeOpenedWaitsAndKeepsItsNeedForAHash(bool interrupted, CompressionOpen refused)
    {
        var files = Prepare(1);
        var target = Path.GetFileName(files[0]);
        if (interrupted)
        {
            // Row 1: a crash after the change began leaves the entry open (not yet marked as needing a hash).
            var crashing = Worker();
            crashing.Checkpoint = (point, hash) =>
            {
                if (point == "set" && hash == target)
                    throw new Crash();
            };
            Assert.Throws<Crash>(() => Drain(crashing));
            Assert.True(State().Entry(target)!.Open);
        }
        else
        {
            // Row 3a: an orderly end after the change began: the entry needs a hash.
            compression.SetResult = path => path == files[0] ? CompressionCall.DiskFull : CompressionCall.Done;
            Drain(Worker());
            compression.SetResult = _ => CompressionCall.Done;
            Assert.True(State().Entry(target)!.NeedsHash);
        }

        // Something else (antivirus, a backup tool) keeps the file from being opened.
        compression.OpenOverride = path => path == files[0] ? refused : null;
        var begun = 0;
        var worker = Worker();
        worker.Checkpoint = (point, hash) =>
        {
            if (point == "begun" && hash == target)
                begun++;
        };
        var waits = new List<TimeSpan>();
        for (var step = 0; step < 50; step++)
            waits.Add(worker.Step());

        // One attempt, then the busy wait: no loop of record writes, and the round never takes the file meanwhile.
        Assert.Equal(1, begun);
        Assert.Equal(0, waits.Skip(1).Count(wait => wait == TimeSpan.Zero));
        var entry = State().Entry(target)!;
        Assert.False(entry.Open);
        // The file may have changed: it still needs its hash, so it is never treated as complete without one (row 11).
        Assert.True(entry.NeedsHash);

        if (refused == CompressionOpen.Failed)
        {
            // A file that cannot be opened at all cannot be verified: a hash STOP names it, and only a check that reads every file clears it.
            Assert.Equal(StorageStopKind.Hash, State().Stop!.Kind);
            Assert.Equal(target, State().Stop!.Hash);
        }
        else
        {
            Assert.Null(State().Stop);
        }

        // Once it can be opened (a later idle moment, a new worker), it is hashed first, then completed.
        compression.OpenOverride = _ => null;
        compression.Log.Clear();
        if (refused == CompressionOpen.Failed)
            Assert.Null(StorageWork.RequestCheck(layout, Locks(), Commit()));
        Drain(Worker());
        Assert.Null(State().Stop);
        Assert.Null(State().Entry(target));
        var read = compression.Log.FindIndex(line => line == "read " + files[0]);
        Assert.True(read >= 0);
    }

    [Fact]
    public void AFolderWhoseClearFailedStaysInTheDecompressionScope()
    {
        Prepare(1);
        Assert.Equal(StorageReadStatus.Read, StorageCompressionLocations.Read(layout, out var record));
        var location = record!.Locations.Single();
        var clearing = location.Entries.First(entry => entry.Owner == StorageFolderOwner.Rsc && entry.State == StorageFolderState.Set);
        StorageFiles.Write(layout.CompressionLocationsPath, record with
        {
            Locations = [location with { Entries = location.Entries.Select(entry => entry.Name == clearing.Name ? entry with { State = StorageFolderState.Clearing } : entry).ToList() }],
        });
        Assert.DoesNotContain(clearing.Name, StorageCompressionLocations.RscFolders(layout, Commit().CatalogueId, Commit().Root));
        Assert.Contains(clearing.Name, StorageCompressionLocations.RscFolders(layout, Commit().CatalogueId, Commit().Root, decompression: true));
    }

    [Fact]
    public void RecoveryActsOnTheCopyThatWasChangedNeverOnTheSavedLooksCopyInAUserFolder()
    {
        var files = Prepare(1);
        var target = Path.GetFileName(files[0]);
        // The saved looks hold a file of the same hash, in a folder recorded as the user's.
        var storeFolder = FolderPath(StorageCompressionFolders.CatalogueBlobs);
        var storeCopy = Path.Combine(storeFolder, target + StorageCompressionScope.StoreBlobExtension);
        Directory.CreateDirectory(storeFolder);
        File.Copy(files[0], storeCopy);
        Assert.Equal(StorageReadStatus.Read, StorageCompressionLocations.Read(layout, out var record));
        var location = record!.Locations.Single();
        var entries = location.Entries.Where(entry => entry.Name != StorageCompressionFolders.CatalogueBlobs)
            .Append(new StorageFolderEntry(StorageCompressionFolders.CatalogueBlobs, StorageFolderOwner.User, StorageFolderState.Set)).ToList();
        StorageFiles.Write(layout.CompressionLocationsPath, record with { Locations = [location with { Entries = entries }] });
        compression.Log.Clear();

        var worker = Worker();
        worker.Checkpoint = (point, hash) =>
        {
            if (point == "set" && hash == target)
                throw new Crash();
        };
        Assert.Throws<Crash>(() => Drain(worker));
        Assert.True(State().Entry(target)!.Open);
        Assert.Null(State().Entry(target, store: true));

        Drain(Worker());

        Assert.Null(State().Entry(target));
        Assert.Contains(files[0], compression.Compressed);
        Assert.DoesNotContain(storeCopy, compression.Compressed);
        Assert.DoesNotContain(compression.Log, line => line.EndsWith(storeCopy, StringComparison.Ordinal));
    }

    [Fact]
    public void AStopAndAnOpenEntryAreKeptByLocationThroughANewGeneration()
    {
        var files = Prepare(2);
        var target = Path.GetFileName(files[0]);
        var worker = Worker();
        worker.Checkpoint = (point, hash) =>
        {
            if (point == "begun" && hash == target)
                throw new Crash();
        };
        Assert.Throws<Crash>(() => Drain(worker));
        // A → B → A gives A a new generation; its entries and STOP are keyed by catalogue id and root.
        var commit = Commit();
        var returned = commit with { Generation = commit.Generation + 2 };
        StorageFiles.Write(layout.CommitPath, returned);

        Assert.True(State(returned).Entry(target)!.Open);
        Assert.NotNull(StorageWork.Refusal(layout, returned.CatalogueId, returned.Root, entriesToo: true));
        Drain(Worker(commit: returned));
        Assert.Null(State(returned).Entry(target));
    }

    [Fact]
    public void WorkRefusesWhenTheCommittedLocationChangedSinceTheLoadBegan()
    {
        Prepare(1);
        var started = Commit();
        StorageFiles.Write(layout.CommitPath, started with { Generation = started.Generation + 1 });

        var worker = Worker(commit: started);
        Drain(worker);

        Assert.DoesNotContain(compression.Log, line => line.StartsWith("open-", StringComparison.Ordinal));
        Assert.Contains("storage location changed", worker.Progress);
    }

    [Fact]
    public void RetentionFailsClosedAndHeldFilesAreSkipped()
    {
        var files = Prepare(2);
        // Another game process's retention journal pauses all work at the location.
        Assert.True(HumanCatalogueJournal.TryWrite(layout.Catalogue(null), GameB, [Path.GetFileName(files[0])]));
        Drain(Worker());
        Assert.DoesNotContain(compression.Log, line => line.StartsWith("open-", StringComparison.Ordinal));
        File.Delete(Path.Combine(layout.Catalogue(null), HumanCatalogueJournal.FileName));

        // A file this process holds is never touched; the other is.
        var held = Path.GetFileName(files[0]);
        Drain(Worker(isHeld: hash => hash == held));
        Assert.DoesNotContain(files[0], compression.Compressed);
        Assert.Contains(files[1], compression.Compressed);
        Assert.DoesNotContain(compression.Log, line => line.EndsWith(files[0], StringComparison.Ordinal));
    }

    [Fact]
    public void TheS2R3FolderMirrorIsAlwaysBoundToTheActiveGenerationAndMergedBackCautiously()
    {
        Prepare(1);
        var commit = Commit();
        var returned = commit with { Generation = commit.Generation + 2 };
        var notes = new List<string>();

        Assert.True(StorageCompressionLocations.Before(layout, returned, StorageCompressionFolders.TryWrite, notes));

        // A legacy reader finds the record bound to the commit, so it never discards RSC's folders.
        Assert.Equal(StorageReadStatus.Read, StorageCompressionFolders.Read(layout, out var mirror));
        Assert.Equal(returned.Generation, mirror!.Generation);
        Assert.Contains(mirror.Entries, entry => entry.Owner == StorageFolderOwner.Rsc);

        // A legacy build in between records a folder as the user's: the more cautious owner wins.
        var changed = mirror.Entries.First(entry => entry.Owner == StorageFolderOwner.Rsc);
        StorageFiles.Write(layout.CompressionFoldersPath, mirror with
        {
            Entries = mirror.Entries.Select(entry => entry.Name == changed.Name ? entry with { Owner = StorageFolderOwner.User } : entry).ToList(),
        });
        Assert.True(StorageCompressionLocations.Before(layout, returned, StorageCompressionFolders.TryWrite, notes));
        Assert.Equal(StorageReadStatus.Read, StorageCompressionLocations.Read(layout, out var locations));
        Assert.Equal(StorageFolderOwner.User, locations!.Locations.Single().Entries.Single(entry => entry.Name == changed.Name).Owner);
    }

    [Fact]
    public void AnS2R3PendingPassIsWithdrawnOnceAndNeverRuns()
    {
        Prepare(1);
        Assert.Null(StorageCompressionPass.Choose(layout, Locks(), StorageCompressionAction.Compress));
        compression.Log.Clear();

        var startup = StorageStartupResolver.Resolve(Context(GameA) with
        {
            Roots = new StorageRootContext(Path.Combine(root, "default-root"), Locks()) { Wait = _ => { }, SharedRetry = TimeSpan.Zero },
            Slots = slots,
        });

        Assert.Equal(StorageStartupKind.Ready, startup.Kind);
        Assert.Equal(StorageReadStatus.Read, StorageCompressionPass.Read(layout, out var pass));
        Assert.Equal(StorageCompressionState.Withdrawn, pass!.State);
        Assert.Empty(compression.Log);
        startup.Hold?.Dispose();
        startup.RootHold?.Dispose();
    }

    // ---------- 5.1 and 5.2, as the live data root: a switch's records, then "Clear old downloads" ----------

    [Fact]
    public void ADataRootChoiceIsRefusedForEachCheckAndItsRecordsDecideWhichRootTheNextLoadUses()
    {
        Prepare(0);
        var roots = new StorageRootContext(Path.Combine(root, "default-root"), Locks()) { Wait = _ => { }, SharedRetry = TimeSpan.Zero };
        Load(roots);
        Assert.Equal(StorageReadStatus.Read, StorageIdentity.Read(layout, out var identity));
        var installId = identity!.Id;
        var before = Commit();
        Assert.Null(before.Root);
        string? NoModFolder() => null;
        string? RelativeModFolder() => "mods";

        // The refusals of 5.1, checked by the switch's validation (read only: nothing is recorded or created).
        string? Check(string? target, string? modFolder, bool localFixed = true) =>
            StorageLiveSwitch.Validate(layout, installId, target!, before, [], modFolder, _ => localFixed, separateCopy: false, out _);
        Assert.NotNull(Check(null, PenumbraModFolder()));
        var target = Path.Combine(root, "new-root");
        Assert.Contains("local fixed drive", Check(target, PenumbraModFolder(), localFixed: false));
        // Penumbra's mod folder unread (none reported, or not a full path): refused.
        Assert.Contains(PenumbraUnread, Check(target, NoModFolder()));
        Assert.Contains(PenumbraUnread, Check(target, RelativeModFolder()));
        // A non-empty root this installation never used, with no owner file, needs the take-over (2.1) before any other check.
        var stranger = Path.Combine(root, "stranger-root");
        Directory.CreateDirectory(Path.Combine(stranger, "something"));
        Assert.Contains("take over", Check(stranger, PenumbraModFolder()), StringComparison.OrdinalIgnoreCase);
        // Roots this installation used before (listed) reach the remaining checks.
        var staged = Path.Combine(root, "staged-root");
        Directory.CreateDirectory(Path.Combine(staged, ".rsc-move-0001"));
        Assert.True(StorageKnownLocations.Touch(layout, StorageFiles.NewId(), staged, DateTime.UtcNow));
        Assert.Contains("unfinished", Check(staged, PenumbraModFolder()));
        var copy = Path.Combine(root, "copy-root");
        CopyFolder(layout.DefaultCatalogue, layout.Catalogue(copy));
        Assert.True(StorageKnownLocations.Touch(layout, StorageFiles.NewId(), copy, DateTime.UtcNow));
        Assert.Contains("same catalogue id", Check(copy, PenumbraModFolder()));
        Assert.Equal(before, Commit());
        Assert.False(Directory.Exists(target));
        Assert.Equal(StorageReadStatus.Absent, StorageRedirect.Read(layout, out _));

        // Accepted: the switch's records name the new root at the next generation, and a load uses it.
        Switch(roots, installId, target);
        Load(roots);
        var after = Commit();
        Assert.True(StorageLayout.SameRoot(target, after.Root));
        Assert.Equal(before.Generation + 1, after.Generation);
        Assert.NotEqual(before.CatalogueId, after.CatalogueId);
        Assert.Equal(StorageReadStatus.Read, StorageRootAccess.ReadOwner(target, out var owner));
        Assert.Equal(installId, owner);
        Assert.Equal(StorageRootMode.Managed, StorageRootModes.Recorded(layout, target));
        Assert.Equal(StorageReadStatus.Absent, StorageRedirect.Read(layout, out _));
        // The previous location keeps its contents and is listed for a switch back or "Clear old downloads".
        Assert.True(File.Exists(Path.Combine(layout.DefaultCatalogue, StorageLayout.CatalogueIdFile)));
        Assert.Contains(StorageKnownLocations.Read(layout), entry => entry.CatalogueId == before.CatalogueId && entry.Root is null);
    }

    [Fact]
    public void ClearOldDownloadsIsRefusedWhereItMustBeAndDeletesOnlyTheOldCachesOwnFilesAtALoad()
    {
        Prepare(0);
        var roots = new StorageRootContext(Path.Combine(root, "default-root"), Locks()) { Wait = _ => { }, SharedRetry = TimeSpan.Zero };
        Load(roots);
        Assert.Equal(StorageReadStatus.Read, StorageIdentity.Read(layout, out var identity));
        var old = Commit();
        var target = Path.Combine(root, "new-root");
        Switch(roots, identity!.Id, target);
        Load(roots);
        var active = Commit();
        Assert.True(StorageLayout.SameRoot(target, active.Root));

        // The old (settings folder) cache: two of its own files, and three files that are not its own.
        var cache = layout.Cache(null);
        var blobs = Path.Combine(cache, StorageCompressionScope.CacheFormat, StorageCompressionScope.CacheBlobs);
        var temporary = Path.Combine(cache, StorageCompressionScope.CacheFormat, StorageCompressionScope.CacheTemporary);
        var own = Path.Combine(blobs, "ab", "ab" + new string('0', 62));
        var partial = Path.Combine(temporary, "partial-download");
        var notAHash = Path.Combine(blobs, "ab", "readme.txt");
        var wrongShard = Path.Combine(blobs, "ab", "cd" + new string('0', 62));
        var besideTheCache = Path.Combine(cache, "notes.txt");
        foreach (var path in new[] { own, partial, notAHash, wrongShard, besideTheCache })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, new byte[100]);
        }
        Assert.Equal(200, StorageClearDownloads.Size(layout, null));

        // Refused: the active cache, an unknown location, the older default without the owner's confirmation, a STOP there.
        Assert.NotNull(StorageClearDownloads.Request(layout, active, active.CatalogueId, active.Root, noOlderBuildConfirmed: true, identity!.Id));
        Assert.NotNull(StorageClearDownloads.Request(layout, active, old.CatalogueId, Path.Combine(root, "unknown"), noOlderBuildConfirmed: true, identity!.Id));
        Assert.Equal(char.ToUpperInvariant(StorageClearDownloads.OlderBuildRefusal[0]) + StorageClearDownloads.OlderBuildRefusal[1..] + ".",
            StorageClearDownloads.Request(layout, active, old.CatalogueId, null, noOlderBuildConfirmed: false, identity!.Id));
        Assert.Null(StorageCompressionStates.Change(layout, Locks(), record => record.With(record.LocationOrNew(old.CatalogueId, null) with
        {
            Stop = new StorageStopMarker(StorageStopKind.Interrupt, old.Generation, own[^64..], [], true, "test stop", DateTime.UtcNow.Ticks),
        }), out _));
        Assert.Contains("stopped", StorageClearDownloads.Request(layout, active, old.CatalogueId, null, noOlderBuildConfirmed: true, identity!.Id));
        Assert.Null(StorageCompressionStates.Change(layout, Locks(), record => record.With(record.LocationOrNew(old.CatalogueId, null) with { Stop = null }), out _));

        // Refused: a data root whose owner file names another installation, though this one used it before (2.1).
        var takenOver = Path.Combine(root, "taken-over-root");
        Directory.CreateDirectory(takenOver);
        Assert.True(StorageRootAccess.TryReplaceOwner(takenOver, StorageFiles.NewId()));
        Assert.True(StorageKnownLocations.Touch(layout, StorageFiles.NewId(), takenOver, DateTime.UtcNow));
        var otherLocation = StorageKnownLocations.Read(layout).Single(entry => StorageLayout.SameRoot(entry.Root, takenOver));
        Assert.Contains(StorageRootAccess.OwnedByAnother, StorageClearDownloads.Request(layout, active, otherLocation.CatalogueId, takenOver,
            noOlderBuildConfirmed: true, identity!.Id), StringComparison.OrdinalIgnoreCase);

        // Recorded now; nothing is deleted until a load.
        Assert.Null(StorageClearDownloads.Request(layout, active, old.CatalogueId, null, noOlderBuildConfirmed: true, identity!.Id));
        Assert.True(File.Exists(own));

        // A load while another process holds a slot keeps the request and every file.
        slots.OthersInUse = true;
        Load(roots);
        Assert.Equal(StorageReadStatus.Read, StorageClearDownloads.Read(layout, out _));
        Assert.True(File.Exists(own));
        Assert.True(File.Exists(partial));

        // A load with the storage to itself deletes only the cache's own files, under the maintenance byte, and ends the request.
        slots.OthersInUse = false;
        var taken = slots.MaintenanceTaken;
        Load(roots);
        Assert.True(slots.MaintenanceTaken > taken);
        Assert.False(File.Exists(own));
        Assert.False(File.Exists(partial));
        Assert.True(File.Exists(notAHash));
        Assert.True(File.Exists(wrongShard));
        Assert.True(File.Exists(besideTheCache));
        Assert.True(Directory.Exists(Path.Combine(blobs, "ab")));
        Assert.Equal(StorageReadStatus.Absent, StorageClearDownloads.Read(layout, out _));
        // The saved looks at the old location are never touched.
        Assert.True(File.Exists(Path.Combine(layout.DefaultCatalogue, StorageLayout.CatalogueIdFile)));
    }

    [Fact]
    public async Task ASwitchThenAMigrationCopiesFromTheSwitchedRootHoldingItUntilTheMoveEnds()
    {
        Prepare(0);
        var roots = new StorageRootContext(Path.Combine(root, "default-root"), Locks()) { Wait = _ => { }, SharedRetry = TimeSpan.Zero };
        Load(roots);
        Assert.Equal(StorageReadStatus.Read, StorageIdentity.Read(layout, out var identity));
        var installId = identity!.Id;
        var redirected = Path.Combine(root, "redirected-root");
        Switch(roots, installId, redirected);
        Load(roots);
        var atRedirect = Commit();
        Assert.True(StorageLayout.SameRoot(redirected, atRedirect.Root));

        // "Copy my saved looks here" from the redirected root to a third root.
        var target = Path.Combine(root, "migrated-root");
        // Penumbra's mod folder unread: refused, nothing recorded.
        Assert.Contains(PenumbraUnread, StoragePending.Choose(layout, target, atRedirect.Root, [], () => null, _ => true));
        Assert.Equal(StorageReadStatus.Absent, StoragePending.Read(layout, out _));
        Assert.Null(StoragePending.Choose(layout, target, atRedirect.Root, [], PenumbraModFolder, _ => true));
        var startup = StorageStartupResolver.Resolve(Context(GameA) with { Roots = roots, Slots = slots });
        Assert.Equal(StorageStartupKind.MoveStarting, startup.Kind);
        // The source root's hold is handed to the move, not released at the load.
        Assert.NotNull(startup.RootHold);
        Assert.Null(roots.Locks.TryRoot(redirected, exclusive: true));
        var worker = StorageMoveWorker.Begin(layout, startup.Plan!, lease, GameA, "load", out var refusal);
        Assert.Null(refusal);
        worker!.Own(startup.Hold!);
        worker.OwnSourceRoot(startup.RootHold!);
        worker.Claims = (roots, installId);
        var (outcome, _) = await worker.RunAsync(CancellationToken.None);
        Assert.Equal(StorageMoveOutcome.Finished, outcome);
        // Released when the move has wholly exited.
        using (var free = roots.Locks.TryRoot(redirected, exclusive: true))
            Assert.NotNull(free);

        Load(roots);
        var migrated = Commit();
        Assert.True(StorageLayout.SameRoot(target, migrated.Root));
        Assert.Equal(atRedirect.CatalogueId, migrated.CatalogueId);
        Assert.Equal(StorageReadStatus.Read, StorageRootAccess.ReadOwner(target, out var owner));
        Assert.Equal(installId, owner);
        Assert.True(File.Exists(Path.Combine(layout.Catalogue(redirected), StorageLayout.TombstoneFile)));
    }

    [Fact]
    public void AnUnusableDataRootCanBeLeftByASwitchChosenWhileTheLoadIsUnavailable()
    {
        Prepare(0);
        var roots = new StorageRootContext(Path.Combine(root, "default-root"), Locks()) { Wait = _ => { }, SharedRetry = TimeSpan.Zero };
        Load(roots);
        Assert.Equal(StorageReadStatus.Read, StorageIdentity.Read(layout, out var identity));
        var lost = Path.Combine(root, "lost-root");
        Switch(roots, identity!.Id, lost);
        Load(roots);
        // Another installation takes the root over.
        Assert.True(StorageRootAccess.TryReplaceOwner(lost, StorageFiles.NewId()));

        var refused = StorageStartupResolver.Resolve(Context(GameA) with { Roots = roots, Slots = slots });
        Assert.Equal(StorageStartupKind.Unavailable, refused.Kind);
        Assert.Equal(StorageRootOffer.TakeOver, refused.RootIssue!.Offer);
        Assert.Equal(identity.Id, refused.InstallId);

        // "Choose a data root" while unavailable: the switch's records are made against the recorded location, without opening that root.
        var next = Path.Combine(root, "next-root");
        Switch(roots, refused.InstallId!, next);
        Load(roots);
        Assert.True(StorageLayout.SameRoot(next, Commit().Root));
        Assert.False(File.Exists(Path.Combine(lost, StorageLayout.CatalogueFolder, StorageLayout.TombstoneFile)));
    }

    [Fact]
    public void AHandCopyIsRefusedUnlessUsedAsASeparateCopyWhichWritesOnlyAFreshCatalogueId()
    {
        Prepare(0);
        var roots = new StorageRootContext(Path.Combine(root, "default-root"), Locks()) { Wait = _ => { }, SharedRetry = TimeSpan.Zero };
        Load(roots);
        Assert.Equal(StorageReadStatus.Read, StorageIdentity.Read(layout, out var identity));
        var before = Commit();
        var copy = Path.Combine(root, "hand-copy-root");
        CopyFolder(layout.DefaultCatalogue, layout.Catalogue(copy));
        Assert.True(StorageKnownLocations.Touch(layout, StorageFiles.NewId(), copy, DateTime.UtcNow));
        var idFile = Path.Combine(layout.Catalogue(copy), StorageLayout.CatalogueIdFile);
        var others = Directory.EnumerateFiles(layout.Catalogue(copy), "*", SearchOption.AllDirectories)
            .Where(file => file != idFile).Order(StringComparer.Ordinal).Select(file => (file, Hash(file))).ToList();

        // Refused and reported as a hand copy; nothing written.
        var refusal = StorageLiveSwitch.Validate(layout, identity!.Id, copy, before, [], PenumbraModFolder(), _ => true, separateCopy: false, out var isHandCopy);
        Assert.StartsWith("Those saved looks are a copy of", refusal);
        Assert.True(isHandCopy);
        Assert.Equal(before.CatalogueId, File.ReadAllText(idFile).Trim());

        // Confirmed "Use as a separate copy": accepted, and the catalogue id file is the one file changed there.
        Assert.Null(StorageLiveSwitch.Validate(layout, identity.Id, copy, before, [], PenumbraModFolder(), _ => true, separateCopy: true, out isHandCopy));
        Assert.True(isHandCopy);
        // Prepared but never committed (a refusal, a cancellation or an unload before step 5): the copy's id is unchanged.
        var notes = new List<string>();
        var prepared = StorageLiveSwitch.Prepare(layout, roots, identity.Id, copy, StorageRootMode.Managed, separateCopy: true, notes, out var prepareRefusal);
        Assert.Null(prepareRefusal);
        Assert.True(prepared!.FreshId);
        Assert.NotEqual(before.CatalogueId, prepared.CatalogueId);
        prepared.Hold.Dispose();
        Assert.Equal(before.CatalogueId, File.ReadAllText(idFile).Trim());
        var after = Switch(roots, identity.Id, copy, separateCopy: true);
        Assert.NotEqual(before.CatalogueId, after.CatalogueId);
        Assert.Equal(after.CatalogueId, File.ReadAllText(idFile).Trim());
        Assert.Equal(others, Directory.EnumerateFiles(layout.Catalogue(copy), "*", SearchOption.AllDirectories)
            .Where(file => file != idFile).Order(StringComparer.Ordinal).Select(file => (file, Hash(file))).ToList());
        Assert.Equal(StorageReadStatus.Read, StorageFiles.ReadCatalogueId(layout.DefaultCatalogue, out var original));
        Assert.Equal(before.CatalogueId, original);
        Load(roots);
    }

    [Fact]
    public void ARecordedModeIsKeptAndARootThisInstallationOwnsIsNotClaimedAgainWhileItsOldSessionHoldsIt()
    {
        Prepare(0);
        var roots = new StorageRootContext(Path.Combine(root, "default-root"), Locks()) { Wait = _ => { }, SharedRetry = TimeSpan.Zero };
        Load(roots);
        Assert.Equal(StorageReadStatus.Read, StorageIdentity.Read(layout, out var identity));
        var a = Path.Combine(root, "root-a");
        var b = Path.Combine(root, "root-b");

        // A root recorded hands-off stays hands-off, whatever mode the scan found.
        Directory.CreateDirectory(b);
        Assert.True(StorageRootModes.Set(layout, b, StorageRootMode.HandsOff, DateTime.UtcNow));
        Switch(roots, identity!.Id, a);
        var notes = new List<string>();
        var prepared = StorageLiveSwitch.Prepare(layout, roots, identity.Id, b, StorageRootMode.Managed, separateCopy: false, notes, out var refusal);
        Assert.Null(refusal);
        Assert.Equal(StorageRootMode.HandsOff, prepared!.Mode);
        prepared.Hold.Dispose();
        // A refused preparation (another installation owns the root) leaves only the mode record, before anything is created there.
        var foreign = Path.Combine(root, "foreign-root");
        Directory.CreateDirectory(foreign);
        Assert.True(StorageRootAccess.TryReplaceOwner(foreign, StorageFiles.NewId()));
        Assert.Null(StorageLiveSwitch.Prepare(layout, roots, identity.Id, foreign, StorageRootMode.HandsOff, separateCopy: false, notes, out refusal));
        Assert.NotNull(refusal);
        Assert.Equal(StorageRootMode.HandsOff, StorageRootModes.Recorded(layout, foreign));
        Assert.False(Directory.Exists(layout.Catalogue(foreign)));

        // A to B to A while A's old session still holds A shared: A is owned, so only its shared hold is opened.
        Switch(roots, identity.Id, b);
        using (var drainingA = roots.Locks.TryRoot(StorageLayout.Normalize(a), exclusive: false))
        {
            Assert.NotNull(drainingA);
            var back = Switch(roots, identity.Id, a);
            Assert.True(StorageLayout.SameRoot(a, back.Root));
        }
        Load(roots);
    }

    [Fact]
    public void TheCommitIsReadAgainAndAChangedRecordRefusesTheSwitchWithNothingWritten()
    {
        Prepare(0);
        var roots = new StorageRootContext(Path.Combine(root, "default-root"), Locks()) { Wait = _ => { }, SharedRetry = TimeSpan.Zero };
        Load(roots);
        Assert.Equal(StorageReadStatus.Read, StorageIdentity.Read(layout, out var identity));
        var stale = Commit();
        var target = Path.Combine(root, "late-root");
        var notes = new List<string>();
        var prepared = StorageLiveSwitch.Prepare(layout, roots, identity!.Id, target, StorageRootMode.Managed, separateCopy: false, notes, out var refusal);
        Assert.Null(refusal);
        // Meanwhile another switch commits (same root path, next generation: the generation alone differs).
        StorageFiles.Write(layout.CommitPath, stale with { Generation = stale.Generation + 1 });
        var commitBytes = File.ReadAllBytes(layout.CommitPath);
        var locations = File.Exists(layout.LocationsPath) ? File.ReadAllBytes(layout.LocationsPath) : null;
        using (prepared!.Hold)
        using (var record = Locks().TryRecord())
        {
            Assert.NotNull(record);
            Assert.Null(StorageLiveSwitch.Commit(layout, stale, prepared.Root, prepared.CatalogueId, DateTime.UtcNow, notes, out refusal));
        }
        Assert.Contains("changed meanwhile", refusal);
        Assert.Equal(commitBytes, File.ReadAllBytes(layout.CommitPath));
        Assert.Equal(locations, File.Exists(layout.LocationsPath) ? File.ReadAllBytes(layout.LocationsPath) : null);
        Assert.False(File.Exists(layout.HistoryPath));
        Assert.False(StorageLiveSwitch.SameCommit(stale, Commit()));
    }

    [Fact]
    public void ACrashBetweenTheHistoryAndTheLocationRecordIsMendedAtTheNextLoad()
    {
        Prepare(0);
        var roots = new StorageRootContext(Path.Combine(root, "default-root"), Locks()) { Wait = _ => { }, SharedRetry = TimeSpan.Zero };
        Load(roots);
        Assert.Equal(StorageReadStatus.Read, StorageIdentity.Read(layout, out var identity));
        var before = Commit();
        var history = new StorageHistory(StorageHistory.CurrentFormat, before.CatalogueId, before.Generation, ["an-old-copy"]);
        StorageFiles.Write(layout.HistoryPath, history);

        // The switch writes the locations list, then the histories, then the record.
        var after = Switch(roots, identity!.Id, Path.Combine(root, "crash-root"));
        Assert.Equal(StorageReadStatus.Read, StorageFiles.Read(layout.HistoryPath, out StorageHistory? written));
        Assert.Equal(after.CatalogueId, written!.CatalogueId);
        Assert.Contains(StorageKnownLocations.Read(layout), entry => entry.CatalogueId == after.CatalogueId);
        Assert.Contains(StorageKnownLocations.Read(layout), entry => entry.CatalogueId == before.CatalogueId);

        // As if the process ended after 5.2: the record still names the old location.
        StorageFiles.Write(layout.CommitPath, before);
        Load(roots);
        Assert.Equal(before, Commit());
        Assert.Equal(StorageReadStatus.Read, StorageFiles.Read(layout.HistoryPath, out StorageHistory? mended));
        Assert.Equal(before.CatalogueId, mended!.CatalogueId);
        Assert.Equal(new[] { "an-old-copy" }, mended.Unmarked);
        // Nothing is left to mend: the next load is not exclusive for it.
        Assert.False(StorageStartupResolver.Inspect(Context(GameA) with { Roots = roots }).RedirectPending);
    }

    [Fact]
    public void ALeftoverRedirectRecordIsNeverAppliedAndCanBeDismissed()
    {
        Prepare(0);
        var roots = new StorageRootContext(Path.Combine(root, "default-root"), Locks()) { Wait = _ => { }, SharedRetry = TimeSpan.Zero };
        Load(roots);
        Assert.Equal(StorageReadStatus.Read, StorageIdentity.Read(layout, out var identity));
        var before = Commit();
        var leftover = Path.Combine(root, "leftover-root");
        // As an earlier test build recorded it.
        Assert.Null(StorageRedirect.Choose(layout, identity!.Id, leftover, before.Root, [], PenumbraModFolder, _ => true));

        Load(roots);
        Load(roots);
        Assert.Equal(before, Commit());
        Assert.False(Directory.Exists(leftover));
        Assert.True(StorageLiveSwitch.LeftoverRedirect(layout, out var shown));
        Assert.True(StorageLayout.SameRoot(leftover, shown));

        Assert.True(StorageLiveSwitch.DismissRedirect(layout));
        Assert.False(StorageLiveSwitch.LeftoverRedirect(layout, out shown));
        Assert.Null(shown);
        Load(roots);
        Assert.Equal(before, Commit());
    }

    [Fact]
    public void A256MiBFileIsCompressedDecompressedWithinTheSpaceRuleAndChecked()
    {
        Prepare(0);
        var file = SeedZeros(256 * MiB);
        Drain(Worker());
        Assert.Contains(file, compression.Compressed);

        // The space rule: free space must cover this file's growth (128 MiB in the fake) plus the 64 MiB margin.
        Assert.Null(StorageWork.RequestDecompression(layout, Locks(), Commit()));
        var growth = 256 * MiB - 128 * MiB;
        var free = growth + StorageStartupResolver.MinimumMarginBytes - 1;
        Drain(Worker(settingOn: () => false, freeBytes: _ => free));
        Assert.Contains(file, compression.Compressed);
        Assert.False(State().Entry(Path.GetFileName(file))?.Open ?? false);
        free += 1;
        Drain(Worker(settingOn: () => false, freeBytes: _ => free));
        Assert.DoesNotContain(file, compression.Compressed);

        // "Check stored files" hashes it while holding the maintenance byte.
        var heldWhileChecking = false;
        Assert.Null(StorageWork.RequestCheck(layout, Locks(), Commit()));
        var checker = Worker(settingOn: () => false);
        checker.Checkpoint = (point, _) =>
        {
            if (point == "checked")
                heldWhileChecking |= slots.MaintenanceHeld;
        };
        Drain(checker);
        Assert.True(heldWhileChecking);
        Assert.Contains("matched", State().LastCheck!.Text);
    }

    // ---------- The state record never outgrows its reader ----------

    [Fact]
    public void AStateRecordOfExactlyItsReadersBoundIsWrittenAndOneByteMoreIsRefusedKeepingTheReadableRecord()
    {
        // The writer checks the serialized size against the reader's 1 MiB bound.
        var id = StorageFiles.NewId();
        StorageCompressionStateRecord Padded(int length) => StorageCompressionStateRecord.Empty with
        {
            Locations = [new StorageLocationState(id, null, StorageWorkMode.Compress, false, null, null, [],
                new StorageStopMarker(StorageStopKind.Hash, 1, null, [], false, new string('x', length), 0))],
        };
        var fits = StorageFiles.MaximumLocationRecordBytes - StorageFiles.SerializedBytes(Padded(0));
        var exact = Padded(fits);
        var over = Padded(fits + 1);
        Assert.Equal(StorageFiles.MaximumLocationRecordBytes, StorageFiles.SerializedBytes(exact));
        Assert.Equal(StorageFiles.MaximumLocationRecordBytes + 1, StorageFiles.SerializedBytes(over));

        // Exactly at the bound: written, and it reads back.
        Assert.Null(StorageCompressionStates.Change(layout, Locks(), _ => exact, out var written));
        Assert.Same(exact, written);
        Assert.Equal(StorageFiles.MaximumLocationRecordBytes, new FileInfo(layout.CompressionStatePath).Length);
        Assert.Equal(StorageReadStatus.Read, StorageCompressionStates.Read(layout, out var back));
        Assert.Equal(fits, back!.Locations[0].Stop!.Text.Length);

        // One byte over: refused as TooMany (the worker never retries it), and the readable record is left exactly as it was.
        var before = File.ReadAllBytes(layout.CompressionStatePath);
        Assert.Equal(StorageCompressionStates.TooMany, StorageCompressionStates.Change(layout, Locks(), _ => over, out written));
        Assert.Null(written);
        Assert.Equal(before, File.ReadAllBytes(layout.CompressionStatePath));
        Assert.Equal(StorageReadStatus.Read, StorageCompressionStates.Read(layout, out back));
        Assert.Equal(fits, back!.Locations[0].Stop!.Text.Length);
        Assert.Empty(Directory.EnumerateFiles(layout.ConfigDirectory, "*.tmp"));
    }

    [Fact]
    public void EntryCountsWithinTheirBoundsThatWouldOutgrowTheReaderAreRefusedBeforeTheRecordIsReplaced()
    {
        // Each count is within bounds, but the serialized JSON exceeds 1 MiB.
        var id = StorageFiles.NewId();
        StorageLocationState Location(int index, int entries) => new(id, Path.Combine(root, $"data-{index}"), StorageWorkMode.Compress, false, null, null,
            Enumerable.Range(0, entries).Select(n => new StorageFileEntry(((long)index << 32 | (long)n).ToString("x64"), StorageFileOperation.Compress, true, true,
                StorageBackgroundWorker.InterruptLimit)).ToList(), null);
        var small = StorageCompressionStateRecord.Empty with { Locations = [Location(0, 1)] };
        Assert.Null(StorageCompressionStates.Change(layout, Locks(), _ => small, out _));
        var before = File.ReadAllBytes(layout.CompressionStatePath);

        var full = StorageCompressionStateRecord.Empty with
        {
            Locations = Enumerable.Range(0, 4).Select(index => Location(index, StorageCompressionStateRecord.MaximumEntries)).ToList(),
        };
        Assert.True(full.Locations.Count <= StorageCompressionStateRecord.MaximumLocations);
        Assert.All(full.Locations, location => Assert.Equal(StorageCompressionStateRecord.MaximumEntries, location.Entries.Count));
        Assert.True(StorageFiles.SerializedBytes(full) > StorageFiles.MaximumLocationRecordBytes);

        Assert.Equal(StorageCompressionStates.TooMany, StorageCompressionStates.Change(layout, Locks(), _ => full, out var written));
        Assert.Null(written);
        Assert.Equal(before, File.ReadAllBytes(layout.CompressionStatePath));
        Assert.Equal(StorageReadStatus.Read, StorageCompressionStates.Read(layout, out var back));
        Assert.Single(back!.Locations[0].Entries);
        Assert.Empty(Directory.EnumerateFiles(layout.ConfigDirectory, "*.tmp"));
    }

    /// <summary>One load with root coordination and the fake slots, as production composes it; its holds are released after.</summary>
    private void Load(StorageRootContext roots)
    {
        var startup = StorageStartupResolver.Resolve(Context(GameA) with { Roots = roots, Slots = slots });
        Assert.Equal(StorageStartupKind.Ready, startup.Kind);
        startup.Hold?.Dispose();
        startup.RootHold?.Dispose();
    }

    /// <summary>
    /// A live switch's record steps as the plugin runs
    /// them: validation, preparation at the target, then the commit under the
    /// record lock. The target's shared hold is released after.
    /// </summary>
    private StorageCommitRecord Switch(StorageRootContext roots, string installId, string target, bool separateCopy = false,
        StorageRootMode mode = StorageRootMode.Managed)
    {
        var active = Commit();
        Assert.Null(StorageLiveSwitch.Validate(layout, installId, target, active, [], PenumbraModFolder(), _ => true, separateCopy, out _));
        var notes = new List<string>();
        var prepared = StorageLiveSwitch.Prepare(layout, roots, installId, target, mode, separateCopy, notes, out var refusal);
        Assert.Null(refusal);
        using (prepared!.Hold)
        {
            using var record = Locks().TryRecord();
            Assert.NotNull(record);
            var next = StorageLiveSwitch.Commit(layout, active, prepared.Root, prepared.CatalogueId, DateTime.UtcNow, notes, out refusal,
                writeFreshId: prepared.FreshId);
            Assert.Null(refusal);
            Assert.NotNull(next);
            Assert.Equal(next, Commit());
            return next!;
        }
    }

    private (StorageLayout Layout, StorageRootContext Roots, string Id) Installation(string settings, string dataRoot)
    {
        var installation = new StorageLayout(Path.Combine(root, settings));
        Directory.CreateDirectory(installation.ConfigDirectory);
        return (installation, new StorageRootContext(dataRoot, new FileStorageLocks(installation)) { Wait = _ => { }, SharedRetry = TimeSpan.Zero },
            StorageFiles.NewId());
    }

    /// <summary>An installed catalogue at the settings folder's default, <paramref name="count"/> cached files, and the setting applied (RSC's folders set).</summary>
    private List<string> Prepare(int count)
    {
        fixture = HumanCatalogueFixture.Create();
        CopyFolder(fixture.Root, layout.DefaultCatalogue);
        var startup = StorageStartupResolver.Resolve(Context(GameA));
        startup.Hold?.Dispose();
        Directory.CreateDirectory(FolderPath(StorageCompressionFolders.CacheBlobs));
        Directory.CreateDirectory(FolderPath(StorageCompressionFolders.CacheTemporary));
        var files = new List<string>();
        for (var index = 0; index < count; index++)
            files.Add(SeedFileIn(null, userFolder: false));
        StorageCompressionFolders.Apply(layout, true, compression, Locks(), isLocalFixed: _ => true, perLocation: true);
        Assert.Null(StorageWork.SettingChanged(layout, Locks(), Commit(), on: true));
        // The saved looks' own stored files are compressed too; the tests follow the cache files.
        return files;
    }

    // Ownership is per folder. Never reclassify a random RSC file's shard as the user's.
    private string SeedUserFileOutside(List<string> managed)
    {
        var shard = Enumerable.Range(0, 256).Select(i => i.ToString("x2", System.Globalization.CultureInfo.InvariantCulture))
            .First(prefix => managed.All(path => !Path.GetFileName(path).StartsWith(prefix, StringComparison.Ordinal)));
        var userFile = SeedFileIn(StorageCompressionFolders.ShardPrefix + shard, userFolder: true);
        Assert.All(managed, file => Assert.NotEqual(Path.GetDirectoryName(userFile), Path.GetDirectoryName(file)));
        return userFile;
    }

    /// <summary>A cache file named by its hash, in its shard (or in <paramref name="shard"/>'s folder, recorded as the user's when <paramref name="userFolder"/>).</summary>
    private string SeedFileIn(string? shard, bool userFolder)
    {
        string path;
        byte[] bytes;
        do
        {
            bytes = RandomNumberGenerator.GetBytes(300);
            var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
            var name = shard ?? StorageCompressionFolders.ShardPrefix + hash[..2];
            path = Path.Combine(FolderPath(name), hash);
            if (shard is null || hash[..2] == shard[StorageCompressionFolders.ShardPrefix.Length..])
                break;
        }
        while (true);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        if (userFolder)
        {
            // The folder was compressed by the user before RSC applied the setting there: recorded as the user's.
            var name = StorageCompressionFolders.ShardPrefix + Path.GetFileName(Path.GetDirectoryName(path)!);
            Assert.Equal(StorageReadStatus.Read, StorageCompressionLocations.Read(layout, out var record));
            var location = record!.Locations.Single();
            var entries = location.Entries.Where(entry => entry.Name != name).Append(new StorageFolderEntry(name, StorageFolderOwner.User, StorageFolderState.Set)).ToList();
            StorageFiles.Write(layout.CompressionLocationsPath, record with { Locations = [location with { Entries = entries }] });
        }
        return path;
    }

    /// <summary>A file of zeros of <paramref name="length"/> bytes, named by its hash in its shard.</summary>
    private string SeedZeros(long length)
    {
        var temporary = Path.Combine(root, "zeros.tmp");
        using (var stream = new FileStream(temporary, FileMode.CreateNew))
            stream.SetLength(length);
        string hash;
        using (var stream = File.OpenRead(temporary))
            hash = Convert.ToHexStringLower(SHA256.HashData(stream));
        var path = Path.Combine(FolderPath(StorageCompressionFolders.ShardPrefix + hash[..2]), hash);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.Move(temporary, path);
        // Its shard was set by the setting before it existed: still RSC's.
        StorageCompressionFolders.Apply(layout, true, compression, Locks(), isLocalFixed: _ => true, perLocation: true);
        return path;
    }

    private StorageBackgroundWorker Worker(Func<bool>? settingOn = null, Func<string, bool>? isHeld = null, Func<string, long?>? freeBytes = null,
        StorageCommitRecord? commit = null, Func<long>? changes = null, Func<long>? clock = null, Func<StoragePreferenceState>? preference = null,
        StorageActivityGate? gate = null) =>
        new(new StorageWorkerContext(layout, commit ?? Commit(), Locks(), slots, slots.TryTakeSlot()!, compression, lease, GameA, "hv6-shared")
        {
            SettingOn = settingOn ?? (() => true),
            IsHeld = isHeld ?? (_ => false),
            FreeBytes = freeBytes ?? (_ => long.MaxValue / 4),
            RetentionMarkerSet = () => false,
            Gate = gate ?? new StorageActivityGate(),
            UtcNow = () => DateTime.UtcNow,
            Delay = (_, _) => Task.CompletedTask,
            Changes = changes,
            MonotonicMilliseconds = clock ?? (() => 0),
            Preference = preference,
        });

    /// <summary>Steps the worker until it has had enough turns for every file, as idle moments would give it.</summary>
    private static void Drain(StorageBackgroundWorker worker)
    {
        for (var step = 0; step < 400; step++)
            worker.Step();
    }

    /// <summary>The fixture's Penumbra mod folder: fully qualified, beside (never inside or holding) every data root the tests choose.</summary>
    private string? PenumbraModFolder() => Path.Combine(root, "mods");

    private const string PenumbraUnread = "Penumbra's mod folder could not be read";

    private StorageStartupContext Context(HumanCatalogueProcess process) =>
        new(layout, process, lease, [], PenumbraModFolder, "hv6-shared", () => false, _ => true, _ => long.MaxValue / 4)
        {
            Locks = Locks(),
            Compression = compression,
        };

    private FileStorageLocks Locks() => new(layout);

    private StorageCommitRecord Commit()
    {
        Assert.Equal(StorageReadStatus.Read, StorageFiles.Read(layout.CommitPath, out StorageCommitRecord? commit));
        return commit!;
    }

    private StorageLocationState State(StorageCommitRecord? commit = null)
    {
        var at = commit ?? Commit();
        var record = StorageCompressionStates.Current(layout);
        Assert.NotNull(record);
        return record!.LocationOrNew(at.CatalogueId, at.Root);
    }

    private string FolderPath(string name) => StorageCompressionFolders.PathOf(layout, null, name);

    private static string Hash(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    private static void CopyFolder(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }

    private sealed class Crash : Exception
    {
    }

    private sealed class FakeLease : IStorageMoveLease
    {
        public string? Value { get; set; }

        public string? Read() => Value;

        public void Write(string? value) => Value = value;
    }

    /// <summary>The slots of one process: always free unless the test says otherwise; the maintenance byte recorded.</summary>
    private sealed class FakeSlots : IStorageSlots
    {
        public bool Full { get; set; }

        public bool OthersInUse { get; set; }

        public bool MaintenanceElsewhere { get; set; }

        public bool MaintenanceHeld { get; private set; }

        public int MaintenanceTaken { get; private set; }

        public int SlotsReleased { get; private set; }

        public StorageSlotHold? TryTakeSlot() => Full ? null : new FakeSlotHold(this);

        public StorageLockHold? TryMaintenance()
        {
            if (MaintenanceElsewhere || MaintenanceHeld)
                return null;
            MaintenanceHeld = true;
            MaintenanceTaken++;
            return new Maintenance(this);
        }

        public bool OtherSlotsInUse(int ownSlot) => OthersInUse;

        // Named FakeSlotHold, so it no longer shares its name with the Slot property it overrides.
        private sealed class FakeSlotHold(FakeSlots owner) : StorageSlotHold
        {
            public override int Slot => 0;

            protected override void Release() => owner.SlotsReleased++;
        }

        private sealed class Maintenance(FakeSlots owner) : StorageLockHold
        {
            public override bool Exclusive => true;

            protected override void Release() => owner.MaintenanceHeld = false;
        }
    }

    /// <summary>NTFS compression simulated over real files: real handles with the worker's sharing, "compressed" a set of paths.</summary>
    private sealed class FakeCompression : IFileCompression
    {
        public HashSet<string> Compressed { get; } = new(StringComparer.OrdinalIgnoreCase);

        public List<string> Log { get; } = [];

        public Func<string, CompressionCall> SetResult { get; set; } = _ => CompressionCall.Done;

        /// <summary>A forced result for opening a path (null: open it for real).</summary>
        public Func<string, CompressionOpen?> OpenOverride { get; set; } = _ => null;

        public string? VolumeRefusal(string folder) => null;

        public bool? IsFolderCompressed(string folder) => Directory.Exists(folder) ? Compressed.Contains(folder) : null;

        public bool SetFolder(string folder, bool on)
        {
            Add((on ? "folder-on " : "folder-off ") + folder);
            if (on)
                Compressed.Add(folder);
            else
                Compressed.Remove(folder);
            return true;
        }

        public CompressionOpen Open(string path, bool write, out ICompressionFile? file)
        {
            file = null;
            if (OpenOverride(path) is { } forced)
                return forced;
            FileStream stream;
            try
            {
                stream = new FileStream(path, FileMode.Open, write ? FileAccess.ReadWrite : FileAccess.Read, write ? FileShare.None : FileShare.Read);
            }
            catch (FileNotFoundException)
            {
                return CompressionOpen.Failed;
            }
            catch (IOException)
            {
                return CompressionOpen.Busy;
            }
            Add((write ? "open-write " : "open-read ") + path);
            file = new FakeFile(this, path, stream);
            return CompressionOpen.Opened;
        }

        public long? OnDiskBytes(string path) => Compressed.Contains(path) ? new FileInfo(path).Length / 2 : new FileInfo(path).Length;

        private void Add(string entry)
        {
            lock (Log)
                Log.Add(entry);
        }

        private sealed class FakeFile(FakeCompression owner, string path, FileStream stream) : ICompressionFile
        {
            public bool? IsCompressed() => owner.Compressed.Contains(path);

            public CompressionCall Set(bool on)
            {
                owner.Add((on ? "set-on " : "set-off ") + path);
                var result = owner.SetResult(path);
                if (result == CompressionCall.Done)
                {
                    if (on)
                        owner.Compressed.Add(path);
                    else
                        owner.Compressed.Remove(path);
                }
                return result;
            }

            public int Read(Span<byte> buffer, long offset)
            {
                if (offset == 0)
                    owner.Add("read " + path);
                return RandomAccess.Read(stream.SafeFileHandle, buffer, offset);
            }

            public DateTime LastWriteTimeUtc
            {
                get => File.GetLastWriteTimeUtc(stream.SafeFileHandle);
                set => File.SetLastWriteTimeUtc(stream.SafeFileHandle, value);
            }

            public long? OnDiskBytes() => owner.Compressed.Contains(path) ? stream.Length / 2 : stream.Length;

            public void Dispose()
            {
                owner.Add("close " + path);
                stream.Dispose();
            }
        }
    }
}
