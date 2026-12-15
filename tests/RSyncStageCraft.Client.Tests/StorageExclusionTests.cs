using System.Security.Cryptography;
using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Storage;

namespace RSyncStageCraft.Tests;

/// <summary>
/// The storage in-use lock, the
/// read-only inspection and acquisition of the lock before startup writes. Synthetic
/// folders and lock files in a temporary folder only.
/// The retention registration is process-wide, so these tests run alone.
/// </summary>
[Collection(StorageInUseRetentionCollection.Name)]
public sealed class StorageExclusionTests : IDisposable
{
    private static readonly HumanCatalogueProcess GameA = new(4100, 638_000_000_000_000_001);
    private static readonly HumanCatalogueProcess GameB = new(4200, 638_000_000_000_000_002);

    private readonly string root = Path.Combine(Path.GetTempPath(), "rsc-s2-exclusion", Guid.NewGuid().ToString("N"));
    private readonly StorageLayout layout;
    private readonly string custom;
    private readonly FakeLease lease = new();
    private HumanCatalogueFixture? fixture;

    public StorageExclusionTests()
    {
        layout = new StorageLayout(Path.Combine(root, "config"));
        custom = Path.Combine(root, "elsewhere", "RSC data");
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
    public void SharedHoldsCoexistAndExcludeAnExclusiveHoldAndTheReverse()
    {
        var locks = new FileStorageLocks(layout);

        using (var first = locks.TryInUse(exclusive: false))
        using (var second = locks.TryInUse(exclusive: false))
        {
            Assert.NotNull(first);
            Assert.NotNull(second);
            Assert.False(first!.Exclusive);
            Assert.Null(locks.TryInUse(exclusive: true));
        }
        using (var exclusive = locks.TryInUse(exclusive: true))
        {
            Assert.NotNull(exclusive);
            Assert.True(exclusive!.Exclusive);
            Assert.Null(locks.TryInUse(exclusive: false));
            Assert.Null(locks.TryInUse(exclusive: true));
        }
        using (var again = locks.TryInUse(exclusive: true))
            Assert.NotNull(again);
        // The lock file is created once and never deleted.
        Assert.True(File.Exists(Path.Combine(layout.ConfigDirectory, FileStorageLocks.InUseFile)));
    }

    [Fact]
    public void TheRecordLockIsExclusiveAndIndependentOfTheInUseLock()
    {
        var locks = new FileStorageLocks(layout);

        using var record = locks.TryRecord();
        Assert.NotNull(record);
        Assert.True(record!.Exclusive);
        Assert.Null(locks.TryRecord());
        using var inUse = locks.TryInUse(exclusive: true);
        Assert.NotNull(inUse);
        Assert.True(File.Exists(Path.Combine(layout.ConfigDirectory, FileStorageLocks.RecordFile)));
    }

    [Fact]
    public void AHoldIsReleasedOnceAndReleasingItAgainChangesNothing()
    {
        var locks = new FileStorageLocks(layout);
        var hold = locks.TryInUse(exclusive: true)!;
        hold.Dispose();
        using var other = locks.TryInUse(exclusive: true);
        Assert.NotNull(other);
        hold.Dispose();
        // The second dispose did not touch the other hold.
        Assert.Null(locks.TryInUse(exclusive: false));
    }

    [Fact]
    public void ALockFileThatIsALinkIsNeverOpened()
    {
        var target = Path.Combine(root, "elsewhere-lock");
        File.WriteAllText(target, "");
        var link = Path.Combine(layout.ConfigDirectory, FileStorageLocks.InUseFile);
        // A machine that cannot create the link fails this test; it never passes without its assertions.
        File.CreateSymbolicLink(link, target);
        Assert.NotNull(new FileInfo(link).LinkTarget);

        Assert.Null(new FileStorageLocks(layout).TryInUse(exclusive: false));
        Assert.Null(new FileStorageLocks(layout).TryInUse(exclusive: true));
    }

    [Fact]
    public void TheInspectionChangesNothingAndNamesWhatIsPresent()
    {
        SeedExistingInstall();
        Assert.Equal(StorageStartupKind.Ready, Resolve(GameA).Kind);
        Assert.Null(StoragePending.Choose(layout, custom, null, [], Mods, _ => true));
        File.WriteAllText(layout.JournalPath, "{ not a journal");
        var commit = StorageFiles.Read(layout.CommitPath, out StorageCommitRecord? read) == StorageReadStatus.Read ? read! : throw new InvalidOperationException();
        StorageFiles.Write(layout.CompressionPath, new StorageCompressionRecord(StorageCompressionRecord.CurrentFormat, StorageFiles.NewId(),
            StorageCompressionAction.Compress, commit.CatalogueId, commit.Generation, commit.Root, StorageCompressionState.Pending, 0, 0, 0, null));
        var before = Snapshot(root);

        var inspection = StorageStartupResolver.Inspect(Context(GameB));

        Assert.Equal(new StorageInspection(JournalPresent: true, MovePending: true, PassPending: true), inspection);
        Assert.True(inspection.NeedsExclusive);
        Assert.Equal(before, Snapshot(root));
    }

    [Fact]
    public void APendingChoiceEqualToTheActiveLocationNeedsOnlyTheSharedLock()
    {
        SeedExistingInstall();
        Resolve(GameA);
        StorageFiles.Write(layout.PendingPath, new StoragePendingChoice(StoragePendingChoice.CurrentFormat, null));

        Assert.False(StorageStartupResolver.Inspect(Context(GameA)).NeedsExclusive);
    }

    [Fact]
    public void AnUnreadablePassRecordStartsNothingAndNeedsNoExclusiveLock()
    {
        SeedExistingInstall();
        Resolve(GameA);
        File.WriteAllText(layout.CompressionPath, "{ not a pass record");

        Assert.False(StorageStartupResolver.Inspect(Context(GameA)).PassPending);
        var startup = Resolve(GameA);
        Assert.Equal(StorageStartupKind.Ready, startup.Kind);
        Assert.Contains(startup.Notes, note => note.Contains("compression choice could not be read", StringComparison.Ordinal));
        Assert.Equal("{ not a pass record", File.ReadAllText(layout.CompressionPath));
    }

    [Fact]
    public void WhileAnotherLoadHoldsTheExclusiveLockThisLoadChangesNothing()
    {
        SeedExistingInstall();
        var first = ResolveLocked(GameA);
        Assert.Equal(StorageStartupKind.Ready, first.Kind);
        first.Hold?.Dispose();
        // A pending choice equal to the active location (the unlocked load would delete it).
        StorageFiles.Write(layout.PendingPath, new StoragePendingChoice(StoragePendingChoice.CurrentFormat, null));
        using var elsewhere = new FileStorageLocks(layout).TryInUse(exclusive: true);
        Assert.NotNull(elsewhere);
        var before = Snapshot(root);

        var startup = ResolveLocked(GameB);

        Assert.Equal(StorageStartupKind.Unavailable, startup.Kind);
        Assert.Null(startup.Hold);
        Assert.Contains(startup.Notes, note => note.Contains(StorageStartupResolver.InUseBlocked, StringComparison.Ordinal));
        Assert.Equal(before, Snapshot(root));
        Assert.True(File.Exists(layout.PendingPath));
    }

    [Fact]
    public void WhileAnotherLoadHoldsTheExclusiveLockAMoveJournalIsNotRecovered()
    {
        SeedExistingInstall();
        ResolveLocked(GameA).Hold?.Dispose();
        File.WriteAllText(layout.JournalPath, "{ a journal this load must not touch");
        using var elsewhere = new FileStorageLocks(layout).TryInUse(exclusive: true);
        var before = Snapshot(root);

        var startup = ResolveLocked(GameB);

        Assert.Equal(StorageStartupKind.Unavailable, startup.Kind);
        Assert.Equal(before, Snapshot(root));
    }

    [Fact]
    public void AFirstInstallWaitsForAnExclusiveHolderAndCreatesNothing()
    {
        using var elsewhere = new FileStorageLocks(layout).TryInUse(exclusive: true);

        var startup = ResolveLocked(GameA);

        Assert.Equal(StorageStartupKind.Unavailable, startup.Kind);
        Assert.False(File.Exists(layout.CommitPath));
        Assert.False(Directory.Exists(layout.DefaultCatalogue));
    }

    // ---------- A first record is written by one load only ----------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TwoFirstLoadsLeaveOneConsistentIdentityAndTheSecondWritesNothingWhileTheFirstHoldsTheLock(bool existingLooks)
    {
        if (existingLooks)
            SeedExistingInstall();
        Assert.True(StorageStartupResolver.Inspect(Context(GameA)).FirstRecordPending);
        Assert.True(StorageStartupResolver.Inspect(Context(GameA)).NeedsExclusive);
        StorageStartup? second = null;
        string? duringSecond = null;
        string? beforeSecond = null;
        var locks = new ScriptedLocks(new FileStorageLocks(layout));
        locks.AfterGrant = exclusive =>
        {
            if (second is not null)
                return;
            // The first load holds the in-use lock and has written nothing yet; the second load runs to its end now.
            Assert.True(exclusive);
            beforeSecond = Fingerprint();
            second = ResolveLocked(GameB);
            duringSecond = Fingerprint();
        };

        var first = StorageStartupResolver.Resolve(Context(GameA) with { Locks = locks });

        Assert.NotNull(second);
        Assert.Equal(StorageStartupKind.Unavailable, second!.Kind);
        Assert.Null(second.Hold);
        Assert.Contains(second.Notes, note => note.Contains(StorageStartupResolver.FirstRecordBlocked, StringComparison.Ordinal));
        Assert.Equal(beforeSecond, duringSecond);
        Assert.Equal(StorageStartupKind.Ready, first.Kind);
        Assert.False(first.Hold!.Exclusive);
        var identity = Identity();

        // The second load, reloaded, adopts the first load's identity and rewrites nothing.
        var records = Fingerprint();
        var again = ResolveLocked(GameB);
        Assert.Equal(StorageStartupKind.Ready, again.Kind);
        Assert.Equal(identity, Identity());
        Assert.Equal(records, Fingerprint());
        again.Hold?.Dispose();
        first.Hold.Dispose();
        Assert.Equal(locks.Granted, locks.Released);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFirstRecordWrittenByAnotherLoadBeforeThisLoadsLockIsReadAgainAndAdoptedNotRewritten(bool existingLooks)
    {
        if (existingLooks)
            SeedExistingInstall();
        string? written = null;
        var locks = new ScriptedLocks(new FileStorageLocks(layout));
        locks.BeforeTry = _ =>
        {
            if (written is not null)
                return;
            // After this load's read-only inspection found no record, another load writes one and releases its lock.
            var other = ResolveLocked(GameB);
            Assert.Equal(StorageStartupKind.Ready, other.Kind);
            other.Hold?.Dispose();
            written = Fingerprint();
        };

        var startup = StorageStartupResolver.Resolve(Context(GameA) with { Locks = locks });

        Assert.NotNull(written);
        Assert.Equal(StorageStartupKind.Ready, startup.Kind);
        // The other load's identity stands: this load wrote no second catalogue id or record.
        Assert.Equal(written, Fingerprint());
        Identity();
        startup.Hold?.Dispose();
        Assert.Equal(locks.Granted, locks.Released);
    }

    [Fact]
    public void AFirstLoadWhileAnotherLoadHoldsTheSharedLockWritesNothing()
    {
        using var elsewhere = new FileStorageLocks(layout).TryInUse(exclusive: false);
        Assert.NotNull(elsewhere);
        var before = Snapshot(root);

        var startup = ResolveLocked(GameA);

        Assert.Equal(StorageStartupKind.Unavailable, startup.Kind);
        Assert.Null(startup.Hold);
        Assert.Contains(startup.Notes, note => note.Contains(StorageStartupResolver.FirstRecordBlocked, StringComparison.Ordinal));
        Assert.Equal(before, Snapshot(root));
        Assert.False(File.Exists(layout.CommitPath));
    }

    [Fact]
    public void WhileAnotherLoadHoldsTheSharedLockAPendingMoveIsPostponedWithItsChoiceKept()
    {
        SeedExistingInstall();
        ResolveLocked(GameA).Hold?.Dispose();
        Assert.Null(StoragePending.Choose(layout, custom, null, [], Mods, _ => true));
        using var elsewhere = new FileStorageLocks(layout).TryInUse(exclusive: false);
        var pending = File.ReadAllBytes(layout.PendingPath);

        var startup = ResolveLocked(GameB);

        Assert.Equal(StorageStartupKind.Ready, startup.Kind);
        Assert.True(startup.HasPending);
        Assert.NotNull(startup.Hold);
        Assert.False(startup.Hold!.Exclusive);
        Assert.Contains(startup.Notes, note => note.Contains("postponed", StringComparison.Ordinal));
        Assert.Equal(pending, File.ReadAllBytes(layout.PendingPath));
        Assert.False(File.Exists(layout.JournalPath));
        Assert.False(Directory.Exists(custom));
        startup.Hold.Dispose();
    }

    [Fact]
    public void WhileAnotherLoadHoldsTheSharedLockAMoveJournalLeavesThisLoadUnavailable()
    {
        SeedExistingInstall();
        ResolveLocked(GameA).Hold?.Dispose();
        File.WriteAllText(layout.JournalPath, "{ a journal");
        using var elsewhere = new FileStorageLocks(layout).TryInUse(exclusive: false);
        var before = Snapshot(root);

        var startup = ResolveLocked(GameB);

        Assert.Equal(StorageStartupKind.Unavailable, startup.Kind);
        Assert.Null(startup.Hold);
        Assert.Equal(before, Snapshot(root));
    }

    [Fact]
    public void AReadyLoadKeepsItsSharedLockAndAnotherReadyLoadMayJoinIt()
    {
        SeedExistingInstall();
        var first = ResolveLocked(GameA);
        var second = ResolveLocked(GameB);

        Assert.Equal(StorageStartupKind.Ready, first.Kind);
        Assert.Equal(StorageStartupKind.Ready, second.Kind);
        Assert.False(first.Hold!.Exclusive);
        Assert.False(second.Hold!.Exclusive);
        Assert.Null(new FileStorageLocks(layout).TryInUse(exclusive: true));
        first.Hold.Dispose();
        second.Hold.Dispose();
        using var free = new FileStorageLocks(layout).TryInUse(exclusive: true);
        Assert.NotNull(free);
    }

    // ---------- changes between the inspection and the locked re-read ----------

    [Fact]
    public void AJournalThatAppearsBeforeTheSharedReReadLeavesTheLoadUnavailableWithNothingChanged()
    {
        SeedExistingInstall();
        ResolveLocked(GameA).Hold?.Dispose();
        var locks = new ScriptedLocks(new FileStorageLocks(layout))
        {
            // Another process starts a move after this load's inspection, before its re-read.
            AfterGrant = _ => File.WriteAllText(layout.JournalPath, "{ written by another load"),
        };
        string? before = null;
        locks.AfterGrant += _ => before = Fingerprint();

        var startup = StorageStartupResolver.Resolve(Context(GameB) with { Locks = locks });

        Assert.Equal(StorageStartupKind.Unavailable, startup.Kind);
        Assert.Null(startup.Hold);
        Assert.Contains(startup.Notes, note => note.Contains(StorageStartupResolver.ChangedWhileStarting, StringComparison.Ordinal));
        Assert.Equal(before, Fingerprint());
        Assert.Equal(locks.Granted, locks.Released);
    }

    [Fact]
    public void AChoiceThatAppearsBeforeTheSharedReReadIsPostponedNotStarted()
    {
        SeedExistingInstall();
        ResolveLocked(GameA).Hold?.Dispose();
        var locks = new ScriptedLocks(new FileStorageLocks(layout))
        {
            AfterGrant = granted => Assert.Null(StoragePending.Choose(layout, custom, null, [], Mods, static folder => true)),
        };

        var startup = StorageStartupResolver.Resolve(Context(GameB) with { Locks = locks });

        Assert.Equal(StorageStartupKind.Ready, startup.Kind);
        Assert.True(startup.HasPending);
        Assert.False(startup.Hold!.Exclusive);
        Assert.False(File.Exists(layout.JournalPath));
        Assert.True(File.Exists(layout.PendingPath));
        startup.Hold.Dispose();
    }

    [Fact]
    public void AnExclusiveLoadWithNoMoveToStartDowngradesAndIsUnavailableWhenTheSharedLockIsTakenInBetween()
    {
        SeedExistingInstall();
        ResolveLocked(GameA).Hold?.Dispose();
        Assert.Null(StoragePending.Choose(layout, custom, null, [], Mods, _ => true));
        // The move is refused (files still held in this game process), so no move starts and the exclusive hold is given up.
        var locks = new ScriptedLocks(new FileStorageLocks(layout));
        StorageLockHold? thief = null;
        locks.AfterRelease = exclusive =>
        {
            if (exclusive)
                thief = new FileStorageLocks(layout).TryInUse(exclusive: true);
        };
        var context = Context(GameB, retentionMarkerSet: true) with { Locks = locks };

        var startup = StorageStartupResolver.Resolve(context);

        Assert.NotNull(thief);
        Assert.Equal(StorageStartupKind.Unavailable, startup.Kind);
        Assert.Null(startup.Hold);
        Assert.True(File.Exists(layout.PendingPath));
        thief!.Dispose();
    }

    [Fact]
    public void AnExclusiveLoadWithNoMoveToStartKeepsASharedLock()
    {
        SeedExistingInstall();
        ResolveLocked(GameA).Hold?.Dispose();
        Assert.Null(StoragePending.Choose(layout, custom, null, [], Mods, _ => true));

        var startup = StorageStartupResolver.Resolve(Context(GameB, retentionMarkerSet: true) with { Locks = new FileStorageLocks(layout) });

        Assert.Equal(StorageStartupKind.Ready, startup.Kind);
        Assert.True(startup.HasPending);
        Assert.False(startup.Hold!.Exclusive);
        using (var other = new FileStorageLocks(layout).TryInUse(exclusive: false))
            Assert.NotNull(other);
        startup.Hold.Dispose();
    }

    // ---------- the move worker owns the exclusive lock ----------

    [Fact]
    public async Task AStartingMoveHoldsTheExclusiveLockAndItsWorkerReleasesItAfterTheLease()
    {
        SeedExistingInstall();
        ResolveLocked(GameA).Hold?.Dispose();
        Assert.Null(StoragePending.Choose(layout, custom, null, [], Mods, _ => true));
        var locks = new ScriptedLocks(new FileStorageLocks(layout));
        string? leaseAtRelease = "unset";
        locks.AfterRelease = exclusive =>
        {
            if (exclusive)
                leaseAtRelease = lease.Value;
        };

        var startup = StorageStartupResolver.Resolve(Context(GameA) with { Locks = locks });

        Assert.Equal(StorageStartupKind.MoveStarting, startup.Kind);
        Assert.True(startup.Hold!.Exclusive);
        Assert.Null(new FileStorageLocks(layout).TryInUse(exclusive: false));
        var worker = StorageMoveWorker.Begin(layout, startup.Plan!, lease, GameA, "load", out var refusal);
        Assert.Null(refusal);
        worker!.Own(startup.Hold);
        using (var second = new FileStorageLocks(layout).TryRecord())
            Assert.Throws<InvalidOperationException>(() => worker.Own(second!));

        var (outcome, _) = await worker.RunAsync(CancellationToken.None);

        Assert.Equal(StorageMoveOutcome.Finished, outcome);
        Assert.Null(leaseAtRelease);
        using var free = new FileStorageLocks(layout).TryInUse(exclusive: true);
        Assert.NotNull(free);
    }

    [Fact]
    public async Task AWorkerThatStopsStillReleasesItsLockLast()
    {
        SeedExistingInstall();
        ResolveLocked(GameA).Hold?.Dispose();
        Assert.Null(StoragePending.Choose(layout, custom, null, [], Mods, _ => true));
        var startup = ResolveLocked(GameA);
        var worker = StorageMoveWorker.Begin(layout, startup.Plan!, lease, GameA, "load", out _)!;
        worker.Own(startup.Hold!);

        await worker.RunAsync(new CancellationToken(canceled: true));

        Assert.Null(lease.Value);
        using var free = new FileStorageLocks(layout).TryInUse(exclusive: true);
        Assert.NotNull(free);
    }

    [Fact]
    public void ASharedLockDetachedWithRetainedFilesKeepsTheNextLoadFromMovingAndItsJournalIsKept()
    {
        SeedExistingInstall();
        // Load A: Ready, shared lock registered, then an unload that retains a file.
        var a = ResolveLocked(GameA);
        Assert.Equal(StorageStartupKind.Ready, a.Kind);
        var stream = FileStorageLocks.StreamOf(a.Hold!);
        Assert.NotNull(stream);
        StorageInUseRetention.Register(stream!);
        Assert.True(HumanCatalogueJournal.TryWrite(layout.DefaultCatalogue, GameA, [new string('e', 64)]));
        var log = new List<string>();
        StorageInUseRetention.DetachWithRetained(HumanCatalogueHoldSet.DetachHandle, log.Add, "test ");
        Assert.Contains(log, line => line.Contains("stays held", StringComparison.Ordinal));
        // Releasing A's hold afterwards does not close the detached handle.
        a.Hold!.Dispose();
        Assert.Null(new FileStorageLocks(layout).TryInUse(exclusive: true));

        // Load B (another game process): its move is postponed and A's journal is kept byte-identical.
        Assert.Null(StoragePending.Choose(layout, custom, null, [], Mods, _ => true));
        var journalPath = Path.Combine(layout.DefaultCatalogue, HumanCatalogueJournal.FileName);
        var journalBytes = File.ReadAllBytes(journalPath);
        var b = StorageStartupResolver.Resolve(Context(GameB) with
        {
            Locks = new FileStorageLocks(layout),
            JournalCleanup = JournalCleanupFakes.Answering(ProcessPresence.Present),
        });

        Assert.Equal(StorageStartupKind.Ready, b.Kind);
        Assert.True(b.HasPending);
        Assert.False(b.Hold!.Exclusive);
        Assert.Equal(journalBytes, File.ReadAllBytes(journalPath));
        Assert.False(Directory.Exists(custom));
        b.Hold.Dispose();
    }

    [Fact]
    public void ADetachThatFailsReleasesTheSharedLockAndSaysSo()
    {
        SeedExistingInstall();
        var a = ResolveLocked(GameA);
        StorageInUseRetention.Register(FileStorageLocks.StreamOf(a.Hold!)!);
        var log = new List<string>();

        StorageInUseRetention.DetachWithRetained(_ => false, log.Add, "test ");

        Assert.Contains(log, line => line.Contains("could not be kept", StringComparison.Ordinal));
        using var free = new FileStorageLocks(layout).TryInUse(exclusive: true);
        Assert.NotNull(free);
        a.Hold!.Dispose();
    }

    [Fact]
    public void AReleasedHoldIsNotDetachedByALaterUnload()
    {
        SeedExistingInstall();
        var a = ResolveLocked(GameA);
        StorageInUseRetention.Register(FileStorageLocks.StreamOf(a.Hold!)!);
        a.Hold!.Dispose();
        var called = false;

        StorageInUseRetention.DetachWithRetained(_ => called = true, _ => { }, "test ");

        Assert.False(called);
    }

    // ---------- a foreign retention journal at the move ----------

    [Fact]
    public void AMoveWithAForeignJournalWhoseProcessMayBePresentIsRefusedAndTheJournalKept()
    {
        SeedExistingInstall();
        ResolveLocked(GameA).Hold?.Dispose();
        Assert.True(HumanCatalogueJournal.TryWrite(layout.DefaultCatalogue, GameA, [new string('e', 64)]));
        var journalPath = Path.Combine(layout.DefaultCatalogue, HumanCatalogueJournal.FileName);
        var journalBytes = File.ReadAllBytes(journalPath);
        Assert.Null(StoragePending.Choose(layout, custom, null, [], Mods, _ => true));

        foreach (var answer in new[] { ProcessPresence.Present, ProcessPresence.Unknown })
        {
            var startup = StorageStartupResolver.Resolve(Context(GameB) with
            {
                Locks = new FileStorageLocks(layout),
                JournalCleanup = JournalCleanupFakes.Answering(answer),
            });

            Assert.NotEqual(StorageStartupKind.MoveStarting, startup.Kind);
            Assert.True(startup.HasPending);
            Assert.Contains(startup.Notes, note => note.Contains(StorageStartupResolver.ForeignJournalNote, StringComparison.Ordinal));
            Assert.Equal(journalBytes, File.ReadAllBytes(journalPath));
            Assert.False(File.Exists(layout.JournalPath));
            startup.Hold?.Dispose();
        }
    }

    private void SeedExistingInstall()
    {
        fixture = HumanCatalogueFixture.Create();
        CopyFolder(fixture.Root, layout.DefaultCatalogue);
    }

    /// <summary>The record's catalogue id, which must equal the id the active saved looks folder carries.</summary>
    private string Identity()
    {
        Assert.Equal(StorageReadStatus.Read, StorageFiles.Read(layout.CommitPath, out StorageCommitRecord? commit));
        Assert.Equal(StorageReadStatus.Read, StorageFiles.ReadCatalogueId(layout.Catalogue(commit!.Root), out var id));
        Assert.Equal(commit.CatalogueId, id);
        return id!;
    }

    private StorageStartupContext Context(HumanCatalogueProcess process, bool retentionMarkerSet = false) =>
        new(layout, process, lease, [], Mods, "hv6-shared", () => retentionMarkerSet, _ => true, _ => long.MaxValue / 4);

    private string? ModsFolder() => Path.Combine(root, "penumbra-mods");

    private Func<string?> Mods => ModsFolder;

    private StorageStartup Resolve(HumanCatalogueProcess process) => StorageStartupResolver.Resolve(Context(process));

    /// <summary>A resolve with the real lock files.</summary>
    private StorageStartup ResolveLocked(HumanCatalogueProcess process) =>
        StorageStartupResolver.Resolve(Context(process) with { Locks = new FileStorageLocks(layout) });

    /// <summary>Every file under the test root except the lock files (which a lock opens), with its hash.</summary>
    private string Fingerprint() => string.Join('\n', Snapshot(root).Select(pair => pair.Key + " " + pair.Value));

    private static Dictionary<string, string> Snapshot(string folder)
    {
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!Directory.Exists(folder))
            return found;
        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        {
            var name = Path.GetFileName(file);
            if (name is FileStorageLocks.InUseFile or FileStorageLocks.RecordFile)
                continue;
            found[Path.GetRelativePath(folder, file).Replace('\\', '/')] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
        }
        return found;
    }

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

    private sealed class FakeLease : IStorageMoveLease
    {
        public string? Value { get; set; }

        public string? Read() => Value;

        public void Write(string? value) => Value = value;
    }

    /// <summary>Real locks with hooks after each grant and each release (another process acting in between).</summary>
    private sealed class ScriptedLocks(IStorageLocks inner) : IStorageLocks
    {
        /// <summary>Before each in-use try (another process acting between the inspection and the lock).</summary>
        public Action<bool>? BeforeTry { get; set; }

        public Action<bool>? AfterGrant { get; set; }

        public Action<bool>? AfterRelease { get; set; }

        public int Granted { get; private set; }

        public int Released { get; private set; }

        public StorageLockHold? TryInUse(bool exclusive)
        {
            BeforeTry?.Invoke(exclusive);
            var hold = inner.TryInUse(exclusive);
            if (hold is null)
                return null;
            Granted++;
            var wrapped = new Wrapped(this, hold);
            try
            {
                AfterGrant?.Invoke(exclusive);
            }
            catch
            {
                // A failing hook releases what it was granted, so a failing test leaks no lock.
                wrapped.Dispose();
                throw;
            }
            return wrapped;
        }

        public StorageLockHold? TryRecord() => inner.TryRecord();

        private sealed class Wrapped(ScriptedLocks owner, StorageLockHold inner) : StorageLockHold
        {
            public override bool Exclusive => inner.Exclusive;

            protected override void Release()
            {
                inner.Dispose();
                owner.Released++;
                owner.AfterRelease?.Invoke(inner.Exclusive);
            }
        }
    }
}

/// <summary><see cref="StorageInUseRetention"/> is process-wide; its tests run with no other test in parallel.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class StorageInUseRetentionCollection
{
    public const string Name = "S2 storage in-use retention";
}
