using System.Security.Cryptography;
using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Storage;

namespace RSyncStageCraft.Tests;

/// <summary>
/// The appearance-data location, its first record, the worker lease, the
/// move, and recovery at selected checkpoints (not every possible interruption). Synthetic folders and a
/// synthetic capture only: no game, no IPC, no real catalogue, and nothing
/// outside a temporary folder.
/// </summary>
public sealed class StorageLocationTests : IDisposable
{
    private static readonly HumanCatalogueProcess GameA = new(4100, 638_000_000_000_000_001);
    private static readonly HumanCatalogueProcess GameB = new(4200, 638_000_000_000_000_002);

    private readonly string root = Path.Combine(Path.GetTempPath(), "rsc-s1-storage", Guid.NewGuid().ToString("N"));
    private readonly StorageLayout layout;
    private readonly string custom;
    private readonly FakeLease lease = new();
    private HumanCatalogueFixture? fixture;

    public StorageLocationTests()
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
        }
    }

    [Fact]
    public void AnExistingInstallGetsItsCatalogueIdFirstThenTheRecordAndNothingElseChanges()
    {
        SeedExistingInstall();
        var before = Snapshot(layout.DefaultCatalogue);

        var startup = Resolve(GameA);

        Assert.Equal(StorageStartupKind.Ready, startup.Kind);
        Assert.Null(startup.ActiveRoot);
        Assert.Equal(layout.DefaultCatalogue, startup.CatalogueRoot);
        Assert.Equal(layout.DefaultCache, startup.CacheRoot);
        var commit = Commit();
        Assert.Equal(1, commit.Generation);
        Assert.Null(commit.Root);
        // The only addition is the catalogue id; every entry and stored file is byte-identical.
        var after = Snapshot(layout.DefaultCatalogue);
        Assert.Equal(new[] { StorageLayout.CatalogueIdFile }, after.Keys.Except(before.Keys));
        AssertContains(before, after);
        Assert.Equal(commit.CatalogueId, File.ReadAllText(Path.Combine(layout.DefaultCatalogue, StorageLayout.CatalogueIdFile)));
    }

    [Fact]
    public void AFirstInstallCreatesTheDefaultFolderWithItsIdAndTheRecord()
    {
        var startup = Resolve(GameA);

        Assert.Equal(StorageStartupKind.Ready, startup.Kind);
        Assert.Equal(new[] { StorageLayout.CatalogueIdFile }, Snapshot(layout.DefaultCatalogue).Keys);
        Assert.Equal(1, Commit().Generation);
    }

    [Fact]
    public void AnIdWrittenWithoutItsRecordIsAdopted()
    {
        SeedExistingInstall();
        var id = new string('a', 32);
        File.WriteAllText(Path.Combine(layout.DefaultCatalogue, StorageLayout.CatalogueIdFile), id);

        Assert.Equal(StorageStartupKind.Ready, Resolve(GameA).Kind);
        Assert.Equal(id, Commit().CatalogueId);
    }

    [Fact]
    public void NoRecordButATombstoneOrAJournalIsUnavailableAndNothingIsCreated()
    {
        SeedExistingInstall();
        File.WriteAllText(Path.Combine(layout.DefaultCatalogue, StorageLayout.TombstoneFile), "{}");
        var before = Snapshot(layout.ConfigDirectory);
        Assert.Equal(StorageStartupKind.Unavailable, Resolve(GameA).Kind);
        Assert.Equal(before, Snapshot(layout.ConfigDirectory));

        File.Delete(Path.Combine(layout.DefaultCatalogue, StorageLayout.TombstoneFile));
        File.WriteAllText(layout.JournalPath, "{}");
        before = Snapshot(layout.ConfigDirectory);
        Assert.Equal(StorageStartupKind.Unavailable, Resolve(GameA).Kind);
        Assert.Equal(before, Snapshot(layout.ConfigDirectory));
    }

    [Fact]
    public void ADamagedRecordFailsClosedAndNoLocationIsReactivated()
    {
        SeedExistingInstall();
        Assert.Equal(StorageStartupKind.Ready, Resolve(GameA).Kind);
        File.WriteAllText(layout.CommitPath, "{ not json");
        var before = Snapshot(layout.ConfigDirectory);

        var startup = Resolve(GameA);

        Assert.Equal(StorageStartupKind.Unavailable, startup.Kind);
        Assert.Null(startup.CatalogueRoot);
        Assert.Null(startup.CacheRoot);
        Assert.Equal(before, Snapshot(layout.ConfigDirectory));
    }

    [Fact]
    public void ALeaseOfThisProcessBlocksTheLoadEvenWithNoJournalOrRecord()
    {
        // A worker of this game process still holds its lease (an unload timed out before any journal was written).
        SeedExistingInstall();
        lease.Value = StorageMoveLease.Value(new string('b', 32), GameA);
        var before = Snapshot(layout.ConfigDirectory);

        var startup = Resolve(GameA);

        Assert.Equal(StorageStartupKind.Unavailable, startup.Kind);
        Assert.Contains(startup.Notes, note => note.Contains("still finishing", StringComparison.Ordinal));
        // Nothing was created, recovered, renamed or deleted: not even the first record or the catalogue id.
        Assert.Equal(before, Snapshot(layout.ConfigDirectory));
        Assert.False(File.Exists(layout.CommitPath));
    }

    [Fact]
    public void AnUnreadableLeaseBlocksAndALeaseOfAnotherProcessDoesNot()
    {
        SeedExistingInstall();
        lease.Value = "rsc-move-1 garbled";
        Assert.Equal(StorageStartupKind.Unavailable, Resolve(GameA).Kind);
        Assert.False(File.Exists(layout.CommitPath));

        lease.Value = StorageMoveLease.Value(new string('b', 32), GameB);
        Assert.Equal(StorageStartupKind.Ready, Resolve(GameA).Kind);
    }

    [Fact]
    public async Task TheLeaseIsTakenBeforeTheJournalAndHeldUntilTheWholeWorkerExits()
    {
        SeedExistingInstall();
        Resolve(GameA);
        var worker = StartMove(custom);
        Assert.NotNull(lease.Value);
        var seen = new List<string>();
        worker.Checkpoint = point =>
        {
            // At every point the lease is held, and a load in this game process is refused without touching anything.
            Assert.True(StorageMoveLease.HeldByThisProcess(lease, GameA, out var id));
            Assert.Equal(worker.Plan.MoveId, id);
            var before = Snapshot(root);
            Assert.Equal(StorageStartupKind.Unavailable, Resolve(GameA).Kind);
            Assert.Equal(before, Snapshot(root));
            seen.Add(point);
        };

        var (outcome, _) = await worker.RunAsync(CancellationToken.None);

        Assert.Equal(StorageMoveOutcome.Finished, outcome);
        Assert.Contains("copying", seen);
        Assert.Contains("journal-removed", seen);
        Assert.Null(lease.Value);
        // A second Begin while a lease is held is refused.
        lease.Value = StorageMoveLease.Value(new string('c', 32), GameA);
        Assert.Null(StorageMoveWorker.Begin(layout, worker.Plan, lease, GameA, "load", out var refusal));
        Assert.NotNull(refusal);
    }

    [Fact]
    public async Task AnUnloadTimeoutLeavesTheJournalAndCopyUntouchedUntilTheLeaseIsClear()
    {
        SeedExistingInstall();
        Resolve(GameA);
        var worker = StartMove(custom);
        // The worker crashed in mid-copy, but its lease is still held as if it were still running.
        worker.Checkpoint = point =>
        {
            if (point == "file")
                throw new Crash();
        };
        await Assert.ThrowsAsync<Crash>(() => worker.RunAsync(CancellationToken.None));
        lease.Value = StorageMoveLease.Value(worker.Plan.MoveId, GameA);
        var before = Snapshot(root);

        Assert.Equal(StorageStartupKind.Unavailable, Resolve(GameA).Kind);
        Assert.Equal(before, Snapshot(root));

        // Once the lease is clear (the worker exited), or at a new game process, recovery proceeds.
        lease.Value = null;
        var startup = Resolve(GameB);
        Assert.Equal(StorageStartupKind.Ready, startup.Kind);
        Assert.Null(startup.ActiveRoot);
        Assert.False(File.Exists(layout.JournalPath));
    }

    [Fact]
    public async Task MovePreservesTheSeparateLibraryAndItsOriginalAssets()
    {
        SeedExistingInstall();
        Resolve(GameA);
        var library = Path.Combine(layout.DefaultCatalogue,"library-v2");
        Directory.CreateDirectory(Path.Combine(library,"blobs"));
        var data = new byte[]{1,2,3,4};
        var id = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)).ToLowerInvariant();
        File.WriteAllBytes(Path.Combine(library,"blobs",id+".blob"),data);
        File.WriteAllText(Path.Combine(library,"library.json"),"""{"Format":1,"Generation":1,"Looks":[]}""");
        var source = Snapshot(layout.DefaultCatalogue);
        var worker = StartMove(custom);
        var result = await worker.RunAsync(default);
        Assert.Equal(StorageMoveOutcome.Finished,result.Outcome);
        Assert.Equal(source,Snapshot(layout.Catalogue(custom)));
        AssertContains(source,Snapshot(layout.DefaultCatalogue));
    }

    [Fact]
    public async Task AMoveCopiesVerifiesAndCommitsAndTheSourceKeepsEveryByte()
    {
        SeedExistingInstall();
        Resolve(GameA);
        Directory.CreateDirectory(layout.DefaultCache);
        File.WriteAllText(Path.Combine(layout.DefaultCache, "kept.bin"), "old cache");
        var source = Snapshot(layout.DefaultCatalogue);
        var worker = StartMove(custom);

        var (outcome, _) = await worker.RunAsync(CancellationToken.None);

        Assert.Equal(StorageMoveOutcome.Finished, outcome);
        var commit = Commit();
        Assert.Equal(2, commit.Generation);
        Assert.Equal(StorageLayout.Normalize(custom), commit.Root);
        // The copy holds exactly the source's files, byte for byte (the marker was removed).
        var copy = Snapshot(layout.Catalogue(custom));
        Assert.Equal(source, copy);
        // The source keeps every byte; its one addition is the tombstone.
        var after = Snapshot(layout.DefaultCatalogue);
        Assert.Equal(new[] { StorageLayout.TombstoneFile }, after.Keys.Except(source.Keys));
        AssertContains(source, after);
        Assert.False(File.Exists(layout.JournalPath));
        Assert.False(File.Exists(layout.PendingPath));
        Assert.False(Directory.Exists(StorageLayout.StagingParent(layout.Catalogue(custom), worker.Plan.MoveId)));

        var startup = Resolve(GameA);
        Assert.Equal(StorageStartupKind.Ready, startup.Kind);
        Assert.Equal(layout.Catalogue(StorageLayout.Normalize(custom)), startup.CatalogueRoot);
        // The new cache starts empty (it is not copied); the old cache is left as it is.
        Assert.Equal(layout.Cache(StorageLayout.Normalize(custom)), startup.CacheRoot);
        Assert.False(Directory.Exists(startup.CacheRoot));
        Assert.Equal("old cache", File.ReadAllText(Path.Combine(layout.DefaultCache, "kept.bin")));
        // The store lists the copy exactly as it listed the source.
        Assert.Single(HumanCatalogueStore.ListReadOnly(startup.CatalogueRoot!).Entries);
    }

    public static TheoryData<string, bool> MovePoints => new()
    {
        { "copying", false },
        { "marker", false },
        { "file", false },
        { "verified", false },
        { "rename-intent", false },
        { "renamed-unrecorded", false },
        { "renamed", false },
        { "committed-unrecorded", true },
        { "committed", true },
        { "history", true },
        { "tombstone", true },
        { "marker-removed", true },
        { "journal-removed", true },
    };

    [Theory]
    [MemberData(nameof(MovePoints))]
    public async Task AMoveInterruptedAtASelectedCheckpointRecoversToExactlyOneLocation(string point, bool committed)
    {
        SeedExistingInstall();
        Resolve(GameA);
        var source = Snapshot(layout.DefaultCatalogue);
        var worker = StartMove(custom);
        CrashAt(worker, point);

        await Assert.ThrowsAsync<Crash>(() => worker.RunAsync(CancellationToken.None));
        Assert.Null(lease.Value);

        // The same game process after the worker exited: the lease is clear, so recovery runs, and the move is not started again.
        var startup = Resolve(GameA);
        Assert.Equal(StorageStartupKind.Ready, startup.Kind);
        Assert.Null(startup.Plan);
        Assert.False(File.Exists(layout.JournalPath));
        var destination = layout.Catalogue(StorageLayout.Normalize(custom));
        if (committed)
        {
            Assert.Equal(destination, startup.CatalogueRoot);
            Assert.Equal(source, Snapshot(destination));
            Assert.Equal(new[] { StorageLayout.TombstoneFile }, Snapshot(layout.DefaultCatalogue).Keys.Except(source.Keys));
            Assert.False(File.Exists(layout.PendingPath));
        }
        else
        {
            Assert.Equal(layout.DefaultCatalogue, startup.CatalogueRoot);
            // The source is byte-identical, with no tombstone; the destination is free again and the choice is withdrawn.
            Assert.Equal(source, Snapshot(layout.DefaultCatalogue));
            Assert.False(Directory.Exists(destination));
            Assert.False(File.Exists(layout.PendingPath));
            Assert.Contains(startup.Notes, note => note.Contains("abandoned", StringComparison.Ordinal));
            if (point is "renamed-unrecorded" or "renamed")
                Assert.True(Directory.Exists(StorageLayout.Abandoned(destination, worker.Plan.MoveId)));
        }
        // A second load changes nothing more.
        var settled = Snapshot(root);
        Assert.Equal(StorageStartupKind.Ready, Resolve(GameB).Kind);
        Assert.Equal(settled, Snapshot(root));
    }

    [Fact]
    public async Task ACommittedMoveWithItsMarkerGoneButItsJournalLeftIsFinishedAgainEvenWhenRecoveryIsInterrupted()
    {
        SeedExistingInstall();
        Resolve(GameA);
        var worker = StartMove(custom);
        CrashAt(worker, "marker-removed");
        await Assert.ThrowsAsync<Crash>(() => worker.RunAsync(CancellationToken.None));
        var journal = Journal();
        Assert.Equal(StorageMoveState.Committed, journal.State);
        Assert.False(File.Exists(StorageLayout.MoveMarker(journal.Destination, journal.MoveId)));

        // Recovery itself is interrupted at the same point, then runs again.
        Assert.Throws<Crash>(() => StorageStartupResolver.Recover(layout, journal, [], [], point =>
        {
            if (point == "marker-removed")
                throw new Crash();
        }));
        Assert.True(File.Exists(layout.JournalPath));
        var startup = Resolve(GameB);

        Assert.Equal(StorageStartupKind.Ready, startup.Kind);
        Assert.Equal(journal.Destination, startup.CatalogueRoot);
        Assert.False(File.Exists(layout.JournalPath));
        Assert.Contains(startup.Notes, note => note.Contains("had committed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ACopyAtBothItsStagingFolderAndItsDestinationIsUnavailableAndNothingChanges()
    {
        SeedExistingInstall();
        Resolve(GameA);
        var worker = StartMove(custom);
        CrashAt(worker, "renamed-unrecorded");
        await Assert.ThrowsAsync<Crash>(() => worker.RunAsync(CancellationToken.None));
        var staging = StorageLayout.Staging(worker.Plan.Destination, worker.Plan.MoveId);
        Directory.CreateDirectory(staging);
        File.WriteAllText(StorageLayout.MoveMarker(staging, worker.Plan.MoveId), worker.Plan.MoveId);
        var before = Snapshot(root);

        var startup = Resolve(GameB);

        Assert.Equal(StorageStartupKind.Unavailable, startup.Kind);
        Assert.Contains(worker.Plan.Destination, startup.Folders);
        Assert.Equal(before, Snapshot(root));
    }

    [Theory]
    [InlineData("verified")]
    [InlineData("renamed")]
    public async Task CancellationBeforeTheRenameOrTheCommitNeverCommits(string point)
    {
        SeedExistingInstall();
        Resolve(GameA);
        var source = Snapshot(layout.DefaultCatalogue);
        var worker = StartMove(custom);
        using var cancel = new CancellationTokenSource();
        worker.Checkpoint = reached =>
        {
            if (reached == point)
                cancel.Cancel();
        };

        var (outcome, _) = await worker.RunAsync(cancel.Token);

        Assert.Equal(StorageMoveOutcome.Cancelled, outcome);
        Assert.Null(lease.Value);
        Assert.Equal(1, Commit().Generation);
        var startup = Resolve(GameA);
        Assert.Equal(layout.DefaultCatalogue, startup.CatalogueRoot);
        Assert.Equal(source, Snapshot(layout.DefaultCatalogue));
    }

    public static TheoryData<string, bool> ReturnPoints => new()
    {
        { "park-journal", false },
        { "park-marker", false },
        { "park-renamed", false },
        { "parked", false },
        { "copying", false },
        { "verified", false },
        { "rename-intent", false },
        { "renamed-unrecorded", false },
        { "renamed", false },
        { "committed-unrecorded", true },
        { "committed", true },
        { "history", true },
        { "tombstone", true },
        { "marker-removed", true },
        { "journal-removed", true },
    };

    [Theory]
    [MemberData(nameof(ReturnPoints))]
    public async Task AReturnToTheDefaultParksTheOldCopyAndRecoversAtSelectedCheckpoints(string point, bool committed)
    {
        SeedExistingInstall();
        Resolve(GameA);
        var original = Snapshot(layout.DefaultCatalogue);
        Assert.Equal(StorageMoveOutcome.Finished, (await StartMove(custom).RunAsync(CancellationToken.None)).Outcome);
        var at = layout.Catalogue(StorageLayout.Normalize(custom));
        Assert.Equal(at, Resolve(GameA).CatalogueRoot);
        var moved = Snapshot(at);

        var back = StartMove(null);
        Assert.True(back.Plan.Park);
        CrashAt(back, point);
        await Assert.ThrowsAsync<Crash>(() => back.RunAsync(CancellationToken.None));

        var startup = Resolve(GameB);
        Assert.Equal(StorageStartupKind.Ready, startup.Kind);
        Assert.False(File.Exists(layout.JournalPath));
        var parked = layout.Parked(back.Plan.MoveId);
        if (committed)
        {
            Assert.Null(startup.ActiveRoot);
            Assert.Equal(layout.DefaultCatalogue, startup.CatalogueRoot);
            Assert.Equal(3, Commit().Generation);
            Assert.Equal(moved, Snapshot(layout.DefaultCatalogue));
            Assert.True(File.Exists(Path.Combine(at, StorageLayout.TombstoneFile)));
            // The old default copy is parked and kept, still tombstoned, with every original byte.
            AssertContains(original, Snapshot(parked));
            Assert.True(File.Exists(Path.Combine(parked, StorageLayout.TombstoneFile)));
        }
        else
        {
            Assert.Equal(at, startup.CatalogueRoot);
            Assert.Equal(2, Commit().Generation);
            Assert.Equal(moved, Snapshot(at));
            // Whether or not it was parked, the old default copy keeps every original byte and stays tombstoned.
            var old = Directory.Exists(parked) ? parked : layout.DefaultCatalogue;
            if (point is "renamed-unrecorded" or "renamed")
                Assert.True(Directory.Exists(StorageLayout.Abandoned(layout.DefaultCatalogue, back.Plan.MoveId)));
            AssertContains(original, Snapshot(old));
            Assert.True(File.Exists(Path.Combine(old, StorageLayout.TombstoneFile)));
        }
    }

    [Fact]
    public async Task AReturnToADefaultHoldingSomethingElseIsRefusedAndTheChoiceStaysPending()
    {
        SeedExistingInstall();
        Resolve(GameA);
        Assert.Equal(StorageMoveOutcome.Finished, (await StartMove(custom).RunAsync(CancellationToken.None)).Outcome);
        Resolve(GameA);
        // The tombstone no longer matches: this is not an earlier copy of these saved looks.
        File.WriteAllText(Path.Combine(layout.DefaultCatalogue, StorageLayout.CatalogueIdFile), new string('d', 32));
        Assert.Null(StoragePending.Choose(layout, null, StorageLayout.Normalize(custom), [], Mods, _ => true));

        var startup = Resolve(GameA);

        Assert.Equal(StorageStartupKind.Ready, startup.Kind);
        Assert.NotNull(startup.ActiveRoot);
        Assert.True(startup.HasPending);
        Assert.Contains(startup.Notes, note => note.Contains("not started", StringComparison.Ordinal));
    }

    [Fact]
    public void ADestinationMustBeAbsoluteLocalFixedFreeOfLinksAndOutsideTheGuardedFolders()
    {
        string? Refusal(string text, Func<string, bool>? fixedDrive = null, IReadOnlyList<string>? forbidden = null, Func<string?>? mods = null) =>
            StoragePending.Choose(layout, text, null, forbidden ?? Array.Empty<string>(), mods ?? Mods, fixedDrive ?? (static _ => true));

        Assert.NotNull(Refusal("relative/folder"));
        Assert.NotNull(Refusal(@"\\server\share\looks"));
        Assert.NotNull(Refusal(custom, _ => false));
        Assert.NotNull(Refusal(Path.Combine(layout.ConfigDirectory, "inside")));
        Assert.NotNull(Refusal(root));
        Assert.NotNull(Refusal(custom, forbidden: [Path.Combine(root, "elsewhere")]));
        Directory.CreateDirectory(layout.Catalogue(custom));
        File.WriteAllText(Path.Combine(layout.Catalogue(custom), "x"), "x");
        Assert.NotNull(Refusal(custom));
        Assert.False(File.Exists(layout.PendingPath));

        File.Delete(Path.Combine(layout.Catalogue(custom), "x"));
        Assert.Null(Refusal(custom));
        Assert.True(File.Exists(layout.PendingPath));
    }

    [Fact]
    public void HeldFilesOfThisProcessRefuseTheMoveAndKeepTheChoicePending()
    {
        SeedExistingInstall();
        Resolve(GameA);
        Assert.True(HumanCatalogueJournal.TryWrite(layout.DefaultCatalogue, GameA, [new string('e', 64)]));
        Assert.Null(StoragePending.Choose(layout, custom, null, [], Mods, _ => true));

        var startup = Resolve(GameA);

        Assert.Equal(StorageStartupKind.Ready, startup.Kind);
        Assert.Null(startup.Plan);
        Assert.True(File.Exists(layout.PendingPath));
        Assert.False(Directory.Exists(custom));
    }

    [Fact]
    public void NotEnoughFreeSpaceRefusesTheMove()
    {
        SeedExistingInstall();
        Resolve(GameA);
        Assert.Null(StoragePending.Choose(layout, custom, null, [], Mods, _ => true));

        var startup = StorageStartupResolver.Resolve(Context(GameA) with { FreeBytes = _ => 1024 });

        Assert.Equal(StorageStartupKind.Ready, startup.Kind);
        Assert.Null(startup.Plan);
        Assert.Contains(startup.Notes, note => note.Contains("free space", StringComparison.Ordinal));
    }

    // Root selection and migration

    [Fact]
    public async Task AnAbandonmentThatCannotWithdrawTheChoiceKeepsTheJournalAndNeverStartsTheMove()
    {
        // The choice is withdrawn before the journal closes; if it cannot be, the load stays in recovery.
        SeedExistingInstall();
        Resolve(GameA);
        var worker = StartMove(custom);
        CrashAt(worker, "file");
        await Assert.ThrowsAsync<Crash>(() => worker.RunAsync(CancellationToken.None));
        File.Delete(layout.PendingPath);
        Directory.CreateDirectory(layout.PendingPath);

        var blocked = Resolve(GameA);

        Assert.Equal(StorageStartupKind.Unavailable, blocked.Kind);
        Assert.Null(blocked.Plan);
        Assert.True(File.Exists(layout.JournalPath));

        // The withdrawal succeeded but the journal was not yet deleted (an interruption between the two): recovery runs again, and nothing restarts.
        Directory.Delete(layout.PendingPath);
        var recovered = Resolve(GameA);
        Assert.Equal(StorageStartupKind.Ready, recovered.Kind);
        Assert.Null(recovered.Plan);
        Assert.Null(recovered.ActiveRoot);
        Assert.False(File.Exists(layout.JournalPath));
    }

    [Theory]
    [InlineData("renamed-unrecorded")]
    [InlineData("renamed")]
    public async Task ACopyAlreadySetAsideByAnInterruptedRecoveryIsRecognisedAndTheRecoveryFinishes(string point)
    {
        // Recovery renamed the uncommitted copy aside, then was interrupted before closing the journal.
        SeedExistingInstall();
        Resolve(GameA);
        var source = Snapshot(layout.DefaultCatalogue);
        var worker = StartMove(custom);
        CrashAt(worker, point);
        await Assert.ThrowsAsync<Crash>(() => worker.RunAsync(CancellationToken.None));
        var aside = StorageLayout.Abandoned(worker.Plan.Destination, worker.Plan.MoveId);
        Directory.Move(worker.Plan.Destination, aside);

        var startup = Resolve(GameB);

        Assert.Equal(StorageStartupKind.Ready, startup.Kind);
        Assert.Null(startup.ActiveRoot);
        Assert.Null(startup.Plan);
        Assert.False(File.Exists(layout.JournalPath));
        Assert.False(File.Exists(layout.PendingPath));
        Assert.True(File.Exists(StorageLayout.MoveMarker(aside, worker.Plan.MoveId)));
        Assert.Equal(source, Snapshot(layout.DefaultCatalogue));
    }

    [Fact]
    public async Task ASetAsideFolderThatIsNotThisMovesCopyIsUnavailableAndNothingChanges()
    {
        SeedExistingInstall();
        Resolve(GameA);
        var worker = StartMove(custom);
        CrashAt(worker, "renamed");
        await Assert.ThrowsAsync<Crash>(() => worker.RunAsync(CancellationToken.None));
        var aside = StorageLayout.Abandoned(worker.Plan.Destination, worker.Plan.MoveId);
        Directory.Move(worker.Plan.Destination, aside);
        File.WriteAllText(Path.Combine(aside, StorageLayout.CatalogueIdFile), new string('f', 32));
        var before = Snapshot(root);

        Assert.Equal(StorageStartupKind.Unavailable, Resolve(GameB).Kind);
        Assert.Equal(before, Snapshot(root));
    }

    [Fact]
    public async Task AStoredFileWhoseContentDoesNotMatchItsHashNameIsNeverCommitted()
    {
        // Equal source and copy are not enough; each stored file must hash to its own name.
        SeedExistingInstall();
        Resolve(GameA);
        var blob = Directory.EnumerateFiles(Path.Combine(layout.DefaultCatalogue, "blobs")).First();
        var bytes = File.ReadAllBytes(blob);
        bytes[0] ^= 0xFF;
        File.WriteAllBytes(blob, bytes);
        var worker = StartMove(custom);

        var (outcome, _) = await worker.RunAsync(CancellationToken.None);

        Assert.Equal(StorageMoveOutcome.Failed, outcome);
        Assert.Equal(1, Commit().Generation);
        Assert.Equal(StorageMoveState.Copying, Journal().State);
        Assert.Equal(layout.DefaultCatalogue, Resolve(GameA).CatalogueRoot);
    }

    [Fact]
    public async Task AnEntryThatBecomesUnreadableDuringTheCopyIsNeverCommitted()
    {
        // Matching unreadable counts are not accepted; the worker requires none.
        SeedExistingInstall();
        Resolve(GameA);
        var worker = StartMove(custom);
        worker.Checkpoint = point =>
        {
            if (point == "copying")
                File.WriteAllText(Path.Combine(layout.DefaultCatalogue, "entries", new string('0', 32) + ".json"), "{ not an entry");
        };

        var (outcome, _) = await worker.RunAsync(CancellationToken.None);

        Assert.Equal(StorageMoveOutcome.Failed, outcome);
        Assert.Equal(1, Commit().Generation);
    }

    [Theory]
    [InlineData("unreadable")]
    [InlineData("incomplete")]
    [InlineData("misnamed")]
    public void AnUnreadableIncompleteOrMisnamedCatalogueIsNotMovedAndTheChoiceStaysPending(string damage)
    {
        SeedExistingInstall();
        Resolve(GameA);
        var blobs = Path.Combine(layout.DefaultCatalogue, "blobs");
        switch (damage)
        {
            case "unreadable":
                File.WriteAllText(Path.Combine(layout.DefaultCatalogue, "entries", new string('0', 32) + ".json"), "{ not an entry");
                break;
            case "incomplete":
                File.Delete(Directory.EnumerateFiles(blobs).First());
                break;
            default:
                File.WriteAllText(Path.Combine(blobs, "not-a-hash.blob"), "x");
                break;
        }
        Assert.Null(StoragePending.Choose(layout, custom, null, [], Mods, _ => true));

        var startup = Resolve(GameA);

        Assert.Equal(StorageStartupKind.Ready, startup.Kind);
        Assert.Null(startup.Plan);
        Assert.True(startup.HasPending);
        Assert.False(Directory.Exists(custom));
    }

    [Fact]
    public void PenumbrasModFolderIsExcludedAndAnUnreadableOneRefusesTheRoot()
    {
        // Revalidate the move at startup.
        SeedExistingInstall();
        Resolve(GameA);
        Assert.NotNull(StoragePending.Choose(layout, custom, null, [], () => null, _ => true));
        Assert.NotNull(StoragePending.Choose(layout, custom, null, [], () => Path.Combine(custom, "mods"), _ => true));
        Assert.NotNull(StoragePending.Choose(layout, Path.Combine(root, "penumbra-mods", "looks"), null, [], Mods, _ => true));
        Assert.False(File.Exists(layout.PendingPath));

        // A choice made earlier is checked again at the load: with no mod folder reported, the move is not started.
        Assert.Null(StoragePending.Choose(layout, custom, null, [], Mods, _ => true));
        var startup = StorageStartupResolver.Resolve(Context(GameA) with { ModFolder = () => null });
        Assert.Null(startup.Plan);
        Assert.True(startup.HasPending);
        Assert.Contains(startup.Notes, note => note.Contains("mod folder", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("populated")]
    [InlineData("file")]
    public void ADownloadCacheTargetThatIsNotNewIsRefused(string kind)
    {
        // An empty saved-looks folder does not establish an empty new cache.
        var cache = layout.Cache(custom);
        if (kind == "file")
        {
            Directory.CreateDirectory(custom);
            File.WriteAllText(cache, "x");
        }
        else
        {
            Directory.CreateDirectory(cache);
            File.WriteAllText(Path.Combine(cache, "old.bin"), "x");
        }

        Assert.NotNull(StoragePending.Choose(layout, custom, null, [], Mods, _ => true));
        Assert.False(File.Exists(layout.PendingPath));
    }

    [Fact]
    public async Task ACacheTargetPopulatedDuringTheMoveIsNeverCommitted()
    {
        SeedExistingInstall();
        Resolve(GameA);
        var worker = StartMove(custom);
        worker.Checkpoint = point =>
        {
            if (point == "verified")
            {
                Directory.CreateDirectory(layout.Cache(custom));
                File.WriteAllText(Path.Combine(layout.Cache(custom), "late.bin"), "x");
            }
        };

        var (outcome, _) = await worker.RunAsync(CancellationToken.None);

        Assert.Equal(StorageMoveOutcome.Failed, outcome);
        Assert.Equal(1, Commit().Generation);
    }

    [Fact]
    public async Task FinishNeverAcceptsAnUnrelatedTombstoneAndChangesNothing()
    {
        SeedExistingInstall();
        Resolve(GameA);
        var worker = StartMove(custom);
        CrashAt(worker, "committed-unrecorded");
        await Assert.ThrowsAsync<Crash>(() => worker.RunAsync(CancellationToken.None));
        var unrelated = new StorageTombstone(StorageTombstone.CurrentFormat, new string('9', 32), 7, null);
        StorageFiles.Write(Path.Combine(layout.DefaultCatalogue, StorageLayout.TombstoneFile), unrelated);
        var before = Snapshot(root);

        var startup = Resolve(GameB);

        Assert.Equal(StorageStartupKind.Unavailable, startup.Kind);
        Assert.Equal(before, Snapshot(root));
    }

    [Fact]
    public async Task FinishNeverWritesATombstoneIntoAnUnconfirmedSource()
    {
        SeedExistingInstall();
        Resolve(GameA);
        var worker = StartMove(custom);
        CrashAt(worker, "committed-unrecorded");
        await Assert.ThrowsAsync<Crash>(() => worker.RunAsync(CancellationToken.None));
        File.WriteAllText(Path.Combine(layout.DefaultCatalogue, StorageLayout.CatalogueIdFile), new string('8', 32));
        var before = Snapshot(root);

        Assert.Equal(StorageStartupKind.Unavailable, Resolve(GameB).Kind);
        Assert.False(File.Exists(Path.Combine(layout.DefaultCatalogue, StorageLayout.TombstoneFile)));
        Assert.Equal(before, Snapshot(root));
    }

    [Fact]
    public async Task ACommittedMoveWhoseOldFolderIsGoneFinishesWithoutMarkingIt()
    {
        SeedExistingInstall();
        Resolve(GameA);
        var worker = StartMove(custom);
        CrashAt(worker, "committed-unrecorded");
        await Assert.ThrowsAsync<Crash>(() => worker.RunAsync(CancellationToken.None));
        var away = Path.Combine(root, "unplugged");
        Directory.Move(layout.DefaultCatalogue, away);

        var startup = Resolve(GameB);

        Assert.Equal(StorageStartupKind.Ready, startup.Kind);
        Assert.Equal(worker.Plan.Destination, startup.CatalogueRoot);
        Assert.Contains(startup.Notes, note => note.Contains("not marked", StringComparison.Ordinal));
        Assert.False(File.Exists(Path.Combine(away, StorageLayout.TombstoneFile)));
    }

    [Fact]
    public async Task ASourceThatChangesIdentityBeforeTheRenameIsNeverCommitted()
    {
        SeedExistingInstall();
        Resolve(GameA);
        var worker = StartMove(custom);
        worker.Checkpoint = point =>
        {
            if (point == "verified")
                File.WriteAllText(Path.Combine(layout.DefaultCatalogue, StorageLayout.CatalogueIdFile), new string('7', 32));
        };

        var (outcome, _) = await worker.RunAsync(CancellationToken.None);

        Assert.Equal(StorageMoveOutcome.Failed, outcome);
        Assert.Equal(1, Commit().Generation);
        Assert.False(Directory.Exists(worker.Plan.Destination));
    }

    [Fact]
    public async Task ADestinationAncestorReplacedByALinkBeforeTheRenameIsNeverCommitted()
    {
        SeedExistingInstall();
        Resolve(GameA);
        var worker = StartMove(custom);
        var parent = Path.GetDirectoryName(custom)!;
        var linked = false;
        worker.Checkpoint = point =>
        {
            if (point != "verified")
                return;
            // The destination's parent becomes a link to a folder holding the same staging copy.
            var moved = Path.Combine(root, "moved-parent");
            Directory.Move(parent, moved);
            try
            {
                Directory.CreateSymbolicLink(parent, moved);
                linked = true;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                // This machine cannot create links; the check is still exercised by the move back.
                Directory.Move(moved, parent);
            }
        };

        var (outcome, _) = await worker.RunAsync(CancellationToken.None);

        if (!linked)
            return;
        Assert.Equal(StorageMoveOutcome.Failed, outcome);
        Assert.Equal(1, Commit().Generation);
    }

    [Fact]
    public void BootstrapRefusesALinkedSettingsFolderBeforeWritingAnything()
    {
        // The settings-folder boundary is checked before any id or record is written.
        var real = Path.Combine(root, "real-config");
        Directory.CreateDirectory(real);
        CopyFolder(SeededCatalogue(), Path.Combine(real, StorageLayout.DefaultCatalogueFolder));
        var linkedConfig = Path.Combine(root, "linked-config");
        if (!TryLink(linkedConfig, real))
            return;
        var linked = new StorageLayout(linkedConfig);
        var before = Snapshot(real);

        var startup = StorageStartupResolver.Resolve(Context(GameA) with { Layout = linked });

        Assert.Equal(StorageStartupKind.Unavailable, startup.Kind);
        Assert.Equal(before, Snapshot(real));
        Assert.False(File.Exists(Path.Combine(real, StorageLayout.CommitFile)));
    }

    [Fact]
    public void BootstrapRefusesALinkedDefaultCatalogueBeforeWritingAnything()
    {
        var real = Path.Combine(root, "real-catalogue");
        CopyFolder(SeededCatalogue(), real);
        if (!TryLink(layout.DefaultCatalogue, real))
            return;
        var before = Snapshot(real);

        Assert.Equal(StorageStartupKind.Unavailable, Resolve(GameA).Kind);
        Assert.Equal(before, Snapshot(real));
        Assert.False(File.Exists(layout.CommitPath));
    }

    [Fact]
    public void AFirstInstallWhoseSettingsFolderDoesNotExistYetIsStillBootstrapped()
    {
        // The boundary check does not refuse the legitimate case of a settings folder created at first load.
        var fresh = new StorageLayout(Path.Combine(root, "not-yet", "config"));

        var startup = StorageStartupResolver.Resolve(Context(GameA) with { Layout = fresh });

        Assert.Equal(StorageStartupKind.Ready, startup.Kind);
        Assert.True(File.Exists(fresh.CommitPath));
        Assert.True(File.Exists(Path.Combine(fresh.DefaultCatalogue, StorageLayout.CatalogueIdFile)));
    }

    [Fact]
    public async Task AnUnmarkedOldDefaultThatReturnsIsNeverAdoptedWhenTheRecordIsLaterMissing()
    {
        // The old folder could not be tombstoned, so the finish keeps durable evidence of the move.
        SeedExistingInstall();
        Resolve(GameA);
        var worker = StartMove(custom);
        CrashAt(worker, "committed-unrecorded");
        await Assert.ThrowsAsync<Crash>(() => worker.RunAsync(CancellationToken.None));
        var away = Path.Combine(root, "unplugged");
        Directory.Move(layout.DefaultCatalogue, away);
        Assert.Equal(worker.Plan.Destination, Resolve(GameB).CatalogueRoot);
        Assert.False(File.Exists(layout.JournalPath));
        Assert.Equal(StorageReadStatus.Read, StorageFiles.Read(layout.HistoryPath, out StorageHistory? history));
        Assert.Contains(worker.Plan.Source, history!.Unmarked);

        // The old default comes back untombstoned, and the location record is lost.
        Directory.Move(away, layout.DefaultCatalogue);
        File.Delete(layout.CommitPath);
        var before = Snapshot(root);

        var startup = Resolve(GameB);

        Assert.Equal(StorageStartupKind.Unavailable, startup.Kind);
        Assert.Null(startup.CatalogueRoot);
        Assert.Equal(before, Snapshot(root));
        Assert.False(File.Exists(layout.CommitPath));
    }

    [Fact]
    public async Task AnyCommittedMoveLeavesEvidenceThatBlocksAdoptionWithoutItsRecord()
    {
        SeedExistingInstall();
        Resolve(GameA);
        Assert.Equal(StorageMoveOutcome.Finished, (await StartMove(custom).RunAsync(CancellationToken.None)).Outcome);
        Assert.True(File.Exists(layout.HistoryPath));
        // Even with the tombstone gone too, the default is not adopted.
        File.Delete(Path.Combine(layout.DefaultCatalogue, StorageLayout.TombstoneFile));
        File.Delete(layout.CommitPath);
        var before = Snapshot(root);

        Assert.Equal(StorageStartupKind.Unavailable, Resolve(GameA).Kind);
        Assert.Equal(before, Snapshot(root));
    }

    [Fact]
    public async Task AnUnreadableHistoryStopsTheFinishAndKeepsTheJournal()
    {
        SeedExistingInstall();
        Resolve(GameA);
        var worker = StartMove(custom);
        CrashAt(worker, "committed-unrecorded");
        await Assert.ThrowsAsync<Crash>(() => worker.RunAsync(CancellationToken.None));
        File.WriteAllText(layout.HistoryPath, "{ not json");
        var before = Snapshot(root);

        Assert.Equal(StorageStartupKind.Unavailable, Resolve(GameB).Kind);
        Assert.Equal(before, Snapshot(root));
        Assert.True(File.Exists(layout.JournalPath));
    }

    /// <summary>A synthetic catalogue folder (the fixture's), for tests that place it themselves.</summary>
    private string SeededCatalogue()
    {
        fixture ??= HumanCatalogueFixture.Create();
        return fixture.Root;
    }

    /// <summary>Creates a directory link; false on a machine that cannot (the test then has nothing to check).</summary>
    private static bool TryLink(string link, string target)
    {
        try
        {
            Directory.CreateSymbolicLink(link, target);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return false;
        }
    }

    private void SeedExistingInstall()
    {
        fixture = HumanCatalogueFixture.Create();
        CopyFolder(fixture.Root, layout.DefaultCatalogue);
    }

    private StorageStartupContext Context(HumanCatalogueProcess process) =>
        new(layout, process, lease, [], Mods, "hv6-shared", () => false, _ => true, _ => long.MaxValue / 4);

    /// <summary>A synthetic Penumbra mod folder, outside every folder the tests move to.</summary>
    private string? ModsFolder() => Path.Combine(root, "penumbra-mods");

    private Func<string?> Mods => ModsFolder;

    private StorageStartup Resolve(HumanCatalogueProcess process) => StorageStartupResolver.Resolve(Context(process));

    /// <summary>Chooses <paramref name="target"/> (null: the default), resolves the load, and begins its worker for game A.</summary>
    private StorageMoveWorker StartMove(string? target)
    {
        var active = StorageFiles.Read(layout.CommitPath, out StorageCommitRecord? commit) == StorageReadStatus.Read ? commit!.Root : null;
        Assert.Null(StoragePending.Choose(layout, target, active, [], Mods, _ => true));
        var startup = Resolve(GameA);
        Assert.Equal(StorageStartupKind.MoveStarting, startup.Kind);
        var worker = StorageMoveWorker.Begin(layout, startup.Plan!, lease, GameA, "load", out var refusal);
        Assert.Null(refusal);
        return worker!;
    }

    private static void CrashAt(StorageMoveWorker worker, string point)
    {
        var fired = false;
        worker.Checkpoint = reached =>
        {
            if (reached == point && !fired)
            {
                fired = true;
                throw new Crash();
            }
        };
    }

    private StorageCommitRecord Commit()
    {
        Assert.Equal(StorageReadStatus.Read, StorageFiles.Read(layout.CommitPath, out StorageCommitRecord? commit));
        return commit!;
    }

    private StorageMoveJournal Journal()
    {
        Assert.Equal(StorageReadStatus.Read, StorageFiles.Read(layout.JournalPath, out StorageMoveJournal? journal));
        return journal!;
    }

    /// <summary>Every file under <paramref name="folder"/>, by relative path, with its SHA-256.</summary>
    private static Dictionary<string, string> Snapshot(string folder)
    {
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!Directory.Exists(folder))
            return found;
        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            found[Path.GetRelativePath(folder, file).Replace('\\', '/')] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
        return found;
    }

    /// <summary>Every file of <paramref name="expected"/> is in <paramref name="actual"/> with the same bytes.</summary>
    private static void AssertContains(Dictionary<string, string> expected, Dictionary<string, string> actual)
    {
        foreach (var (file, hash) in expected)
        {
            Assert.True(actual.TryGetValue(file, out var found), file);
            Assert.Equal(hash, found);
        }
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
}
