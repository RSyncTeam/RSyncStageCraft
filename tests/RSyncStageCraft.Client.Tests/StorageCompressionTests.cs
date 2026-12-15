using System.Security.Cryptography;
using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Storage;

namespace RSyncStageCraft.Tests;

/// <summary>
/// The pass record, its
/// admission at load, the worker, and the folder ownership sequences. A fake
/// <see cref="IFileCompression"/> over real files in a temporary folder (no
/// native call); the real lock files.
/// </summary>
public sealed class StorageCompressionTests : IDisposable
{
    private static readonly HumanCatalogueProcess GameA = new(4100, 638_000_000_000_000_001);
    private static readonly HumanCatalogueProcess GameB = new(4200, 638_000_000_000_000_002);

    private readonly string root = Path.Combine(Path.GetTempPath(), "rsc-s2-compression", Guid.NewGuid().ToString("N"));
    private readonly StorageLayout layout;
    private readonly FakeLease lease = new();
    private readonly FakeCompression compression = new();
    private HumanCatalogueFixture? fixture;

    public StorageCompressionTests()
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
    public void AChoiceWritesAPendingPassBoundToTheActiveLayout()
    {
        Install();

        Assert.Null(StorageCompressionPass.Choose(layout, Locks(), StorageCompressionAction.Compress));

        var record = Pass();
        var commit = Commit();
        Assert.Equal(StorageCompressionState.Pending, record.State);
        Assert.Equal(0, record.Attempts);
        Assert.True(StorageFiles.IsId(record.PassId));
        Assert.True(record.BoundTo(commit));
        // A second choice is refused while the first is pending.
        Assert.NotNull(StorageCompressionPass.Choose(layout, Locks(), StorageCompressionAction.Verify));
        Assert.Equal(record, Pass());
    }

    [Fact]
    public void AChoiceIsRefusedWhileAMoveIsPending()
    {
        Install();
        Assert.Null(StoragePending.Choose(layout, Path.Combine(root, "elsewhere"), null, [], () => Path.Combine(root, "mods"), _ => true));

        Assert.NotNull(StorageCompressionPass.Choose(layout, Locks(), StorageCompressionAction.Compress));
        Assert.False(File.Exists(layout.CompressionPath));
    }

    [Fact]
    public void AChoiceOrWithdrawalWhileTheRecordLockIsHeldElsewhereWritesNothing()
    {
        Install();
        Assert.Null(StorageCompressionPass.Choose(layout, Locks(), StorageCompressionAction.Compress));
        var before = File.ReadAllBytes(layout.CompressionPath);
        using (var elsewhere = Locks().TryRecord())
        {
            Assert.NotNull(elsewhere);
            Assert.Contains(StorageCompressionPass.LockHeld, StorageCompressionPass.Withdraw(layout, Locks()));
            Assert.Equal(before, File.ReadAllBytes(layout.CompressionPath));
        }
        File.Delete(layout.CompressionPath);
        using (var elsewhere = Locks().TryRecord())
        {
            Assert.Contains(StorageCompressionPass.LockHeld, StorageCompressionPass.Choose(layout, Locks(), StorageCompressionAction.Verify));
            Assert.False(File.Exists(layout.CompressionPath));
        }
    }

    [Fact]
    public void AWithdrawalEndsThePassAndATerminalRecordNeverStartsOne()
    {
        Install();
        Assert.Null(StorageCompressionPass.Choose(layout, Locks(), StorageCompressionAction.Compress));
        var id = Pass().PassId;

        Assert.Null(StorageCompressionPass.Withdraw(layout, Locks()));

        Assert.Equal(StorageCompressionState.Withdrawn, Pass().State);
        Assert.Equal(id, Pass().PassId);
        var startup = ResolvePass(GameA);
        Assert.Equal(StorageStartupKind.Ready, startup.Kind);
        Assert.Equal(StorageCompressionState.Withdrawn, Pass().State);
        Assert.Empty(compression.Log);
        startup.Hold?.Dispose();
    }

    [Fact]
    public void APendingPassIsAdmittedUnderBothLocksWithItsLeaseAndItsFirstAttempt()
    {
        Install();
        Choose(StorageCompressionAction.Compress);

        var startup = ResolvePass(GameA);

        Assert.Equal(StorageStartupKind.CompressionStarting, startup.Kind);
        Assert.Null(startup.CatalogueRoot);
        Assert.True(startup.Hold!.Exclusive);
        Assert.NotNull(startup.RecordHold);
        var record = Pass();
        Assert.Equal(StorageCompressionState.Running, record.State);
        Assert.Equal(1, record.Attempts);
        Assert.Equal(GameA.Id, record.ProcessId);
        Assert.Equal(StorageMoveLease.CompressionValue(record.PassId, GameA), lease.Value);
        Assert.Equal(record, startup.Pass!.Record);
        // Another load can take neither lock.
        Assert.Null(Locks().TryInUse(exclusive: false));
        Assert.Null(Locks().TryRecord());
        // A reload in this game process is refused with the compression text while the lease is held.
        var reload = StorageStartupResolver.Resolve(Context(GameA));
        Assert.Equal(StorageStartupKind.Unavailable, reload.Kind);
        Assert.Contains(reload.Notes, note => note.Contains("compression pass from an earlier load", StringComparison.Ordinal));
        startup.Hold.Dispose();
        startup.RecordHold!.Dispose();
    }

    [Fact]
    public void AnotherProcessesCompressionLeaseDoesNotBlockAndAnUnknownValueDoes()
    {
        Install();
        lease.Value = StorageMoveLease.CompressionValue(new string('c', 32), GameB);
        Assert.Equal(StorageStartupKind.Ready, Dispose(StorageStartupResolver.Resolve(Context(GameA))).Kind);
        lease.Value = "rsc-compress-2 something";
        Assert.Equal(StorageStartupKind.Unavailable, StorageStartupResolver.Resolve(Context(GameA)).Kind);
    }

    [Theory]
    [InlineData("no native compression")]
    [InlineData("volume")]
    [InlineData("not local")]
    [InlineData("marker")]
    [InlineData("own journal")]
    public void ARefusedAdmissionChangesNothingAndTheLoadIsASharedReadyLoad(string refusal)
    {
        Install();
        Choose(StorageCompressionAction.Compress);
        var context = Context(GameA);
        switch (refusal)
        {
            case "no native compression":
                context = context with { Compression = null };
                break;
            case "volume":
                compression.Volume = "the drive does not support NTFS compression";
                break;
            case "not local":
                context = context with { IsLocalFixed = _ => false };
                break;
            case "marker":
                context = context with { RetentionMarkerSet = () => true };
                break;
            default:
                Assert.True(HumanCatalogueJournal.TryWrite(layout.DefaultCatalogue, GameA, [new string('e', 64)]));
                break;
        }
        var before = File.ReadAllBytes(layout.CompressionPath);

        var startup = StorageStartupResolver.Resolve(context);

        Assert.Equal(StorageStartupKind.Ready, startup.Kind);
        Assert.False(startup.Hold!.Exclusive);
        Assert.Null(startup.RecordHold);
        Assert.Contains(startup.Notes, note => note.Contains("compression pass was not started", StringComparison.Ordinal));
        Assert.Equal(before, File.ReadAllBytes(layout.CompressionPath));
        Assert.Null(lease.Value);
        Assert.DoesNotContain(compression.Log, entry => entry.StartsWith("set", StringComparison.Ordinal));
        startup.Hold.Dispose();
    }

    [Theory]
    [InlineData(ProcessPresence.Present)]
    [InlineData(ProcessPresence.Unknown)]
    public void RegressionThreeAForeignJournalWhoseProcessMayLiveRefusesAndIsKept(ProcessPresence presence)
    {
        Install();
        Choose(StorageCompressionAction.Compress);
        foreach (var journalRoot in new[] { layout.DefaultCatalogue, layout.SharedRoot("hv6-shared") })
        {
            Assert.True(HumanCatalogueJournal.TryWrite(journalRoot, GameB, [new string('e', 64)]));
            var journal = Path.Combine(journalRoot, HumanCatalogueJournal.FileName);
            var bytes = File.ReadAllBytes(journal);
            var record = File.ReadAllBytes(layout.CompressionPath);

            var startup = StorageStartupResolver.Resolve(Context(GameA) with { JournalCleanup = JournalCleanupFakes.Answering(presence) });

            Assert.Equal(StorageStartupKind.Ready, startup.Kind);
            Assert.False(startup.Hold!.Exclusive);
            Assert.Contains(startup.Notes, note => note.Contains(StorageStartupResolver.ForeignJournalNote, StringComparison.Ordinal));
            Assert.Equal(bytes, File.ReadAllBytes(journal));
            Assert.Equal(record, File.ReadAllBytes(layout.CompressionPath));
            startup.Hold.Dispose();
            File.Delete(journal);
        }
    }

    [Fact]
    public void AForeignJournalWhoseProcessIdIsAbsentIsClearedUnderTheLockAndThePassStarts()
    {
        Install();
        Choose(StorageCompressionAction.Compress);
        Assert.True(HumanCatalogueJournal.TryWrite(layout.DefaultCatalogue, GameB, [new string('e', 64)]));

        var startup = StorageStartupResolver.Resolve(Context(GameA) with { JournalCleanup = JournalCleanupFakes.Answering(ProcessPresence.Absent) });

        Assert.Equal(StorageStartupKind.CompressionStarting, startup.Kind);
        Assert.False(File.Exists(Path.Combine(layout.DefaultCatalogue, HumanCatalogueJournal.FileName)));
        Release(startup);
    }

    [Fact]
    public void ADecompressionIsAdmittedOnlyOnAFreshMeasurementWithAMargin()
    {
        Install();
        SeedCache(3);
        Choose(StorageCompressionAction.Decompress);
        var record = File.ReadAllBytes(layout.CompressionPath);

        compression.OnDisk = _ => null;
        Assert.Contains(Dispose(StorageStartupResolver.Resolve(Context(GameA))).Notes, note => note.Contains("size on disk could not be read", StringComparison.Ordinal));
        compression.OnDisk = path => new FileInfo(path).Length / 2;
        Assert.Contains(Dispose(StorageStartupResolver.Resolve(Context(GameA) with { FreeBytes = _ => null })).Notes,
            note => note.Contains("free space could not be read", StringComparison.Ordinal));
        Assert.Contains(Dispose(StorageStartupResolver.Resolve(Context(GameA) with { FreeBytes = _ => StorageStartupResolver.MinimumMarginBytes })).Notes,
            note => note.Contains("not enough free space", StringComparison.Ordinal));
        Assert.Equal(record, File.ReadAllBytes(layout.CompressionPath));

        var startup = StorageStartupResolver.Resolve(Context(GameA));
        Assert.Equal(StorageStartupKind.CompressionStarting, startup.Kind);
        Release(startup);
    }

    [Fact]
    public void APassChosenForAnEarlierLayoutIsSupersededAndNeverRuns()
    {
        Install();
        Choose(StorageCompressionAction.Compress);
        StorageFiles.Write(layout.CompressionPath, Pass() with { Generation = Commit().Generation + 1 });

        var startup = ResolvePass(GameA);

        Assert.Equal(StorageStartupKind.Ready, startup.Kind);
        Assert.Equal(StorageCompressionState.Superseded, Pass().State);
        Assert.Null(lease.Value);
        startup.Hold?.Dispose();
    }

    [Fact]
    public void AnInterruptedAttemptRunsOnceMoreAndThenIsAbandoned()
    {
        Install();
        Choose(StorageCompressionAction.Compress);
        StorageFiles.Write(layout.CompressionPath, Pass() with { State = StorageCompressionState.Running, Attempts = 1, ProcessId = GameB.Id });

        var second = ResolvePass(GameA);
        Assert.Equal(StorageStartupKind.CompressionStarting, second.Kind);
        Assert.Equal(2, Pass().Attempts);
        Release(second);

        var third = ResolvePass(GameA);
        Assert.Equal(StorageStartupKind.Ready, third.Kind);
        Assert.Equal(StorageCompressionState.Abandoned, Pass().State);
        Assert.Contains("two attempts", Pass().Result!.Text, StringComparison.Ordinal);
        third.Hold?.Dispose();
    }

    [Fact]
    public void AFailedRunningWriteStartsNothingReleasesTheLeaseAndUsesNoAttempt()
    {
        Install();
        Choose(StorageCompressionAction.Compress);
        var before = File.ReadAllBytes(layout.CompressionPath);

        var startup = StorageStartupResolver.Resolve(Context(GameA) with { PassWriter = (_, _) => false });

        Assert.Equal(StorageStartupKind.Ready, startup.Kind);
        Assert.Null(lease.Value);
        Assert.Equal(before, File.ReadAllBytes(layout.CompressionPath));
        Assert.Contains(startup.Notes, note => note.Contains("No attempt was used", StringComparison.Ordinal));
        Assert.Empty(compression.Log);
        startup.Hold?.Dispose();
    }

    [Fact]
    public void AMoveAndAPassPendingTogetherStartNeither()
    {
        Install();
        Choose(StorageCompressionAction.Compress);
        // A rolled-back build can record a move beside the pass.
        StorageFiles.Write(layout.PendingPath, new StoragePendingChoice(StoragePendingChoice.CurrentFormat, Path.Combine(root, "elsewhere")));

        var startup = ResolvePass(GameA);

        Assert.Equal(StorageStartupKind.Ready, startup.Kind);
        Assert.Contains(startup.Notes, note => note.Contains("both pending", StringComparison.Ordinal));
        Assert.Equal(StorageCompressionState.Pending, Pass().State);
        Assert.False(File.Exists(layout.JournalPath));
        startup.Hold?.Dispose();
    }

    [Fact]
    public void SimultaneousAdmissionStartsOnlyTheLoadHoldingTheRecordLock()
    {
        Install();
        Choose(StorageCompressionAction.Compress);
        var before = File.ReadAllBytes(layout.CompressionPath);

        // Load A holds the record lock (its admission in progress); load B's attempt writes nothing and starts nothing.
        using (var a = Locks().TryRecord())
        {
            var b = ResolvePass(GameB);
            Assert.Equal(StorageStartupKind.Ready, b.Kind);
            Assert.Contains(b.Notes, note => note.Contains(StorageStartupResolver.RecordLockBlocked, StringComparison.Ordinal));
            Assert.Equal(before, File.ReadAllBytes(layout.CompressionPath));
            b.Hold?.Dispose();
        }

        // Then A starts; B's later attempt finds both locks held and composes nothing.
        var started = ResolvePass(GameA);
        Assert.Equal(StorageStartupKind.CompressionStarting, started.Kind);
        var running = File.ReadAllBytes(layout.CompressionPath);
        var late = ResolvePass(GameB);
        Assert.Equal(StorageStartupKind.Unavailable, late.Kind);
        Assert.Equal(running, File.ReadAllBytes(layout.CompressionPath));
        Release(started);
    }

    [Fact]
    public void AMoveIsNotStartedWhileTheRecordLockIsHeldElsewhere()
    {
        Install();
        Assert.Null(StoragePending.Choose(layout, Path.Combine(root, "elsewhere"), null, [], () => Path.Combine(root, "mods"), _ => true));
        using var elsewhere = Locks().TryRecord();

        var startup = ResolvePass(GameA);

        Assert.Equal(StorageStartupKind.Ready, startup.Kind);
        Assert.True(startup.HasPending);
        Assert.False(File.Exists(layout.JournalPath));
        startup.Hold?.Dispose();
    }

    [Fact]
    public async Task ACompressionChangesOnlyScopeFilesThroughOneHandleEachAndRecordsItsResult()
    {
        Install();
        var cached = SeedCache(2);
        var outside = SeedOutOfScope();
        Choose(StorageCompressionAction.Compress);
        var stamps = cached.ToDictionary(path => path, File.GetLastWriteTimeUtc);
        var (worker, locks) = Start();

        var (outcome, _) = await worker.RunAsync(CancellationToken.None);

        Assert.Equal(StorageCompressionOutcome.Finished, outcome);
        var record = Pass();
        Assert.Equal(StorageCompressionState.Finished, record.State);
        var scope = StorageCompressionScope.List(layout, null).Files;
        Assert.Equal(scope.Count, record.Result!.Files);
        Assert.Equal(scope.Count, record.Result.Changed);
        // The cache's temporary folder is not listed at all; the other three are listed and skipped.
        Assert.True(record.Result.Skipped >= outside.Count - 1);
        foreach (var file in scope)
        {
            Assert.Contains(file.Path, compression.Compressed);
            // One open per file, and its close after the set, the hash and the restoration.
            var steps = compression.Log.Where(entry => entry.EndsWith(" " + file.Path, StringComparison.Ordinal)).Select(entry => entry.Split(' ')[0]).ToList();
            Assert.Equal(1, steps.Count(step => step == "open-write"));
            Assert.Equal("close", steps[^1]);
            Assert.True(steps.IndexOf("set-on") < steps.IndexOf("read"));
            Assert.True(steps.LastIndexOf("read") < steps.IndexOf("restore"));
        }
        foreach (var path in outside)
            Assert.DoesNotContain(path, compression.Compressed);
        // The cache's eviction order is kept.
        foreach (var (path, stamp) in stamps)
            Assert.Equal(stamp, File.GetLastWriteTimeUtc(path));
        // Release order: the terminal write, the lease, the in-use lock, the record lock.
        Assert.Equal(new[] { "in-use released (lease clear)", "record released (lease clear)" }, locks.Releases);
        Assert.Null(lease.Value);
    }

    [Fact]
    public async Task AHashMismatchStopsThePassKeepsTheFileAndChangesNothingFurther()
    {
        Install();
        SeedCache(3);
        Choose(StorageCompressionAction.Compress);
        var damaged = StorageCompressionScope.List(layout, null).Files.First().Path;
        File.WriteAllBytes(damaged, [1, 2, 3]);
        var (worker, _) = Start();

        var (outcome, text) = await worker.RunAsync(CancellationToken.None);

        Assert.Equal(StorageCompressionOutcome.Stopped, outcome);
        Assert.StartsWith("STOP", text, StringComparison.Ordinal);
        var record = Pass();
        Assert.Equal(StorageCompressionState.Stopped, record.State);
        Assert.Equal(Path.GetFileName(damaged).Replace(".blob", "", StringComparison.Ordinal), record.Result!.StopHash);
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(damaged));
        // Nothing after the mismatched file was opened.
        Assert.Single(compression.Log, entry => entry.StartsWith("open-write", StringComparison.Ordinal));
        // A Stopped record never reruns.
        var next = ResolvePass(GameA);
        Assert.Equal(StorageStartupKind.Ready, next.Kind);
        next.Hold?.Dispose();
    }

    [Fact]
    public async Task ABusyFileIsSkippedAndAVerifyChangesNothing()
    {
        Install();
        SeedCache(1);
        Choose(StorageCompressionAction.Verify);
        var busy = StorageCompressionScope.List(layout, null).Files.First().Path;
        using (new FileStream(busy, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var (worker, _) = Start();
            var (outcome, _) = await worker.RunAsync(CancellationToken.None);
            Assert.Equal(StorageCompressionOutcome.Finished, outcome);
        }
        var result = Pass().Result!;
        // Verify opens for read and shares read, so a reader does not make it busy.
        Assert.Equal(0, result.Busy);
        Assert.Equal(0, result.Changed);
        Assert.DoesNotContain(compression.Log, entry => entry.StartsWith("set", StringComparison.Ordinal) || entry.StartsWith("open-write", StringComparison.Ordinal));

        File.Delete(layout.CompressionPath);
        Choose(StorageCompressionAction.Compress);
        using (new FileStream(busy, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var (worker, _) = Start();
            await worker.RunAsync(CancellationToken.None);
        }
        Assert.Equal(1, Pass().Result!.Busy);
        Assert.DoesNotContain(busy, compression.Compressed);
    }

    [Fact]
    public async Task AFileStepThatFailsStopsThePassWithItsResultRecordedAndTheLocksReleased()
    {
        Install();
        Choose(StorageCompressionAction.Compress);
        compression.FailStamp = true;
        var (worker, locks) = Start();

        var (outcome, text) = await worker.RunAsync(CancellationToken.None);

        Assert.Equal(StorageCompressionOutcome.Stopped, outcome);
        Assert.Contains("IOException", text, StringComparison.Ordinal);
        Assert.Equal(StorageCompressionState.Stopped, Pass().State);
        Assert.NotNull(Pass().Result!.StopHash);
        Assert.DoesNotContain(compression.Log, entry => entry.StartsWith("set", StringComparison.Ordinal));
        Assert.Equal(2, locks.Releases.Count);
        Assert.Null(lease.Value);
    }

    [Fact]
    public async Task DiskFullStopsThePassAndFilesAlreadyChangedStayValid()
    {
        Install();
        Choose(StorageCompressionAction.Compress);
        compression.SetResult = _ => CompressionCall.DiskFull;
        var (worker, _) = Start();

        var (outcome, text) = await worker.RunAsync(CancellationToken.None);

        Assert.Equal(StorageCompressionOutcome.Stopped, outcome);
        Assert.Contains("disk full", text, StringComparison.Ordinal);
        Assert.Equal(StorageCompressionState.Stopped, Pass().State);
    }

    [Fact]
    public async Task ADecompressionStopsForLowSpaceBeforeAFile()
    {
        Install();
        foreach (var file in StorageCompressionScope.List(layout, null).Files)
            compression.Compressed.Add(file.Path);
        Choose(StorageCompressionAction.Decompress);
        var (worker, _) = Start(freeBytes: _ => 1);

        var (outcome, text) = await worker.RunAsync(CancellationToken.None);

        Assert.Equal(StorageCompressionOutcome.Stopped, outcome);
        Assert.Contains("low space", text, StringComparison.Ordinal);
        Assert.DoesNotContain(compression.Log, entry => entry.StartsWith("open", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnOrderlyUnloadGivesTheAttemptBack()
    {
        Install();
        Choose(StorageCompressionAction.Compress);
        var (worker, _) = Start();

        var (outcome, _) = await worker.RunAsync(new CancellationToken(canceled: true));

        Assert.Equal(StorageCompressionOutcome.Cancelled, outcome);
        var record = Pass();
        Assert.Equal(StorageCompressionState.Pending, record.State);
        Assert.Equal(0, record.Attempts);
        Assert.Null(lease.Value);
    }

    [Fact]
    public async Task ACrashMidPassCountsTheAttemptAndASecondCrashAbandonsIt()
    {
        Install();
        Choose(StorageCompressionAction.Compress);
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var (worker, _) = Start();
            worker.Checkpoint = (point, _) =>
            {
                if (point == "hashed")
                    throw new Crash();
            };
            await Assert.ThrowsAsync<Crash>(() => worker.RunAsync(CancellationToken.None));
            Assert.Equal(StorageCompressionState.Running, Pass().State);
            Assert.Equal(attempt, Pass().Attempts);
            Assert.Null(lease.Value);
            // The file being changed when it stopped is still whole: its hash is unchanged.
            foreach (var file in StorageCompressionScope.List(layout, null).Files)
                Assert.Equal(file.Hash, Hash(file.Path));
        }
        var last = ResolvePass(GameA);
        Assert.Equal(StorageStartupKind.Ready, last.Kind);
        Assert.Equal(StorageCompressionState.Abandoned, Pass().State);
        last.Hold?.Dispose();
    }

    [Fact]
    public async Task AWorkerNeverOverwritesARecordThatIsNoLongerItsAttempt()
    {
        Install();
        Choose(StorageCompressionAction.Compress);
        var (worker, _) = Start();
        // While it runs, the record becomes another attempt's (as a stale worker would find it).
        worker.Checkpoint = (point, _) =>
        {
            if (point == "closed" && Pass().State == StorageCompressionState.Running)
                StorageFiles.Write(layout.CompressionPath, Pass() with { State = StorageCompressionState.Withdrawn });
        };

        var (_, text) = await worker.RunAsync(CancellationToken.None);

        Assert.Equal(StorageCompressionState.Withdrawn, Pass().State);
        Assert.Contains("not recorded", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFailedTerminalWriteLeavesTheAttemptCounted()
    {
        Install();
        Choose(StorageCompressionAction.Compress);
        var (worker, _) = Start();
        worker.Writer = (_, _) => false;

        var (outcome, text) = await worker.RunAsync(CancellationToken.None);

        Assert.Equal(StorageCompressionOutcome.Finished, outcome);
        Assert.Contains("could not be recorded", text, StringComparison.Ordinal);
        Assert.Equal(StorageCompressionState.Running, Pass().State);
        Assert.Equal(1, Pass().Attempts);
    }

    [Fact]
    public void WhileTheSettingHasNeverBeenOnNothingIsTouchedWrittenOrCalled()
    {
        Install();
        SeedCacheFolders();
        var before = Snapshot(root);

        Assert.Empty(StorageCompressionFolders.Apply(layout, settingOn: false, compression, Locks()));

        Assert.False(File.Exists(layout.CompressionFoldersPath));
        Assert.Empty(compression.Log);
        Assert.Equal(before, Snapshot(root));
    }

    [Fact]
    public void EnablingSetsChildrenBeforeTheParentReloadsKeepOwnersAndDisablingClearsOnlyRscsParentFirst()
    {
        Install();
        SeedCacheFolders();
        var userShard = FolderPath(StorageCompressionFolders.ShardPrefix + "0a");
        Directory.CreateDirectory(userShard);
        compression.Compressed.Add(userShard);

        StorageCompressionFolders.Apply(layout, settingOn: true, compression, Locks());

        var entries = Folders().Entries.ToDictionary(entry => entry.Name);
        Assert.Equal(StorageFolderOwner.User, entries[StorageCompressionFolders.ShardPrefix + "0a"].Owner);
        Assert.Equal(StorageFolderOwner.Rsc, entries[StorageCompressionFolders.CacheBlobs].Owner);
        Assert.Equal(StorageFolderState.Set, entries[StorageCompressionFolders.CacheBlobs].State);
        Assert.Equal(256 + 3, entries.Count);
        foreach (var shard in StorageCompressionScope.ShardNames())
            Assert.True(Directory.Exists(FolderPath(StorageCompressionFolders.ShardPrefix + shard)));
        var sets = compression.Log.Where(entry => entry.StartsWith("folder-on ", StringComparison.Ordinal)).ToList();
        Assert.Equal("folder-on " + FolderPath(StorageCompressionFolders.CacheBlobs), sets[^1]);
        Assert.DoesNotContain("folder-on " + userShard, sets);

        // Reloads: every owner is kept, though the folders are now compressed.
        for (var reload = 0; reload < 3; reload++)
            StorageCompressionFolders.Apply(layout, settingOn: true, compression, Locks());
        Assert.Equal(entries.Values.Select(entry => (entry.Name, entry.Owner)), Folders().Entries.Select(entry => (entry.Name, entry.Owner)));

        compression.Log.Clear();
        StorageCompressionFolders.Apply(layout, settingOn: false, compression, Locks());

        var clears = compression.Log.Where(entry => entry.StartsWith("folder-off ", StringComparison.Ordinal)).ToList();
        Assert.Equal("folder-off " + FolderPath(StorageCompressionFolders.CacheBlobs), clears[0]);
        Assert.DoesNotContain("folder-off " + userShard, clears);
        Assert.Contains(userShard, compression.Compressed);
        var left = Assert.Single(Folders().Entries);
        Assert.Equal(StorageFolderOwner.User, left.Owner);

        // Re-enabling does not reclassify the user's shard.
        StorageCompressionFolders.Apply(layout, settingOn: true, compression, Locks());
        Assert.Equal(StorageFolderOwner.User, Folders().Entries.Single(entry => entry.Name == left.Name).Owner);
    }

    [Fact]
    public void AFreshInstallsMissingStoreBlobsFolderIsCreatedAndSetAtThisLoadBeforeTheStoreIsBuilt()
    {
        // A fresh install; the saved-look store has not been built, so its blobs folder does not exist yet.
        Dispose(StorageStartupResolver.Resolve(Context(GameA)));
        SeedCacheFolders();
        var blobs = FolderPath(StorageCompressionFolders.CatalogueBlobs);
        Assert.False(Directory.Exists(blobs));

        StorageCompressionFolders.Apply(layout, settingOn: true, compression, Locks());

        Assert.True(Directory.Exists(blobs));
        Assert.Contains(blobs, compression.Compressed);
        var entry = Folders().Entries.Single(entry => entry.Name == StorageCompressionFolders.CatalogueBlobs);
        Assert.Equal((StorageFolderOwner.Rsc, StorageFolderState.Set), (entry.Owner, entry.State));
        // Set with the other fixed folders, before the shards' parent.
        var sets = compression.Log.Where(line => line.StartsWith("folder-on ", StringComparison.Ordinal)).ToList();
        Assert.Contains("folder-on " + blobs, sets);
        Assert.Equal("folder-on " + FolderPath(StorageCompressionFolders.CacheBlobs), sets[^1]);

        // The store, built after, accepts the folder as it finds it.
        var store = new HumanCatalogueStore(layout.DefaultCatalogue);
        Assert.Equal(0, store.UsedBytes());
        Assert.True(Directory.Exists(blobs));

        // Disabling clears it as RSC's, parent order kept; the folder stays.
        compression.Log.Clear();
        StorageCompressionFolders.Apply(layout, settingOn: false, compression, Locks());
        Assert.Contains("folder-off " + blobs, compression.Log);
        Assert.DoesNotContain(blobs, compression.Compressed);
        Assert.True(Directory.Exists(blobs));
    }

    [Theory]
    [InlineData(true, StorageFolderOwner.User)]
    [InlineData(null, StorageFolderOwner.Uncertain)]
    public void AStoreBlobsFolderCreatedUnderACompressionRscDidNotSetIsNeverRscs(bool? createdCompressed, StorageFolderOwner expected)
    {
        Dispose(StorageStartupResolver.Resolve(Context(GameA)));
        SeedCacheFolders();
        var blobs = FolderPath(StorageCompressionFolders.CatalogueBlobs);
        // The new folder reads as compressed (it inherited the saved looks folder's attribute), or cannot be read.
        compression.Override[blobs] = createdCompressed;

        StorageCompressionFolders.Apply(layout, settingOn: true, compression, Locks());

        Assert.True(Directory.Exists(blobs));
        var entry = Folders().Entries.Single(entry => entry.Name == StorageCompressionFolders.CatalogueBlobs);
        Assert.Equal((expected, StorageFolderState.Set), (entry.Owner, entry.State));
        Assert.DoesNotContain("folder-on " + blobs, compression.Log);
        StorageCompressionFolders.Apply(layout, settingOn: false, compression, Locks());
        Assert.DoesNotContain("folder-off " + blobs, compression.Log);
    }

    [Fact]
    public void TheBlobsFoldersOwnerIsDecidedAgainWhenItHasToBeCreatedAgain()
    {
        Dispose(StorageStartupResolver.Resolve(Context(GameA)));
        SeedCacheFolders();
        var blobs = FolderPath(StorageCompressionFolders.CatalogueBlobs);
        compression.Override[blobs] = true;
        StorageCompressionFolders.Apply(layout, settingOn: true, compression, Locks());
        Assert.Equal(StorageFolderOwner.User, Folders().Entries.Single(entry => entry.Name == StorageCompressionFolders.CatalogueBlobs).Owner);
        // The folder goes away before the store's first write, and the saved looks folder is no longer compressed.
        Directory.Delete(blobs);
        compression.Override.Remove(blobs);
        compression.Log.Clear();

        StorageCompressionFolders.Apply(layout, settingOn: true, compression, Locks());

        var entry = Folders().Entries.Single(entry => entry.Name == StorageCompressionFolders.CatalogueBlobs);
        Assert.Equal((StorageFolderOwner.Rsc, StorageFolderState.Set), (entry.Owner, entry.State));
        Assert.Contains("folder-on " + blobs, compression.Log);
    }

    [Fact]
    public void ARunThatStopsAfterTheBlobsFolderAppearsNeverMakesRscClearACompressionItDidNotSet()
    {
        Dispose(StorageStartupResolver.Resolve(Context(GameA)));
        SeedCacheFolders();
        var blobs = FolderPath(StorageCompressionFolders.CatalogueBlobs);
        // The new folder inherits the saved looks folder's compression, and the run stops before its owner is recorded.
        compression.Override[blobs] = true;
        StorageCompressionFolders.Apply(layout, settingOn: true, compression, Locks(),
            (l, r) => !Directory.Exists(blobs) && StorageCompressionFolders.TryWrite(l, r));
        Assert.True(Directory.Exists(blobs));
        Assert.Equal(StorageFolderState.Creating, Folders().Entries.Single(entry => entry.Name == StorageCompressionFolders.CatalogueBlobs).State);

        // A disable first leaves it; then an enable records it as not RSC's, and a later disable leaves it too.
        StorageCompressionFolders.Apply(layout, settingOn: false, compression, Locks());
        StorageCompressionFolders.Apply(layout, settingOn: true, compression, Locks());
        var entry = Folders().Entries.Single(entry => entry.Name == StorageCompressionFolders.CatalogueBlobs);
        Assert.Equal((StorageFolderOwner.Uncertain, StorageFolderState.Set), (entry.Owner, entry.State));
        StorageCompressionFolders.Apply(layout, settingOn: false, compression, Locks());

        Assert.DoesNotContain("folder-on " + blobs, compression.Log);
        Assert.DoesNotContain("folder-off " + blobs, compression.Log);
    }

    [Fact]
    public void WithTheSettingOffAMissingStoreBlobsFolderIsNotCreated()
    {
        Dispose(StorageStartupResolver.Resolve(Context(GameA)));
        SeedCacheFolders();
        StorageCompressionFolders.Apply(layout, settingOn: false, compression, Locks());
        Assert.False(Directory.Exists(FolderPath(StorageCompressionFolders.CatalogueBlobs)));
    }

    [Fact]
    public void ACompressedShardAppearingLaterIsUncertainAndNeverCleared()
    {
        Install();
        SeedCacheFolders();
        StorageCompressionFolders.Apply(layout, settingOn: true, compression, Locks());
        // Deleted outside RSC, then recreated compressed (as the cache would under a compressed parent).
        var shard = FolderPath(StorageCompressionFolders.ShardPrefix + "ff");
        var record = Folders();
        StorageFiles.Write(layout.CompressionFoldersPath, record with { Entries = record.Entries.Where(entry => !entry.Name.EndsWith("/ff", StringComparison.Ordinal)).ToList() });
        compression.Compressed.Add(shard);

        var notes = StorageCompressionFolders.Apply(layout, settingOn: true, compression, Locks());

        Assert.Equal(StorageFolderOwner.Uncertain, Folders().Entries.Single(entry => entry.Name.EndsWith("/ff", StringComparison.Ordinal)).Owner);
        Assert.Contains(notes, note => note.Contains("cannot tell", StringComparison.Ordinal));
        StorageCompressionFolders.Apply(layout, settingOn: false, compression, Locks());
        Assert.Contains(shard, compression.Compressed);
    }

    [Theory]
    [InlineData("generation")]
    [InlineData("root")]
    [InlineData("catalogue")]
    [InlineData("absolute entry")]
    [InlineData("unknown entry")]
    public void AStaleOrInvalidRecordClearsNothingAndIsReplaced(string damage)
    {
        Install();
        SeedCacheFolders();
        StorageCompressionFolders.Apply(layout, settingOn: true, compression, Locks());
        var record = Folders();
        StorageCompressionFolderRecord changed = damage switch
        {
            "generation" => record with { Generation = record.Generation + 1 },
            "root" => record with { Root = Path.Combine(root, "elsewhere") },
            "catalogue" => record with { CatalogueId = new string('d', 32) },
            "absolute entry" => record with { Entries = [.. record.Entries, new StorageFolderEntry(Path.Combine(root, "x"), StorageFolderOwner.Rsc, StorageFolderState.Set)] },
            _ => record with { Entries = [.. record.Entries, new StorageFolderEntry("cache:v1/other", StorageFolderOwner.Rsc, StorageFolderState.Set)] },
        };
        StorageFiles.Write(layout.CompressionFoldersPath, changed);
        compression.Log.Clear();

        var notes = StorageCompressionFolders.Apply(layout, settingOn: false, compression, Locks());

        Assert.DoesNotContain(compression.Log, entry => entry.StartsWith("folder-off", StringComparison.Ordinal));
        Assert.NotEmpty(notes);
        var replaced = Folders();
        Assert.Empty(replaced.Entries);
        Assert.False(replaced.Applied);
        Assert.Equal(Commit().Generation, replaced.Generation);
    }

    [Fact]
    public void AFailedIntentWriteMakesNoNativeCallAndAnInterruptedSetIsRecoveredAsRscs()
    {
        Install();
        SeedCacheFolders();
        var writes = 0;
        // The first write (what exists) succeeds; the shard intent write fails.
        StorageCompressionFolders.Apply(layout, settingOn: true, compression, Locks(),
            (l, r) => ++writes == 1 && StorageCompressionFolders.TryWrite(l, r));
        Assert.DoesNotContain(compression.Log, entry => entry.StartsWith("folder-on", StringComparison.Ordinal));

        // A native call that succeeded with a failed "set" write: recovered at the next load as RSC's own.
        writes = 0;
        StorageCompressionFolders.Apply(layout, settingOn: true, compression, Locks(),
            (l, r) => r.Entries.All(entry => entry.State != StorageFolderState.Set || entry.Owner != StorageFolderOwner.Rsc) && StorageCompressionFolders.TryWrite(l, r));
        Assert.Contains(Folders().Entries, entry => entry is { Owner: StorageFolderOwner.Rsc, State: StorageFolderState.Setting });
        StorageCompressionFolders.Apply(layout, settingOn: true, compression, Locks());
        Assert.All(Folders().Entries.Where(entry => entry.Owner == StorageFolderOwner.Rsc), entry => Assert.Equal(StorageFolderState.Set, entry.State));
        Assert.DoesNotContain(Folders().Entries, entry => entry.Owner != StorageFolderOwner.Rsc);
    }

    [Fact]
    public void TheFolderSequenceIsSkippedWhileTheRecordLockIsHeldElsewhere()
    {
        Install();
        SeedCacheFolders();
        using var elsewhere = Locks().TryRecord();

        var notes = StorageCompressionFolders.Apply(layout, settingOn: true, compression, Locks());

        Assert.Contains(notes, note => note.Contains("in use by another load", StringComparison.Ordinal));
        Assert.Empty(compression.Log);
        Assert.False(File.Exists(layout.CompressionFoldersPath));
    }

    private void Install()
    {
        fixture = HumanCatalogueFixture.Create();
        CopyFolder(fixture.Root, layout.DefaultCatalogue);
        Dispose(StorageStartupResolver.Resolve(Context(GameA)));
    }

    private StorageStartupContext Context(HumanCatalogueProcess process) =>
        new(layout, process, lease, [], () => Path.Combine(root, "mods"), "hv6-shared", () => false, _ => true, _ => long.MaxValue / 4)
        {
            Locks = Locks(),
            Compression = compression,
        };

    private StorageStartup ResolvePass(HumanCatalogueProcess process) => StorageStartupResolver.Resolve(Context(process));

    private FileStorageLocks Locks() => new(layout);

    private void Choose(StorageCompressionAction action) => Assert.Null(StorageCompressionPass.Choose(layout, Locks(), action));

    /// <summary>Resolves, begins the worker as the plugin does, and hands it both locks (through a recorder of their release).</summary>
    private (StorageCompressionWorker Worker, ReleaseRecorder Locks) Start(Func<string, long?>? freeBytes = null)
    {
        var startup = ResolvePass(GameA);
        Assert.Equal(StorageStartupKind.CompressionStarting, startup.Kind);
        var worker = StorageCompressionWorker.Begin(layout, startup.Pass!, lease, compression, freeBytes ?? (_ => long.MaxValue / 4));
        var recorder = new ReleaseRecorder(lease);
        worker.Own(recorder.Wrap("in-use", startup.Hold!), recorder.Wrap("record", startup.RecordHold!));
        return (worker, recorder);
    }

    private void Release(StorageStartup startup)
    {
        StorageMoveLease.Release(lease, startup.Pass!.LeaseValue);
        startup.Hold?.Dispose();
        startup.RecordHold?.Dispose();
    }

    private static StorageStartup Dispose(StorageStartup startup)
    {
        startup.Hold?.Dispose();
        startup.RecordHold?.Dispose();
        return startup;
    }

    private StorageCompressionRecord Pass()
    {
        Assert.Equal(StorageReadStatus.Read, StorageCompressionPass.Read(layout, out var record));
        return record!;
    }

    private StorageCompressionFolderRecord Folders()
    {
        Assert.Equal(StorageReadStatus.Read, StorageCompressionFolders.Read(layout, out var record));
        return record!;
    }

    private StorageCommitRecord Commit()
    {
        Assert.Equal(StorageReadStatus.Read, StorageFiles.Read(layout.CommitPath, out StorageCommitRecord? commit));
        return commit!;
    }

    private string FolderPath(string name) => StorageCompressionFolders.PathOf(layout, null, name);

    /// <summary>Cached files named by their hash in their shard folders.</summary>
    private List<string> SeedCache(int count)
    {
        var paths = new List<string>();
        for (var index = 0; index < count; index++)
        {
            var bytes = RandomNumberGenerator.GetBytes(200 + index);
            var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
            var path = Path.Combine(FolderPath(StorageCompressionFolders.ShardPrefix + hash[..2]), hash);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, bytes);
            File.SetLastWriteTimeUtc(path, new DateTime(2026, 1, 1 + index, 0, 0, 0, DateTimeKind.Utc));
            paths.Add(path);
        }
        return paths;
    }

    /// <summary>Files the pass must skip: a temporary file, a misnamed file, a B1-style workspace and a file in the wrong shard.</summary>
    private List<string> SeedOutOfScope()
    {
        SeedCacheFolders();
        var bytes = RandomNumberGenerator.GetBytes(64);
        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var wrongShard = hash[..2] == "00" ? "01" : "00";
        var paths = new List<string>
        {
            Path.Combine(FolderPath(StorageCompressionFolders.CacheTemporary), "partial.tmp"),
            Path.Combine(layout.DefaultCatalogue, "blobs", "not-a-hash.blob"),
            Path.Combine(layout.DefaultCatalogue, "blobs", "b1-workspace", "x.bin"),
            Path.Combine(FolderPath(StorageCompressionFolders.ShardPrefix + wrongShard), hash),
        };
        foreach (var path in paths)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, bytes);
        }
        return paths;
    }

    private void SeedCacheFolders()
    {
        Directory.CreateDirectory(FolderPath(StorageCompressionFolders.CacheBlobs));
        Directory.CreateDirectory(FolderPath(StorageCompressionFolders.CacheTemporary));
    }

    private static string Hash(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    private static Dictionary<string, string> Snapshot(string folder)
    {
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            found[Path.GetRelativePath(folder, file)] = Hash(file);
        foreach (var directory in Directory.EnumerateDirectories(folder, "*", SearchOption.AllDirectories))
            found[Path.GetRelativePath(folder, directory) + "/"] = "";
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

    private sealed class Crash : Exception
    {
    }

    /// <summary>Records each lock's release and whether the lease was already clear then.</summary>
    private sealed class ReleaseRecorder(FakeLease lease)
    {
        private readonly FakeLease trackedLease = lease;

        public List<string> Releases { get; } = [];

        public StorageLockHold Wrap(string name, StorageLockHold inner) => new Recorded(this, name, inner);

        private sealed class Recorded(ReleaseRecorder owner, string name, StorageLockHold inner) : StorageLockHold
        {
            public override bool Exclusive => inner.Exclusive;

            protected override void Release()
            {
                owner.Releases.Add($"{name} released (lease {(owner.trackedLease.Value is null ? "clear" : "held")})");
                inner.Dispose();
            }
        }
    }

    /// <summary>
    /// NTFS compression simulated over real files: an open is a real
    /// <see cref="FileStream"/> with the pass's sharing (so a second opener
    /// is refused), "compressed" is a set of paths, and the set call touches
    /// the last write time as a native call might. Every step is logged with its path.
    /// </summary>
    private sealed class FakeCompression : IFileCompression
    {
        public HashSet<string> Compressed { get; } = new(StringComparer.OrdinalIgnoreCase);

        public List<string> Log { get; } = [];

        public string? Volume { get; set; }

        public Func<string, long?> OnDisk { get; set; } = path => new FileInfo(path).Length;

        public Func<string, CompressionCall> SetResult { get; set; } = _ => CompressionCall.Done;

        /// <summary>The handle's timestamp read fails (as the native read can).</summary>
        public bool FailStamp { get; set; }

        public string? VolumeRefusal(string folder) => Volume;

        /// <summary>A folder's answer set by the test (true, false or unreadable), in place of the record of calls.</summary>
        public Dictionary<string, bool?> Override { get; } = new(StringComparer.Ordinal);

        public bool? IsFolderCompressed(string folder) =>
            Override.TryGetValue(folder, out var forced) ? forced : Directory.Exists(folder) ? Compressed.Contains(folder) : null;

        public bool SetFolder(string folder, bool on)
        {
            lock (Log)
                Log.Add((on ? "folder-on " : "folder-off ") + folder);
            if (on)
                Compressed.Add(folder);
            else
                Compressed.Remove(folder);
            return true;
        }

        public CompressionOpen Open(string path, bool write, out ICompressionFile? file)
        {
            file = null;
            var info = new FileInfo(path);
            if (info.LinkTarget is not null)
                return CompressionOpen.NotPlain;
            FileStream stream;
            try
            {
                stream = new FileStream(path, FileMode.Open, write ? FileAccess.ReadWrite : FileAccess.Read, write ? FileShare.None : FileShare.Read);
            }
            catch (IOException)
            {
                return CompressionOpen.Busy;
            }
            Add((write ? "open-write " : "open-read ") + path);
            file = new FakeFile(this, path, stream);
            return CompressionOpen.Opened;
        }

        public long? OnDiskBytes(string path) => OnDisk(path);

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
                    File.SetLastWriteTimeUtc(stream.SafeFileHandle, DateTime.UtcNow);
                }
                return result;
            }

            public int Read(Span<byte> buffer, long offset)
            {
                owner.Add("read " + path);
                return RandomAccess.Read(stream.SafeFileHandle, buffer, offset);
            }

            public DateTime LastWriteTimeUtc
            {
                get => owner.FailStamp ? throw new IOException("synthetic") : File.GetLastWriteTimeUtc(stream.SafeFileHandle);
                set
                {
                    owner.Add("restore " + path);
                    File.SetLastWriteTimeUtc(stream.SafeFileHandle, value);
                }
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
