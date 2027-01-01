using System.Numerics;
using RSyncStageCraft.Core.Actors;
using RSyncStageCraft.Core.Actors.Humans;

namespace RSyncStageCraft.Tests;

/// <summary>
/// One regular, visible, client-only human: named before the copies and
/// before any draw, initialized by the copy from the player and the
/// self-copy, the player's kind left as the copies leave it (never written),
/// drawn when ready, shown at alpha 1 only with a human draw object, and
/// deleted. Synthetic identities and a fake scene only: no game, no IPC.
/// </summary>
public sealed class HumanActorBaselineTests
{
    private readonly FakeHumanActorScene scene = new();
    private readonly List<string> lines = [];

    private HumanActorBaseline Baseline(Func<string?>? sceneExit = null) => new(scene, sceneExit ?? (() => null), lines.Add);

    private int IndexOf(string call)
    {
        var index = scene.Calls.IndexOf(call);
        Assert.True(index >= 0, $"missing call: {call}");
        return index;
    }

    private static void Run(HumanActorBaseline baseline, int updates)
    {
        for (var i = 0; i < updates; i++)
            baseline.OnFrameworkUpdate();
    }

    [Fact]
    public void TheActorIsNamedCopiedPlacedDrawnAndShownInTheGamesOwnOrder()
    {
        var baseline = Baseline();
        Assert.True(baseline.Spawn(), string.Join(" | ", lines));
        Assert.Equal(HumanActorPhase.WaitingForReady, baseline.Phase);
        var actor = scene.At(200);
        Assert.True(HumanPuppetName.IsWellFormed(actor.Name));
        // Alpha 0, then the name, before both copies and before any draw.
        Assert.True(IndexOf("alpha 200 0") < IndexOf($"name 200"));
        Assert.True(IndexOf("name 200") < IndexOf("copy 200<-0"));
        Assert.True(IndexOf("copy 200<-0") < IndexOf("copy 200<-200"));
        Assert.True(IndexOf("copy 200<-200") < IndexOf("place 200"));
        Assert.True(IndexOf("place 200") < IndexOf("untargetable 200"));
        Assert.DoesNotContain(scene.Calls, call => call.StartsWith("draw on", StringComparison.Ordinal));
        // HV-1 writes no home world; the actor keeps what creation and the copies left.
        Assert.DoesNotContain(scene.Calls, call => call.StartsWith("world ", StringComparison.Ordinal));
        Assert.Equal(scene.CreatedWorld, actor.World);
        // The kind is the copies' own result: the player's kind, never written.
        Assert.Equal(1, actor.Kind);
        Assert.False(actor.Targetable);
        Assert.Equal(0f, actor.Alpha);

        // The draw waits for readiness and never happens on the spawn's own update.
        scene.ReadyAfter = 1;
        Run(baseline, 1);
        Assert.DoesNotContain("draw on 200", scene.Calls);
        Run(baseline, 2);
        Assert.Contains("draw on 200", scene.Calls);
        Assert.Equal(HumanActorPhase.WaitingForModel, baseline.Phase);
        // Still invisible until the human draw object exists.
        Assert.Equal(0f, actor.Alpha);
        Run(baseline, 1);
        Assert.Equal(HumanActorPhase.Visible, baseline.Phase);
        Assert.Equal(1f, actor.Alpha);
        Assert.True(IndexOf("draw on 200") < scene.Calls.LastIndexOf("alpha 200 1"));
        Assert.Contains(lines, line => line.Contains("visible: human model after", StringComparison.Ordinal));
        Assert.Null(baseline.Stop);
    }

    [Fact]
    public void ThePlayerIsOnlyRead()
    {
        var baseline = Baseline();
        Assert.True(baseline.Spawn());
        Run(baseline, 5);
        Assert.True(baseline.Remove());
        Assert.DoesNotContain(scene.Calls, call => call.StartsWith("copy 0<-", StringComparison.Ordinal) || call.StartsWith("name 0", StringComparison.Ordinal) ||
            call.StartsWith("place 0", StringComparison.Ordinal) || call == "alpha 0 0" || call == "alpha 0 1");
        Assert.Equal(FakeHumanActorScene.PlayerName, scene.Player.Name);
        Assert.True(scene.Player.Targetable);
    }

    [Fact]
    public void TheActorStandsTwoYalmsInFrontOfThePlayerFacingThem()
    {
        var baseline = Baseline();
        Assert.True(baseline.Spawn());
        var actor = scene.At(200);
        var expected = HumanActorBaseline.InFrontOf(new(FakeHumanActorScene.PlayerPosition, FakeHumanActorScene.PlayerRotation));
        Assert.Equal(expected.Position, actor.Position);
        Assert.Equal(expected.Rotation, actor.Rotation);
        Assert.Equal((double)HumanActorBaseline.Distance, (double)Vector3.Distance(FakeHumanActorScene.PlayerPosition, actor.Position), 3);
        Assert.InRange(expected.Rotation, -MathF.PI, MathF.PI);
    }

    [Fact]
    public void ANameAnObjectAlreadyCarriesIsNeverUsed()
    {
        const string taken = "Rsc Aaaaaaaaaaaaaaa";
        const string fresh = "Rsc Bbbbbbbbbbbbbbb";
        scene.Add(5, -1, kind: 1).Name = "RSC AAAAAAAAAAAAAAA"; // the scan ignores case
        var names = new Queue<string>([taken, fresh]);
        var baseline = Baseline();
        baseline.NameSource = _ => names.Dequeue();
        Assert.True(baseline.Spawn());
        Assert.Equal(fresh, scene.At(200).Name);
    }

    [Fact]
    public void CopiesThatDoNotLeaveThePlayersKindStopAndDeleteWithNoKindWrite()
    {
        scene.CopyCopiesKind = false;
        var baseline = Baseline();
        Assert.False(baseline.Spawn());
        Assert.StartsWith("copy: ", baseline.Stop, StringComparison.Ordinal);
        Assert.Contains("delete 200", scene.Calls);
        Assert.False(scene.Exists(200));
        Assert.DoesNotContain(scene.Calls, call => call.StartsWith("place", StringComparison.Ordinal) || call.StartsWith("draw on", StringComparison.Ordinal));
        // Never retried.
        Assert.False(baseline.Spawn());
        Assert.Single(scene.Calls, call => call == "create");
    }

    [Fact]
    public void ANameThatDoesNotReadBackStopsBeforeTheCopies()
    {
        scene.NameWriteFails = true;
        var baseline = Baseline();
        Assert.False(baseline.Spawn());
        Assert.StartsWith("name: ", baseline.Stop, StringComparison.Ordinal);
        Assert.DoesNotContain(scene.Calls, call => call.StartsWith("copy", StringComparison.Ordinal));
        Assert.False(scene.Exists(200));
    }

    [Fact]
    public void CopiesThatOverwriteTheNameStopAndDelete()
    {
        scene.CopyCopiesName = true;
        var baseline = Baseline();
        Assert.False(baseline.Spawn());
        Assert.Equal("copy: the copies changed the name", baseline.Stop);
        Assert.False(scene.Exists(200));
    }

    [Fact]
    public void AnActorNeverReadyToDrawIsDeletedAtTheLimit()
    {
        scene.ReadyAfter = int.MaxValue;
        var baseline = Baseline();
        Assert.True(baseline.Spawn());
        Run(baseline, HumanActorBaseline.ReadyLimit + 1);
        Assert.StartsWith("draw: not ready", baseline.Stop, StringComparison.Ordinal);
        Assert.DoesNotContain("draw on 200", scene.Calls);
        Assert.False(scene.Exists(200));
        Assert.Equal(HumanActorPhase.None, baseline.Phase);
    }

    [Fact]
    public void AnActorWithNoHumanDrawObjectIsNeverShownAndIsDeleted()
    {
        scene.DrawAppears = false;
        var baseline = Baseline();
        Assert.True(baseline.Spawn());
        Run(baseline, HumanActorBaseline.FirstReadyCheck + HumanActorBaseline.ModelLimit + 2);
        Assert.StartsWith("draw: no human draw object", baseline.Stop, StringComparison.Ordinal);
        Assert.DoesNotContain("alpha 200 1", scene.Calls);
        Assert.True(IndexOf("draw off 200") < IndexOf("delete 200"));
        Assert.False(scene.Exists(200));
    }

    [Fact]
    public void RemoveHidesUndrawsDeletesAndAllowsANewSpawn()
    {
        var baseline = Baseline();
        Assert.True(baseline.Spawn());
        Run(baseline, 4);
        Assert.Equal(HumanActorPhase.Visible, baseline.Phase);
        Assert.True(baseline.Remove());
        var hide = scene.Calls.LastIndexOf("alpha 200 0");
        Assert.True(hide < IndexOf("draw off 200"));
        Assert.True(IndexOf("draw off 200") < IndexOf("delete 200"));
        Assert.False(scene.Exists(200));
        Assert.Equal(0, baseline.LiveCount);
        Assert.Contains(lines, line => line.EndsWith("removed: deleted, slot empty yes.", StringComparison.Ordinal));
        Assert.True(baseline.Spawn());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UnavailableManagerOrReusedSlotCannotConfirmRelease(bool reuse)
    {
        var baseline = Baseline();
        Assert.True(baseline.Spawn());
        Run(baseline, 4);
        scene.AfterDeletion = () =>
        {
            if (reuse) scene.Readback = 0x7788;
            else scene.IsAvailable = false;
        };
        Assert.False(baseline.Remove());
        Assert.Equal(1, baseline.UnconfirmedDeletions);
        Assert.NotNull(baseline.Stop);
        Assert.False(baseline.Spawn());
        Assert.Single(scene.Calls, call => call == "delete 200");
    }

    [Fact]
    public void SlotReusedDuringUndrawIsNeverDeleted()
    {
        var baseline = Baseline();
        Assert.True(baseline.Spawn());
        Run(baseline,4);
        scene.AfterUndraw = () => scene.Replace(200);
        Assert.False(baseline.Remove());
        Assert.DoesNotContain("delete 200", scene.Calls);
        Assert.Equal(1,baseline.Residue);
    }

    [Fact]
    public void AnActorThatChangesHandsIsForgottenAndNeverTouched()
    {
        var baseline = Baseline();
        Assert.True(baseline.Spawn());
        scene.Replace(200);
        var before = scene.Calls.Count;
        baseline.OnFrameworkUpdate();
        Assert.Equal(1, baseline.Residue);
        Assert.StartsWith("ownership: ", baseline.Stop, StringComparison.Ordinal);
        Assert.Equal(before, scene.Calls.Count);
        Assert.False(baseline.Remove());
        baseline.Unload();
        Assert.Equal(before, scene.Calls.Count);
        Assert.Equal("Someone Else", scene.At(200).Name);
    }

    [Fact]
    public void AnObjectThatWasNotProvablyNewIsNeverWrittenOrDeleted()
    {
        // The allocator reports a slot whose object was there before the call.
        scene.Add(205, 5, kind: 2);
        scene.CreateReturnsIndex = 5;
        var baseline = Baseline();
        Assert.False(baseline.Spawn());
        Assert.StartsWith("creation: ", baseline.Stop, StringComparison.Ordinal);
        Assert.Equal(new[] { "create" }, scene.Calls);
    }

    private sealed class MovingSlot : FakeHumanActorScene, IHumanAllocationProof
    {
        public int ReadsAfterProof;
        private bool proven;
        public bool IsUndrawn(nint address) => proven = true;
        public override nint ObjectTableEntry(int index) =>
            proven && ++ReadsAfterProof >= 2 ? 0 : base.ObjectTableEntry(index);
    }

    [Fact]
    public void SwappedSlotAfterAllocationProofNeverReceivesWritesOrDeletion()
    {
        var scene = new MovingSlot();
        var baseline = new HumanActorBaseline(scene, () => null, lines.Add);
        Assert.False(baseline.Spawn());
        Assert.Equal(2,scene.ReadsAfterProof);
        Assert.Equal(1,baseline.Residue);
        Assert.NotNull(baseline.Stop);
        Assert.DoesNotContain(scene.Calls,c=>c.StartsWith("delete") || c.StartsWith("alpha"));
    }

    [Fact]
    public void AnObjectOutsideTheRangeIsDeletedUnwritten()
    {
        scene.NextGlobalIndex = 440;
        var baseline = Baseline();
        Assert.False(baseline.Spawn());
        Assert.Equal(new[] { "create", "delete 440" }, scene.Calls);
    }

    [Fact]
    public void SpawnIsRefusedWhileTheSceneIsNotQuietOrAnActorExists()
    {
        var busy = Baseline(() => "GPose is active");
        Assert.False(busy.Spawn());
        Assert.Empty(scene.Calls);
        Assert.Null(busy.Stop);

        var baseline = Baseline();
        Assert.True(baseline.Spawn());
        var calls = scene.Calls.Count;
        Assert.False(baseline.Spawn());
        Assert.Equal(calls, scene.Calls.Count);
    }

    [Fact]
    public void UnloadDeletesTheActor()
    {
        var baseline = Baseline();
        Assert.True(baseline.Spawn());
        Run(baseline, 4);
        baseline.Unload();
        Assert.False(scene.Exists(200));
        Assert.Contains(lines, line => line.EndsWith("unload: deleted, slot empty yes, residue 0.", StringComparison.Ordinal));
    }

    [Fact]
    public void TheBackendHasNoKindWriteAndNoProviderCall()
    {
        var members = typeof(IHumanActorBackend).GetMembers().Select(member => member.Name).ToArray();
        Assert.DoesNotContain(members, name => name.Contains("Kind", StringComparison.Ordinal));
        Assert.DoesNotContain(members, name => name.Contains("Penumbra", StringComparison.Ordinal) ||
            name.Contains("Glamourer", StringComparison.Ordinal) || name.Contains("Customize", StringComparison.Ordinal));
    }
}

/// <summary>A synthetic scene for HV-1: the object table, the COM array and the copy, logged in order.</summary>
internal class FakeHumanActorScene : IHumanActorBackend, IHumanPoseOrigin
{
    public const string PlayerName = "Test Player";
    public static readonly Vector3 PlayerPosition = new(10f, 0f, -4f);
    public const float PlayerRotation = 2.5f;

    private readonly nint[] com = new nint[ActorSlotRange.ComSlotCount];
    private readonly Dictionary<int, Obj> table = [];
    private readonly Dictionary<nint, Obj> byAddress = [];
    private nint nextAddress = 0x1000;

    public FakeHumanActorScene()
    {
        Player = Add(0, -1, kind: 1);
        Player.Name = PlayerName;
        Player.Targetable = true;
        Player.Customize = [1, 0, 1, 0, 1, .. new byte[21]];
        Player.Position = PlayerPosition;
        Player.Rotation = PlayerRotation;
        Player.DrawEnabled = true;
    }

    public List<string> Calls { get; } = [];
    public Obj Player { get; }

    public int NextGlobalIndex { get; set; } = -1;
    /// <summary>The COM index the allocator reports instead of the first free one.</summary>
    public int? CreateReturnsIndex { get; set; }
    public bool CopyCopiesKind { get; set; } = true;
    /// <summary>The customize write is recorded and not applied.</summary>
    public bool CustomizeWriteIgnored { get; set; }
    /// <summary>After the customize write, this index reads back one higher than written.</summary>
    public int? CustomizeWriteAlsoChanges { get; set; }
    /// <summary>Runs inside a draw request, as a provider subscribed to the creation would (the object is the drawn one).</summary>
    public Action<Obj>? DuringDraw { get; set; }
    public bool CopyCopiesName { get; set; }
    public bool NameWriteFails { get; set; }
    /// <summary>
    /// The home world a created object starts with. The copies never change it:
    /// with RSC's flags (the position flag, then none) the real copies did not
    /// carry the player's world, or HV-4's guard would have passed. 65535 is
    /// the value inferred, not observed.
    /// </summary>
    public ushort CreatedWorld { get; set; } = ushort.MaxValue;
    /// <summary>The home world write is logged but not applied.</summary>
    public bool WorldWriteIgnored { get; set; }
    /// <summary>Runs inside the home world write, before it lands.</summary>
    public Action? DuringWorldWrite { get; set; }
    public bool DrawAppears { get; set; } = true;
    /// <summary>The draw object's own placement write is recorded and not applied (what T-I1 observed).</summary>
    public bool DrawnWriteIgnored { get; set; }
    public Action<Obj>? AfterPlacement { get; set; }
    /// <summary>A human draw object is reported, but its placement cannot be read.</summary>
    public bool DrawnReadFails { get; set; }
    /// <summary>What the drawn placement reads back as, instead of what it is (for example NaN).</summary>
    public HumanActorPlacement? DrawnReadsAs { get; set; }
    /// <summary>What an actor's (never the player's) object placement reads back as, instead of what it is.</summary>
    public HumanActorPlacement? PlacementReadsAs { get; set; }
    /// <summary>Ready-to-draw reads before the first true one.</summary>
    public int ReadyAfter { get; set; }

    public bool IsAvailable { get; set; } = true;
    public Action? AfterUndraw { get; set; }
    public Action? AfterDeletion { get; set; }
    public nint? Readback { get; set; }
    public nint LocalPlayer => table[0].Address;
    public int ObjectTableLength => 449;

    public Obj Add(int globalIndex, int comIndex, int kind)
    {
        var obj = new Obj(nextAddress, globalIndex) { Kind = kind, EntityId = (uint)(0x40000000 + globalIndex) };
        nextAddress += 0x100;
        table[globalIndex] = obj;
        byAddress[obj.Address] = obj;
        if (comIndex >= 0)
            com[comIndex] = obj.Address;
        return obj;
    }

    public Obj At(int globalIndex) => table[globalIndex];

    public bool Exists(int globalIndex) => table.ContainsKey(globalIndex);

    /// <summary>The slot changes hands: another object now sits at the same indices.</summary>
    public void Replace(int globalIndex)
    {
        var old = table[globalIndex];
        var comIndex = Array.IndexOf(com, old.Address);
        byAddress.Remove(old.Address);
        var obj = Add(globalIndex, comIndex, kind: 1);
        obj.Name = "Someone Else";
        obj.Alpha = 1f;
    }

    public nint[] ComEntriesSnapshot() => (nint[])com.Clone();

    public int CreateCharacter()
    {
        Calls.Add("create");
        if (CreateReturnsIndex is { } reported)
            return reported;
        var comIndex = Array.IndexOf(com, 0);
        var globalIndex = NextGlobalIndex >= 0 ? NextGlobalIndex : ActorSlotRange.MinimumGlobalIndex + comIndex;
        Add(globalIndex, comIndex, kind: 2).World = CreatedWorld;
        return comIndex;
    }

    public nint ComEntry(int comIndex) => comIndex is >= 0 and < ActorSlotRange.ComSlotCount ? com[comIndex] : 0;

    public nint ComObjectByIndex(int comIndex) => Readback ?? ComEntry(comIndex);

    public int ComIndexOf(nint address) => address == 0 ? -1 : Array.IndexOf(com, address);

    public virtual nint ObjectTableEntry(int globalIndex) => table.TryGetValue(globalIndex, out var obj) ? obj.Address : 0;

    public HumanPuppetScanEntry? ScanEntry(int globalIndex) =>
        table.TryGetValue(globalIndex, out var obj) && !string.IsNullOrEmpty(obj.Name) ? new(globalIndex, obj.Name, 0) : null;

    public HumanPuppetFacts ReadFacts(nint address)
    {
        if (!byAddress.TryGetValue(address, out var obj))
            return new(-1, 0, 0, -1, null, false, 0, 0, 0, false, null, true);
        return new(obj.GlobalIndex, (ulong)obj.EntityId, obj.EntityId, obj.Kind, obj.Name, obj.Name is not null, obj.World, 0,
            HumanPuppetFacts.NoOwner, HasHumanModel(obj), (byte[]?)obj.Customize?.Clone(), obj.Targetable);
    }

    public void WriteName(nint actor, string name)
    {
        var obj = byAddress[actor];
        Calls.Add($"name {obj.GlobalIndex}");
        if (!NameWriteFails)
            obj.Name = name;
    }

    public void WriteHomeWorld(nint actor, ushort homeWorld)
    {
        var obj = byAddress[actor];
        Calls.Add($"world {obj.GlobalIndex} {homeWorld}");
        DuringWorldWrite?.Invoke();
        if (!WorldWriteIgnored)
            obj.World = homeWorld;
    }

    /// <summary>
    /// The whole customize write, recorded, and ignored (never applied)
    /// when <see cref="CustomizeWriteIgnored"/> is set. Like the native one, it
    /// writes nothing unless given exactly 26 bytes.
    /// </summary>
    public void WriteAppearance(nint actor, byte[] customize)
    {
        var obj = byAddress[actor];
        Calls.Add($"customize {obj.GlobalIndex}");
        if (CustomizeWriteIgnored || customize is not { Length: HumanPuppetFacts.CustomizeLength })
            return;
        obj.Customize = (byte[])customize.Clone();
        if (CustomizeWriteAlsoChanges is { } index)
            obj.Customize[index]++;
    }

    public void CopyCharacter(nint actor, nint source)
    {
        var target = byAddress[actor];
        var from = byAddress[source];
        Calls.Add($"copy {target.GlobalIndex}<-{from.GlobalIndex}");
        if (target == from)
            return;
        target.Customize = (byte[]?)from.Customize?.Clone();
        target.Position = from.Position;
        target.Rotation = from.Rotation;
        // No world copy. The fake used to copy the player's world, which the real copies do not do.
        if (CopyCopiesKind)
            target.Kind = from.Kind;
        if (CopyCopiesName)
            target.Name = from.Name;
    }

    public HumanActorPlacement? ReadPlacement(nint address) =>
        !byAddress.TryGetValue(address, out var obj) ? null
        : obj != Player && PlacementReadsAs is { } reads ? reads
        : new HumanActorPlacement(obj.Position, obj.Rotation);

    public bool MissingOrigin { get; set; }
    public HumanActorPlacement? ReadOrigin(nint actor) =>
        !MissingOrigin && byAddress.TryGetValue(actor, out var obj) ? obj.Origin : null;

    public void Place(nint actor, HumanActorPlacement placement)
    {
        var obj = byAddress[actor];
        Calls.Add($"place {obj.GlobalIndex}");
        obj.Origin = placement;
        obj.Position = placement.Position;
        obj.Rotation = placement.Rotation;
        AfterPlacement?.Invoke(obj);
    }

    /// <summary>The human draw object's placement, separate from the object's; null without one.</summary>
    public HumanActorPlacement? ReadDrawnPlacement(nint address) =>
        byAddress.TryGetValue(address, out var obj) && HasHumanModel(obj) && !DrawnReadFails
            ? DrawnReadsAs ?? new HumanActorPlacement(obj.DrawnPosition, obj.DrawnRotation)
            : null;

    /// <summary>Like the native one, writes nothing without a human draw object.</summary>
    public void PlaceDrawn(nint actor, HumanActorPlacement placement)
    {
        var obj = byAddress[actor];
        Calls.Add($"place drawn {obj.GlobalIndex}");
        if (!HasHumanModel(obj) || DrawnWriteIgnored)
            return;
        obj.DrawnPosition = placement.Position;
        obj.DrawnRotation = placement.Rotation;
    }

    private bool HasHumanModel(Obj obj) => obj.DrawEnabled && (DrawAppears || obj == Player);

    public void MakeUntargetable(nint actor)
    {
        var obj = byAddress[actor];
        Calls.Add($"untargetable {obj.GlobalIndex}");
        obj.Targetable = false;
    }

    public void SetAlpha(nint actor, float alpha)
    {
        var obj = byAddress[actor];
        Calls.Add($"alpha {obj.GlobalIndex} {alpha}");
        obj.Alpha = alpha;
    }

    public bool IsReadyToDraw(nint actor)
    {
        if (ReadyAfter > 0)
        {
            ReadyAfter--;
            return false;
        }
        return byAddress.ContainsKey(actor);
    }

    public void EnableDraw(nint actor)
    {
        var obj = byAddress[actor];
        Calls.Add($"draw on {obj.GlobalIndex}");
        obj.DrawEnabled = true;
        // The game builds the draw object where the object stands; later object writes do not move it.
        obj.DrawnPosition = obj.Position;
        obj.DrawnRotation = obj.Rotation;
        DuringDraw?.Invoke(obj);
    }

    public void DisableDraw(nint actor)
    {
        var obj = byAddress[actor];
        Calls.Add($"draw off {obj.GlobalIndex}");
        obj.DrawEnabled = false;
        AfterUndraw?.Invoke();
    }

    public void DeleteComObject(int comIndex)
    {
        var address = com[comIndex];
        var obj = byAddress[address];
        Calls.Add($"delete {obj.GlobalIndex}");
        com[comIndex] = 0;
        byAddress.Remove(address);
        table.Remove(obj.GlobalIndex);
        AfterDeletion?.Invoke();
    }

    internal sealed class Obj(nint address, int globalIndex)
    {
        public nint Address { get; } = address;
        public int GlobalIndex { get; } = globalIndex;
        public int Kind { get; set; }
        public uint EntityId { get; set; }
        public string? Name { get; set; }
        /// <summary>The home world: <see cref="CreatedWorld"/> for a created object, 0 for others unless a test sets one.</summary>
        public ushort World { get; set; }
        public byte[]? Customize { get; set; }
        public HumanActorPlacement? Origin { get; set; }
        public Vector3 Position { get; set; }
        public float Rotation { get; set; }
        public bool Targetable { get; set; } = true;
        public bool DrawEnabled { get; set; }
        public float Alpha { get; set; } = 1f;
        /// <summary>Where the human draw object is drawn, set when it is built.</summary>
        public Vector3 DrawnPosition { get; set; }
        public float DrawnRotation { get; set; }
    }
}
