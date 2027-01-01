using System.IO.Compression;
using System.Text;
using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Appearance;
using RSyncStageCraft.Core.Connection;
using RSyncStageCraft.Core.Diagnostics;
using RSyncStageCraft.Core.Furniture;
using RSyncStageCraft.Core.Location;
using RSyncStageCraft.Core.Protocol;
using RSyncStageCraft.Core.Receiver;
using RSyncStageCraft.Core.Storage;

namespace RSyncStageCraft.Tests;

/// <summary>
/// Drive <see cref="HumanSharedActorRun"/> with synthetic files and controllable preparation outcomes. Fake
/// the native, provider, framework and download ports. Check identity, submissions and resource ownership
/// through the production host.
/// <para>The synthetic Glamourer export uses version byte 6 and gzip, with <c>Equipment.Weapon</c> shown.
/// Hidden and Shown both exercise the in-memory edit. Set <c>exportable: false</c> to test a stored state
/// that cannot be edited.</para>
/// </summary>
public sealed class HumanSharedHostTests : IDisposable
{
    /// <summary>The synthetic saved look's reference: the test player's, with the sheathed weapon shown and applied.</summary>
    private static readonly string Reference = CustomizeReferences.For(CustomizeReferences.TestPlayer()).Replace(
        "\"Equipment\":{\"Body\":{\"ItemId\":7,\"Apply\":true}}",
        "\"Equipment\":{\"Body\":{\"ItemId\":7,\"Apply\":true},\"Weapon\":{\"Show\":true,\"Apply\":true}}", StringComparison.Ordinal);

    /// <summary>Base64 of the version byte, then gzip of <paramref name="json"/>, as Glamourer 1.7.1.3 exports a state.</summary>
    private static string Export(string json)
    {
        using var output = new MemoryStream();
        output.WriteByte(WeaponVisibilityEdit.StateVersion);
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
            gzip.Write(Encoding.UTF8.GetBytes(json));
        return Convert.ToBase64String(output.ToArray());
    }

    private static readonly string Exported = Export(Reference);

    /// <summary>The visibility probe's copy of the synthetic look for <paramref name="value"/> (Hidden or Shown), made as the host makes it.</summary>
    private static HumanGlamourerPayload Copy(HumanWeaponVisibility value)
    {
        var payload = HumanWeaponDisplay.Payload(Exported, Reference, value, out var refusal);
        Assert.Null(refusal);
        return payload!;
    }
    private static readonly HumanCatalogueProcess Game = new(4242, 638_000_000_000_000_000);
    private static readonly RscUserId Me = new("alice");
    private static readonly RscUserId Other = new("bob");
    private static readonly SceneLocation Place = new(128, null);
    private static readonly RscSceneId Scene = LocationScenes.SceneFor(Place)!.Value;

    private static readonly IReadOnlySet<string> Group =
        new HashSet<string>([FakeHumanActorPenumbra.Skeleton, FakeHumanActorPenumbra.Deformer], StringComparer.OrdinalIgnoreCase);

    private readonly List<string> folders = [];
    // The host's and the coordinator's log. Thread safe: the host's Actors-tab operations (and a preparation's
    // continuation) resume after ConfigureAwait(false) on the thread pool and log from there.
    private readonly LogRecorder lines = new();
    private readonly List<string> records = [];
    private readonly List<(object Request, TaskCompletionSource<ServerCommandResult> Reply)> sent = [];
    private readonly Dictionary<string, HumanCatalogueFixture> bundles = new(StringComparer.Ordinal);
    private readonly HostPorts ports;
    private readonly HumanRetentionCoordinator retention;
    private readonly HumanSharedActorRun host;

    private sealed class BodyPort : IHumanPosePort
    {
        public List<PoseStep> Steps { get; } = [];
        public Action? OnRead;
        public List<nint> Writes { get; } = [];
        public void Recreated()
        {
            clip = 3;
            over = 0;
            locked = false;
        }
        private ushort clip = 3, over;
        private bool locked;
        public ushort Resolve(string key) => (ushort)(key == "chair" ? 643 : 3);
        public BodyFrame Read(nint owned, ushort expected)
        {
            OnRead?.Invoke();
            return new(0x7000, !locked, locked, 0, over, clip == expected, clip);
        }
        public void Apply(nint owned, PoseStep step, ushort id)
        {
            Steps.Add(step);
            Writes.Add(owned);
            if (step == PoseStep.Lock) locked = true;
            if (step == PoseStep.Override) over = id;
            if (step == PoseStep.Play) clip = id;
        }
    }

    [Theory]
    [InlineData("normal")]
    [InlineData("height")]
    [InlineData("displaced")]
    [InlineData("settled")]
    [InlineData("settled late")]
    [InlineData("move")]
    [InlineData("turn")]
    public void SharedChairUsesTheCurrentVerifiedTransform(string test)
    {
        var human = Human(1, 1) with { Location = Place };
        var view = new HumanActorDesiredView(new ReceiverSessionKey(2,2,2), ++version, [human]);
        var root = NewFixture();
        var body = new BodyPort();
        long clock = 0;
        var services = new HumanSharedServices(null, new FurnitureEditor((_, _) => throw new InvalidOperationException()),
            () => Me, () => Place, () => ServerConnectionState.SyncReady, CurrentView: () => view, PoseReady: () => true);
        var active = new HumanSharedActorRun(ports, () => exit, () => new HumanCatalogueStore(root.Root),
            () => HumanCatalogueFixture.Versions, retention, services, lines.Add, posePort: body, testClock: () => clock);
        if (test is "height" or "displaced" or "settled")
            ports.Scene.DuringDraw = obj =>
            {
                obj.Position = new(1, 0.047f, 0);
                obj.DrawnPosition = test == "height" ? new(1, 0, 0) : obj.Position;
            };
        for (int i = 0; i < 1000 && active.HostStatus.Find(human.ObjectId)?.Kind != HumanHostStatusKind.Visible; i++)
        {
            active.Tick(view);
            ports.SettleEnded();
            foreach (var pending in ports.Pending.Where(p => !p.Done).ToArray()) ports.Complete(pending);
        }
        Assert.Equal(HumanHostStatusKind.Visible, active.HostStatus.Find(human.ObjectId)?.Kind);
        var actor = ports.Scene.At(200);
        if (test == "settled late") actor.Position = actor.DrawnPosition = new(1, 0.047f, 0);
        clock = 1001;
        active.Tick(view);
        Assert.Empty(body.Steps);
        if (test is "displaced" or "settled" or "settled late")
        {
            Assert.Contains("Checking", active.PoseNotice(human.ObjectId));
            if (test == "displaced") actor.Position = actor.DrawnPosition = new(1, 0.08f, 0);
            clock += 100;
            active.Tick(view);
            Assert.Empty(body.Steps);
        }
        var chair = human with { Revision = new(2), BodyPose = "chair" };
        view = view with { Version = ++version, Humans = [chair] };
        if (test is "move" or "turn")
            body.OnRead = () =>
            {
                body.OnRead = null;
                var newer = test == "move" ? chair with { Position = new(2,0,0) } : chair with { Yaw = 1 };
                view = view with { Version = ++version, Humans = [newer with { Revision = new(3) }] };
            };
        active.Tick(view);
        if (test == "displaced")
        {
            Assert.Empty(body.Steps);
            Assert.Contains("model with actor", active.PoseNotice(human.ObjectId));
        }
        else
        {
            if (test is "move" or "turn") Assert.Empty(body.Steps);
            active.Tick(view);
            clock += 200;
            active.Tick(view);
            active.Tick(view);
            Assert.Null(active.PoseNotice(human.ObjectId));
            Assert.Equal(new[] { PoseStep.Lock, PoseStep.Override, PoseStep.Play }, body.Steps);
        }
        active.Shutdown(() => TimeSpan.FromSeconds(5));
        Assert.Empty(Actors());
    }
    [Theory]
    [InlineData("replacement")]
    [InlineData("viewer")]
    [InlineData("same bundle")]
    [InlineData("GPose")]
    [InlineData("reconnect")]
    [InlineData("test 9C")]
    [InlineData("reverted")]
    [InlineData("superseded on read")]
    [InlineData("suppressed on read")]
    [InlineData("later move")]
    [InlineData("cancelled pose")]
    [InlineData("drift")]
    [InlineData("lost origin")]
    [InlineData("deleted")]
    [InlineData("session ended")]
    public void SeatedReplacementRevalidatesTheNewDrawBeforeRestoringOnce(string scenario)
    {
        var initial = Human(1, 1, owner: scenario == "viewer" ? Other : Me)
            with { Location = Place, CustomName = "Merchant", Yaw = 0.3f };
        var view = new HumanActorDesiredView(new ReceiverSessionKey(2,2,2), ++version, [initial]);
        var root = NewFixture();
        var body = new BodyPort();
        long clock = 0;
        var services = new HumanSharedServices(null, new FurnitureEditor((_, _) => throw new InvalidOperationException()),
            () => Me, () => Place, () => ServerConnectionState.SyncReady, CurrentView: () => view, PoseReady: () => true);
        var active = new HumanSharedActorRun(ports, () => exit, () => new HumanCatalogueStore(root.Root),
            () => HumanCatalogueFixture.Versions, retention, services, lines.Add, posePort: body, testClock: () => clock);
        void Step(int ms = 0)
        {
            clock += ms;
            active.Tick(view);
            ports.SettleEnded();
            foreach (var pending in ports.Pending.Where(p => !p.Done).ToArray()) ports.Complete(pending);
        }
        void Publish(HumanActorState state) => view = view with { Version = ++version, Humans = [state] };
        void Visible(int instances)
        {
            for (int i = 0; i < 1000; i++)
            {
                Step();
                if (ports.Planned.Count == instances && active.HostStatus.Find(initial.ObjectId)?.Kind == HumanHostStatusKind.Visible)
                    return;
            }
            Assert.Fail("human did not become visible");
        }
        Visible(1);
        var original = ports.Scene.At(Assert.Single(Actors()));
        Step(1001);
        var seated = initial with { BodyPose = "chair", Revision = new(2) };
        Publish(seated);
        Step();
        Step();
        Assert.Equal(3, body.Steps.Count);
        Assert.All(body.Writes, a => Assert.Equal(original.Address, a));

        // Deliberate manual height and turn. Replacement must retain both.
        bool recorded = scenario is "test 9C" or "GPose" or "reconnect";
        float y = recorded ? 5.852f : 0.595f, floor = recorded ? 5.612f : 0;
        var moved = seated with { Position = new(1, y, 0), Yaw = 0.8f, Revision = new(3) };
        Publish(moved);
        Step();
        Step(150);
        var receipt = new HumanActorPlacement(new(1, y, 0), 0.8f);
        Assert.Equal(receipt, original.Origin);
        Assert.Equal(receipt.Position, original.Position);
        var next = moved with { Revision = new(4), AppearanceRevision = 4,
            AppearanceBundleId = scenario == "same bundle" ? moved.AppearanceBundleId : Human(1, 2).AppearanceBundleId };
        ports.Scene.DuringDraw = obj =>
        {
            body.Recreated();
            obj.Position = obj.DrawnPosition = new(1, floor, 0);
        };
        if (scenario is "GPose" or "reconnect")
        {
            if (scenario == "GPose") exit = "GPose is active";
            else view = HumanActorDesiredView.Empty;
            for (int i = 0; i < 1000 && active.Occupied != 0; i++) Step();
            Assert.Empty(Actors());
            Assert.Equal(0, active.Occupied);
            exit = null;
            next = moved;
            if (scenario == "reconnect") view = new HumanActorDesiredView(new ReceiverSessionKey(3,3,3), ++version, [next]);
        }
        Publish(next);
        Visible(2);
        var fresh = ports.Scene.At(Assert.Single(Actors()));
        Assert.NotEqual(original.Address, fresh.Address);
        Assert.Equal(receipt, fresh.Origin);
        Assert.Equal(receipt.Rotation, fresh.Rotation);
        Assert.Equal(floor, fresh.Position.Y);
        int Written() => ports.Scene.Calls.Count(x => x.StartsWith("place drawn ", StringComparison.Ordinal));
        int start = Written();
        Step(1000);
        Assert.Contains("Checking", active.PoseNotice(initial.ObjectId));
        Assert.Null(active.PoseHeightNote(next));
        Assert.Equal(3, body.Steps.Count);
        switch (scenario)
        {
            case "superseded on read":
                body.OnRead = () => { body.OnRead = null; Publish(next with { Revision = new(5), Position = new(1, 0.9f, 0) }); };
                break;
            case "suppressed on read":
                body.OnRead = () => { body.OnRead = null; exit = "GPose is active"; };
                break;
            case "lost origin": ports.Scene.MissingOrigin = true; break;
            case "drift": fresh.Position = fresh.DrawnPosition = new(1, 0.02f, 0); break;
            case "deleted": view = view with { Version = ++version, Humans = [] }; break;
            case "session ended": view = HumanActorDesiredView.Empty; break;
            case "cancelled pose": Publish(next with { Revision = new(5), BodyPose = "idle" }); break;
            case "later move": Publish(next with { Revision = new(5), Position = new(1, 0.9f, 0) }); break;
        }
        Step(100);
        bool move = scenario is "later move" or "superseded on read";
        bool restored = scenario is "replacement" or "same bundle" or "viewer" or "GPose" or "reconnect"
            or "test 9C" or "cancelled pose" or "reverted";
        Assert.Equal(3, body.Steps.Count);
        if (scenario == "superseded on read")
        {
            Assert.Equal(start, Written());
            Step();
        }
        if (move || restored)
        {
            Assert.Equal(start + 1, Written());
            Assert.Equal(move ? 0.9f : y, fresh.Position.Y);
            Assert.Equal(fresh.Position, fresh.DrawnPosition);
            Step(149);
            Assert.Equal(3, body.Steps.Count);
            if (scenario == "reverted") fresh.Position = fresh.DrawnPosition = new(1, floor, 0);
            Step(1);
        }
        else Assert.Equal(start, Written());
        Step();
        if (move || restored && scenario is not ("cancelled pose" or "reverted"))
        {
            Assert.Equal(new[] { PoseStep.Lock, PoseStep.Override, PoseStep.Play }, body.Steps.Skip(3));
            Assert.All(body.Writes.Skip(3), a => Assert.Equal(fresh.Address, a));
            Assert.Null(active.PoseNotice(initial.ObjectId));
            if (move) Assert.Null(active.PoseHeightNote(Assert.Single(view.Humans)));
            else
            {
                Assert.Null(active.PoseHeightNote(next));
                Assert.Null(active.PoseHeightNote(moved));
                Assert.Equal(receipt, fresh.Origin);
                Assert.Equal(receipt.Position, fresh.Position);
                Assert.Equal(receipt.Rotation, fresh.DrawnRotation);
                Assert.Equal(fresh.Position, fresh.DrawnPosition);
                Assert.Equal(next, Assert.Single(view.Humans));
            }
        }
        else
        {
            Assert.Equal(3, body.Steps.Count);
            if (scenario is "lost origin" or "drift") Assert.Contains("position changed", active.PoseNotice(initial.ObjectId));
            if (scenario == "reverted") Assert.Contains("restored placement changed", active.PoseNotice(initial.ObjectId));
            if (scenario == "cancelled pose") Assert.Null(active.PoseNotice(initial.ObjectId));
        }
        int before = body.Steps.Count;
        for (int i = 0; i < 30; i++) Step(200);
        Assert.Equal(before, body.Steps.Count);
        Assert.Equal(start + (move || restored ? 1 : 0), Written());
        active.Shutdown(() => TimeSpan.FromSeconds(5));
        Assert.Empty(Actors());
        Assert.Null(active.PoseHeightNote(next));
    }

    private string? exit;
    private long version;

    /// <summary>The creature host's places, as the shared host reads them (base-game actors in the same scene).</summary>
    private int creatures;

    /// <summary>The scene's count cannot be read this tick (the creature host's read throws).</summary>
    private bool creaturesUnreadable;

    public HumanSharedHostTests()
    {
        ports = new HostPorts(this);
        var root = NewFixture();
        retention = new HumanRetentionCoordinator(root.Root, Game, lines.Add, HumanSharedActorRun.LogPrefix)
        {
            MarkerWriter = (_, count) =>
            {
                records.Add("marker " + count);
                return true;
            },
            JournalWriter = (_, _, hashes) =>
            {
                records.Add("journal " + string.Join(",", hashes.Select(hash => hash[..8])));
                return true;
            },
            // A handle "detached" here stays open; the test process closes it.
            Detacher = _ => true,
        };
        var editor = new FurnitureEditor((request, _) =>
        {
            var reply = new TaskCompletionSource<ServerCommandResult>();
            sent.Add((request, reply));
            return reply.Task;
        });
        // The host test never reaches the transfer client or the blob cache: the bundle download is the ports' (no session source).
        var services = new HumanSharedServices(null, editor, () => Me, () => Place);
        host = new HumanSharedActorRun(ports, () => exit, () => new HumanCatalogueStore(root.Root), () => HumanCatalogueFixture.Versions, retention,
            services, lines.Add, creaturePlaces: () => creaturesUnreadable ? throw new InvalidOperationException("the count is unreadable") : creatures);
    }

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
                // A handle kept open on purpose keeps its file until the test process exits.
            }
        }
    }

    /// <summary>
    /// A synthetic catalogue entry with its own files; with <paramref name="profile"/>, the synthetic stored
    /// Customize+ profile. Protocol 8: its stored state is <see cref="Exported"/>, or with <paramref name="exportable"/>
    /// false a state that is not a Glamourer export (the visibility edit refuses Hidden and Shown for it).
    /// </summary>
    private HumanCatalogueFixture NewFixture(bool profile = false, bool exportable = true)
    {
        var fixture = HumanCatalogueFixture.Create(profile: profile ? ProfileSample.Read() : null, glamourerState: exportable ? Exported : null,
            glamourerReference: Reference);
        folders.Add(fixture.Folder);
        return fixture;
    }

    private static RscObjectId Id(int value) => new(new Guid($"00000000-0000-0000-0000-{value:D12}"));

    private static string Bundle(int value, bool profile, bool exportable = true) =>
        value.ToString("x2").PadLeft(64, exportable ? (profile ? 'c' : 'b') : (profile ? 'e' : 'd'));

    /// <summary>
    /// A desired human: object <paramref name="id"/>, a look of bundle
    /// <paramref name="bundle"/> (its own synthetic files; with
    /// <paramref name="profile"/>, its stored Customize+ profile), here.
    /// Protocol 8: As saved look unless <paramref name="visibility"/> says
    /// otherwise; with <paramref name="exportable"/> false, a look whose stored
    /// state the visibility edit refuses.
    /// </summary>
    private HumanActorState Human(int id, int bundle, int revision = 1, RscUserId? owner = null, bool profile = false,
        HumanWeaponVisibility visibility = HumanWeaponVisibility.AsSavedLook, bool exportable = true)
    {
        var bundleId = Bundle(bundle, profile, exportable);
        if (!bundles.ContainsKey(bundleId))
            bundles[bundleId] = NewFixture(profile, exportable);
        return new HumanActorState(Id(id), new ObjectRevision(revision), owner ?? Me, Scene, bundleId, new Vector3State(id, 0, 0), 0f, visibility);
    }

    private HumanActorDesiredView View(IEnumerable<HumanActorState> humans) => new(null, ++version, humans.ToArray());

    /// <summary>One framework update of the host; every preparation it asked for is completed now when <paramref name="complete"/>.</summary>
    private void Tick(IReadOnlyList<HumanActorState> humans, bool complete = true)
    {
        host.Tick(View(humans));
        // Barrier: a preparation the host cancelled during this tick (honoured by the fake's token callback) has ended.
        ports.SettleEnded();
        Assert.True(ports.InFlight <= HumanSharedActorRun.PreparationSlots, $"{ports.InFlight} preparations in flight");
        Assert.True(host.Preparing <= HumanSharedActorRun.PreparationSlots, $"{host.Preparing} preparation slots in use");
        if (complete)
        {
            foreach (var pending in ports.Pending.Where(pending => !pending.Done).ToArray())
                ports.Complete(pending);
        }
    }

    /// <summary>Ticks until every human in <paramref name="humans"/> is visible; the ticks taken.</summary>
    private int UntilVisible(IReadOnlyList<HumanActorState> humans, int limit = 6000)
    {
        for (var tick = 1; tick <= limit; tick++)
        {
            Tick(humans);
            if (humans.All(human => host.HostStatus.Find(human.ObjectId)?.Kind == HumanHostStatusKind.Visible))
                return tick;
        }
        Assert.Fail("not every human became visible: " + string.Join(" | ", host.HostStatus.Objects) + " || " + string.Join(" | ", lines.TakeLast(20)));
        return limit;
    }

    private int Until(IReadOnlyList<HumanActorState> humans, Func<bool> done, int limit = 6000, bool complete = true)
    {
        for (var tick = 1; tick <= limit; tick++)
        {
            Tick(humans, complete);
            if (done())
                return tick;
        }
        Assert.Fail("not reached: " + string.Join(" | ", lines.TakeLast(20)));
        return limit;
    }

    /// <summary>The game-object index of each visible human's actor, by its object id (the fake scene's slots, in spawn order).</summary>
    private IReadOnlyList<int> Actors() => Enumerable.Range(200, 40).Where(ports.Scene.Exists).ToArray();

    /// <summary>RSC's temporary Customize+ profiles now: receipt to the identity (the actor's full name) it targets.</summary>
    private Dictionary<Guid, string> RscProfiles() => ports.CustomizePlus.Profiles.Where(pair => pair.Key != HostPorts.ForeignReceipt)
        .ToDictionary(pair => pair.Key, pair => pair.Value.Name);

    /// <summary>
    /// Before any cleanup, each actor at <paramref name="indices"/> carries
    /// its own stored profile under its own receipt, targeting its own full
    /// name (with <paramref name="profile"/>); otherwise none was applied
    /// (detach only). The receipts, by actor index.
    /// </summary>
    private Dictionary<int, Guid> ProfilesBefore(IReadOnlyList<int> indices, bool profile)
    {
        var profiles = RscProfiles();
        UnrelatedProfilesIntact();
        if (!profile)
        {
            Assert.Empty(profiles);
            Assert.DoesNotContain(ports.Scene.Calls, call => call.StartsWith("customize+ apply", StringComparison.Ordinal));
            return new Dictionary<int, Guid>();
        }
        Assert.Equal(indices.Count, profiles.Count);
        Assert.Equal(indices.Count, profiles.Keys.Distinct().Count());
        var byIndex = indices.ToDictionary(index => index, index => Assert.Single(profiles, pair => pair.Value == ports.Scene.At(index).Name).Key);
        Assert.Equal(indices.Count, byIndex.Values.Distinct().Count());
        Assert.All(indices, index => Assert.Contains($"customize+ apply {index}", ports.Scene.Calls));
        Assert.All(ports.CustomizePlus.Profiles.Where(pair => pair.Key != HostPorts.ForeignReceipt),
            pair => Assert.False(string.IsNullOrEmpty(pair.Value.Json)));
        return byIndex;
    }

    /// <summary>Another plugin's temporary profile and the owner's normal profiles are never touched.</summary>
    private void UnrelatedProfilesIntact()
    {
        Assert.Equal((HostPorts.ForeignTarget, "{}"), ports.CustomizePlus.Profiles[HostPorts.ForeignReceipt]);
        Assert.Equal(HostPorts.OwnerProfiles, ports.CustomizePlus.OwnerFingerprint);
    }

    private IEnumerable<HumanCatalogueHold> HoldsOf(RscObjectId id) => ports.Pending.Where(pending => pending.Id == id && pending.Ready is not null)
        .SelectMany(pending => pending.Ready!.Holds);

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void TwentyDesiredHumansArePreparedTwoAtATimeInAdmissionOrderAndAllBecomeVisible(bool sharedBundle, bool profile)
    {
        var humans = Enumerable.Range(1, 20).Select(id => Human(id, sharedBundle ? 1 : id, profile: profile)).Reverse().ToArray();

        // The first tick admits all twenty in object-id order and starts exactly two preparations.
        Tick(humans, complete: false);
        Assert.Equal([Id(1), Id(2)], ports.Pending.Select(pending => pending.Id));
        Assert.Equal(2, host.Preparing);
        Assert.Equal(20, host.Occupied);
        foreach (var id in Enumerable.Range(3, 18))
            Assert.Equal(new HumanHostObjectStatus(Id(id), HumanHostStatusKind.Waiting, HumanHostStatus.WaitingForPreparation,
                Queue: new HumanQueuePosition(HumanQueueKind.Slot, id - 2, 18)), host.HostStatus.Find(Id(id)));
        Assert.Equal(HumanHostStatusKind.Preparing, host.HostStatus.Find(Id(1))!.Kind);

        UntilVisible(humans);

        // Every human was prepared once, in admission order, never more than two at once; nothing was refused or retried.
        Assert.Equal(Enumerable.Range(1, 20).Select(Id), ports.Pending.Select(pending => pending.Id));
        Assert.Equal(HumanSharedActorRun.PreparationSlots, ports.MaxInFlight);
        Assert.Equal(humans.OrderBy(human => human.ObjectId.Value).Select(human => human.AppearanceBundleId), ports.Pending.Select(pending => pending.Bundle));
        Assert.DoesNotContain(lines, line => line.Contains("is not drawn", StringComparison.Ordinal));
        // Twenty actors, each with its own collection, name, Glamourer state and holds.
        Assert.Equal(20, Actors().Count);
        Assert.Equal(20, ports.Penumbra.Live.Count);
        Assert.Equal(20, Actors().Select(index => ports.Penumbra.AssignedTo(index)).Distinct().Count());
        Assert.Equal(20, Actors().Select(index => ports.Scene.At(index).Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(20, ports.Glamourer.States.Count);
        // With a stored profile, twenty independent receipts, each targeting its own actor.
        ProfilesBefore(Actors(), profile);
        Assert.Equal(20 * HoldsOf(Id(1)).Count(), retention.Active);
        Assert.All(ports.Pending, pending => Assert.All(pending.Ready!.Holds, hold => Assert.True(hold.Stream.CanRead)));
        Assert.Equal(sharedBundle ? 1 : 20, ports.Pending.Select(pending => string.Join(",", pending.Ready!.Holds.Select(hold => hold.Hash))).Distinct().Count());
        Assert.Equal(20, host.Occupied);
        Assert.Equal(20, retention.Registered);
        Assert.Equal(0, host.Preparing);
    }

    [Fact]
    public void WaitingForASlotIsNeverAFailureAndHasNoDeadline()
    {
        var humans = Enumerable.Range(1, 5).Select(id => Human(id, id)).ToArray();
        for (var tick = 0; tick < 5000; tick++)
            Tick(humans, complete: false);
        Assert.Equal([Id(1), Id(2)], ports.Pending.Select(pending => pending.Id));
        Assert.Equal(5, host.Occupied);
        foreach (var id in new[] { 3, 4, 5 })
            Assert.Equal(new HumanHostObjectStatus(Id(id), HumanHostStatusKind.Waiting, HumanHostStatus.WaitingForPreparation,
                Queue: new HumanQueuePosition(HumanQueueKind.Slot, id - 2, 3)), host.HostStatus.Find(Id(id)));
        Assert.DoesNotContain(lines, line => line.Contains("is not drawn", StringComparison.Ordinal));
        Assert.Empty(Actors());

        // A slot frees when its preparation ends, and the next admitted human, in order, takes it.
        ports.Complete(ports.Pending[1]);
        Tick(humans, complete: false);
        Assert.Equal([Id(1), Id(2), Id(3)], ports.Pending.Select(pending => pending.Id));
    }

    [Fact]
    public void DownloadRetryOnlyReadmitsTheSameDesiredRevisionAfterTransientFailure()
    {
        foreach(var status in Enum.GetValues<AppearanceTransferStatus>())
        {
            var transient=status is AppearanceTransferStatus.ServerBusy or AppearanceTransferStatus.TimedOut or AppearanceTransferStatus.ConnectionInterrupted;
            Assert.Equal(transient,HumanSharedActorRun.TransientDownload(status));
            Assert.Equal(transient,HumanSharedActorRun.CanRetryDownload($"the bundle could not be fetched ({status})"));
        }
        var humans=new[]{Human(1,1),Human(2,2)};
        Tick(humans,complete:false);
        ports.Fail(ports.Pending[0],"the bundle could not be fetched (TimedOut)");
        Tick(humans,complete:false);
        Assert.True(host.HostStatus.Find(Id(1))!.Refused);
        host.RequestLocalRetry(humans[0] with { Revision=new(99) });
        Tick(humans,complete:false);
        Assert.True(host.HostStatus.Find(Id(1))!.Refused);
        host.RequestLocalRetry(humans[0]);
        Tick(humans,complete:false);
        Assert.False(host.HostStatus.Find(Id(1))!.Refused);
        Assert.Equal(2,ports.Pending.Count(p=>p.Id==Id(1)));
        Assert.Single(ports.Pending,p=>p.Id==Id(2));
    }

    [Fact]
    public void AFailedPreparationIsRefusedForThatHumanAloneAndFreesItsSlot()
    {
        var humans = Enumerable.Range(1, 3).Select(id => Human(id, id)).ToArray();
        Tick(humans, complete: false);
        ports.Fail(ports.Pending[0], "the bundle could not be fetched (ServiceUnavailable)");
        Tick(humans, complete: false);
        Assert.Equal(HumanHostStatusKind.Waiting, host.HostStatus.Find(Id(1))!.Kind);
        Assert.Equal(new HumanHostObjectStatus(Id(1), HumanHostStatusKind.Waiting, "the bundle could not be fetched (ServiceUnavailable)", Refused: true),
            host.HostStatus.Find(Id(1)));
        Assert.Equal("Not drawn: the bundle could not be fetched (ServiceUnavailable).", HumanHostStatus.Notice(host.HostStatus.Find(Id(1))));
        // The next human takes the freed slot; the failure is not retried while it stays desired.
        Assert.Equal([Id(1), Id(2), Id(3)], ports.Pending.Select(pending => pending.Id));
        Until(humans, () => humans.Skip(1).All(human => host.HostStatus.Find(human.ObjectId)?.Kind == HumanHostStatusKind.Visible));
        Assert.Equal(3, ports.Pending.Count);
        Assert.Equal("the bundle could not be fetched (ServiceUnavailable)", host.HostStatus.Find(Id(1))!.Reason);
        Assert.Equal(2, Actors().Count);
    }

    private static AppearanceDownloadProgress Downloading(int file, int count, long received, long? total = 1000) =>
        new(AppearanceDownloadStage.Downloading, file, count, file - 1, 0, received, total);

    [Fact]
    public void EachPreparationsDownloadIsPublishedForItsOwnHumanRoundedAndSlotsQueueInAdmissionOrder()
    {
        var humans = Enumerable.Range(1, 5).Select(id => Human(id, id)).ToArray();
        Tick(humans, complete: false);
        Assert.Equal([Id(1), Id(2)], ports.Pending.Select(pending => pending.Id));
        Assert.Equal(new HumanHostObjectStatus(Id(1), HumanHostStatusKind.Preparing, null), host.HostStatus.Find(Id(1)));
        foreach (var id in new[] { 3, 4, 5 })
            Assert.Equal(new HumanQueuePosition(HumanQueueKind.Slot, id - 2, 3), host.HostStatus.Find(Id(id))!.Queue);
        Assert.Equal("queued (download) 1/3", HumanHostStatus.Short(host.HostStatus.Find(Id(3))));

        // Human 2's preparation reports; only human 2's status carries it, rounded to a whole percent.
        ports.Pending[1].Progress(Downloading(2, 3, 500));
        Tick(humans, complete: false);
        Assert.Equal(new HumanHostObjectStatus(Id(2), HumanHostStatusKind.Preparing, null,
            Download: new HumanDownloadStatus(AppearanceDownloadStage.Downloading, 2, 3, 1, 0, 50, 0)), host.HostStatus.Find(Id(2)));
        Assert.Null(host.HostStatus.Find(Id(1))!.Download);
        Assert.Equal("downloading 2/3", HumanHostStatus.Short(host.HostStatus.Find(Id(2))));

        // A report that changes no rounded figure publishes no new snapshot.
        var before = host.HostStatus;
        ports.Pending[1].Progress(Downloading(2, 3, 504));
        Tick(humans, complete: false);
        Assert.Same(before, host.HostStatus);
        ports.Pending[1].Progress(Downloading(2, 3, 510));
        Tick(humans, complete: false);
        Assert.NotSame(before, host.HostStatus);
        Assert.Equal(51, host.HostStatus.Find(Id(2))!.Download!.FilePercent);

        // A slot frees: human 3 takes it, and the slot queue moves up in admission order.
        ports.Complete(ports.Pending[0]);
        Tick(humans, complete: false);
        Assert.Equal([Id(1), Id(2), Id(3)], ports.Pending.Select(pending => pending.Id));
        Assert.Null(host.HostStatus.Find(Id(3))!.Queue);
        Assert.Equal(new HumanQueuePosition(HumanQueueKind.Slot, 1, 2), host.HostStatus.Find(Id(4))!.Queue);
        Assert.Equal(new HumanQueuePosition(HumanQueueKind.Slot, 2, 2), host.HostStatus.Find(Id(5))!.Queue);
        // Once drawn, a human carries no download figures and no queue position.
        UntilVisible(humans);
        Assert.All(humans, human => Assert.True(host.HostStatus.Find(human.ObjectId) is { Kind: HumanHostStatusKind.Visible, Download: null, Queue: null, Refused: false },
            $"{host.HostStatus.Find(human.ObjectId)}"));
    }

    [Fact]
    public void AReplacedPreparationsLateReportsNeverReachTheNewPipeline()
    {
        var human = Human(1, 1);
        Tick([human], complete: false);
        var stale = ports.Pending[0];
        ports.HonourCancellation = false;
        stale.Progress(Downloading(1, 2, 900));
        Tick([human], complete: false);
        Assert.Equal(90, host.HostStatus.Find(Id(1))!.Download!.FilePercent);

        // The weapon setting changes while it prepares: a new pipeline, whose status starts with no download.
        var shown = human with { Revision = new ObjectRevision(2), WeaponVisibility = HumanWeaponVisibility.Shown };
        Tick([shown], complete: false);
        Assert.Equal([Id(1), Id(1)], ports.Pending.Select(pending => pending.Id));
        Assert.Equal(new HumanHostObjectStatus(Id(1), HumanHostStatusKind.Preparing, null), host.HostStatus.Find(Id(1)));

        // The stale preparation keeps reporting: never shown. The new one's own report is.
        stale.Progress(Downloading(2, 2, 999));
        Tick([shown], complete: false);
        Assert.Equal(new HumanHostObjectStatus(Id(1), HumanHostStatusKind.Preparing, null), host.HostStatus.Find(Id(1)));
        ports.Pending[1].Progress(new AppearanceDownloadProgress(AppearanceDownloadStage.Checking, 1, 2, 0, 0));
        stale.Progress(Downloading(2, 2, 1000));
        Tick([shown], complete: false);
        Assert.Equal(new HumanHostObjectStatus(Id(1), HumanHostStatusKind.Preparing, null,
            Download: new HumanDownloadStatus(AppearanceDownloadStage.Checking, 1, 2, 0, 0, null, 0)), host.HostStatus.Find(Id(1)));

        ports.Fail(stale, "the bundle could not be fetched (ServiceUnavailable)");
        ports.HonourCancellation = true;
        ports.Complete(ports.Pending[1]);
        UntilVisible([shown]);
        Assert.Null(host.HostStatus.Find(Id(1))!.Download);
    }

    [Fact]
    public void HumansWaitingForAPlaceAreQueuedInObjectIdOrderAndAnUnreadableCountGivesNoPosition()
    {
        var humans = Enumerable.Range(3, ActorCapacityPolicy.ActiveMaximumActorsPerScene).Select(id => Human(id, id)).ToList();
        UntilVisible(humans);
        humans.Insert(0, Human(2, 2));
        humans.Insert(0, Human(1, 1));
        Tick(humans);
        Assert.Equal(new HumanHostObjectStatus(Id(1), HumanHostStatusKind.Waiting, HumanCoexistence.SceneFull,
            Queue: new HumanQueuePosition(HumanQueueKind.Place, 1, 2)), host.HostStatus.Find(Id(1)));
        Assert.Equal(new HumanHostObjectStatus(Id(2), HumanHostStatusKind.Waiting, HumanCoexistence.SceneFull,
            Queue: new HumanQueuePosition(HumanQueueKind.Place, 2, 2)), host.HostStatus.Find(Id(2)));
        Assert.Equal("queued (place) 2/2", HumanHostStatus.Short(host.HostStatus.Find(Id(2))));

        // The scene's count cannot be read: both still wait, with that reason and no position.
        creaturesUnreadable = true;
        Tick(humans);
        foreach (var id in new[] { 1, 2 })
        {
            Assert.Equal(new HumanHostObjectStatus(Id(id), HumanHostStatusKind.Waiting, "the scene could not be read (InvalidOperationException)"),
                host.HostStatus.Find(Id(id)));
            Assert.Equal("waiting", HumanHostStatus.Short(host.HostStatus.Find(Id(id))));
        }

        // Readable again, and one place frees: human 1 is admitted first, and human 2 is first in the place queue.
        creaturesUnreadable = false;
        humans.RemoveAt(humans.Count - 1);
        Until(humans, () => host.HostStatus.Find(Id(1))?.Kind == HumanHostStatusKind.Visible);
        Assert.Equal(new HumanHostObjectStatus(Id(2), HumanHostStatusKind.Waiting, HumanCoexistence.SceneFull,
            Queue: new HumanQueuePosition(HumanQueueKind.Place, 1, 1)), host.HostStatus.Find(Id(2)));
    }

    public enum BundleCase { Cold, Warm, Damaged, WrongOwner }

    [Theory]
    [InlineData(BundleCase.Cold, false)]
    [InlineData(BundleCase.Warm, false)]
    [InlineData(BundleCase.Damaged, false)]
    [InlineData(BundleCase.WrongOwner, false)]
    [InlineData(BundleCase.Cold, true)]
    public async Task SharedBundleLoggingRequiresHeldFileVerificationAndKeepsRealRefusalsVisible(BundleCase scenario, bool development)
    {
        var fixture = HumanCatalogueFixture.Create(swap: false, glamourerState: Exported, glamourerReference: Reference);
        folders.Add(fixture.Folder);
        var store = new HumanCatalogueStore(fixture.Root);
        var entry = store.FindEntry(HumanCatalogueFixture.Label, out var unknown);
        Assert.True(entry is not null, unknown);
        var package = HumanSharedPackageBuilder.Build(entry, Other, false, fixture.RecordedVersions, out var why);
        Assert.True(package is not null, why);
        using var service = new FakeAppearanceService { AcceptHumanPackages = true };
        var uploadCache = new AppearanceBlobCache(Path.Combine(fixture.Folder, "sender"));
        using var uploader = new AppearanceTransferClient(() => service.Settings(Other.Value), uploadCache, null, service);
        var (shared, line) = await HumanSharedPublisher.ShareAsync(package, store, uploadCache, uploader, CancellationToken.None);
        Assert.True(shared, line);

        var manifest = package.Manifest;
        var cache = new AppearanceBlobCache(Path.Combine(fixture.Folder, "receiver"));
        var transfer = new AppearanceTransferClient(() => service.Settings(Me.Value), cache, null, service);
        var commit = new StorageCommitRecord(StorageCommitRecord.CurrentFormat, 1, fixture.Folder, StorageFiles.NewId());
        using var session = new StorageSession(commit, fixture.Root, StorageRootMode.Managed, true, cache, transfer, StorageSessionRefusals.None, null);
        var sessions = new StorageSessionSource();
        sessions.MakeCurrent(session);
        var warm = scenario is BundleCase.Warm or BundleCase.Damaged;
        if (warm)
        {
            var seed = await transfer.DownloadBundleAsync(manifest.BundleId, CancellationToken.None, AppearanceManifestReadOptions.AllowHumanPackages);
            Assert.Equal(manifest.Blobs.Count, seed.DownloadedBlobs);
        }
        var model = Assert.Single(manifest.Files, file => file.GamePath == FakeHumanActorPenumbra.TopModel).Content;
        if (scenario == BundleCase.Damaged)
        {
            // The transfer reuses this same-size entry. Only the held-file hash catches the change.
            var path = cache.PathOf(model.Hash);
            var bytes = await File.ReadAllBytesAsync(path);
            bytes[0] ^= 1;
            await File.WriteAllBytesAsync(path, bytes);
        }
        service.ClearRequests();

        var information = new LogRecorder();
        var warning = new LogRecorder();
        var debug = new LogRecorder();
        var sink = new RscLogSink(information.Add, warning.Add, debug.Add, development);
        var diagnostics = new Ui.AppearanceDebugState();
        var editor = new FurnitureEditor((_, _) => throw new InvalidOperationException("unexpected scene mutation"));
        var services = new HumanSharedServices(sessions, editor, () => Me, () => Place);
        var receiver = new HostPorts(this, fixture);
        var active = new HumanSharedActorRun(receiver, () => null, session.Store, () => fixture.RecordedVersions,
            retention, services, RscLog.Wrap(sink.Problem, diagnostics.Record));
        var actor = new HumanActorState(Id(1), new ObjectRevision(1), scenario == BundleCase.WrongOwner ? Me : Other, Scene,
            manifest.BundleId.Value, new Vector3State(1, 0, 0), 0f, HumanWeaponVisibility.AsSavedLook);
        active.Tick(View([actor]));
        await Assert.Single(receiver.Downloads).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(0, active.Preparing);
        var fetched = warm ? 0 : manifest.Blobs.Count;
        Assert.Equal(fetched, service.RequestsOf(Me.Value).Count(request => request.Contains("/blobs/", StringComparison.Ordinal)));
        if (scenario is BundleCase.Cold or BundleCase.Warm)
        {
            Assert.True(cache.HeldHandleCount > 0);
            var expected = HumanSharedActorRun.LogPrefix + $"shared human 00000000: bundle verified, {fetched} of " +
                $"{manifest.Blobs.Count} blob(s) downloaded (the rest came from the cache).";
            Assert.Empty(warning);
            Assert.Empty(development ? debug : information);
            Assert.Equal(expected, Assert.Single(development ? information : debug, text => text.Contains("bundle verified", StringComparison.Ordinal)));
            var history = diagnostics.Snapshot();
            Assert.Null(history.LastProblem);
            Assert.Equal(expected, Assert.Single(history.Lines, item => item.Text.Contains("bundle verified", StringComparison.Ordinal)).Text);
            active.Tick(View([])); // Withdraw the prepared actor before spawning.
        }
        else
        {
            active.Tick(View([actor])); // The host latches a preparation refusal on the next tick.
            var reason = scenario == BundleCase.Damaged
                ? $"a file of the bundle is missing from the cache ({model.Hash.Value[..8]}); nothing was created"
                : "the bundle's owner is not the shared human's owner";
            Assert.Equal(new HumanHostObjectStatus(actor.ObjectId, HumanHostStatusKind.Waiting, reason, Refused: true),
                active.HostStatus.Find(actor.ObjectId));
            var history = diagnostics.Snapshot();
            Assert.DoesNotContain(history.Lines, item => item.Text.Contains("bundle verified", StringComparison.Ordinal));
            var refused = Assert.Single(warning, text => text.Contains("is not drawn: " + reason, StringComparison.Ordinal));
            Assert.Equal(refused, history.LastProblem);
            Assert.Empty(information);
        }
        Assert.Equal(0, session.Uses);
        Assert.Equal(0, cache.HeldHandleCount);
        Assert.Equal(0, cache.Usage.InUseEntries);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SaveAndPublishTheLocalPlayerBesideAVisibleHumanWithoutChangingIt(bool otherOwner)
    {
        var player = HumanCatalogueFixture.Create(swap: false, profile: ProfileSample.Read(), glamourerState: Exported,
            glamourerReference: Reference, textures: ["chara/accessory/a0115/texture/v05_{chain_n}_id.tex"]);
        folders.Add(player.Folder);
        using var service = new FakeAppearanceService { AcceptHumanPackages = true };
        var cache = new AppearanceBlobCache(Path.Combine(player.Folder, "cache"));
        var transfer = new AppearanceTransferClient(() => service.Settings(Me.Value), cache, null, service);
        var commit = new StorageCommitRecord(StorageCommitRecord.CurrentFormat, 1, player.Folder, StorageFiles.NewId());
        using var session = new StorageSession(commit, player.Root, StorageRootMode.Managed, true, cache, transfer,
            StorageSessionRefusals.None, null);
        var sessions = new StorageSessionSource();
        sessions.MakeCurrent(session);
        var looks = new HumanLookSelection();
        var editor = new FurnitureEditor((_, _) => throw new InvalidOperationException("unexpected scene mutation"));
        var services = new HumanSharedServices(sessions, editor, () => Me, () => Place,
            () => ServerConnectionState.SyncReady, looks, () => 1);
        var active = new HumanSharedActorRun(ports, () => exit, session.Store, () => HumanCatalogueFixture.Versions,
            retention, services, lines.Add);
        var actor = Human(1, 1, owner: otherOwner ? Other : Me);
        active.Tick(View([actor]));
        Assert.NotNull(active.PlayerCaptureBlock);
        ports.Complete(Assert.Single(ports.Pending));
        Assert.NotNull(active.PlayerCaptureBlock);
        for (var tick = 0; tick < 100 && active.HostStatus.Find(actor.ObjectId)?.Kind != HumanHostStatusKind.Visible; tick++)
            active.Tick(View([actor]));
        Assert.Equal(HumanHostStatusKind.Visible, active.HostStatus.Find(actor.ObjectId)?.Kind);
        var index = Assert.Single(Actors());
        var holds = HoldsOf(actor.ObjectId).ToArray();
        Assert.NotEmpty(holds);
        Assert.True(active.Busy); // Redraw and the local probe still wait.
        Assert.Null(active.PlayerCaptureBlock);

        const string label = "Player only";
        var read = new HumanCatalogueRead(player.Mods, player.Resources, Exported, Reference, "player-only",
            new AppearanceCharacterRace(1, 1, 0), 1, HumanCatalogueFixture.Summary, player.RecordedVersions,
            "0:1:2", ProfileSample.Read());
        var saved = await HumanCatalogueCapture.CaptureAsync(label, session.Store(), _ =>
        {
            Assert.Null(active.PlayerCaptureBlock);
            return Task.FromResult(new HumanCatalogueReadResult(read, null));
        }, () => DateTimeOffset.UtcNow, CancellationToken.None, withProfile: true);
        Assert.True(saved.Entry is not null, saved.Refusal);
        var expected = HumanSharedPackageBuilder.Build(saved.Entry, Me, true, player.RecordedVersions, out var why);
        Assert.True(expected is not null, why);
        active.Step("upload-publish " + label + HumanCatalogueCaptureCommand.WithProfile);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (active.CommandRunning)
            await Task.Delay(5, deadline.Token);
        Assert.StartsWith(HumanLookUploadPublish.ReadyPrefix, active.LastUpload, StringComparison.Ordinal);
        Assert.Equal(expected.Manifest.BundleId, looks.Chosen(Me)?.Bundle.BundleId);
        Assert.NotEqual(actor.AppearanceBundleId, expected.Manifest.BundleId.Value);
        active.Tick(View([actor]));
        Assert.Equal(index, Assert.Single(Actors()));
        Assert.Equal(HumanHostStatusKind.Visible, active.HostStatus.Find(actor.ObjectId)?.Kind);
        Assert.All(holds, hold => Assert.True(hold.Stream.CanRead));
        active.Shutdown(() => TimeSpan.FromSeconds(5));
        Assert.NotNull(active.PlayerCaptureBlock);
        Assert.All(holds, hold => Assert.False(hold.Stream.CanRead));
    }

    [Fact]
    public void SavePermissionFollowsHostChangesIndependentlyOfRedraw()
    {
        var view = new Ui.AppearanceDebugState();
        void Publish() => view.Publish(host.StatusText, host.StopReason, false, host.Busy, true, host.PlayerCaptureBlock);
        var humans = new[] { Human(1, 1), Human(2, 2, owner: Other) };
        Tick(humans, complete: false);
        Publish();
        Assert.NotNull(view.Snapshot().PlayerCaptureBlock);
        UntilVisible(humans);
        Publish();
        Assert.True(view.Snapshot().SharedBusy);
        Assert.Null(view.Snapshot().PlayerCaptureBlock);
        var redrawing = new[] { humans[0], humans[1] with { WeaponVisibility = HumanWeaponVisibility.Hidden } };
        Tick(redrawing, complete: false);
        Publish();
        Assert.NotNull(view.Snapshot().PlayerCaptureBlock);
        UntilVisible(redrawing);
        Publish();
        Assert.True(view.Snapshot().SharedBusy);
        Assert.Null(view.Snapshot().PlayerCaptureBlock);
        Until([], () => !host.Busy);
        Publish();
        Assert.False(view.Snapshot().SharedBusy);
        Assert.Null(view.Snapshot().PlayerCaptureBlock);
    }

    [Fact]
    public void ASecondPreparationBlocksCaptureEvenAfterLeavingUntilItSettles()
    {
        var first = Human(1, 1);
        UntilVisible([first]);
        Assert.Null(host.PlayerCaptureBlock);
        ports.HonourCancellation = false;
        Tick([first, Human(2, 2)], complete: false);
        Assert.NotNull(host.PlayerCaptureBlock);
        Tick([first], complete: false);
        Assert.NotNull(host.PlayerCaptureBlock);
        ports.Cancel(ports.Pending.Last());
        Assert.Null(host.PlayerCaptureBlock);
        Tick([]);
    }

    [Fact]
    public void AHumanRemovedBeforeItsGrantIsNeverPreparedAndOneRemovedWhilePreparingKeepsItsSlotUntilItsTaskEnds()
    {
        var humans = Enumerable.Range(1, 5).Select(id => Human(id, id)).ToArray();
        Tick(humans, complete: false);
        Assert.Equal([Id(1), Id(2)], ports.Pending.Select(pending => pending.Id));

        // 4 leaves before its grant; 1 leaves while preparing, its fake fetch ignoring the cancellation for now.
        ports.HonourCancellation = false;
        var without = humans.Where(human => human.ObjectId != Id(4) && human.ObjectId != Id(1)).ToArray();
        Tick(without, complete: false);
        Assert.True(ports.Pending[0].Token.IsCancellationRequested);
        // The slot of the cancelled preparation is still in use: no third preparation started.
        Assert.Equal([Id(1), Id(2)], ports.Pending.Select(pending => pending.Id));
        Assert.Equal(2, host.Preparing);
        Assert.Equal(3, host.Occupied);

        // Its task ends (cancelled): the slot frees, and 3 takes it; 4 was never prepared, 5 follows.
        ports.Cancel(ports.Pending[0]);
        Tick(without, complete: false);
        Assert.Equal([Id(1), Id(2), Id(3)], ports.Pending.Select(pending => pending.Id));
        ports.HonourCancellation = true;
        UntilVisible(without);
        Assert.Equal([Id(1), Id(2), Id(3), Id(5)], ports.Pending.Select(pending => pending.Id));
        Assert.DoesNotContain(ports.Pending, pending => pending.Id == Id(4));
        Assert.Equal(3, Actors().Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ALateResultOfARemovedHumanNeverReachesItsReadmission(bool lateReady)
    {
        var first = Human(1, 1);
        Tick([first], complete: false);
        var stale = ports.Pending[0];
        ports.HonourCancellation = false;
        Tick([], complete: false); // removed while preparing
        // Re-admitted (a later revision of the same object id): a new pipeline with its own preparation, in the second slot
        // (the stale task still holds the first).
        var again = first with { Revision = new ObjectRevision(2) };
        Tick([again], complete: false);
        Assert.Equal([Id(1), Id(1)], ports.Pending.Select(pending => pending.Id));
        Assert.Equal(2, host.Preparing);
        var replacement = ports.Pending[1];
        Assert.False(replacement.Token.IsCancellationRequested);

        // The stale result arrives: its holds are closed, nothing reaches the replacement.
        if (lateReady)
            ports.Complete(stale);
        else
            ports.Fail(stale, "the bundle could not be fetched (ServiceUnavailable)");
        if (lateReady)
            Assert.All(stale.Ready!.Holds, hold => Assert.False(hold.Stream.CanRead));
        Tick([again], complete: false);
        Assert.Equal(2, ports.Pending.Count);
        Assert.Equal(1, host.Preparing);
        Assert.Equal(HumanHostStatusKind.Preparing, host.HostStatus.Find(Id(1))!.Kind);
        Assert.DoesNotContain(lines, line => line.Contains("is not drawn", StringComparison.Ordinal));
        Assert.Empty(Actors());
        Assert.Equal(0, retention.Active);

        ports.HonourCancellation = true;
        UntilVisible([again]);
        Assert.Equal(replacement.Ready!.Holds.Count, retention.Active);
        Assert.All(replacement.Ready!.Holds, hold => Assert.True(hold.Stream.CanRead));
        if (lateReady)
            Assert.All(stale.Ready!.Holds, hold => Assert.False(hold.Stream.CanRead));
        Assert.Single(Actors());
    }

    [Theory]
    [InlineData(1, false, false)]
    [InlineData(2, false, false)]
    [InlineData(20, false, false)]
    [InlineData(1, true, false)]
    [InlineData(2, true, false)]
    [InlineData(20, true, false)]
    [InlineData(1, false, true)]
    [InlineData(2, false, true)]
    [InlineData(20, false, true)]
    [InlineData(1, true, true)]
    [InlineData(2, true, true)]
    [InlineData(20, true, true)]
    public void ADisconnectOrASceneExitReleasesEveryHumanAndEveryHold(int count, bool sceneExit, bool profile)
    {
        var humans = Enumerable.Range(1, count).Select(id => Human(id, id, profile: profile)).ToArray();
        UntilVisible(humans);
        var indices = Actors();
        Assert.Equal(count, indices.Count);
        var holds = ports.Pending.SelectMany(pending => pending.Ready!.Holds).ToArray();
        Assert.All(holds, hold => Assert.True(hold.Stream.CanRead));
        var receipts = ProfilesBefore(indices, profile);

        if (sceneExit)
            exit = "GPose is active";
        // A disconnect ends the session: no human is desired any more.
        var after = sceneExit ? humans : [];
        Until(after, () => Actors().Count == 0 && host.Occupied == 0);

        Assert.All(indices, index => Assert.Contains($"delete {index}", ports.Scene.Calls));
        Assert.Empty(ports.Penumbra.Live);
        // Every receipt RSC applied was deleted; the unrelated profiles are untouched.
        Assert.All(receipts.Values, receipt => Assert.False(ports.CustomizePlus.Profiles.ContainsKey(receipt)));
        Assert.Empty(RscProfiles());
        UnrelatedProfilesIntact();
        Assert.All(ports.Glamourer.States.Values, state => Assert.True(state.Reverted));
        Assert.All(holds, hold => Assert.False(hold.Stream.CanRead));
        Assert.Equal((0, 0, 0), (retention.Active, retention.Retained, retention.Registered));
        Assert.Empty(records);
        Assert.Null(host.StopReason);
        if (sceneExit)
        {
            Assert.All(humans, human => Assert.Equal(new HumanHostObjectStatus(human.ObjectId, HumanHostStatusKind.Removed, "GPose is active"),
                host.HostStatus.Find(human.ObjectId)));
            // The scene rule ends: every human is admitted and prepared again, in order.
            exit = null;
            UntilVisible(humans);
            Assert.Equal(Enumerable.Range(1, count).Concat(Enumerable.Range(1, count)).Select(Id), ports.Pending.Select(pending => pending.Id));
            Assert.Equal(count, Actors().Count);
        }
        else
        {
            Assert.Empty(host.HostStatus.Objects);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnUnloadThatRunsOutOfTimeOnASlowProviderCallLeavesThePipelinesNotReachedAsResidueWithTheirHoldsRetained(bool profile)
    {
        var humans = Enumerable.Range(1, 3).Select(id => Human(id, id, profile: profile)).ToArray();
        UntilVisible(humans);
        var indices = Actors();
        var receipts = ProfilesBefore(indices, profile);
        var before = ports.CustomizePlus.Profiles.ToDictionary(pair => pair.Key, pair => pair.Value);
        var elapsed = TimeSpan.Zero;
        var reverts = 0;
        // The first revert is a synchronous provider call that takes six seconds: it is not interrupted.
        ports.Glamourer.DuringRevert = () =>
        {
            if (reverts++ == 0)
                elapsed += TimeSpan.FromSeconds(6);
        };
        host.Shutdown(() => TimeSpan.FromSeconds(5) - elapsed);

        // The first pipeline (object id order) finished its whole unload, its slow call included.
        Assert.Equal(1, reverts);
        Assert.False(ports.Scene.Exists(indices[0]));
        Assert.All(HoldsOf(Id(1)), hold => Assert.False(hold.Stream.CanRead));
        // The other two were not reached: their actors are residue, their holds retained, listed and left open.
        Assert.True(ports.Scene.Exists(indices[1]) && ports.Scene.Exists(indices[2]));
        // The reached actor's receipt was deleted; the unreached actors' profiles stay exactly as applied.
        if (profile)
        {
            Assert.False(ports.CustomizePlus.Profiles.ContainsKey(receipts[indices[0]]));
            foreach (var index in indices.Skip(1))
            {
                Assert.Equal(before[receipts[index]], ports.CustomizePlus.Profiles[receipts[index]]);
                Assert.Equal(ports.Scene.At(index).Name, ports.CustomizePlus.Profiles[receipts[index]].Name);
            }
            Assert.Equal(2, RscProfiles().Count);
        }
        else
        {
            Assert.Empty(RscProfiles());
        }
        UnrelatedProfilesIntact();
        Assert.Contains(lines, line => line.Contains("unload: 2 of 3 shared human(s) not reached within the bound", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.Contains("CLEANUP FAILURE", StringComparison.Ordinal));
        var kept = HoldsOf(Id(2)).Concat(HoldsOf(Id(3))).ToArray();
        Assert.All(kept, hold => Assert.True(hold.Stream.CanRead));
        Assert.Equal(kept.Select(hold => hold.Hash).Distinct().Order(StringComparer.Ordinal), retention.Listed);
        Assert.True(retention.Detached);
        Assert.Equal("marker " + kept.Length, records[0]);
        Assert.Equal("journal " + string.Join(",", retention.Listed.Select(hash => hash[..8])), records[1]);
        Assert.Contains(lines, line => line.Contains($"unload: {kept.Length} held file(s) of 2 human pipeline(s) detached", StringComparison.Ordinal));
        var calls = ports.Scene.Calls.Count;
        host.Tick(View(humans));
        Assert.Equal(calls, ports.Scene.Calls.Count);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(20, false)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(20, true)]
    public void AnUnloadWithinTheBoundReleasesEveryPipelineAndKeepsNoRecord(int count, bool profile)
    {
        // The production Shutdown path, separate from a disconnect or a scene exit.
        var humans = Enumerable.Range(1, count).Select(id => Human(id, id, profile: profile)).ToArray();
        UntilVisible(humans);
        var indices = Actors();
        var holds = ports.Pending.SelectMany(pending => pending.Ready!.Holds).ToArray();
        var collections = indices.Select(index => ports.Penumbra.AssignedTo(index)).ToArray();
        // Before: every actor, its own collection, its own receipt and its holds exist.
        Assert.Equal(count, indices.Count);
        Assert.Equal(count, ports.Penumbra.Live.Count);
        Assert.All(collections, collection => Assert.Contains(collection!.Value, ports.Penumbra.Live));
        Assert.Equal(count, collections.Distinct().Count());
        var receipts = ProfilesBefore(indices, profile);
        Assert.NotEmpty(holds);
        Assert.All(holds, hold => Assert.True(hold.Stream.CanRead));
        Assert.Equal(holds.Length, retention.Active);
        Assert.Equal(count, retention.Registered);

        host.Shutdown(() => TimeSpan.FromSeconds(5));

        // After: no actor, collection, receipt or hold is left, and no retention record was written.
        Assert.Empty(Actors());
        Assert.All(indices, index => Assert.Contains($"delete {index}", ports.Scene.Calls));
        Assert.Empty(ports.Penumbra.Live);
        Assert.All(receipts.Values, receipt => Assert.False(ports.CustomizePlus.Profiles.ContainsKey(receipt)));
        Assert.Empty(RscProfiles());
        UnrelatedProfilesIntact();
        Assert.All(ports.Glamourer.States.Values, state => Assert.True(state.Reverted));
        Assert.All(holds, hold => Assert.False(hold.Stream.CanRead));
        Assert.Equal((0, 0, 0), (retention.Active, retention.Retained, retention.Registered));
        Assert.Empty(records);
        Assert.DoesNotContain(lines, line => line.Contains("CLEANUP FAILURE", StringComparison.Ordinal) ||
            line.Contains("not reached within the bound", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnUncertainCleanupBesideASuccessfulOneRetainsOnlyItsOwnHoldsKeepsItsPlaceAndBlocksNewHumans(bool profile)
    {
        var humans = new[] { Human(1, 1, profile: profile), Human(2, 2, profile: profile) };
        UntilVisible(humans);
        var indices = Actors();
        var receipts = ProfilesBefore(indices, profile);
        var holdsA = HoldsOf(Id(1)).ToArray();
        var holdsB = HoldsOf(Id(2)).ToArray();

        // Human 1's slot changes hands: its actor is lost (not deleted, unresolved), its holds are retained.
        ports.Scene.Replace(indices[0]);
        Until(humans, () => retention.Retained > 0);
        Assert.NotNull(host.PlayerCaptureBlock);
        Assert.Equal(holdsA.Length, retention.Retained);
        Assert.Equal(holdsA.Select(hold => hold.Hash).Distinct().Order(StringComparer.Ordinal), retention.Listed);
        Assert.All(holdsA, hold => Assert.True(hold.Stream.CanRead));
        Assert.Equal("Someone Else", ports.Scene.At(indices[0]).Name);
        // Its unresolved object keeps its place; human 2 continues, visible and untouched.
        Assert.Equal(2, host.Occupied);
        Assert.Equal(HumanHostStatusKind.Visible, host.HostStatus.Find(Id(2))!.Kind);
        Assert.All(holdsB, hold => Assert.True(hold.Stream.CanRead));
        // Human 2's profile is untouched by human 1's loss.
        if (profile)
            Assert.Equal(ports.Scene.At(indices[1]).Name, ports.CustomizePlus.Profiles[receipts[indices[1]]].Name);
        UnrelatedProfilesIntact();
        var profilesBeforeRemoval = RscProfiles();

        // A third human is not admitted: no preparation is started for it.
        var three = humans.Append(Human(3, 3)).ToArray();
        for (var tick = 0; tick < 20; tick++)
            Tick(three);
        Assert.DoesNotContain(ports.Pending, pending => pending.Id == Id(3));
        Assert.NotNull(host.HostStatus.PlaceBlock);
        Assert.Equal(HumanHostStatusKind.Waiting, host.HostStatus.Find(Id(3))!.Kind);
        // A blocked human is refused, never queued, and its row says so.
        Assert.True(host.HostStatus.Find(Id(3))!.Refused);
        Assert.Null(host.HostStatus.Find(Id(3))!.Queue);
        Assert.Equal("not drawn", HumanHostStatus.Short(host.HostStatus.Find(Id(3))));

        // Human 2 is removed normally: only its own holds close; the journal keeps human 1's hashes.
        var listed = retention.Listed;
        Until([humans[0], three[2]], () => !ports.Scene.Exists(indices[1]));
        Assert.All(holdsB, hold => Assert.False(hold.Stream.CanRead));
        Assert.All(holdsA, hold => Assert.True(hold.Stream.CanRead));
        // Exactly human 2's receipt was deleted; whatever else RSC held is unchanged, and the unrelated profiles too.
        var expected = profilesBeforeRemoval.Where(pair => !profile || pair.Key != receipts[indices[1]]).ToDictionary(pair => pair.Key, pair => pair.Value);
        Assert.Equal(expected, RscProfiles());
        if (profile)
            Assert.False(ports.CustomizePlus.Profiles.ContainsKey(receipts[indices[1]]));
        UnrelatedProfilesIntact();
        Assert.Equal(listed, retention.Listed);
        Assert.Equal(1, host.Occupied);
        Assert.Equal(1, retention.Registered);
    }

    [Fact]
    public async Task TheActorsTabsDeleteAndMoveReachOnlyTheSelectedObjectAndEachCompletionNamesItsOwn()
    {
        var humans = new[] { Human(1, 1), Human(2, 2), Human(3, 3, owner: Other) };
        UntilVisible(humans);
        var states = ports.Glamourer.States.ToDictionary(pair => pair.Key, pair => pair.Value.LockKey);

        var delete = host.DeleteHumanAsync(humans[1]);
        var move = host.SendTransformAsync(humans[0], new System.Numerics.Vector3(4, 0, 2), 1f);
        Assert.Equal(2, sent.Count);
        var deleted = Assert.IsType<DeleteObjectRequest>(sent[0].Request);
        Assert.Equal((Id(2), new ObjectRevision(1)), (deleted.ObjectId, deleted.BaseRevision));
        var moved = Assert.IsType<UpdateObjectRequest>(sent[1].Request);
        Assert.Equal((Id(1), new ObjectRevision(1)), (moved.ObjectId, moved.BaseRevision));

        // The completions arrive in the other order; each is reported for its own object, and neither changes a drawn human.
        sent[1].Reply.SetResult(Completed(ObjectMutationCompletionKind.Update));
        sent[0].Reply.SetResult(Completed(ObjectMutationCompletionKind.Delete));
        // The host's operations resume after ConfigureAwait(false) on the thread pool: await the operations themselves
        // (bounded). A fault rethrows here with its own type; a pending operation fails at the bound.
        await Task.WhenAll(delete, move).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(delete.IsCompletedSuccessfully && move.IsCompletedSuccessfully);
        Assert.True((await delete).Completed && (await move).Completed);
        var short1 = Id(1).Value.ToString("N")[..8];
        var short2 = Id(2).Value.ToString("N")[..8];
        Assert.Contains(HumanSharedActorRun.LogPrefix + $"move (Actors): shared human {short1} done.", lines);
        Assert.Contains(HumanSharedActorRun.LogPrefix + $"remove (Actors): shared human {short2} done.", lines);
        for (var tick = 0; tick < 10; tick++)
            Tick(humans);
        Assert.Equal(3, Actors().Count);
        Assert.Equal(states, ports.Glamourer.States.ToDictionary(pair => pair.Key, pair => pair.Value.LockKey));
        Assert.All(humans, human => Assert.Equal(HumanHostStatusKind.Visible, host.HostStatus.Find(human.ObjectId)!.Kind));

        // The server's echo of the move (a later revision of object 1) moves object 1 alone.
        var placements = Actors().ToDictionary(index => index, index => ports.Scene.At(index).Position);
        var echo = humans[0] with { Revision = new ObjectRevision(2), Position = new Vector3State(4, 0, 2), Yaw = 1f };
        var next = new[] { echo, humans[1], humans[2] };
        Until(next, () => Actors().Any(index => ports.Scene.At(index).Position != placements[index]), limit: 50);
        Assert.Single(Actors(), index => ports.Scene.At(index).Position != placements[index]);

        // The console step acts only on an unambiguous object: with two own humans here it sends nothing.
        host.Step(HumanSharedCommand.RemoveVerb);
        Assert.Equal(2, sent.Count);
        Assert.Contains(lines, line => line.Contains("you have 2 shared humans in this scene; choose one in the Actors tab. Nothing was sent.", StringComparison.Ordinal));
    }

    private static ServerCommandResult Completed(ObjectMutationCompletionKind kind) =>
        new(ServerCommandStatus.Completed, new ObjectMutationCompletion(Guid.NewGuid(), kind, false, new ServerSequence(2), null, null));

    private string WeaponRefusal => "its weapon setting could not be applied: the stored state has version byte";

    [Fact]
    public void AFailedRedrawIsRefusedForThatValueAloneAndAChangeBackClearsItsRefusal()
    {
        var human = Human(1, 1, exportable: false);
        UntilVisible([human]);
        var first = Assert.Single(Actors());
        var place = ports.Scene.At(first).Position;
        var stored = Assert.Single(ports.Planned);
        Assert.Equal(HumanActorGlamourerStage.EquipmentAndCustomization, stored.Flags);

        // Hidden at a later revision: the drawn human leaves by the existing removal path and is admitted again with a
        // fresh preparation of the same object. This look's stored state is not a Glamourer export, so the visibility edit refuses it
        // there: nothing is drawn, nothing is applied, and its holds are closed.
        var hidden = human with { Revision = new ObjectRevision(2), WeaponVisibility = HumanWeaponVisibility.Hidden };
        Until([hidden], () => host.HostStatus.Find(Id(1))?.Reason?.StartsWith(WeaponRefusal, StringComparison.Ordinal) == true);
        Assert.Contains(lines, line => line.EndsWith($"removed: {HumanSharedActorRun.DisplayChanged}.", StringComparison.Ordinal));
        Assert.Equal([Id(1), Id(1)], ports.Pending.Select(pending => pending.Id));
        Assert.Empty(Actors());
        Assert.Single(ports.Planned);
        Assert.Equal((0, 0), (retention.Active, retention.Retained));
        // The refusal holds while the setting stays the same: nothing is retried.
        for (var tick = 0; tick < 20; tick++)
            Tick([hidden]);
        Assert.Equal(2, ports.Pending.Count);

        // As saved look clears the refusal: drawn again, at the same shared place, from the stored state.
        var saved = hidden with { Revision = new ObjectRevision(3), WeaponVisibility = HumanWeaponVisibility.AsSavedLook };
        UntilVisible([saved]);
        Assert.Equal(3, ports.Pending.Count);
        Assert.Equal(place, ports.Scene.At(Assert.Single(Actors())).Position);
        Assert.Equal([stored, stored], ports.Planned);
        Assert.DoesNotContain(lines, line => line.Contains("CLEANUP FAILURE", StringComparison.Ordinal));
    }

    private const string WeaponShown = "\"Weapon\":{\"Show\":true,\"Apply\":true}";
    private const string WeaponHidden = "\"Weapon\":{\"Show\":false,\"Apply\":true}";

    /// <summary>The JSON of RSC's temporary Customize+ profiles now, in receipt order.</summary>
    private string[] RscProfileJson() => ports.CustomizePlus.Profiles.Where(pair => pair.Key != HostPorts.ForeignReceipt)
        .OrderBy(pair => pair.Key).Select(pair => pair.Value.Json).ToArray();

    /// <summary>The shared object id each drawn actor stands for: the synthetic placement puts object n at x = n.</summary>
    private int ObjectAt(int index) => (int)MathF.Round(ports.Scene.At(index).Position.X);

    [Theory]
    [InlineData(HumanWeaponVisibility.Hidden, false)]
    [InlineData(HumanWeaponVisibility.Hidden, true)]
    [InlineData(HumanWeaponVisibility.Shown, false)]
    [InlineData(HumanWeaponVisibility.Shown, true)]
    public void AHiddenOrShownHumanIsDrawnFromM1asCopyReadBackAsSetAndCleanedUp(HumanWeaponVisibility value, bool profile)
    {
        var human = Human(1, 1, profile: profile, visibility: value);
        UntilVisible([human]);

        // The plan carries The visibility probe's copy, made in the preparation: the stored state edited at Equipment.Weapon only (as
        // plain JSON) and the reference with the same edit, in the one keyed apply. The stored look is unchanged.
        var copy = Copy(value);
        Assert.Equal(value == HumanWeaponVisibility.Shown ? Reference : Reference.Replace(WeaponShown, WeaponHidden, StringComparison.Ordinal),
            copy.Reference);
        Assert.Equal(HumanActorGlamourerStage.EquipmentAndCustomization, copy.Flags);
        Assert.NotEqual(Exported, copy.State);
        Assert.Equal([copy], ports.Planned);
        Assert.Equal(copy.State, ports.Glamourer.LastPayload);
        var ready = Assert.Single(ports.Pending).Ready!;
        Assert.Equal((Exported, Reference), (ready.Entry.GlamourerState, ready.Entry.GlamourerReference));
        // Glamourer's readback equals the edited reference (the spawn's strict comparison), and the scoped line says so.
        Assert.Contains(lines, line => line.EndsWith("glamourer: weapon read back (Equipment.Weapon only): " +
            (value == HumanWeaponVisibility.Shown ? "shown" : "hidden") + ", applied, as the reference applies it.", StringComparison.Ordinal));
        var index = Assert.Single(Actors());
        Assert.Equal(1, ObjectAt(index));
        // The stored Customize+ profile is applied as for any saved look.
        var receipts = ProfilesBefore(Actors(), profile);
        Assert.Equal(profile, ports.PlannedProfiles.Single() is not null);
        var holds = ready.Holds.ToArray();
        Assert.All(holds, hold => Assert.True(hold.Stream.CanRead));

        // Removed: everything is released as for any human.
        Until([], () => Actors().Count == 0 && host.Occupied == 0);
        Assert.Contains($"delete {index}", ports.Scene.Calls);
        Assert.Empty(ports.Penumbra.Live);
        Assert.All(receipts.Values, receipt => Assert.False(ports.CustomizePlus.Profiles.ContainsKey(receipt)));
        Assert.Empty(RscProfiles());
        UnrelatedProfilesIntact();
        Assert.All(ports.Glamourer.States.Values, state => Assert.True(state.Reverted));
        Assert.All(holds, hold => Assert.False(hold.Stream.CanRead));
        Assert.Equal((0, 0, 0), (retention.Active, retention.Retained, retention.Registered));
        Assert.DoesNotContain(lines, line => line.Contains("CLEANUP FAILURE", StringComparison.Ordinal));
        Assert.Null(host.StopReason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReplacementPreparesOnceBeforeRemovingTheOldHuman(bool weaponAlso)
    {
        var a = Human(1,1);
        UntilVisible([a]);
        var original = Assert.Single(Actors());
        var b = Human(1,2,2,visibility: weaponAlso ? HumanWeaponVisibility.Hidden : a.WeaponVisibility);
        Tick([b],complete:false);
        Assert.Equal(2,ports.Pending.Count);
        Assert.Equal(original,Assert.Single(Actors()));
        Assert.NotEqual(HumanHostStatusKind.Visible, host.HostStatus.Find(Id(1))?.Kind);
        Assert.Single(ports.Planned);
        var moved = b with { Revision = new ObjectRevision(3), Position = new(7,0,9) };
        Tick([moved]);
        Assert.NotNull(host.PlayerCaptureBlock);
        Until([moved], () => ports.Planned.Count == 2 && host.HostStatus.Find(Id(1))?.Kind == HumanHostStatusKind.Visible);
        Assert.Equal(2,ports.Pending.Count);
        Assert.Equal(new System.Numerics.Vector3(7,0,9),ports.Scene.At(Assert.Single(Actors())).Position);
        Assert.All(ports.Pending[0].Ready!.Holds,hold => Assert.False(hold.Stream.CanRead));
        Assert.All(ports.Pending[1].Ready!.Holds,hold => Assert.True(hold.Stream.CanRead));
        Assert.Null(host.StopReason);
    }

    [Fact]
    public void SimultaneousRemovalHidesEvenTheActorWaitingForAReleaseStep()
    {
        UntilVisible([Human(1,1),Human(2,2)]);
        Assert.Equal(2,Actors().Count());
        Tick([]);
        Assert.All(Actors(), id => Assert.Equal(0f,ports.Scene.At(id).Alpha));
        Tick([]);
        Assert.Empty(Actors());
    }

    [Fact]
    public void SameBundleNewAppearanceRevisionRebuildsOnce()
    {
        var original = Human(1,1);
        UntilVisible([original]);
        var reapply = original with { Revision = new(2), AppearanceRevision = 2 };
        Until([reapply], () => ports.Planned.Count == 2 && host.HostStatus.Find(Id(1))?.Kind == HumanHostStatusKind.Visible);
        Tick([reapply]);
        Assert.Equal(2, ports.Pending.Count);
        Assert.Single(Actors());
    }

    [Fact]
    public void SessionHandoverAbandonsPreparedReplacement()
    {
        var first = Human(1,1);
        UntilVisible([first]);
        var second = Human(1,2,2);
        Tick([second]);
        var old = ports.Pending.Last().Ready!;
        host.Tick(new HumanActorDesiredView(new ReceiverSessionKey(2,2,2),++version,[second]));
        Assert.All(old.Holds, h => Assert.False(h.Stream.CanRead));
        Assert.Single(ports.Planned);
    }

    [Fact]
    public void DeleteDuringReplacementAbandonsIncomingAndCleansOldHuman()
    {
        UntilVisible([Human(1,1)]);
        Tick([Human(1,2,2)]);
        Until([], () => !Actors().Any());
        Assert.Single(ports.Planned);
        Assert.All(ports.Pending, p => Assert.All(p.Ready!.Holds, hold => Assert.False(hold.Stream.CanRead)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASuccessfulToggleRedrawsTheSameHumanAtItsPlaceWithItsStoredProfileAndTheNewCopy(bool profile)
    {
        var human = Human(1, 1, profile: profile);
        UntilVisible([human]);
        var place = ports.Scene.At(Assert.Single(Actors())).Position;
        var stored = Assert.Single(ports.Planned);
        Assert.Equal(new HumanGlamourerPayload(Exported, HumanActorGlamourerStage.EquipmentAndCustomization, Reference), stored);
        Assert.Contains(lines, line => line.EndsWith("glamourer: weapon read back (Equipment.Weapon only): shown, applied, as the reference applies it.",
            StringComparison.Ordinal));
        var profileJson = RscProfileJson();
        Assert.Equal(profile ? 1 : 0, profileJson.Length);

        var revision = 1;
        var redraws = 0;
        foreach (var value in new[] { HumanWeaponVisibility.Hidden, HumanWeaponVisibility.Shown, HumanWeaponVisibility.AsSavedLook,
                     HumanWeaponVisibility.Hidden })
        {
            human = human with { Revision = new ObjectRevision(++revision), WeaponVisibility = value };
            var plans = ports.Planned.Count;
            Until([human], () => ports.Planned.Count == plans + 1 && host.HostStatus.Find(Id(1))?.Kind == HumanHostStatusKind.Visible);
            redraws++;

            // The same shared object, drawn again by the removal path and a fresh preparation, at its shared place.
            Assert.Equal(redraws, lines.Count(line => line.EndsWith($"removed: {HumanSharedActorRun.DisplayChanged}.", StringComparison.Ordinal)));
            Assert.Equal(new HumanHostObjectStatus(Id(1), HumanHostStatusKind.Visible, null), Assert.Single(host.HostStatus.Objects) with { Reason = null });
            var index = Assert.Single(Actors());
            Assert.Equal(place, ports.Scene.At(index).Position);
            Assert.All(ports.Pending, pending => Assert.Equal(Id(1), pending.Id));
            // From the payload for the new value: The visibility probe's copy, or for As saved look the stored state unchanged.
            Assert.Equal(value == HumanWeaponVisibility.AsSavedLook ? stored : Copy(value), ports.Planned[^1]);
            Assert.Equal(ports.Planned[^1].State, ports.Glamourer.LastPayload);
            Assert.Single(ports.Glamourer.States.Values, state => !state.Reverted);
            // Its stored Customize+ profile is applied again unchanged; the earlier receipt is gone.
            Assert.Equal(profileJson, RscProfileJson());
            UnrelatedProfilesIntact();
            // Only the current preparation's holds stay open.
            var current = ports.Pending[^1].Ready!.Holds;
            Assert.All(current, hold => Assert.True(hold.Stream.CanRead));
            Assert.All(ports.Pending.Take(ports.Pending.Count - 1).SelectMany(pending => pending.Ready?.Holds ?? []),
                hold => Assert.False(hold.Stream.CanRead));
            Assert.Equal(current.Count(), retention.Active);
        }
        Assert.Equal(5, ports.Pending.Count);
        Assert.DoesNotContain(lines, line => line.Contains("CLEANUP FAILURE", StringComparison.Ordinal) ||
            line.Contains("is not drawn", StringComparison.Ordinal));
        Assert.Null(host.StopReason);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(6)]
    public void SuccessfulTogglesAtTwentyActorsKeepTheirPlacesWithinBothLimits(int creatureCount)
    {
        // Shared capacity with base-game actors in the same scene: the creature host holds creatureCount places, humans the rest.
        creatures = creatureCount;
        var count = ActorCapacityPolicy.ActiveMaximumActorsPerScene - creatureCount;
        var humans = Enumerable.Range(2, count).Select(id => Human(id, id)).ToList();
        UntilVisible(humans);
        Assert.Equal(count, Actors().Count);

        // Human 1, shared later, waits: the scene is full. It has the lowest object id.
        humans.Insert(0, Human(1, 1));
        Tick(humans);
        Assert.Equal(new HumanHostObjectStatus(Id(1), HumanHostStatusKind.Waiting, HumanCoexistence.SceneFull, Queue: new HumanQueuePosition(HumanQueueKind.Place, 1, 1)), host.HostStatus.Find(Id(1)));

        // Three humans are set Hidden at once. Each leaves, keeps its counted place while it leaves, and takes it back
        // before human 1; at most two prepare at a time and the scene never holds more than twenty actors.
        HashSet<int> toggled = [3, 8, 12];
        var untouched = Actors().Where(index => !toggled.Contains(ObjectAt(index))).ToDictionary(index => index, index => ObjectAt(index));
        foreach (var id in toggled)
            humans[id - 1] = humans[id - 1] with { Revision = new ObjectRevision(2), WeaponVisibility = HumanWeaponVisibility.Hidden };
        var plans = ports.Planned.Count;
        ports.MaxInFlight = ports.InFlight;
        Until(humans, () =>
        {
            Assert.True(host.Occupied + creatures <= ActorCapacityPolicy.ActiveMaximumActorsPerScene, $"{host.Occupied} + {creatures} places");
            // Redrawing humans are queued first, so human 1, the only one not redrawn, is always last in the place queue.
            var first = host.HostStatus.Find(Id(1));
            Assert.Equal(new HumanHostObjectStatus(Id(1), HumanHostStatusKind.Waiting, HumanCoexistence.SceneFull), first! with { Queue = null });
            Assert.True(first.Queue is { Kind: HumanQueueKind.Place } queue && queue.Position == queue.Count, $"{first.Queue}");
            return ports.Planned.Count == plans + toggled.Count &&
                toggled.All(id => host.HostStatus.Find(Id(id))?.Kind == HumanHostStatusKind.Visible);
        });
        // Measured over the toggles alone (the Tick helper also checks both slot counts on every tick).
        Assert.InRange(ports.MaxInFlight, 1, HumanSharedActorRun.PreparationSlots);
        Assert.Equal(Enumerable.Repeat(Copy(HumanWeaponVisibility.Hidden), toggled.Count), ports.Planned.Skip(plans));
        Assert.Equal(count, Actors().Count);
        Assert.Equal(new[] { 3, 8, 12 }, Actors().Select(index => ObjectAt(index)).Where(id => toggled.Contains(id)).Order().ToArray());
        // Every other human stayed drawn as it was, on the same actor.
        Assert.All(untouched, pair => Assert.Equal(pair.Value, ObjectAt(pair.Key)));
        Assert.Equal(new HumanHostObjectStatus(Id(1), HumanHostStatusKind.Waiting, HumanCoexistence.SceneFull, Queue: new HumanQueuePosition(HumanQueueKind.Place, 1, 1)), host.HostStatus.Find(Id(1)));
        Assert.DoesNotContain(ports.Pending, pending => pending.Id == Id(1));

        // A place frees (a creature leaves, or with none, a human is no longer shared): human 1 is admitted and drawn.
        if (creatureCount > 0)
            creatures--;
        else
            humans.RemoveAt(humans.Count - 1);
        UntilVisible(humans);
        Assert.Equal(ActorCapacityPolicy.ActiveMaximumActorsPerScene, Actors().Count + creatures);
        Assert.DoesNotContain(lines, line => line.Contains("is not drawn", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AResultPreparedForAnEarlierWeaponSettingIsDroppedAndNeverApplied(bool lateReady)
    {
        var human = Human(1, 1);
        Tick([human], complete: false);
        var stale = ports.Pending[0];
        ports.HonourCancellation = false;

        // Shown while it is still preparing: it leaves at once (nothing was created) and is admitted again, its new
        // preparation in the second slot while the stale task keeps the first.
        var shown = human with { Revision = new ObjectRevision(2), WeaponVisibility = HumanWeaponVisibility.Shown };
        Tick([shown], complete: false);
        Assert.True(stale.Token.IsCancellationRequested);
        Assert.Equal([Id(1), Id(1)], ports.Pending.Select(pending => pending.Id));
        Assert.Equal(2, host.Preparing);

        // The stale success or failure arrives: dropped, its holds closed, no refusal latched, nothing applied.
        if (lateReady)
            ports.Complete(stale);
        else
            ports.Fail(stale, "the bundle could not be fetched (ServiceUnavailable)");
        if (lateReady)
            Assert.All(stale.Ready!.Holds, hold => Assert.False(hold.Stream.CanRead));
        Tick([shown], complete: false);
        Assert.Equal(1, host.Preparing);
        Assert.Equal(HumanHostStatusKind.Preparing, host.HostStatus.Find(Id(1))!.Kind);
        Assert.DoesNotContain(lines, line => line.Contains("is not drawn", StringComparison.Ordinal));
        Assert.Empty(ports.Planned);
        Assert.Equal(0, retention.Active);

        // The replacement's own result is for Shown: drawn once, from the visibility edit's Shown copy, and read back as shown.
        ports.HonourCancellation = true;
        ports.Complete(ports.Pending[1]);
        UntilVisible([shown]);
        Assert.Equal([Copy(HumanWeaponVisibility.Shown)], ports.Planned);
        Assert.Single(Actors());
        Assert.Equal(Copy(HumanWeaponVisibility.Shown).State, ports.Glamourer.LastPayload);
        Assert.Equal(2, ports.Pending.Count);
        Assert.Equal(0, host.Preparing);
    }

    [Fact]
    public void ARedrawThatM1aRefusesGivesUpItsPlaceAndComesBackOnlyThroughTheCombinedLimit()
    {
        // Only this failure path gives a place up: a successful redraw keeps it (the tests that follow).
        var humans = Enumerable.Range(1, 21).Select(id => Human(id, id, exportable: id != 5)).ToList();
        Until(humans, () => humans.Take(20).All(human => host.HostStatus.Find(human.ObjectId)?.Kind == HumanHostStatusKind.Visible));
        Assert.Equal(new HumanHostObjectStatus(Id(21), HumanHostStatusKind.Waiting, HumanCoexistence.SceneFull, Queue: new HumanQueuePosition(HumanQueueKind.Place, 1, 1)), host.HostStatus.Find(Id(21)));

        // Human 5 is set Hidden: it leaves and is admitted again first. The visibility edit refuses its look's stored state, which is
        // not a Glamourer export, so 5 holds no place afterwards and 21 takes it.
        humans[4] = humans[4] with { Revision = new ObjectRevision(2), WeaponVisibility = HumanWeaponVisibility.Hidden };
        Until(humans, () =>
        {
            Assert.True(host.Occupied <= ActorCapacityPolicy.ActiveMaximumActorsPerScene, $"{host.Occupied} places");
            return host.HostStatus.Find(Id(5))?.Reason?.StartsWith(WeaponRefusal, StringComparison.Ordinal) == true &&
                host.HostStatus.Find(Id(21))?.Kind == HumanHostStatusKind.Visible;
        });
        Assert.Equal(2, ports.Pending.Count(pending => pending.Id == Id(5)));

        // Back to As saved look: its refusal is cleared, and it waits for a free place like any other human.
        humans[4] = humans[4] with { Revision = new ObjectRevision(3), WeaponVisibility = HumanWeaponVisibility.AsSavedLook };
        for (var tick = 0; tick < 50; tick++)
        {
            Tick(humans);
            Assert.True(host.Occupied <= ActorCapacityPolicy.ActiveMaximumActorsPerScene, $"{host.Occupied} places");
        }
        Assert.Equal(new HumanHostObjectStatus(Id(5), HumanHostStatusKind.Waiting, HumanCoexistence.SceneFull, Queue: new HumanQueuePosition(HumanQueueKind.Place, 1, 1)), host.HostStatus.Find(Id(5)));
        Assert.Equal(20, Actors().Count);
        Assert.Equal(2, ports.Pending.Count(pending => pending.Id == Id(5)));

        // A place frees: 5 is admitted, prepared afresh and drawn.
        humans.RemoveAt(20);
        Until(humans, () => humans.All(human => host.HostStatus.Find(human.ObjectId)?.Kind == HumanHostStatusKind.Visible));
        Assert.Equal(3, ports.Pending.Count(pending => pending.Id == Id(5)));
        Assert.Equal(20, Actors().Count);
    }

    [Fact]
    public async Task HumanPlacementCannotSendToAPreviousScene()
    {
        var human = Human(1, 1);
        var result = await host.PlaceLookAsync(new SceneLocation(129, null), human.AppearanceBundleId, default, 0f);
        Assert.Equal(ServerCommandStatus.Invalid, result.Status);
        Assert.Empty(sent);
    }

    [Fact]
    public async Task TheSettingsSendOneDisplayUpdateFromTheShownRevisionAndANewHumanIsCreatedHidden()
    {
        var human = Human(1, 1);
        UntilVisible([human]);

        var send = host.SendDisplayAsync(human, HumanWeaponVisibility.Hidden);
        var update = Assert.IsType<UpdateObjectRequest>(Assert.Single(sent).Request);
        Assert.Equal((Id(1), new ObjectRevision(1)), (update.ObjectId, update.BaseRevision));
        Assert.Equal(new HumanDisplayPatch(HumanWeaponVisibility.Hidden), update.Patch);
        sent[0].Reply.SetResult(Completed(ObjectMutationCompletionKind.Update));
        Assert.True((await send.WaitAsync(TimeSpan.FromSeconds(30))).Completed);
        Assert.Contains(HumanSharedActorRun.LogPrefix + $"weapon (Actors): shared human {Id(1).Value.ToString("N")[..8]} set to hidden.", lines);

        // The value it already has sends nothing, and nothing is redrawn until the new revision arrives.
        Assert.False((await host.SendDisplayAsync(human, HumanWeaponVisibility.AsSavedLook).WaitAsync(TimeSpan.FromSeconds(30))).Completed);
        Assert.Single(sent);
        for (var tick = 0; tick < 10; tick++)
            Tick([human]);
        Assert.Single(Actors());
        Assert.Single(ports.Pending);

        var place = host.PlaceLookAsync(Place, human.AppearanceBundleId, new System.Numerics.Vector3(1, 2, 3), 0.5f);
        var create = Assert.IsType<CreateObjectRequest>(sent[^1].Request);
        Assert.Equal(HumanWeaponVisibility.Hidden, Assert.IsType<HumanActorCreatePayload>(create.Payload).WeaponVisibility);
        sent[^1].Reply.SetResult(Completed(ObjectMutationCompletionKind.Create));
        await place.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void FiftyAdmissionsInTurnLeaveNoRegisteredSetBehindAndTakeNothingAfterRetirement()
    {
        for (var round = 1; round <= 50; round++)
        {
            var human = Human(round, 1);
            UntilVisible([human]);
            Assert.Equal(1, retention.Registered);
            Until([], () => Actors().Count == 0 && retention.Registered == 0);
            Assert.Equal((0, 0), (retention.Active, retention.Retained));
        }
        Assert.Equal(50, ports.Pending.Count);
        Assert.Empty(retention.Listed);
        Assert.Empty(records);
        Assert.Equal(0, host.Occupied);
    }

    /// <summary>Fake native and provider calls. Use controlled preparations by default or the production download with a supplied fixture.</summary>
    private sealed class HostPorts : IHumanSharedHostPorts
    {
        private readonly HumanSharedHostTests test;
        private readonly HumanCatalogueFixture? downloadFixture;

        public HostPorts(HumanSharedHostTests test, HumanCatalogueFixture? downloadFixture = null)
        {
            this.test = test;
            this.downloadFixture = downloadFixture;
            Scene = new FakeHumanActorScene();
            Scene.Player.World = 9000;
            Penumbra = new FakeHumanActorPenumbra(Scene);
            // Protocol 8: Glamourer reads back the state that was applied (the stored export, or The visibility probe's copy).
            Glamourer = new FakeHumanActorGlamourer(Scene) { StateJson = Reference, ReadbackFromApplied = true };
            CustomizePlus = new FakeHumanActorCustomizePlus(Scene) { OwnerFingerprint = OwnerProfiles };
            // Another plugin's temporary profile on another identity, which RSC must never touch.
            CustomizePlus.Profiles[ForeignReceipt] = (ForeignTarget, "{}");
            for (var index = 200; index < 260; index++)
            {
                Penumbra.Parents[index] = index;
                CustomizePlus.Parents[index] = index;
            }
        }

        /// <summary>Another plugin's temporary profile, by its receipt and target.</summary>
        public static readonly Guid ForeignReceipt = new("33333333-3333-3333-3333-333333333333");
        public const string ForeignTarget = "Another Plugins Target";

        /// <summary>The owner's normal Customize+ profiles, as the fake's fingerprint of them.</summary>
        public const string OwnerProfiles = "active 3:none; list 1:abc";

        public FakeHumanActorScene Scene { get; }
        public FakeHumanActorPenumbra Penumbra { get; }
        public FakeHumanActorGlamourer Glamourer { get; }
        public FakeHumanActorCustomizePlus CustomizePlus { get; }
        public FakeHumanActorWorldSource Worlds { get; } = new();
        public List<PendingPreparation> Pending { get; } = [];
        public List<Task> Downloads { get; } = [];
        public int InFlight { get; private set; }
        public int MaxInFlight { get; set; }

        /// <summary>False: a cancelled fetch does not end until the test ends it (a request already on the wire).</summary>
        public bool HonourCancellation { get; set; } = true;

        IHumanActorBackend IHumanSharedHostPorts.Backend => Scene;
        IHumanActorPenumbra IHumanSharedHostPorts.Penumbra => Penumbra;
        IHumanActorGlamourer IHumanSharedHostPorts.Glamourer => Glamourer;
        IHumanActorCustomizePlus IHumanSharedHostPorts.CustomizePlus => CustomizePlus;
        public IHumanActorWorldSource World => Worlds;
        public bool OnFrameworkThread => true;

        public Task RunOnFramework(Action action)
        {
            action();
            return Task.CompletedTask;
        }

        /// <summary>
        /// The host's background start of a preparation. Its PrepareAsync calls <see cref="PrepareAsync"/> before its
        /// first await, so the preparation just added is this task's; the task is kept as that preparation's barrier.
        /// </summary>
        public void Background(Func<Task> work)
        {
            if (downloadFixture is not null)
            {
                Downloads.Add(work());
                return;
            }
            var before = Pending.Count;
            var task = work();
            Assert.Equal(before + 1, Pending.Count);
            Pending[^1].Host = task;
        }

        /// <summary>
        /// The completion barrier. The host awaits the preparation with ConfigureAwait(false), so under the test
        /// runner's synchronization context its continuation (the result published to its own pipeline, or a stale
        /// result's holds closed, then its slot freed) runs on the thread pool, not inline in SetResult. This waits
        /// for that task to end and requires it to end normally: a task still pending at the bound, or a faulted one,
        /// fails the test with its own message. It is a wait for one known event, never a sleep or a retry.
        /// </summary>
        private static void Settled(PendingPreparation pending)
        {
            var host = pending.Host ?? throw new InvalidOperationException("the preparation has no host task");
            Assert.True(((IAsyncResult)host).AsyncWaitHandle.WaitOne(Barrier), "the host's preparation task did not end within the bound");
            Assert.True(host.IsCompletedSuccessfully, $"the host's preparation task ended {host.Status}: {host.Exception?.GetBaseException().GetType().Name}");
        }

        private static readonly TimeSpan Barrier = TimeSpan.FromSeconds(30);

        /// <summary>The barrier for every preparation already ended (by the test or by a cancellation callback).</summary>
        public void SettleEnded()
        {
            foreach (var pending in Pending.Where(pending => pending.Done).ToArray())
                Settled(pending);
        }

        public HumanCatalogueSpawnRead? ReadNow() => (downloadFixture ?? test.bundles.Values.First()).Current();

        public Task<(HumanCatalogueSpawnReady? Ready, string? Refusal)> PrepareAsync(HumanActorState target, StorageSession? session,
            HumanCatalogueSpawnRead read, Action<AppearanceDownloadProgress> progress, CancellationToken cancellationToken)
        {
            if (downloadFixture is not null)
                return HumanSharedActorRun.PrepareBundleAsync(target, session, read, progress, cancellationToken);
            var pending = new PendingPreparation(target.ObjectId, target.AppearanceBundleId, cancellationToken) { Progress = progress };
            Pending.Add(pending);
            InFlight++;
            MaxInFlight = Math.Max(MaxInFlight, InFlight);
            cancellationToken.Register(() =>
            {
                if (HonourCancellation)
                    CancelNow(pending);
            });
            return pending.Reply.Task;
        }

        /// <summary>Protocol 8: every Glamourer payload a plan was built with, in order (the host chooses it in the preparation).</summary>
        public List<HumanGlamourerPayload> Planned { get; } = [];

        /// <summary>Protocol 8: every stored Customize+ profile a plan was built with, in order.</summary>
        public List<HumanCustomizePlusPayload?> PlannedProfiles { get; } = [];

        public HumanActorSpawnPlan Plan(HumanCatalogueSpawnReady ready, HumanGlamourerPayload glamourer, HumanActorPlacement placement,
            HumanCustomizePlusPayload? profile, Func<HumanCatalogueSpawnRead?> readNow, CancellationToken cancellationToken)
        {
            Planned.Add(glamourer);
            PlannedProfiles.Add(profile);
            // The prepared payload itself is what the spawn applies and reads back.
            return new(1, 1, 0, 1, Group, _ => null, _ => null, glamourer, true, false, null, _ => 0x7000,
                profile, placement, NonBaseSkeletonDifference: _ => false);
        }

        public HumanCatalogueSpawnReady Complete(PendingPreparation pending)
        {
            var fixture = test.bundles[pending.Bundle];
            var (ready, refusal) = HumanCatalogueSpawnPreparation.PrepareAsync(HumanCatalogueFixture.Label, false, new HumanCatalogueStore(fixture.Root),
                fixture.Current(), default).GetAwaiter().GetResult();
            Assert.True(ready is not null, refusal);
            pending.Ready = ready;
            End(pending);
            pending.Reply.SetResult((ready, null));
            Settled(pending);
            return ready!;
        }

        public void Fail(PendingPreparation pending, string refusal)
        {
            End(pending);
            pending.Reply.SetResult((null, refusal));
            Settled(pending);
        }

        /// <summary>The test ends a preparation as cancelled, then waits for the host's task to end (its slot freed).</summary>
        public void Cancel(PendingPreparation pending)
        {
            if (!CancelNow(pending))
                return;
            Settled(pending);
        }

        /// <summary>
        /// A cancellation honoured from the token's callback. That callback runs inside the host's own cancel (the
        /// game thread, during Tick), so it never waits there: the Tick helper's barrier (<see cref="SettleEnded"/>)
        /// waits for the task once the host's tick has returned.
        /// </summary>
        private bool CancelNow(PendingPreparation pending)
        {
            if (pending.Done)
                return false;
            End(pending);
            pending.Reply.TrySetCanceled(pending.Token);
            return true;
        }

        private void End(PendingPreparation pending)
        {
            Assert.False(pending.Done);
            pending.Done = true;
            InFlight--;
        }
    }

    /// <summary>
    /// A thread-safe log recorder: each append is taken under one lock, and every read (enumeration) is of a
    /// snapshot copied under that lock, so no entry is lost to concurrent appends and no read sees a torn list.
    /// </summary>
    private sealed class LogRecorder : IEnumerable<string>
    {
        private readonly object gate = new();
        private readonly List<string> entries = [];

        public void Add(string line)
        {
            lock (gate)
                entries.Add(line);
        }

        public IEnumerator<string> GetEnumerator()
        {
            string[] snapshot;
            lock (gate)
                snapshot = [.. entries];
            return ((IEnumerable<string>)snapshot).GetEnumerator();
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class PendingPreparation(RscObjectId id, string bundle, CancellationToken token)
    {
        public RscObjectId Id { get; } = id;
        public string Bundle { get; } = bundle;
        public CancellationToken Token { get; } = token;
        public TaskCompletionSource<(HumanCatalogueSpawnReady? Ready, string? Refusal)> Reply { get; } = new();
        public HumanCatalogueSpawnReady? Ready { get; set; }
        public bool Done { get; set; }

        /// <summary>The host's PrepareAsync task for this preparation (the completion barrier).</summary>
        public Task? Host { get; set; }

        /// <summary>The host's download progress sink for this preparation (the test reports what it likes).</summary>
        public Action<AppearanceDownloadProgress> Progress { get; init; } = _ => { };
    }
}
