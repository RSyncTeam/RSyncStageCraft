using RSyncStageCraft.Core.Actors.Humans;

namespace RSyncStageCraft.Tests;

/// <summary>
/// Several human pipelines on one client, each its own baseline with its
/// own Penumbra, Glamourer and Customize+ stages, sharing one scheduler
/// token. Distinct full names on the same world, distinct collections, keys
/// and receipts; the identity checks around the split Penumbra steps
/// (duplicate identities, parent and ownership changes before the
/// assignment); the phase clock frozen while a step is queued; and a safety
/// check that acts within its update while queued. Synthetic identities, fake
/// providers and synthetic files only: no game, no IPC, no owner data.
/// </summary>
public sealed class HumanMultiPipelineTests
{
    private const string Prefix = "RSC HV-6 ";
    private const string EntryState = "c3RhdGU=";
    private const string EntryMeta = "RU5UUlk=";
    private static readonly string Reference = CustomizeReferences.For(CustomizeReferences.TestPlayer());
    private static readonly string BlobRoot = OperatingSystem.IsWindows() ? @"X:\rsc-hv6\blobs" : "/rsc-hv6/blobs";

    private static readonly IReadOnlySet<string> Group =
        new HashSet<string>([FakeHumanActorPenumbra.Skeleton, FakeHumanActorPenumbra.Deformer], StringComparer.OrdinalIgnoreCase);

    private readonly FakeHumanActorScene scene = new();
    private readonly FakeHumanActorPenumbra penumbra;
    private readonly FakeHumanActorGlamourer glamourer;
    private readonly FakeHumanActorCustomizePlus customizePlus;
    private readonly FakeHumanActorWorldSource worlds = new();
    private readonly List<string> lines = [];

    public HumanMultiPipelineTests()
    {
        penumbra = new FakeHumanActorPenumbra(scene);
        glamourer = new FakeHumanActorGlamourer(scene) { StateJson = Reference };
        customizePlus = new FakeHumanActorCustomizePlus(scene);
        scene.Player.World = 9000;
    }

    private static string Blob(string name) => Path.Combine(BlobRoot, name + ".blob");

    private static HumanActorPenumbraPackage Package() => new(
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [FakeHumanActorPenumbra.TopModel] = Blob("top"),
            [FakeHumanActorPenumbra.Skeleton] = Blob("skl"),
            [FakeHumanActorPenumbra.Deformer] = Blob("pbd"),
            [FakeHumanActorPenumbra.SwapTarget] = FakeHumanActorPenumbra.SwapSource,
        }, 3, 1, 0, 0);

    private static HumanActorSpawnPlan Plan(HumanCustomizePlusPayload? profile = null) =>
        new(1, 1, 0, 1, Group, _ => null, _ => null, new HumanGlamourerPayload(EntryState, 0x06, Reference), true, false, null, _ => 0x7000, profile);

    private static HumanCustomizePlusPayload EntryProfile()
    {
        var read = ProfileSample.Read();
        return new HumanCustomizePlusPayload(read.Profile, read.Counts.Describe());
    }

    /// <summary>One pipeline: its own stages and key, composed as the multi-human host composes it.</summary>
    private sealed record Pipeline(HumanActorBaseline Baseline, HumanActorPenumbraStage Penumbra, HumanActorGlamourerStage Glamourer,
        HumanActorCustomizePlusStage CustomizePlus);

    private Pipeline Compose(string name, uint key, IHumanActorStepGate? gate, Func<IReadOnlySet<char>>? initials = null)
    {
        var glamourerStage = new HumanActorGlamourerStage(glamourer, lines.Add, Prefix) { KeySource = () => key };
        var customizePlusStage = new HumanActorCustomizePlusStage(customizePlus, lines.Add, Prefix) { AllowAbsent = true };
        var penumbraStage = new HumanActorPenumbraStage(penumbra, lines.Add, Prefix)
        {
            ReleaseByDeletion = true,
            ModTag = name,
            TemporaryCollectionName = name,
            Split = true,
            PackageSource = () => (Package(), EntryMeta, null),
        };
        var baseline = new HumanActorBaseline(scene, () => null, lines.Add, penumbraStage, glamourerStage, customizePlusStage, worlds, Prefix)
        {
            StepGate = gate,
            RecheckIdentityAroundAssignment = true,
            InitialsInUse = initials,
        };
        return new Pipeline(baseline, penumbraStage, glamourerStage, customizePlusStage);
    }

    /// <summary>A gate that grants only while <see cref="Open"/> holds, and counts what it was asked.</summary>
    private sealed class TestGate : IHumanActorStepGate
    {
        public Func<bool> Open { get; set; } = () => true;
        public int Asked { get; private set; }

        public bool Request(HumanStepClass stepClass)
        {
            Asked++;
            return stepClass == HumanStepClass.Progress && Open();
        }
    }

    private static void Run(HumanActorBaseline baseline, int updates)
    {
        for (var update = 0; update < updates; update++)
            baseline.OnFrameworkUpdate();
    }

    [Fact]
    public void TwoPipelinesShareOneTokenAndEachKeepsItsOwnNameCollectionKeyStateAndReceipt()
    {
        var scheduler = new HumanStepScheduler();
        var a = Compose("RSC HV-6 1", 0x1111_0001, scheduler.GateFor(Guid.Parse("00000000-0000-0000-0000-000000000001")));
        var b = Compose("RSC HV-6 2", 0x2222_0002, scheduler.GateFor(Guid.Parse("00000000-0000-0000-0000-000000000002")),
            () => a.Baseline.SurnameInitial is { } initial ? new HashSet<char> { initial } : new HashSet<char>());
        Assert.True(a.Baseline.Spawn(Plan(EntryProfile())), string.Join(" | ", lines));
        Assert.True(b.Baseline.Spawn(Plan(EntryProfile())), string.Join(" | ", lines));
        Assert.Equal((200, 201), (scene.At(200).GlobalIndex, scene.At(201).GlobalIndex));

        var before = scheduler.Grants;
        for (var update = 0; update < 1200 && (a.Baseline.Phase != HumanActorPhase.Visible || b.Baseline.Phase != HumanActorPhase.Visible); update++)
        {
            scheduler.BeginUpdate();
            a.Baseline.OnFrameworkUpdate();
            b.Baseline.OnFrameworkUpdate();
            scheduler.EndUpdate();
            // At most one scheduled step per update across the pipelines.
            Assert.True(scheduler.Grants - before <= 1);
            before = scheduler.Grants;
        }
        Assert.Null(a.Baseline.Stop);
        Assert.Null(b.Baseline.Stop);
        Assert.Equal(HumanActorPhase.Visible, a.Baseline.Phase);
        Assert.Equal(HumanActorPhase.Visible, b.Baseline.Phase);
        Assert.True(a.Baseline.QueuedUpdates + b.Baseline.QueuedUpdates > 0);

        // Distinct full names on the same world; different surname initials; each its own collection, state, key and receipt.
        var nameA = scene.At(200).Name!;
        var nameB = scene.At(201).Name!;
        Assert.True(HumanPuppetName.IsWellFormed(nameA) && HumanPuppetName.IsWellFormed(nameB));
        Assert.False(string.Equals(nameA, nameB, StringComparison.OrdinalIgnoreCase));
        Assert.NotEqual(HumanPuppetName.SurnameInitial(nameA), HumanPuppetName.SurnameInitial(nameB));
        Assert.Equal(scene.At(200).World, scene.At(201).World);
        Assert.Equal(2, penumbra.Live.Count);
        Assert.NotNull(penumbra.AssignedTo(200));
        Assert.NotNull(penumbra.AssignedTo(201));
        Assert.NotEqual(penumbra.AssignedTo(200), penumbra.AssignedTo(201));
        Assert.Equal(0x1111_0001u, glamourer.States[(nameA, FakeHumanActorGlamourer.World)].LockKey);
        Assert.Equal(0x2222_0002u, glamourer.States[(nameB, FakeHumanActorGlamourer.World)].LockKey);
        Assert.Equal(2, customizePlus.Profiles.Count);
        // Only index-based Glamourer calls, each at its own index. Every call other than the lock read uses its own
        // pipeline's key. The lock read (ConfirmLocked) deliberately reads CanUnlock twice at its own index: under its
        // own key (locked, unlockable) and under key 0 (locked, not unlockable). No call at either index uses the other
        // pipeline's key.
        foreach (var (index, own, other) in new[] { (200, 0x1111_0001u, 0x2222_0002u), (201, 0x2222_0002u, 0x1111_0001u) })
        {
            var atIndex = glamourer.Log.Where(entry => entry.Index == index).ToArray();
            Assert.Contains(atIndex, entry => entry.Call != "canunlock");
            Assert.All(atIndex.Where(entry => entry.Call != "canunlock"), entry => Assert.Equal(own, entry.Key));
            var probes = atIndex.Where(entry => entry.Call == "canunlock").ToArray();
            Assert.All(probes, entry => Assert.True(entry.Key == own || entry.Key == 0u, $"canunlock at {index} with key {entry.Key:X8}"));
            Assert.Contains(probes, entry => entry.Key == own);
            Assert.Contains(probes, entry => entry.Key == 0u);
            Assert.Equal(probes.Count(entry => entry.Key == own), probes.Count(entry => entry.Key == 0u));
            Assert.DoesNotContain(atIndex, entry => entry.Key == other);
        }

        // Removing one leaves the other exactly as it was.
        var collectionB = penumbra.AssignedTo(201);
        Assert.True(a.Baseline.Remove());
        Assert.False(scene.Exists(200));
        Assert.Equal(HumanActorPhase.Visible, b.Baseline.Phase);
        Assert.Equal(collectionB, penumbra.AssignedTo(201));
        Assert.Single(penumbra.Live);
        Assert.Equal(0x2222_0002u, glamourer.States[(nameB, FakeHumanActorGlamourer.World)].LockKey);
        Assert.False(glamourer.States[(nameB, FakeHumanActorGlamourer.World)].Reverted);
        Assert.Single(customizePlus.Profiles);
        Run(b.Baseline, 30);
        Assert.Null(b.Baseline.Stop);
        Assert.Equal(HumanActorPhase.Visible, b.Baseline.Phase);
    }

    [Fact]
    public void ADuplicateIdentityBeforeASplitStepIsRefusedBeforeTheAssignment()
    {
        var a = Compose("RSC HV-6 1", 0x1111_0001, gate: null);
        Assert.True(a.Baseline.Spawn(Plan()));
        // The apply runs on the first update; the collection, mod and assignment follow, one per update.
        a.Baseline.OnFrameworkUpdate();
        Assert.Equal(HumanActorPhase.AssigningBeforeDraw, a.Baseline.Phase);
        // Another object now carries the actor's full name (another case): the same identity on the same world.
        var name = scene.At(200).Name!;
        scene.Add(150, -1, kind: 1).Name = name.ToUpperInvariant();
        Run(a.Baseline, 5);
        Assert.Equal("penumbra: before the split step: another object carries the actor's name", a.Baseline.Stop);
        Assert.DoesNotContain(scene.Calls, call => call.StartsWith("penumbra assign", StringComparison.Ordinal));
        Assert.DoesNotContain(scene.Calls, call => call.StartsWith("draw on", StringComparison.Ordinal));
        Assert.False(scene.Exists(200));
        Assert.Empty(penumbra.Live);
    }

    [Fact]
    public void ADifferentNameWithTheSameBundleAndWorldIsAssignedNormally()
    {
        var a = Compose("RSC HV-6 1", 0x1111_0001, gate: null);
        Assert.True(a.Baseline.Spawn(Plan()));
        a.Baseline.OnFrameworkUpdate();
        // Another puppet of the same bundle on the same world, with another full name: not a duplicate.
        scene.Add(150, -1, kind: 1).Name = "Rsc Zzzzzzzzzzzzzzz";
        Run(a.Baseline, 600);
        Assert.Null(a.Baseline.Stop);
        Assert.Equal(HumanActorPhase.Visible, a.Baseline.Phase);
        Assert.Contains("penumbra assign 200", scene.Calls);
    }

    [Fact]
    public void AParentChangeBeforeASplitStepIsRefusedBeforeTheAssignment()
    {
        var a = Compose("RSC HV-6 1", 0x1111_0001, gate: null);
        Assert.True(a.Baseline.Spawn(Plan()));
        a.Baseline.OnFrameworkUpdate();
        penumbra.Parents[200] = 0;
        Run(a.Baseline, 5);
        Assert.Equal("penumbra: before the split step: the actor's Penumbra parent does not read -1", a.Baseline.Stop);
        Assert.DoesNotContain(scene.Calls, call => call.StartsWith("penumbra assign", StringComparison.Ordinal));
        Assert.Empty(penumbra.Live);
    }

    [Fact]
    public void AnOwnershipChangeDuringASplitStepFollowsTheLossPathAndTheObjectIsNeverTouchedAgain()
    {
        var a = Compose("RSC HV-6 1", 0x1111_0001, gate: null);
        penumbra.ReplaceActorOnAssign = true;
        Assert.True(a.Baseline.Spawn(Plan()));
        Run(a.Baseline, 10);
        Assert.StartsWith("ownership: after the split Penumbra step: ", a.Baseline.Stop, StringComparison.Ordinal);
        Assert.Equal(1, a.Baseline.Residue);
        var calls = scene.Calls.Count;
        Run(a.Baseline, 5);
        Assert.Equal(calls, scene.Calls.Count);
        // The collection is RSC's by its id and is released whatever became of the object.
        Assert.Empty(penumbra.Live);
        Assert.Equal("Someone Else", scene.At(200).Name);
    }

    [Fact]
    public void QueuedUpdatesNeverCountTowardsAPhaseDeadline()
    {
        var gate = new TestGate();
        var a = Compose("RSC HV-6 1", 0x1111_0001, gate);
        Assert.True(a.Baseline.Spawn(Plan()));
        // The split apply's first step waits far beyond AssignLimit; then the draw waits beyond ReadyLimit.
        a.Baseline.OnFrameworkUpdate();
        Assert.Equal(HumanActorPhase.AssigningBeforeDraw, a.Baseline.Phase);
        gate.Open = () => false;
        Run(a.Baseline, HumanActorBaseline.AssignLimit * 10);
        Assert.Null(a.Baseline.Stop);
        Assert.Equal(HumanActorPhase.AssigningBeforeDraw, a.Baseline.Phase);
        Assert.Equal(HumanActorBaseline.AssignLimit * 10, a.Baseline.QueuedUpdates);
        gate.Open = () => true;
        Run(a.Baseline, 3);
        Assert.Equal(HumanActorPhase.WaitingForReady, a.Baseline.Phase);
        gate.Open = () => false;
        Run(a.Baseline, HumanActorBaseline.ReadyLimit + 50);
        Assert.Null(a.Baseline.Stop);
        Assert.Equal(HumanActorPhase.WaitingForReady, a.Baseline.Phase);
        Assert.DoesNotContain(scene.Calls, call => call.StartsWith("draw on", StringComparison.Ordinal));
        // Granted again: the whole sequence completes with every deadline counting only unqueued updates.
        gate.Open = () => true;
        Run(a.Baseline, 600);
        Assert.Null(a.Baseline.Stop);
        Assert.Equal(HumanActorPhase.Visible, a.Baseline.Phase);
    }

    [Fact]
    public void EveryOtherUpdateGrantedStillReachesTheShowWithNoDeadlineExceeded()
    {
        var gate = new TestGate();
        var granted = false;
        gate.Open = () => granted = !granted;
        var a = Compose("RSC HV-6 1", 0x1111_0001, gate);
        Assert.True(a.Baseline.Spawn(Plan(EntryProfile())));
        Run(a.Baseline, 1500);
        Assert.Null(a.Baseline.Stop);
        Assert.Equal(HumanActorPhase.Visible, a.Baseline.Phase);
        Assert.True(a.Baseline.QueuedUpdates > 0);
    }

    [Fact]
    public void ALossWhileQueuedActsWithinThatUpdateWithoutAskingForTheToken()
    {
        var gate = new TestGate();
        var a = Compose("RSC HV-6 1", 0x1111_0001, gate);
        Assert.True(a.Baseline.Spawn(Plan()));
        gate.Open = () => false;
        Run(a.Baseline, 20);
        var asked = gate.Asked;
        var calls = scene.Calls.Count;
        scene.Replace(200);
        a.Baseline.OnFrameworkUpdate();
        // The ownership checks run on every update, before any step: the loss path acts at once and never waits.
        Assert.StartsWith("ownership: ", a.Baseline.Stop, StringComparison.Ordinal);
        Assert.Equal(asked, gate.Asked);
        Assert.Equal(0, a.Baseline.LiveCount);
        Assert.Equal(1, a.Baseline.Residue);
        Assert.DoesNotContain(scene.Calls.Skip(calls), call => call.Contains(" 200", StringComparison.Ordinal));
    }

    [Fact]
    public void WithoutAGateEveryStepRunsAtOnceAsBeforeC20()
    {
        var a = Compose("RSC HV-6 1", 0x1111_0001, gate: null);
        Assert.True(a.Baseline.Spawn(Plan()));
        Run(a.Baseline, 600);
        Assert.Equal(HumanActorPhase.Visible, a.Baseline.Phase);
        Assert.Equal(0, a.Baseline.QueuedUpdates);
    }

    [Fact]
    public void ThePuppetNameAvoidsTheOtherPuppetsInitials()
    {
        var used = new HashSet<char>(Enumerable.Range('A', 25).Select(value => (char)value));
        var a = Compose("RSC HV-6 1", 0x1111_0001, gate: null, initials: () => used);
        IReadOnlySet<char>? seen = null;
        a.Baseline.NameSource = inUse =>
        {
            seen = inUse;
            return HumanPuppetName.Create(inUse);
        };
        Assert.True(a.Baseline.Spawn(Plan()));
        Assert.Equal(used, seen);
        Assert.Equal('Z', HumanPuppetName.SurnameInitial(scene.At(200).Name!));
        Assert.Equal('Z', a.Baseline.SurnameInitial);
    }
}
