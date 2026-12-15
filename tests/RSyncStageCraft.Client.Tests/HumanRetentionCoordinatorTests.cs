using RSyncStageCraft.Core.Actors.Humans;

namespace RSyncStageCraft.Tests;

/// <summary>
/// One retention coordinator per hold root.
/// Each pipeline's hold set closes only its own handles and never writes the
/// journal or the marker; the coordinator writes the union, the marker first
/// with the total, and the journal never shrinks within a process. Retained
/// holds refuse every pipeline's next take. Synthetic files only.
/// </summary>
public sealed class HumanRetentionCoordinatorTests : IDisposable
{
    private static readonly HumanCatalogueProcess Game = new(4242, 638_000_000_000_000_000);

    private readonly List<string> folders = [];
    private readonly List<string> lines = [];
    private readonly List<string> order = [];
    private bool journal = true;
    private bool marker = true;
    private bool detach = true;

    public void Dispose()
    {
        foreach (var folder in folders)
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // A handle detached on purpose keeps its file open until the test process exits.
            }
        }
    }

    private (HumanRetentionCoordinator Coordinator, HumanCatalogueFixture Fixture) Coordinator()
    {
        var fixture = HumanCatalogueFixture.Create();
        folders.Add(fixture.Folder);
        var coordinator = new HumanRetentionCoordinator(fixture.Root, Game, lines.Add, "RSC HV-6 ")
        {
            MarkerWriter = (process, count) =>
            {
                Assert.Equal(Game, process);
                order.Add("marker " + count);
                return marker;
            },
            JournalWriter = (_, process, hashes) =>
            {
                Assert.Equal(Game, process);
                order.Add("journal " + string.Join(",", hashes.Select(hash => hash[..8])));
                return journal;
            },
            Detacher = _ => detach,
        };
        return (coordinator, fixture);
    }

    private static HumanCatalogueSpawnReady Prepare(HumanCatalogueFixture fixture)
    {
        var (ready, refusal) = HumanCatalogueSpawnPreparation.PrepareAsync(HumanCatalogueFixture.Label, false, new HumanCatalogueStore(fixture.Root),
            fixture.Current(), default).GetAwaiter().GetResult();
        Assert.True(ready is not null, refusal);
        return ready!;
    }

    /// <summary>A pipeline's own set, whose own journal and marker writers fail the test if they are ever called.</summary>
    private static HumanCatalogueHoldSet Open(HumanRetentionCoordinator coordinator, string name)
    {
        var set = coordinator.Open($"RSC HV-6 {name}: ");
        set.JournalWriter = (_, _, _) => throw new InvalidOperationException("a pipeline wrote the journal");
        set.MarkerWriter = (_, _) => throw new InvalidOperationException("a pipeline set the marker");
        set.Detacher = _ => throw new InvalidOperationException("a pipeline detached a handle");
        return set;
    }

    private static string Hashes(HumanCatalogueSpawnReady ready) =>
        string.Join(",", ready.Holds.Select(hold => hold.Hash).Distinct().Order(StringComparer.Ordinal).Select(hash => hash[..8]));

    [Fact]
    public void TwoPipelinesHoldingTheSameFilesOneReleasedAndOneRetainedKeepOnlyTheRetainedHandlesAndTheHashesListed()
    {
        var (coordinator, fixture) = Coordinator();
        var a = Open(coordinator, "a");
        var b = Open(coordinator, "b");
        var readyA = Prepare(fixture);
        var readyB = Prepare(fixture);
        Assert.Equal(Hashes(readyA), Hashes(readyB));
        Assert.True(a.Take(readyA.Holds));
        Assert.True(b.Take(readyB.Holds));
        Assert.Equal(6, coordinator.Active);

        a.ReleaseConfirmed();
        Assert.All(readyA.Holds, hold => Assert.False(hold.Stream.CanRead));
        Assert.All(readyB.Holds, hold => Assert.True(hold.Stream.CanRead));
        Assert.Empty(order); // a confirmed release writes nothing

        b.Retain("the actor's deletion was not confirmed");
        // The marker first, with the total; then the whole union.
        Assert.Equal(["marker 3", "journal " + Hashes(readyB)], order);
        Assert.Equal((0, 3), (b.Active, b.Retained));
        Assert.All(readyB.Holds, hold => Assert.True(hold.Stream.CanRead));
        Assert.Equal(3, coordinator.Retained);
        Assert.Equal(readyB.Holds.Select(hold => hold.Hash).Distinct().Order(StringComparer.Ordinal), coordinator.Listed);
        readyB.Abandon();
    }

    [Fact]
    public void BothRetainedListEachHashOnceAndKeepBothHandlesOpenWithTheTotalInTheMarker()
    {
        var (coordinator, fixture) = Coordinator();
        var a = Open(coordinator, "a");
        var b = Open(coordinator, "b");
        var readyA = Prepare(fixture);
        var readyB = Prepare(fixture);
        Assert.True(a.Take(readyA.Holds));
        Assert.True(b.Take(readyB.Holds));
        a.Retain("the collection's removal was not confirmed");
        b.Retain("the actor's deletion was not confirmed");
        Assert.Equal(["marker 3", "journal " + Hashes(readyA), "marker 6", "journal " + Hashes(readyA)], order);
        Assert.Equal(6, coordinator.Retained);
        Assert.Equal(3, coordinator.Listed.Count);
        Assert.All(readyA.Holds.Concat(readyB.Holds), hold => Assert.True(hold.Stream.CanRead));
        Assert.Contains("6 retained in all", lines[^1], StringComparison.Ordinal);
        Assert.Contains("the other humans continue", lines[^1], StringComparison.Ordinal);
        readyA.Abandon();
        readyB.Abandon();
    }

    [Fact]
    public void ARetentionRefusesEveryPipelinesNextTakeAndTheJournalNeverShrinks()
    {
        var (coordinator, fixture) = Coordinator();
        var a = Open(coordinator, "a");
        var b = Open(coordinator, "b");
        var c = Open(coordinator, "c");
        var readyA = Prepare(fixture);
        var readyB = Prepare(fixture);
        Assert.True(a.Take(readyA.Holds));
        Assert.True(b.Take(readyB.Holds));
        a.Retain("the actor's deletion was not confirmed");
        // The owner's conservative rule: no new human until unload; the confirmed one still cleans up normally.
        var readyC = Prepare(fixture);
        Assert.False(c.Take(readyC.Holds));
        b.ReleaseConfirmed();
        Assert.All(readyB.Holds, hold => Assert.False(hold.Stream.CanRead));
        Assert.False(b.Take(readyC.Holds));
        // A confirmed release by another pipeline rewrote nothing, and the hashes stay listed.
        Assert.Equal(["marker 3", "journal " + Hashes(readyA)], order);
        Assert.Equal(3, coordinator.Listed.Count);
        readyA.Abandon();
        readyC.Abandon();
    }

    [Fact]
    public void MixedOutcomesListExactlyTheUnionOfTheUncertainOnes()
    {
        var (coordinator, fixture) = Coordinator();
        var sets = Enumerable.Range(0, 4).Select(index => Open(coordinator, index.ToString(System.Globalization.CultureInfo.InvariantCulture))).ToArray();
        var readies = sets.Select(_ => Prepare(fixture)).ToArray();
        for (var index = 0; index < sets.Length; index++)
            Assert.True(sets[index].Take(readies[index].Holds));
        sets[0].ReleaseConfirmed();
        sets[1].Retain("the actor's deletion was not confirmed");
        sets[2].ReleaseConfirmed();
        sets[3].Retain("the collection's removal was not confirmed");
        Assert.Equal(6, coordinator.Retained);
        Assert.Equal(0, coordinator.Active);
        Assert.Equal(["marker 3", "journal " + Hashes(readies[1]), "marker 6", "journal " + Hashes(readies[1])], order);
        Assert.All(readies[0].Holds.Concat(readies[2].Holds), hold => Assert.False(hold.Stream.CanRead));
        Assert.All(readies[1].Holds.Concat(readies[3].Holds), hold => Assert.True(hold.Stream.CanRead));
        foreach (var ready in readies)
            ready.Abandon();
    }

    [Fact]
    public void DetachAllCoversEveryPipelineOnceWithTheUnionAndRefusesLaterTakes()
    {
        var (coordinator, fixture) = Coordinator();
        var a = Open(coordinator, "a");
        var b = Open(coordinator, "b");
        var readyA = Prepare(fixture);
        var readyB = Prepare(fixture);
        Assert.True(a.Take(readyA.Holds));
        Assert.True(b.Take(readyB.Holds));
        a.Retain("the actor's deletion was not confirmed");
        order.Clear();
        // A pipeline's own DetachAll is the coordinator's one, for every pipeline.
        b.DetachAll();
        a.DetachAll();
        coordinator.DetachAll();
        Assert.Equal(["marker 6", "journal " + Hashes(readyA)], order);
        Assert.Equal((0, 0), (coordinator.Active, coordinator.Retained));
        Assert.True(coordinator.Detached);
        Assert.StartsWith("RSC HV-6 unload: 6 held file(s) of 2 human pipeline(s) detached and left open until the game exits", lines[^1],
            StringComparison.Ordinal);
        var later = Prepare(fixture);
        Assert.False(a.Take(later.Holds));
        later.Abandon();
    }

    [Fact]
    public void AnUnloadThatDidNotFinishRetainsEveryActiveHoldInOneWrite()
    {
        var (coordinator, fixture) = Coordinator();
        var a = Open(coordinator, "a");
        var b = Open(coordinator, "b");
        var readyA = Prepare(fixture);
        var readyB = Prepare(fixture);
        Assert.True(a.Take(readyA.Holds));
        Assert.True(b.Take(readyB.Holds));
        coordinator.RetainAll("the unload did not finish");
        Assert.Equal(["marker 6", "journal " + Hashes(readyA)], order);
        Assert.Equal(6, coordinator.Retained);
        readyA.Abandon();
        readyB.Abandon();
    }

    [Fact]
    public void FailedWritesAreReportedAndTheHandlesStayOpen()
    {
        journal = false;
        marker = false;
        var (coordinator, fixture) = Coordinator();
        var a = Open(coordinator, "a");
        var ready = Prepare(fixture);
        Assert.True(a.Take(ready.Holds));
        a.Retain("the actor's deletion was not confirmed");
        Assert.Contains("retention journal NOT WRITTEN; same-process marker NOT SET", lines[^1], StringComparison.Ordinal);
        Assert.All(ready.Holds, hold => Assert.True(hold.Stream.CanRead));
        coordinator.DetachAll();
        Assert.EndsWith("NEITHER RECORD WAS KEPT: a reload in this game process would not refuse; restart the game before any HV-5 step.", lines[^1],
            StringComparison.Ordinal);
    }

    [Fact]
    public void AHandleThatCannotBeDetachedIsReportedLostPerHashAndClosed()
    {
        detach = false;
        var (coordinator, fixture) = Coordinator();
        var a = Open(coordinator, "a");
        var ready = Prepare(fixture);
        Assert.True(a.Take(ready.Holds));
        coordinator.DetachAll();
        Assert.Equal(ready.Holds.Select(hold => $"RSC HV-6 hold lost, file unprotected ({hold.ShortHash})."), lines.Skip(1));
        Assert.All(ready.Holds, hold => Assert.False(hold.Stream.CanRead));
    }

    [Fact]
    public void ALaterLoadInTheSameProcessIsRefusedAndALaterProcessClearsTheJournal()
    {
        // The coordinator writes the existing journal format through the existing writer, so the existing load rule applies.
        var fixture = HumanCatalogueFixture.Create();
        folders.Add(fixture.Folder);
        var root = Path.Combine(fixture.Folder, "hv6-shared");
        var coordinator = new HumanRetentionCoordinator(root, Game, lines.Add, "RSC HV-6 ") { MarkerWriter = (_, _) => true, Detacher = _ => true };
        var a = coordinator.Open("RSC HV-6 a: ");
        var ready = Prepare(fixture);
        Assert.True(a.Take(ready.Holds));
        a.Retain("the actor's deletion was not confirmed");
        Assert.Equal(HumanCatalogueJournalState.SameProcess, HumanCatalogueJournal.AtLoad(root, Game, HumanCatalogueJournalCleanup.Never, out var listed));
        Assert.Equal(3, listed);
        // Another process clears it only when this process's id is positively absent.
        Assert.Equal(HumanCatalogueJournalState.Foreign,
            HumanCatalogueJournal.AtLoad(root, Game with { Id = 4343 }, JournalCleanupFakes.Answering(ProcessPresence.Present), out _));
        Assert.Equal(HumanCatalogueJournalState.Cleared,
            HumanCatalogueJournal.AtLoad(root, Game with { Id = 4343 }, JournalCleanupFakes.Answering(ProcessPresence.Absent), out _));
        Assert.Equal(HumanCatalogueJournalState.None, HumanCatalogueJournal.AtLoad(root, Game, HumanCatalogueJournalCleanup.Never, out _));
        ready.Abandon();
    }

    [Fact]
    public void ARetiredEmptySetIsUnregisteredAndRefusesALateTake()
    {
        var (coordinator, fixture) = Coordinator();
        var a = Open(coordinator, "a");
        var b = Open(coordinator, "b");
        Assert.Equal(2, coordinator.Registered);
        var ready = Prepare(fixture);
        Assert.True(a.Take(ready.Holds));
        a.ReleaseConfirmed();
        coordinator.Retire(a);
        coordinator.Retire(b);
        Assert.Equal(0, coordinator.Registered);
        // A late take (a completion after the pipeline left) is refused, and nothing is held.
        var late = Prepare(fixture);
        Assert.False(a.Take(late.Holds));
        Assert.Equal(0, coordinator.Active);
        late.Abandon();
        Assert.Empty(order);
    }

    [Fact]
    public void ARetiredSetWithRetainedHoldsStaysRegisteredUntilUnloadAndTheJournalNeverShrinks()
    {
        var (coordinator, fixture) = Coordinator();
        var a = Open(coordinator, "a");
        var ready = Prepare(fixture);
        Assert.True(a.Take(ready.Holds));
        a.Retain("the actor's deletion was not confirmed");
        var listed = coordinator.Listed;
        coordinator.Retire(a);
        coordinator.Retire(a);
        Assert.Equal(1, coordinator.Registered);
        Assert.Equal(3, coordinator.Retained);
        Assert.Equal(listed, coordinator.Listed);
        Assert.All(ready.Holds, hold => Assert.True(hold.Stream.CanRead));
        // Unload still covers it: the union again, then its handles detached.
        coordinator.DetachAll();
        Assert.Equal(["marker 3", "journal " + Hashes(ready), "marker 3", "journal " + Hashes(ready)], order);
        Assert.Contains("unload: 3 held file(s) of 1 human pipeline(s) detached", lines[^1], StringComparison.Ordinal);
        ready.Abandon();
    }

    [Fact]
    public void AThousandPipelinesInTurnKeepTheBookkeepingBounded()
    {
        var (coordinator, fixture) = Coordinator();
        var ready = Prepare(fixture);
        var holds = ready.Holds;
        for (var round = 0; round < 1000; round++)
        {
            var set = Open(coordinator, "p" + round);
            // Each takes and releases the same held files' handles in turn, as a pipeline whose cleanup was confirmed.
            Assert.True(set.Take([]));
            set.ReleaseConfirmed();
            coordinator.Retire(set);
            Assert.Equal(0, coordinator.Registered);
        }
        // One pipeline with holds at a time, retired once its release is confirmed: never more than one registered.
        var last = Open(coordinator, "last");
        Assert.True(last.Take(holds));
        Assert.Equal(1, coordinator.Registered);
        last.ReleaseConfirmed();
        coordinator.Retire(last);
        Assert.Equal(0, coordinator.Registered);
        Assert.Empty(coordinator.Listed);
        Assert.Empty(order);
    }
}
