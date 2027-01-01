using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Actors;
using RSyncStageCraft.Core.Receiver.Ports;
using RSyncStageCraft.Core.Diagnostics;

namespace RSyncStageCraft.Tests;

/// <summary>
/// One spawn from a catalogue entry through HV-4's composition with
/// the entry's plan: the match, the split Penumbra apply, phase 1 and the
/// skeleton, the entry's Glamourer state at alpha 0, phase 2, the optional
/// test scale and the show last; and the holds tied to the cleanup.
/// Synthetic identities, fake providers and synthetic files only: no game,
/// no IPC, no owner data.
/// </summary>
public sealed partial class HumanCatalogueSpawnTests : IDisposable
{
    private const uint Key = 0x5EED1234;
    private const string Prefix = "RSC HV-5 ";
    private const string EntryState = "c3RhdGU=";
    private const string EntryMeta = "RU5UUlk=";
    /// <summary>The entry's reference carries the whole customization (the test player's, so a matching receiver writes nothing).</summary>
    private static readonly string Reference = CustomizeReferences.For(CustomizeReferences.TestPlayer());

    private static readonly string BlobRoot = OperatingSystem.IsWindows() ? @"X:\rsc-hv5\blobs" : "/rsc-hv5/blobs";

    private readonly FakeHumanActorScene scene = new();
    private readonly FakeHumanActorPenumbra penumbra;
    private readonly FakeHumanActorGlamourer glamourer;
    private readonly FakeHumanActorCustomizePlus customizePlus;
    private readonly FakeHumanActorWorldSource worlds = new();
    private readonly List<string> lines = [];
    // When set, the stages and the baseline log through it (a recording sink), as the plugin's does.
    private RecordingLog? recording;
    private readonly List<string> folders = [];
    private HumanActorPenumbraStage? penumbraStage;
    private HumanActorGlamourerStage? glamourerStage;
    private HumanActorCustomizePlusStage? customizePlusStage;
    private Func<nint, string?> skeleton = _ => null;
    private Func<nint, string?> baseSkeleton = _ => null;
    /// <summary>The plan's non-base classification; false unless a test says otherwise, so a difference halts.</summary>
    private Func<nint, bool> nonBase = _ => false;
    private IHumanActorShowCheck? showCheck;
    /// <summary>The actor's synthetic human draw object: a new value is a replacement.</summary>
    private nint drawObject = 0x7000;

    public HumanCatalogueSpawnTests()
    {
        penumbra = new FakeHumanActorPenumbra(scene);
        glamourer = new FakeHumanActorGlamourer(scene) { StateJson = Reference };
        customizePlus = new FakeHumanActorCustomizePlus(scene);
        scene.Player.World = 9000;
        penumbra.Parents[200] = 200;
        customizePlus.Parents[200] = 200;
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
                // A handle detached on purpose keeps its file open until the test process exits.
            }
        }
    }

    private static string Blob(string name) => Path.Combine(BlobRoot, name + ".blob");

    /// <summary>The entry's package: three stored files (one each of the group's skeleton and deformer) and one swap.</summary>
    private static HumanActorPenumbraPackage Package() => new(
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [FakeHumanActorPenumbra.TopModel] = Blob("top"),
            [FakeHumanActorPenumbra.Skeleton] = Blob("skl"),
            [FakeHumanActorPenumbra.Deformer] = Blob("pbd"),
            [FakeHumanActorPenumbra.SwapTarget] = FakeHumanActorPenumbra.SwapSource,
        }, 3, 1, 0, 0);

    private static readonly IReadOnlySet<string> Group =
        new HashSet<string>([FakeHumanActorPenumbra.Skeleton, FakeHumanActorPenumbra.Deformer], StringComparer.OrdinalIgnoreCase);

    private HumanActorSpawnPlan Plan(bool testScale = false, byte race = 1, byte tribe = 1, byte sex = 0, byte body = 1,
        HumanCustomizePlusPayload? profile = null, string? reference = null) =>
        new(race, tribe, sex, body, Group, address => baseSkeleton(address), address => skeleton(address),
            new HumanGlamourerPayload(EntryState, 0x06, reference ?? Reference), true, testScale, showCheck, _ => drawObject, profile,
            NonBaseSkeletonDifference: address => nonBase(address));

    /// <summary>The synthetic entry profile, canonical, as a spawn's payload.</summary>
    private static HumanCustomizePlusPayload EntryProfile()
    {
        var read = ProfileSample.Read();
        return new HumanCustomizePlusPayload(read.Profile, read.Counts.Describe());
    }

    private HumanActorBaseline Baseline(IHumanActorBackend? backend = null, Func<(HumanActorPenumbraPackage?, string?, string?)>? package = null, bool restore = false)
    {
        Action<string> log = recording is { } sink ? sink.Problem : lines.Add;
        glamourerStage = new HumanActorGlamourerStage(glamourer, log, Prefix) { KeySource = () => Key };
        customizePlusStage = new HumanActorCustomizePlusStage(customizePlus, log, Prefix) { AllowAbsent = true };
        penumbraStage = new HumanActorPenumbraStage(penumbra, log, Prefix)
        {
            ReleaseByDeletion = true,
            ModTag = "RSC HV-5",
            TemporaryCollectionName = "RSC HV-5",
            Split = true,
            PackageSource = package ?? (() => (Package(), EntryMeta, null)),
        };
        return new HumanActorBaseline(backend ?? scene, () => null, log, penumbraStage, glamourerStage, customizePlusStage, worlds, Prefix)
            { PoseClock = () => poseTime, RestoreSharedPlacement = restore };
    }

    /// <summary>A sink that keeps routine lines apart, as the plugin's does; every line also goes to <see cref="lines"/>.</summary>
    private sealed class RecordingLog(List<string> lines) : IRscLogTarget
    {
        internal List<string> Problems { get; } = [];
        internal List<string> Routines { get; } = [];

        public void Problem(string text)
        {
            Problems.Add(text);
            lines.Add(text);
        }

        public void Routine(string text)
        {
            Routines.Add(text);
            lines.Add(text);
        }
    }

    [Fact]
    public void ASuccessfulSpawnAndRemovalLogNoProblem()
    {
        // The whole clean path (spawn, the confirmations, shown, removed, unload) is routine status only,
        // so a Release build's game log stays quiet; the same lines are still written (at Debug).
        recording = new RecordingLog(lines);
        var baseline = Visible();
        Assert.True(baseline.Remove());
        baseline.Unload();
        Assert.Empty(recording.Problems);
        Assert.NotEmpty(recording.Routines);
        Assert.Contains(recording.Routines, line => line.StartsWith(Prefix + "visible: shown last", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AStopIsStillLoggedAsAProblem(bool ignored)
    {
        recording = new RecordingLog(lines);
        AuRaReceiver();
        if (ignored)
            scene.CustomizeWriteIgnored = true;
        else
            scene.CustomizeWriteAlsoChanges = 5;
        var baseline = Baseline();
        Assert.False(baseline.Spawn(Plan()));
        Assert.Contains(Prefix + $"STOP at identity: customize byte {(ignored ? 0 : 5)} did not read back as written; deleted, slot empty yes.",
            recording.Problems);
    }

    /// <summary>Updates until the phase is reached or the actor is gone; the number of updates run.</summary>
    private static int RunUntil(HumanActorBaseline baseline, HumanActorPhase phase, int limit = 600)
    {
        for (var i = 1; i <= limit; i++)
        {
            baseline.OnFrameworkUpdate();
            if (baseline.Phase == phase || baseline.LiveCount == 0)
                return i;
        }
        return limit;
    }

    private HumanActorBaseline Visible(bool testScale = false, HumanCustomizePlusPayload? profile = null)
    {
        var baseline = Baseline();
        Assert.True(baseline.Spawn(Plan(testScale, profile: profile)), string.Join(" | ", lines));
        RunUntil(baseline, HumanActorPhase.Visible);
        Assert.Null(baseline.Stop);
        Assert.Equal(HumanActorPhase.Visible, baseline.Phase);
        return baseline;
    }

    private int IndexOf(string call, int from = 0)
    {
        var index = scene.Calls.IndexOf(call, from);
        Assert.True(index >= 0, $"missing call: {call}");
        return index;
    }

    private int LastIndexOf(string call) => scene.Calls.LastIndexOf(call);

    [Fact]
    public void ACleanSpawnSplitsTheApplyConfirmsTwiceAndShowsLast()
    {
        var check = new FakeShowCheck();
        showCheck = check;
        var baseline = Baseline();
        Assert.True(baseline.Spawn(Plan()));
        // The collection, the mod and the assignment each on its own update.
        var counts = new List<int>();
        for (var i = 0; i < 100 && baseline.Phase != HumanActorPhase.Visible; i++)
        {
            baseline.OnFrameworkUpdate();
            counts.Add(scene.Calls.Count);
        }
        Assert.Equal(HumanActorPhase.Visible, baseline.Phase);
        int UpdateOf(string call) => counts.FindIndex(count => count > scene.Calls.IndexOf(call));
        Assert.True(UpdateOf("penumbra create") < UpdateOf("penumbra mod"));
        Assert.True(UpdateOf("penumbra mod") < UpdateOf("penumbra assign 200"));

        // W-3 and the Customize+ detach for every HV-5 spawn; no profile without the test scale.
        Assert.Contains($"world 200 {HumanActorW3.WorldId}", scene.Calls);
        Assert.True(IndexOf("customize+ setparent 200 -1") < IndexOf("penumbra create"));
        Assert.DoesNotContain("customize+ apply 200", scene.Calls);
        // The entry's package and manipulations, under HV-5's own names.
        Assert.Equal(Package().Paths.OrderBy(pair => pair.Key, StringComparer.Ordinal),
            penumbra.ModPaths!.OrderBy(pair => pair.Key, StringComparer.Ordinal));
        Assert.Equal(EntryMeta, penumbra.ModMeta);
        Assert.Equal("RSC HV-5", penumbra.ModTag);
        Assert.Equal("RSC HV-5", penumbra.CollectionName);

        // The entry's state, Equipment and Customization, locked, after the rebuild and while still hidden.
        var apply = Assert.Single(glamourer.Log, entry => entry.Call == "apply");
        Assert.Equal((200, Key, 0x0EUL), (apply.Index, apply.Key, apply.Flags));
        // The lock bit is added at the apply only: the entry keeps its stored flags.
        Assert.Equal(0x06UL, glamourerStage!.Entry!.Flags);
        Assert.Equal(EntryState, glamourer.LastPayload);
        Assert.True(LastIndexOf("draw on 200") < IndexOf("glamourer apply 200"));
        // Show last: alpha 1 once, after the apply and every confirmation.
        Assert.Single(scene.Calls, call => call == "alpha 200 1");
        Assert.True(IndexOf("glamourer apply 200") < IndexOf("alpha 200 1"));
        Assert.Equal("alpha 200 1", scene.Calls.Last(call => call.StartsWith("alpha 200", StringComparison.Ordinal)));
        var phaseOne = lines.FindIndex(line => line.StartsWith(Prefix + "Penumbra phase 1 confirmed: 2 of 2 required redirect(s) reported", StringComparison.Ordinal));
        var skeletonLine = lines.IndexOf(Prefix + "phase 1: the actor's base skeleton equals the entry's; the rest of the look is checked after " +
            "Glamourer; still alpha 0; Glamourer next.");
        var readback = lines.FindIndex(line => line.Contains("readback equal to the stored reference in every applied field (FileVersion, Equipment, " +
            "Customize; 1 field(s) the entry does not apply not compared)", StringComparison.Ordinal));
        var phaseTwo = lines.FindIndex(line => line.StartsWith(Prefix + "Penumbra phase 2 confirmed: 4 of 4 packaged path(s) resolved to the package", StringComparison.Ordinal));
        var shown = lines.FindIndex(line => line.StartsWith(Prefix + "visible: shown last", StringComparison.Ordinal) && line.EndsWith(
            "Skeleton matched on the actor; deformer resolved for its collection and equal to the player's, checked again before the show; " +
            "use of the deformer unproven (GAP-K4 open).",
            StringComparison.Ordinal));
        Assert.True(phaseOne >= 0 && phaseOne < skeletonLine && skeletonLine < readback && readback < phaseTwo && phaseTwo < shown,
            string.Join(" | ", lines));
        Assert.Equal(1, check.Begun);
    }

    [Fact]
    public void RemovalFollowsHv4sOrderAndRevertsWithTheEntrysFlags()
    {
        var baseline = Visible();
        var from = scene.Calls.Count;
        Assert.True(baseline.Remove());
        Assert.Equal(new[] { "alpha 200 0", "glamourer revert 200", "glamourer canunlock 200", "penumbra delete", "draw off 200", "delete 200" },
            scene.Calls.Skip(from).ToArray());
        Assert.Equal(0x06UL, glamourer.Log.Single(entry => entry.Call == "revert").Flags);
        Assert.Null(baseline.Stop);
        Assert.Empty(penumbra.Live);
    }

    private (string Name, ushort World) Identity => glamourer.IdentityAt(200)!.Value;

    /// <summary>The actor's index now holds another object that Glamourer resolves to the same identity (the same name).</summary>
    private void ReplaceWithTheSameName()
    {
        var name = scene.At(200).Name;
        scene.Replace(200);
        scene.At(200).Name = name;
    }

    private string[] CallsFromTheApply()
    {
        var from = glamourer.Log.FindIndex(entry => entry.Call == "apply");
        Assert.True(from >= 0, "no apply");
        return glamourer.Log.Skip(from).Select(entry => entry.Call).ToArray();
    }

    [Fact]
    public void AnEntryIsLockedWithTheSpawnsKeyConfirmedTwiceAndUnlockedByTheRevertAlone()
    {
        var baseline = Visible();
        var from = glamourer.Log.FindIndex(entry => entry.Call == "apply");
        Assert.Equal(new (string, uint, ulong)[]
        {
            ("apply", Key, 0x0EUL), ("getjson", Key, 0UL), ("canunlock", Key, 0UL), ("canunlock", 0u, 0UL),
        }, glamourer.Log.Skip(from).Select(entry => (entry.Call, entry.Key, entry.Flags)).ToArray());
        // Held under the spawn's key while visible.
        Assert.Equal(Key, glamourer.States[Identity].LockKey);
        Assert.Contains(lines, line => line.Contains("apply Success (flags 0x0E: the entry's 0x06 and Glamourer's cooperative lock under this spawn's key)",
            StringComparison.Ordinal) && line.Contains("lock confirmed;", StringComparison.Ordinal));
        var identity = Identity;

        var removed = glamourer.Log.Count;
        Assert.True(baseline.Remove());
        Assert.Null(baseline.Stop);
        // The cleanup is unchanged: the revert with the key and the stored flags, then the not-locked check; no separate unlock.
        Assert.Equal(new (string, uint, ulong)[] { ("revert", Key, 0x06UL), ("canunlock", 0u, 0UL) },
            glamourer.Log.Skip(removed).Select(entry => (entry.Call, entry.Key, entry.Flags)).ToArray());
        Assert.DoesNotContain(glamourer.Log.Skip(from), entry => entry.Call == "unlock");
        Assert.Equal(0u, glamourer.States[identity].LockKey);
        Assert.True(glamourer.States[identity].Reverted);
        Assert.Equal(HumanGlamourerState.Reverted, glamourerStage!.State);
        Assert.Equal(0, glamourerStage.CleanupFailures);
        // RSC does not log its per-spawn key (Glamourer's own diagnostic logging may).
        Assert.DoesNotContain(lines, line => line.Contains(Key.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal) ||
            line.Contains(Key.ToString("X", System.Globalization.CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("missing", new[] { "apply", "getjson", "canunlock", "revert", "canunlock" },
        "glamourer: the state is not locked after the readback; the state is applied and is not repaired")]
    [InlineData("another key at the readback", new[] { "apply", "getjson", "revert" },
        "glamourer: the readback answered InvalidKey; the state is uncertain")]
    [InlineData("another key after the readback", new[] { "apply", "getjson", "canunlock", "revert" },
        "glamourer: the lock check after the readback with this spawn's key reads not unlockable: the state is locked under another key; " +
        "the state is applied and is not repaired")]
    [InlineData("unanswered", new[] { "apply", "getjson", "canunlock", "revert", "canunlock" },
        "glamourer: the lock check after the readback with this spawn's key did not answer (InvalidOperationException); the state is applied")]
    public void AMissingOrForeignLockStopsHiddenAndIsNeverRepaired(string how, string[] calls, string stop)
    {
        switch (how)
        {
            case "missing":
                // Unlocked reads succeed under any key, so the appearance reads back equal: equality alone does not show the lock.
                glamourer.DuringGetJson = () => glamourer.States[Identity].LockKey = 0;
                break;
            case "another key at the readback":
                // As in Glamourer, a locked state is not read under any other key: the readback itself is refused.
                glamourer.DuringGetJson = () => glamourer.States[Identity].LockKey = Key + 7;
                break;
            case "another key after the readback":
                // A foreign lock appearing after a successful readback, inside the first lock read.
                glamourer.DuringCanUnlock = () => glamourer.States[Identity].LockKey = Key + 7;
                break;
            default:
                glamourer.DuringGetJson = () => glamourer.Throws.Add("canunlock");
                break;
        }
        var baseline = Baseline();
        Assert.True(baseline.Spawn(Plan()));
        RunUntil(baseline, HumanActorPhase.Visible);
        Assert.Equal(stop, baseline.Stop);
        Assert.DoesNotContain("alpha 200 1", scene.Calls);
        Assert.False(scene.Exists(200));
        // No polling and no repair: at most one readback and one lock read, then the existing cleanup (one revert with the key and 0x06).
        // Another key's lock refuses that revert (InvalidKey), so no lock check follows it.
        Assert.Equal(calls, CallsFromTheApply());
        var revert = glamourer.Log.Single(entry => entry.Call == "revert");
        Assert.Equal((Key, 0x06UL), (revert.Key, revert.Flags));
        if (how == "missing")
        {
            Assert.Equal(HumanGlamourerState.Reverted, glamourerStage!.State);
            Assert.Equal(0, glamourerStage.CleanupFailures);
        }
        else
        {
            // Another key's lock refuses RSC's revert (InvalidKey); an unanswered lock check leaves the cleanup unconfirmed. Never retried.
            Assert.Equal(HumanGlamourerState.Left, glamourerStage!.State);
            Assert.Equal(1, glamourerStage.CleanupFailures);
            Assert.Contains(lines, line => line == Prefix + "glamourer residue: an applied or uncertain state for this spawn's synthetic name may be left " +
                "in Glamourer's memory, possibly still locked under this spawn's key; its final state is unknown; CLEANUP FAILURE.");
        }
    }

    [Fact]
    public void AnOwnershipChangeInsideTheFinalProbePreventsTheApply()
    {
        // Armed for the probe just before the apply only (not the early or first-draw probe).
        var baseline = Baseline();
        Assert.True(baseline.Spawn(Plan()));
        RunUntil(baseline, HumanActorPhase.Dressing);
        Assert.Equal(HumanActorPhase.Dressing, baseline.Phase);
        Assert.DoesNotContain(glamourer.Log, entry => entry.Call == "apply");
        var name = scene.At(200).Name;
        var unlocks = glamourer.Log.Count(entry => entry.Call == "unlock");
        var from = scene.Calls.Count;
        glamourer.DuringUnlock = ReplaceWithTheSameName;
        baseline.OnFrameworkUpdate();
        // The probe answered NothingDone for the replacement's identity; nothing was applied or written after it.
        Assert.Equal(unlocks + 1, glamourer.Log.Count(entry => entry.Call == "unlock"));
        Assert.Equal("glamourer: its client-object slot no longer holds it (after the probe before the apply); no apply was made", baseline.Stop);
        Assert.Equal("glamourer unlock 200", scene.Calls.Skip(from).Single(call => call.Contains(" 200", StringComparison.Ordinal)));
        Assert.DoesNotContain(glamourer.Log, entry => entry.Call is "apply" or "getjson" or "canunlock" or "revert");
        Assert.Empty(glamourer.States);
        Assert.True(scene.Exists(200));
        Assert.Equal(name, scene.At(200).Name);
        Assert.Equal(1f, scene.At(200).Alpha);
        Assert.Equal(HumanGlamourerState.None, glamourerStage!.State);
        Assert.Equal(0, glamourerStage.CleanupFailures);
        Assert.Equal(1, baseline.Residue);
        Assert.Equal(0, baseline.LiveCount);
    }

    [Theory]
    [InlineData("revert", "glamourer revert 200",
        "glamourer cleanup: lock check not called after the revert: its client-object slot no longer holds it")]
    [InlineData("lock check", "glamourer canunlock 200", "ownership: its client-object slot no longer holds it")]
    public void AnOwnershipChangeInsideTheGlamourerCleanupLeavesTheReplacementUntouched(string during, string last, string stop)
    {
        // The object is replaced inside the cleanup's revert, or inside its final lock check.
        var baseline = Visible();
        var name = scene.At(200).Name;
        if (during == "revert")
            glamourer.DuringRevert = ReplaceWithTheSameName;
        else
            glamourer.DuringCanUnlock = ReplaceWithTheSameName;
        var from = scene.Calls.Count;
        var logged = glamourer.Log.Count;
        Assert.False(baseline.Remove());
        Assert.Equal(stop, baseline.Stop);
        var calls = scene.Calls.Skip(from).ToList();
        var at = calls.IndexOf(last);
        Assert.True(at >= 0, string.Join(" | ", calls));
        // Nothing after that call targets the object or its index: no Glamourer call, Penumbra detach, undraw or slot deletion.
        Assert.DoesNotContain(calls.Skip(at + 1), call => call.Contains(" 200", StringComparison.Ordinal));
        Assert.Equal(during == "revert" ? new[] { "revert" } : new[] { "revert", "canunlock" },
            glamourer.Log.Skip(logged).Select(entry => entry.Call).ToArray());
        // The collection is RSC's by its id and is still released.
        Assert.Contains("penumbra delete", calls.Skip(at + 1));
        // The replacement is intact, and the loss is reported honestly.
        Assert.True(scene.Exists(200));
        Assert.Equal(name, scene.At(200).Name);
        Assert.Equal(1f, scene.At(200).Alpha);
        Assert.Equal(1, baseline.Residue);
        Assert.Equal(0, baseline.LiveCount);
        Assert.Equal(0, baseline.UnconfirmedDeletions);
        Assert.DoesNotContain(lines, line => line.StartsWith(Prefix + "removed: deleted", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.StartsWith(Prefix + "STOP: the actor is no longer provably RSC's (during the Glamourer cleanup: ",
            StringComparison.Ordinal));
        if (during == "revert")
        {
            Assert.Equal(HumanGlamourerState.Left, glamourerStage!.State);
            Assert.Equal(1, glamourerStage.CleanupFailures);
        }
        else
        {
            // The revert and its lock check answered before the loss was seen: the state is reported reverted, the actor as residue.
            Assert.Equal(HumanGlamourerState.Reverted, glamourerStage!.State);
            Assert.Equal(0, glamourerStage.CleanupFailures);
        }
    }

    [Theory]
    [InlineData("apply", new[] { "apply" }, "glamourer: its client-object slot no longer holds it (after the apply); the state is uncertain and may be locked")]
    [InlineData("readback", new[] { "apply", "getjson" },
        "glamourer: its client-object slot no longer holds it (before the lock check after the readback); the state is applied and locked or unknown")]
    [InlineData("lock check", new[] { "apply", "getjson", "canunlock" },
        "glamourer: its client-object slot no longer holds it (before the lock check after the readback); the state is applied and locked or unknown")]
    public void AnOwnershipChangeInsideAProviderCallGetsNoFurtherGlamourerCall(string during, string[] calls, string stop)
    {
        // The replacement resolves to the same Glamourer identity, so the provider's answers alone would look right.
        switch (during)
        {
            case "apply":
                glamourer.DuringApply = ReplaceWithTheSameName;
                break;
            case "readback":
                glamourer.DuringGetJson = ReplaceWithTheSameName;
                break;
            default:
                glamourer.DuringCanUnlock = ReplaceWithTheSameName;
                break;
        }
        var baseline = Baseline();
        Assert.True(baseline.Spawn(Plan()));
        RunUntil(baseline, HumanActorPhase.Visible);
        Assert.Equal(stop, baseline.Stop);
        // Nothing after the call in which ownership changed: no lock check, no revert and no unlock on the replacement.
        Assert.Equal(calls, CallsFromTheApply());
        Assert.Equal(HumanGlamourerState.Left, glamourerStage!.State);
        Assert.Equal(1, glamourerStage.CleanupFailures);
        Assert.Equal(1, baseline.Residue);
        Assert.Contains(lines, line => line.Contains("possibly still locked under this spawn's key; its final state is unknown; CLEANUP FAILURE.",
            StringComparison.Ordinal));
    }

    [Fact]
    public void TheLockIsConfirmedAgainAfterTheRereadWithNothingLockedOrUnlockedAgain()
    {
        var check = new FakeShowCheck();
        showCheck = check;
        var baseline = Visible();
        var from = glamourer.Log.Count;
        drawObject = 0x7100;
        baseline.OnFrameworkUpdate();
        Assert.Equal(HumanActorPhase.Reconfirming, baseline.Phase);
        RunUntil(baseline, HumanActorPhase.Visible);
        Assert.Null(baseline.Stop);
        Assert.Equal(new (string, uint)[] { ("getjson", Key), ("canunlock", Key), ("canunlock", 0u) },
            glamourer.Log.Skip(from).Select(entry => (entry.Call, entry.Key)).ToArray());
        Assert.Equal(Key, glamourer.States[Identity].LockKey);
        Assert.Contains(lines, line => line.StartsWith(Prefix + "glamourer: read back again after the redraw (no apply)", StringComparison.Ordinal) &&
            line.Contains("still locked under this spawn's key;", StringComparison.Ordinal));
        // Protocol 8: the scoped weapon read-back follows the reread too (this entry's reference has no Equipment.Weapon).
        Assert.Contains(Prefix + "glamourer: weapon read back again (Equipment.Weapon only): the reference has no Equipment.Weapon, " +
            "the readback has no Equipment.Weapon.", lines);
    }

    [Theory]
    [InlineData("missing", "reconfirm glamourer: the state is not locked after the reread; the state is applied and is not repaired")]
    [InlineData("ownership", "reconfirm glamourer: its client-object slot no longer holds it (before the lock check after the reread); " +
        "the state is applied and locked or unknown")]
    public void AMissingLockOrAnOwnershipChangeAtTheRereadNeverShowsTheActorAgain(string how, string stop)
    {
        var check = new FakeShowCheck();
        showCheck = check;
        var baseline = Visible();
        drawObject = 0x7100;
        baseline.OnFrameworkUpdate();
        Assert.Equal(HumanActorPhase.Reconfirming, baseline.Phase);
        var hidden = scene.Calls.Count;
        var from = glamourer.Log.Count;
        if (how == "missing")
            glamourer.States[Identity].LockKey = 0;
        else
            glamourer.DuringGetJson = ReplaceWithTheSameName;
        RunUntil(baseline, HumanActorPhase.Visible, 1000);
        Assert.Equal(stop, baseline.Stop);
        Assert.DoesNotContain("alpha 200 1", scene.Calls.Skip(hidden));
        Assert.Equal(1, Shows());
        if (how == "missing")
        {
            // Not repaired and not polled: one lock read, then the existing cleanup.
            Assert.Equal(new[] { "getjson", "canunlock", "revert", "canunlock" }, glamourer.Log.Skip(from).Select(entry => entry.Call).ToArray());
            Assert.Equal(0x06UL, glamourer.Log.Single(entry => entry.Call == "revert").Flags);
            Assert.Equal(HumanGlamourerState.Reverted, glamourerStage!.State);
            Assert.False(scene.Exists(200));
        }
        else
        {
            Assert.Equal(new[] { "getjson" }, glamourer.Log.Skip(from).Select(entry => entry.Call).ToArray());
            Assert.Equal(HumanGlamourerState.Left, glamourerStage!.State);
            Assert.Equal(1, glamourerStage.CleanupFailures);
        }
        Assert.Equal(1, glamourer.Log.Count(entry => entry.Call == "apply"));
    }

    // ---------- The whole customization from the entry, and the collection before the first draw ----------

    /// <summary>A synthetic Au Ra / Raen / female receiver (race 6, clan 11, gender 1, body 1), with other bytes of its own.</summary>
    private static readonly byte[] AuRaRaenFemale = [6, 1, 1, 50, 11, 2, 7, 0, 3, 4, .. new byte[14], 2, 50];

    private const string HyurMidlanderMale = "race 1 clan 1 gender 0 body 1";
    private const string AuRaRaenFemaleBytes = "race 6 clan 11 gender 1 body 1";

    /// <summary>The actor's identity bytes as the fake holds them, in the log's form.</summary>
    private string ActorIdentity()
    {
        var customize = scene.At(200).Customize!;
        return $"race {customize[0]} clan {customize[4]} gender {customize[1]} body {customize[2]}";
    }

    /// <summary>
    /// The receiver is the Au Ra; the default plan is the saved Hyur / Midlander / male. The skeleton reads model the
    /// game: the entry's skeleton is seen only on an actor whose identity is the entry's.
    /// </summary>
    private void AuRaReceiver(string identity = HyurMidlanderMale)
    {
        scene.Player.Customize = (byte[])AuRaRaenFemale.Clone();
        baseSkeleton = _ => scene.Exists(200) && ActorIdentity() == identity ? null : "the base skeleton is another race's";
        skeleton = baseSkeleton;
    }

    /// <summary>The 26 bytes the entry's export carries for <paramref name="look"/>, with byte 7's bits 0x7F the receiver's (P7-a).</summary>
    private static byte[] Expected(byte[] look, byte[] receiver)
    {
        var bytes = (byte[])look.Clone();
        bytes[7] = (byte)((look[7] & 0x80) | (receiver[7] & 0x7F));
        return bytes;
    }

    [Fact]
    public void AMatchingReceiverWritesNoIdentity()
    {
        // The existing matching-character regression: the copies already carry every byte of the entry's export.
        var baseline = Visible();
        Assert.DoesNotContain(scene.Calls, call => call.StartsWith("customize ", StringComparison.Ordinal));
        Assert.Contains(Prefix + $"customization: the copies already carry every byte ({HyurMidlanderMale}); nothing written; " +
            "byte 7's unexported bits: policy P7-a.", lines);
        Assert.Contains(Prefix + "match: the actor's race, clan, gender and body type are the entry's.", lines);
        Assert.Null(baseline.Stop);
    }

    [Fact]
    public void AMatchingIdentityWithADifferentLookStillWritesTheWholeArray()
    {
        var look = CustomizeReferences.TestPlayer();
        look[5] = 3;
        look[22] = 4;
        var reference = CustomizeReferences.For(look);
        glamourer.StateJson = reference;
        var baseline = Baseline();
        Assert.True(baseline.Spawn(Plan(reference: reference)), string.Join(" | ", lines));
        Assert.Single(scene.Calls, call => call == "customize 200");
        Assert.Equal(look, scene.At(200).Customize);
        RunUntil(baseline, HumanActorPhase.Visible);
        Assert.Null(baseline.Stop);
        Assert.Equal(CustomizeReferences.TestPlayer(), scene.Player.Customize);
    }

    [Fact]
    public void AnAuRaRaenFemaleReceiverInitializesTheSavedHyurMidlanderMaleHiddenBeforeAnyDrawAndShowsIt()
    {
        AuRaReceiver();
        var baseline = Baseline();
        Assert.True(baseline.Spawn(Plan()), string.Join(" | ", lines));

        // 1. Created hidden; 2. all 26 bytes after the copies, before the world, the placement, any draw and any provider call.
        var written = IndexOf("customize 200");
        Assert.True(IndexOf("alpha 200 0") < IndexOf("copy 200<-0"));
        Assert.True(IndexOf("copy 200<-200") < written);
        Assert.True(written < IndexOf($"world 200 {HumanActorW3.WorldId}"));
        Assert.True(written < IndexOf("place 200"));
        Assert.DoesNotContain(scene.Calls.Take(written), call => call.StartsWith("draw on", StringComparison.Ordinal) ||
            call.StartsWith("penumbra", StringComparison.Ordinal) || call.StartsWith("glamourer", StringComparison.Ordinal) ||
            call.StartsWith("customize+", StringComparison.Ordinal));
        Assert.Single(scene.Calls, call => call.StartsWith("customize ", StringComparison.Ordinal));
        // The saved look, whole: no byte the copies left survives except byte 7's unexported bits (P7-a).
        Assert.Equal(Expected(CustomizeReferences.TestPlayer(), AuRaRaenFemale), scene.At(200).Customize);
        Assert.Contains(lines, line => line.StartsWith(Prefix + "after the copies: ", StringComparison.Ordinal) &&
            line.EndsWith($"; player {AuRaRaenFemaleBytes}, actor {AuRaRaenFemaleBytes}, entry {HyurMidlanderMale}.", StringComparison.Ordinal));
        Assert.Contains(Prefix + $"customization: all 26 bytes written to the hidden, undrawn actor and read back (25 bytes and byte 7's Highlights bit from the entry's export) " +
            $"({AuRaRaenFemaleBytes} after the copies; {HyurMidlanderMale} now); byte 7's unexported bits: policy P7-a, the receiver's own kept, " +
            "not the saved look's; the player was only read.", lines);
        Assert.Equal(HumanActorPhase.AssigningBeforeDraw, baseline.Phase);

        // 3.–5. The collection before the first draw, the rebuild, phase 1 on the entry's skeleton, Glamourer, phase 2, the show last.
        RunUntil(baseline, HumanActorPhase.Visible);
        Assert.Null(baseline.Stop);
        Assert.Equal(HumanActorPhase.Visible, baseline.Phase);
        Assert.True(written < IndexOf("penumbra assign 200"));
        Assert.True(IndexOf("penumbra assign 200") < IndexOf("draw on 200"));
        Assert.True(IndexOf("glamourer apply 200") < IndexOf("alpha 200 1"));
        Assert.Single(scene.Calls, call => call == "alpha 200 1");
        Assert.Equal(HyurMidlanderMale, ActorIdentity());
        // Player isolation: the receiver was only read.
        Assert.Equal(AuRaRaenFemale, scene.Player.Customize);
        Assert.DoesNotContain(scene.Calls, call => call.StartsWith("customize 0", StringComparison.Ordinal) || call == "alpha 0 0" ||
            call.StartsWith("world 0", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(1, 1, 0)]
    [InlineData(1, 1, 1)]
    [InlineData(1, 2, 0)]
    [InlineData(1, 2, 1)]
    [InlineData(2, 3, 0)]
    [InlineData(2, 3, 1)]
    [InlineData(2, 4, 0)]
    [InlineData(2, 4, 1)]
    [InlineData(3, 5, 0)]
    [InlineData(3, 5, 1)]
    [InlineData(3, 6, 0)]
    [InlineData(3, 6, 1)]
    [InlineData(4, 7, 0)]
    [InlineData(4, 7, 1)]
    [InlineData(4, 8, 0)]
    [InlineData(4, 8, 1)]
    [InlineData(5, 9, 0)]
    [InlineData(5, 9, 1)]
    [InlineData(5, 10, 0)]
    [InlineData(5, 10, 1)]
    [InlineData(6, 11, 0)]
    [InlineData(6, 11, 1)]
    [InlineData(6, 12, 0)]
    [InlineData(6, 12, 1)]
    [InlineData(7, 13, 0)]
    [InlineData(7, 13, 1)]
    [InlineData(7, 14, 0)]
    [InlineData(7, 14, 1)]
    [InlineData(8, 15, 0)]
    [InlineData(8, 15, 1)]
    [InlineData(8, 16, 0)]
    [InlineData(8, 16, 1)]
    public void EveryAcceptedIdentityIsInitializedWholeHiddenAndFirstDrawnUnderItsCollection(byte race, byte tribe, byte sex)
    {
        // Synthetic only: every (race, clan, gender) AppearanceRaceCodes accepts, received by the Au Ra Raen female.
        AuRaReceiver(FormattableString.Invariant($"race {race} clan {tribe} gender {sex} body 1"));
        var look = CustomizeReferences.Identity(race, tribe, sex);
        var reference = CustomizeReferences.For(look);
        glamourer.StateJson = reference;
        var assignedAtDraw = new List<Guid?>();
        scene.DuringDraw = obj => assignedAtDraw.Add(obj.GlobalIndex == 200 ? penumbra.AssignedTo(200) : null);
        var baseline = Baseline();
        Assert.True(baseline.Spawn(Plan(race: race, tribe: tribe, sex: sex, reference: reference)), string.Join(" | ", lines));
        Assert.Equal(Expected(look, AuRaRaenFemale), scene.At(200).Customize);
        RunUntil(baseline, HumanActorPhase.Visible);
        Assert.Null(baseline.Stop);
        Assert.Equal(HumanActorPhase.Visible, baseline.Phase);
        // Written hidden before any provider call; assigned before the first draw; every draw under the collection.
        Assert.True(IndexOf("customize 200") < IndexOf("penumbra parent 200 -1"));
        Assert.True(IndexOf("penumbra assign 200") < IndexOf("draw on 200"));
        Assert.Equal(2, assignedAtDraw.Count);
        Assert.All(assignedAtDraw, id => Assert.NotNull(id));
        Assert.Single(scene.Calls, call => call == "penumbra create");
        Assert.Equal(Expected(look, AuRaRaenFemale), scene.At(200).Customize);
        Assert.Equal(AuRaRaenFemale, scene.Player.Customize);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnInitializationThatDoesNotReadBackExactlyStopsHiddenBeforeAnyDraw(bool ignored)
    {
        AuRaReceiver();
        if (ignored)
            scene.CustomizeWriteIgnored = true;
        else
            scene.CustomizeWriteAlsoChanges = 5;
        var baseline = Baseline();
        Assert.False(baseline.Spawn(Plan()));
        Assert.Equal($"identity: customize byte {(ignored ? 0 : 5)} did not read back as written", baseline.Stop);
        Assert.False(scene.Exists(200));
        Assert.Contains("delete 200", scene.Calls);
        Assert.DoesNotContain(scene.Calls, call => call.StartsWith("draw on", StringComparison.Ordinal) || call == "alpha 200 1" ||
            call.StartsWith("penumbra", StringComparison.Ordinal) || call.StartsWith("glamourer", StringComparison.Ordinal) ||
            call.StartsWith("customize+", StringComparison.Ordinal) || call.StartsWith("world", StringComparison.Ordinal) ||
            call.StartsWith("place", StringComparison.Ordinal));
        Assert.Contains(Prefix + $"STOP at identity: customize byte {(ignored ? 0 : 5)} did not read back as written; deleted, slot empty yes.", lines);
        // Latched: nothing is retried until unload.
        Assert.False(baseline.Spawn(Plan()));
        Assert.Single(scene.Calls, call => call == "create");
    }

    [Fact]
    public void TheUnexportedHighlightBitsFollowPolicyP7aAndOnlyThePolicyIsLogged()
    {
        // The receiver's byte 7 carries bits 0x7F the export does not (0x5B) and its own Highlights bit (0x80).
        var receiver = (byte[])AuRaRaenFemale.Clone();
        receiver[7] = 0xDB;
        scene.Player.Customize = receiver;
        baseSkeleton = _ => scene.Exists(200) && ActorIdentity() == HyurMidlanderMale ? null : "the base skeleton is another race's";
        skeleton = baseSkeleton;
        var baseline = Baseline();
        Assert.True(baseline.Spawn(Plan()), string.Join(" | ", lines));
        // The entry's Highlights bit (0) and the receiver's own bits 0x7F: the receiver's data, not the saved look's.
        Assert.Equal(0x5B, scene.At(200).Customize![7]);
        RunUntil(baseline, HumanActorPhase.Visible);
        Assert.Null(baseline.Stop);
        Assert.Contains(lines, line => line.Contains("byte 7's unexported bits: policy P7-a, the receiver's own kept, not the saved look's", StringComparison.Ordinal));
        // Only the policy is logged: never the bits themselves, in any form.
        // The dedicated customization (P7-a) messages only. Other lines may say "customization"
        // (the Glamourer weapon scope does) and hold words such as "readback" that contain "db".
        var stated = lines.Where(line => line.StartsWith(Prefix + "customization: ", StringComparison.Ordinal) ||
            line.Contains("byte 7", StringComparison.Ordinal) || line.Contains("P7-a", StringComparison.Ordinal)).ToList();
        var written = Assert.Single(stated);
        Assert.StartsWith(Prefix + "customization: all 26 bytes written", written, StringComparison.Ordinal);
        Assert.DoesNotContain(stated, line => line.Contains("91", StringComparison.Ordinal) || line.Contains("219", StringComparison.Ordinal) ||
            line.Contains("5B", StringComparison.OrdinalIgnoreCase) || line.Contains("DB", StringComparison.OrdinalIgnoreCase));
        // Nowhere in the log as a hexadecimal byte either.
        Assert.DoesNotContain(lines, line => line.Contains("0x5B", StringComparison.OrdinalIgnoreCase) || line.Contains("0xDB", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ThePlanPathAssignsTheCollectionBeforeTheFirstDraw()
    {
        AuRaReceiver();
        var assignedAtFirstDraw = (Guid?)null;
        var draws = 0;
        scene.DuringDraw = obj =>
        {
            if (obj.GlobalIndex == 200 && draws++ == 0)
                assignedAtFirstDraw = penumbra.AssignedTo(200);
        };
        var baseline = Baseline();
        Assert.True(baseline.Spawn(Plan()));
        RunUntil(baseline, HumanActorPhase.Visible);
        Assert.Null(baseline.Stop);
        // The customization, then the parent, the probes, the collection, the mod and the assignment, then the first draw.
        var order = new[]
        {
            "customize 200", "penumbra parent 200 -1", "customize+ setparent 200 -1", "glamourer unlock 200", "penumbra create",
            "penumbra mod", "penumbra assign 200", "draw on 200",
        }.Select(call => IndexOf(call)).ToArray();
        Assert.Equal(order.Order().ToArray(), order);
        Assert.NotNull(assignedAtFirstDraw);
        Assert.Equal(penumbra.Created.Single(), assignedAtFirstDraw);
        var assigned = lines.IndexOf(Prefix + "assigned before the first draw: the hidden actor has never been drawn; its first draw object is " +
            "built under the collection.");
        var ready = lines.FindIndex(line => line.StartsWith(Prefix + "ready to draw after ", StringComparison.Ordinal) &&
            line.EndsWith("draw requested at alpha 0, under the assigned collection.", StringComparison.Ordinal));
        Assert.True(assigned >= 0 && assigned < ready, string.Join(" | ", lines));
        Assert.Contains(lines, line => line.EndsWith("player's collection unchanged; the actor is undrawn; drawing under it.", StringComparison.Ordinal));
    }

    [Fact]
    public void ThePlanPathDoesNotApplyPenumbraAgainAtTheFirstModel()
    {
        var keys = 0;
        var baseline = Baseline();
        glamourerStage!.KeySource = () =>
        {
            keys++;
            return Key;
        };
        Assert.True(baseline.Spawn(Plan()));
        RunUntil(baseline, HumanActorPhase.Visible);
        Assert.Null(baseline.Stop);
        // The explicit already-assigned path: one apply, one collection, one assignment, one key.
        Assert.Single(scene.Calls, call => call == "penumbra create");
        Assert.Single(scene.Calls, call => call == "penumbra assign 200");
        Assert.DoesNotContain(lines, line => line.Contains("already held", StringComparison.Ordinal));
        Assert.Equal(1, keys);
        // The early probe, then the probe after the first draw, both with the spawn's key; the rebuild follows it.
        var probes = glamourer.Log.Where(entry => entry.Call == "unlock").ToList();
        Assert.True(probes.Count >= 2);
        Assert.All(probes, probe => Assert.Equal((200, Key), (probe.Index, probe.Key)));
        var firstDraw = lines.IndexOf(Prefix + "first draw: built under the assigned collection with the initialized customization; no Glamourer " +
            "state appeared (the spawn's key and plugin generation); all 26 bytes read back; rebuilding under the same collection.");
        Assert.True(firstDraw >= 0, string.Join(" | ", lines));
        Assert.True(IndexOf("draw on 200") < IndexOf("draw off 200"));
        Assert.True(IndexOf("draw off 200") < LastIndexOf("draw on 200"));
    }

    [Fact]
    public void APenumbraRefusalBeforeTheFirstDrawStopsHiddenWithNoDrawRequested()
    {
        penumbra.AssignAnswer = HumanAssignmentResult.Failed;
        var baseline = Baseline();
        Assert.True(baseline.Spawn(Plan()));
        RunUntil(baseline, HumanActorPhase.Visible);
        Assert.StartsWith("penumbra: the assignment failed", baseline.Stop, StringComparison.Ordinal);
        Assert.DoesNotContain(scene.Calls, call => call.StartsWith("draw on", StringComparison.Ordinal) || call == "alpha 200 1");
        Assert.False(scene.Exists(200));
        Assert.Empty(penumbra.Live);
    }

    [Fact]
    public void ACollectionNoLongerEffectiveJustBeforeTheFirstDrawStopsHiddenAndReleases()
    {
        var baseline = Baseline();
        Assert.True(baseline.Spawn(Plan()));
        RunUntil(baseline, HumanActorPhase.WaitingForReady);
        Assert.Equal(HumanActorPhase.WaitingForReady, baseline.Phase);
        Assert.DoesNotContain(scene.Calls, call => call.StartsWith("draw on", StringComparison.Ordinal));
        // Penumbra would now identify the actor by a cutscene parent: the collection no longer resolves for it alone.
        penumbra.Parents[200] = 0;
        RunUntil(baseline, HumanActorPhase.Visible);
        Assert.Equal("first draw: the actor's Penumbra parent is no longer -1", baseline.Stop);
        Assert.DoesNotContain(scene.Calls, call => call.StartsWith("draw on", StringComparison.Ordinal) || call == "alpha 200 1");
        Assert.False(scene.Exists(200));
        Assert.Empty(penumbra.Live);
    }

    [Fact]
    public void AnActorDrawnBeforeItsCollectionStopsHidden()
    {
        var baseline = Baseline();
        Assert.True(baseline.Spawn(Plan()));
        // Something other than RSC draws the hidden actor before its collection exists.
        scene.At(200).DrawEnabled = true;
        baseline.OnFrameworkUpdate();
        Assert.Equal("first draw: the actor was drawn before its collection was assigned", baseline.Stop);
        Assert.DoesNotContain(scene.Calls, call => call.StartsWith("penumbra create", StringComparison.Ordinal) || call == "alpha 200 1");
        Assert.False(scene.Exists(200));
    }

    [Fact]
    public void AnActorReplacedDuringTheCollectionQueryBeforeTheFirstDrawIsLostAndTheReplacementUntouched()
    {
        // The query before the first draw calls Penumbra; the slot changes hands inside it.
        var baseline = Baseline();
        Assert.True(baseline.Spawn(Plan()));
        RunUntil(baseline, HumanActorPhase.WaitingForReady);
        Assert.Equal(HumanActorPhase.WaitingForReady, baseline.Phase);
        var replaced = -1;
        penumbra.DuringCollectionQuery = () =>
        {
            scene.Replace(200);
            replaced = scene.Calls.Count;
        };
        RunUntil(baseline, HumanActorPhase.Visible);
        Assert.True(replaced >= 0);
        Assert.StartsWith("ownership: before the first draw: ", baseline.Stop, StringComparison.Ordinal);
        Assert.Equal(0, baseline.LiveCount);
        // The existing loss path: the replacement is never drawn, hidden, undrawn, written or deleted.
        Assert.DoesNotContain(scene.Calls.Skip(replaced), call => call.EndsWith(" 200", StringComparison.Ordinal) &&
            (call.StartsWith("draw ", StringComparison.Ordinal) || call.StartsWith("alpha ", StringComparison.Ordinal) ||
             call.StartsWith("delete ", StringComparison.Ordinal) || call.StartsWith("customize ", StringComparison.Ordinal)));
        Assert.DoesNotContain(scene.Calls, call => call.StartsWith("draw on", StringComparison.Ordinal));
        Assert.True(scene.Exists(200));
        Assert.Equal("Someone Else", scene.At(200).Name);
        Assert.False(scene.At(200).DrawEnabled);
        Assert.Equal(1f, scene.At(200).Alpha);
        Assert.Contains(lines, line => line.StartsWith(Prefix + "STOP: the actor is no longer provably RSC's (", StringComparison.Ordinal));
        // Customize+: the detach only; nothing is restored through the reused index.
        Assert.Single(scene.Calls, call => call.StartsWith("customize+ setparent 200", StringComparison.Ordinal));
    }

    [Fact]
    public void ACustomizationChangedDuringTheCollectionQueryStopsHiddenWithNoDraw()
    {
        // The facts are read again after the Penumbra query, so a change made inside it is seen before the draw.
        var baseline = Baseline();
        Assert.True(baseline.Spawn(Plan()));
        RunUntil(baseline, HumanActorPhase.WaitingForReady);
        penumbra.DuringCollectionQuery = () => scene.At(200).Customize![5]++;
        RunUntil(baseline, HumanActorPhase.Visible);
        Assert.Equal("first draw: customize byte 5 changed before the first draw", baseline.Stop);
        Assert.DoesNotContain(scene.Calls, call => call.StartsWith("draw on", StringComparison.Ordinal) || call == "alpha 200 1");
        Assert.False(scene.Exists(200));
    }

    [Fact]
    public void AReplacementWithTheSameCustomizationDuringTheFirstDrawProbeIsLostAndNotRebuilt()
    {
        // The probe after the first draw calls Glamourer; the slot changes hands inside it, to an object carrying
        // the same 26 bytes, so only ownership tells them apart.
        var baseline = Baseline();
        Assert.True(baseline.Spawn(Plan()));
        RunUntil(baseline, HumanActorPhase.WaitingForModel);
        Assert.Equal(HumanActorPhase.WaitingForModel, baseline.Phase);
        var replaced = -1;
        glamourer.DuringUnlock = () =>
        {
            var same = (byte[])scene.At(200).Customize!.Clone();
            scene.Replace(200);
            scene.At(200).Customize = same;
            scene.At(200).DrawEnabled = true;
            replaced = scene.Calls.Count;
        };
        RunUntil(baseline, HumanActorPhase.Visible);
        Assert.True(replaced >= 0);
        Assert.StartsWith("ownership: after the first-draw probe: ", baseline.Stop, StringComparison.Ordinal);
        Assert.Equal(0, baseline.LiveCount);
        // No rebuild and no apply: the replacement is never undrawn, hidden, shown or deleted.
        Assert.DoesNotContain(scene.Calls.Skip(replaced), call => call.EndsWith(" 200", StringComparison.Ordinal) &&
            (call.StartsWith("draw ", StringComparison.Ordinal) || call.StartsWith("alpha ", StringComparison.Ordinal) ||
             call.StartsWith("delete ", StringComparison.Ordinal) || call.StartsWith("customize ", StringComparison.Ordinal)));
        Assert.DoesNotContain(scene.Calls, call => call == "draw off 200");
        Assert.DoesNotContain(glamourer.Log, entry => entry.Call == "apply");
        Assert.DoesNotContain(lines, line => line.Contains("rebuilding under the same collection", StringComparison.Ordinal));
        Assert.True(scene.Exists(200));
        Assert.Equal("Someone Else", scene.At(200).Name);
        Assert.True(scene.At(200).DrawEnabled);
        Assert.Equal(1f, scene.At(200).Alpha);
        Assert.Single(scene.Calls, call => call.StartsWith("customize+ setparent 200", StringComparison.Ordinal));
    }

    [Fact]
    public void ThePathWithoutAPlanKeepsItsDrawOrder()
    {
        // HV-4's sequence: drawn first, then the Penumbra apply after the first draw, then the rebuild.
        var baseline = Baseline();
        Assert.True(baseline.Spawn(), string.Join(" | ", lines));
        Assert.Equal(HumanActorPhase.WaitingForReady, baseline.Phase);
        RunUntil(baseline, HumanActorPhase.Visible);
        Assert.Null(baseline.Stop);
        Assert.True(IndexOf("draw on 200") < IndexOf("penumbra parent 200 -1"));
        Assert.True(IndexOf("draw on 200") < IndexOf("penumbra create"));
        Assert.DoesNotContain(scene.Calls, call => call.StartsWith("customize ", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, line => line.Contains("before the first draw", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.EndsWith("player's collection unchanged; undrawing to rebuild under it.", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("state")]
    [InlineData("byte")]
    [InlineData("generation")]
    public void AGlamourerStateAByteChangeOrAPluginChangeAtTheFirstDrawStopsHidden(string how)
    {
        var draws = 0;
        scene.DuringDraw = obj =>
        {
            if (obj.GlobalIndex != 200 || draws++ != 0)
                return;
            switch (how)
            {
                case "state":
                    glamourer.States[glamourer.IdentityAt(200)!.Value] = new FakeHumanActorGlamourer.State(0);
                    break;
                case "byte":
                    obj.Customize![5]++;
                    break;
                default:
                    glamourer.Generation++;
                    break;
            }
        };
        var baseline = Baseline();
        Assert.True(baseline.Spawn(Plan()));
        RunUntil(baseline, HumanActorPhase.Visible);
        Assert.Equal(how switch
        {
            "state" => "glamourer: a Glamourer state already exists for the actor (after the first draw); not touched",
            "byte" => "first draw: customize byte 5 changed during the first draw",
            _ => "glamourer: a plugin loaded or unloaded since the gate",
        }, baseline.Stop);
        // Stopped hidden on the first draw object: no rebuild, no apply, never shown.
        Assert.Single(scene.Calls, call => call == "draw on 200");
        Assert.Single(scene.Calls, call => call == "draw off 200");
        Assert.True(IndexOf("draw off 200") < IndexOf("delete 200"));
        Assert.DoesNotContain(glamourer.Log, entry => entry.Call == "apply");
        Assert.DoesNotContain("alpha 200 1", scene.Calls);
        Assert.False(scene.Exists(200));
        Assert.Empty(penumbra.Live);
    }

    [Theory]
    [InlineData("lost receipt")]
    [InlineData("mod refused")]
    [InlineData("assignment refused")]
    [InlineData("not effective")]
    public void APartialPenumbraFailureBeforeTheFirstDrawCleansUpWithNoDraw(string how)
    {
        switch (how)
        {
            case "lost receipt":
                penumbra.CreateWithoutAnswer = true;
                break;
            case "mod refused":
                penumbra.ModAnswer = false;
                break;
            case "assignment refused":
                penumbra.AssignAnswer = HumanAssignmentResult.Refused;
                break;
            default:
                penumbra.AssignmentReachesPlayer = true;
                break;
        }
        var baseline = Baseline();
        Assert.True(baseline.Spawn(Plan()));
        RunUntil(baseline, HumanActorPhase.Visible);
        Assert.StartsWith(how switch
        {
            "lost receipt" => "penumbra: no temporary collection id came back",
            "mod refused" => "penumbra: the temporary mod was refused",
            "assignment refused" => "penumbra: the assignment was refused",
            _ => "penumbra: the player's collection changed with the assignment",
        }, baseline.Stop, StringComparison.Ordinal);
        // Never drawn, never shown, deleted; the Customize+ parent is never restored.
        Assert.DoesNotContain(scene.Calls, call => call.StartsWith("draw on", StringComparison.Ordinal) || call == "alpha 200 1");
        Assert.False(scene.Exists(200));
        Assert.Single(scene.Calls, call => call.StartsWith("customize+ setparent 200", StringComparison.Ordinal));
        if (how == "lost receipt")
        {
            // The existing lost-receipt limitation: a collection made without its id cannot be named, so it is not
            // removed and no clean release is claimed for it.
            Assert.Single(penumbra.Live);
            Assert.DoesNotContain(scene.Calls, call => call == "penumbra delete");
        }
        else
        {
            // Confirmed: the collection RSC holds by its id is deleted.
            Assert.Contains("penumbra delete", scene.Calls);
            Assert.Empty(penumbra.Live);
        }
    }

    [Fact]
    public void AGameThatKeepsTheReceiversSkeletonStopsAtPhaseOneHiddenAndCleansUp()
    {
        // The initialization reads back but the draw is still the receiver's race: phase 1's skeleton never matches.
        AuRaReceiver();
        baseSkeleton = _ => "the base skeleton is another race's";
        var baseline = Baseline();
        Assert.True(baseline.Spawn(Plan()));
        RunUntil(baseline, HumanActorPhase.Visible);
        Assert.StartsWith("skeleton: ", baseline.Stop, StringComparison.Ordinal);
        Assert.False(scene.Exists(200));
        Assert.DoesNotContain("alpha 200 1", scene.Calls);
        Assert.DoesNotContain(glamourer.Log, entry => entry.Call == "apply");
        Assert.Empty(penumbra.Live);
        Assert.Equal(AuRaRaenFemale, scene.Player.Customize);
    }

    [Fact]
    public void ACrossRaceActorRemovedWhileHiddenFollowsTheCleanupOrder()
    {
        AuRaReceiver();
        var baseline = Baseline();
        Assert.True(baseline.Spawn(Plan()));
        RunUntil(baseline, HumanActorPhase.Settling);
        Assert.Equal(HumanActorPhase.Settling, baseline.Phase);
        var from = scene.Calls.Count;
        Assert.True(baseline.Remove());
        Assert.Equal(new[] { "alpha 200 0", "glamourer revert 200", "glamourer canunlock 200", "penumbra delete", "draw off 200", "delete 200" },
            scene.Calls.Skip(from).ToArray());
        Assert.DoesNotContain("alpha 200 1", scene.Calls);
        Assert.Null(baseline.Stop);
        Assert.False(scene.Exists(200));
        Assert.Empty(penumbra.Live);
        Assert.Equal(AuRaRaenFemale, scene.Player.Customize);
    }

    [Fact]
    public void AnIdentityChangedBeforeTheShowStopsHidden()
    {
        // Glamourer applies the race together with the clan; an identity that is no longer the entry's is never shown.
        AuRaReceiver();
        skeleton = baseSkeleton = _ => null;
        var baseline = Baseline();
        Assert.True(baseline.Spawn(Plan()));
        RunUntil(baseline, HumanActorPhase.Settling);
        scene.At(200).Customize![0] = 6;
        RunUntil(baseline, HumanActorPhase.Visible);
        Assert.Equal($"identity: the actor's race is not the entry's (the actor race 6 clan 1 gender 0 body 1; entry {HyurMidlanderMale})", baseline.Stop);
        Assert.DoesNotContain("alpha 200 1", scene.Calls);
        Assert.False(scene.Exists(200));
    }

    [Theory]
    [InlineData(9, 17, 0, 1)]
    [InlineData(1, 3, 0, 1)]
    [InlineData(1, 1, 2, 1)]
    [InlineData(1, 1, 0, 3)]
    [InlineData(0, 0, 0, 0)]
    public void AnEntryIdentityThatIsNotPlayableIsRefusedBeforeCreationWithoutAStop(byte race, byte tribe, byte sex, byte body)
    {
        var baseline = Baseline();
        Assert.False(baseline.Spawn(Plan(race: race, tribe: tribe, sex: sex, body: body)));
        Assert.Null(baseline.Stop);
        Assert.DoesNotContain("create", scene.Calls);
        Assert.DoesNotContain(scene.Calls, call => call.StartsWith("glamourer", StringComparison.Ordinal));
        var why = $"the entry's identity (race {race} clan {tribe} gender {sex} body {body}) is not a playable race, clan, gender and adult body type";
        Assert.Contains(Prefix + "refused: " + why + ".", lines);
        Assert.Equal(why, baseline.LastSpawnRefusal);
        // Not latched: a playable entry spawns afterwards.
        Assert.True(baseline.Spawn(Plan()), string.Join(" | ", lines));
        Assert.Null(baseline.LastSpawnRefusal);
    }

    [Theory]
    [InlineData("missing", "the entry's Customize has no Face")]
    [InlineData("outside its field", "the entry's SmallIris has bits outside its field")]
    [InlineData("contradicts", "the entry's Customize (race 6 clan 11 gender 1 body 1) contradicts its identity (race 1 clan 1 gender 0 body 1)")]
    public void AnIncompleteOrContradictoryExportIsRefusedBeforeCreationWithoutAStop(string how, string why)
    {
        var player = CustomizeReferences.TestPlayer();
        var reference = how switch
        {
            "missing" => CustomizeReferences.For(player, replace: name => name == "Face" ? "" : null),
            "outside its field" => CustomizeReferences.For(player, replace: name => name == "SmallIris" ? "\"SmallIris\":{\"Value\":1}" : null),
            _ => CustomizeReferences.For(AuRaRaenFemale),
        };
        var baseline = Baseline();
        Assert.False(baseline.Spawn(Plan(reference: reference)));
        Assert.Null(baseline.Stop);
        Assert.Equal(why, baseline.LastSpawnRefusal);
        Assert.Contains(Prefix + "refused: " + why + ".", lines);
        // Nothing created and no provider called: no default was filled.
        Assert.DoesNotContain("create", scene.Calls);
        Assert.DoesNotContain(scene.Calls, call => call.StartsWith("glamourer", StringComparison.Ordinal) ||
            call.StartsWith("penumbra", StringComparison.Ordinal) || call.StartsWith("customize", StringComparison.Ordinal));
        // Not latched: a complete export spawns afterwards.
        Assert.True(baseline.Spawn(Plan()), string.Join(" | ", lines));
    }

    [Fact]
    public void PhaseOneWaitsOnlyForTheSkeletonGroupAndHaltsAfterTheBound()
    {
        penumbra.ActorOmits.Add(FakeHumanActorPenumbra.Skeleton);
        var baseline = Baseline();
        Assert.True(baseline.Spawn(Plan()));
        RunUntil(baseline, HumanActorPhase.Dressing);
        Assert.StartsWith("phase 1: 1 of 2 required redirect(s) were not reported", baseline.Stop, StringComparison.Ordinal);
        Assert.DoesNotContain(glamourer.Log, entry => entry.Call == "apply");
        Assert.DoesNotContain("alpha 200 1", scene.Calls);
        Assert.False(scene.Exists(200));
        Assert.Empty(penumbra.Live);
    }

    [Fact]
    public void PhaseOneDefersOtherRedirectsAndPhaseTwoRequiresEveryOne()
    {
        // The first read of the actor's resources omits the body model: phase 1 passes, phase 2 sees it.
        penumbra.ActorOmits.Add(FakeHumanActorPenumbra.TopModel);
        penumbra.ActorOmitsReads = 1;
        Visible();
        Assert.Contains(lines, line => line.StartsWith(Prefix + "Penumbra phase 1 confirmed: 2 of 2 required redirect(s) reported", StringComparison.Ordinal) &&
            line.Contains("1 redirect(s) not yet reported (checked again after Glamourer)", StringComparison.Ordinal));
    }

    [Fact]
    public void PhaseTwoHaltsWhenAPackagedRedirectIsNeverReported()
    {
        penumbra.ActorOmits.Add(FakeHumanActorPenumbra.TopModel);
        var baseline = Baseline();
        Assert.True(baseline.Spawn(Plan()));
        RunUntil(baseline, HumanActorPhase.Visible);
        Assert.StartsWith("phase 2: 1 of 3 packaged redirect(s) were not reported", baseline.Stop, StringComparison.Ordinal);
        Assert.DoesNotContain("alpha 200 1", scene.Calls);
        Assert.Contains("glamourer revert 200", scene.Calls);
        Assert.False(scene.Exists(200));
    }

    [Fact]
    public void APackagedPathResolvedElsewhereHaltsAtOnce()
    {
        penumbra.ActorResolvesElsewhere = FakeHumanActorPenumbra.TopModel;
        var baseline = Baseline();
        Assert.True(baseline.Spawn(Plan()));
        RunUntil(baseline, HumanActorPhase.Dressing);
        Assert.Equal("phase 1: 1 packaged game path(s) resolved elsewhere after the redraw", baseline.Stop);
        Assert.DoesNotContain(glamourer.Log, entry => entry.Call == "apply");
    }

    [Fact]
    public void ABaseSkeletonThatNeverMatchesHaltsBeforeGlamourerAndOneThatSettlesPasses()
    {
        baseSkeleton = _ => "the actor's base skeleton differs from the entry's (partial 0 differs in names)";
        var baseline = Baseline();
        Assert.True(baseline.Spawn(Plan()));
        RunUntil(baseline, HumanActorPhase.Dressing);
        Assert.Equal("skeleton: the actor's base skeleton differs from the entry's (partial 0 differs in names)", baseline.Stop);
        Assert.DoesNotContain(glamourer.Log, entry => entry.Call == "apply");
        Assert.DoesNotContain("alpha 200 1", scene.Calls);

        // A base skeleton still loading for a few updates is read again within the bound.
        var reads = 0;
        using var calm = new HumanCatalogueSpawnTests();
        calm.baseSkeleton = _ => ++reads <= 3 ? "the actor's base skeleton is not read yet" : null;
        calm.Visible();
        Assert.True(reads > 3);
    }

    [Fact]
    public void AWholeSkeletonThatNeverMatchesAfterGlamourerHaltsHiddenAndReverted()
    {
        skeleton = _ => "the actor's skeleton summary differs from the entry's (partial 2 differs in names)";
        var baseline = Baseline();
        Assert.True(baseline.Spawn(Plan()));
        RunUntil(baseline, HumanActorPhase.Visible);
        Assert.Equal("skeleton: the actor's skeleton summary differs from the entry's (partial 2 differs in names)", baseline.Stop);
        Assert.Single(glamourer.Log, entry => entry.Call == "apply");
        Assert.Contains("glamourer revert 200", scene.Calls);
        Assert.DoesNotContain("alpha 200 1", scene.Calls);
        Assert.False(scene.Exists(200));
    }

    [Fact]
    public void ASkeletonHaltReadsItsDiagnosticBeforeTheCleanupAndLogsItAfterTheUnchangedStop()
    {
        const string why = "the actor's skeleton summary differs from the entry's (partial 3 differs in bones, names, parents, reference pose)";
        skeleton = _ => why;
        HumanSkeletonDiagnosticTarget? seen = null;
        var existed = false;
        string? ownership = "unset";
        var callsAtRead = -1;
        var baseline = Baseline();
        Assert.True(baseline.Spawn(Plan() with
        {
            SkeletonDiagnostic = target =>
            {
                seen = target;
                existed = scene.Exists(200);
                ownership = target.OwnershipLost();
                callsAtRead = scene.Calls.Count;
                return "skeleton diagnostic (SK-1; synthetic).";
            },
        }));
        RunUntil(baseline, HumanActorPhase.Visible);

        // The halt, its reason and its cleanup are unchanged.
        Assert.Equal("skeleton: " + why, baseline.Stop);
        Assert.Contains("glamourer revert 200", scene.Calls);
        Assert.DoesNotContain("alpha 200 1", scene.Calls);
        Assert.False(scene.Exists(200));
        // The diagnostic ran once, on the existing, owned actor, before the cleanup.
        Assert.True(existed);
        Assert.Null(ownership);
        Assert.Equal(200, seen!.GlobalIndex);
        Assert.True(seen.UpdatesSinceApply >= HumanActorBaseline.GlamourerQuiet + HumanActorBaseline.SettleLimit);
        Assert.DoesNotContain("glamourer revert 200", scene.Calls.Take(callsAtRead));
        // Its text follows the STOP line.
        var stop = lines.FindIndex(line => line.StartsWith(Prefix + "STOP at skeleton: " + why, StringComparison.Ordinal));
        Assert.True(stop >= 0);
        Assert.Equal(Prefix + "skeleton diagnostic (SK-1; synthetic).", lines[stop + 1]);
    }

    [Fact]
    public void AFailingSkeletonDiagnosticNeverPreventsTheHaltOrItsCleanup()
    {
        skeleton = _ => "the actor's skeleton summary differs from the entry's (partial 3 differs in names)";
        var baseline = Baseline();
        Assert.True(baseline.Spawn(Plan() with { SkeletonDiagnostic = _ => throw new InvalidOperationException("synthetic") }));
        RunUntil(baseline, HumanActorPhase.Visible);

        Assert.Equal("skeleton: the actor's skeleton summary differs from the entry's (partial 3 differs in names)", baseline.Stop);
        Assert.Contains("glamourer revert 200", scene.Calls);
        Assert.False(scene.Exists(200));
        var stop = lines.FindIndex(line => line.StartsWith(Prefix + "STOP at skeleton: ", StringComparison.Ordinal));
        Assert.Equal(Prefix + "skeleton diagnostic (SK-1): unavailable (InvalidOperationException).", lines[stop + 1]);
    }

    [Fact]
    public void TheSkeletonDiagnosticsOwnershipProbeSeesALossAndTheHaltThenTouchesNothing()
    {
        skeleton = _ => "the actor's skeleton summary differs from the entry's (partial 3 differs in names)";
        string? before = "unset";
        string? after = null;
        var baseline = Baseline();
        Assert.True(baseline.Spawn(Plan() with
        {
            SkeletonDiagnostic = target =>
            {
                before = target.OwnershipLost();
                scene.Replace(200);
                after = target.OwnershipLost();
                return "skeleton diagnostic (SK-1; synthetic).";
            },
        }));
        RunUntil(baseline, HumanActorPhase.Visible);

        Assert.Null(before);
        Assert.NotNull(after);
        Assert.StartsWith("skeleton: ", baseline.Stop, StringComparison.Ordinal);
        Assert.DoesNotContain("glamourer revert 200", scene.Calls);
        var stop = lines.FindIndex(line => line.StartsWith(Prefix + "STOP at skeleton: ", StringComparison.Ordinal));
        Assert.Contains("; not deleted: ", lines[stop], StringComparison.Ordinal);
        Assert.Equal(Prefix + "skeleton diagnostic (SK-1; synthetic).", lines[stop + 1]);
    }

    [Fact]
    public void ANonBaseSkeletonDifferenceIsLoggedOnceWithItsDiagnosticAndTheActorIsShown()
    {
        const string why = "the actor's skeleton summary differs from the entry's (partial 3 differs in bones, names, parents, reference pose)";
        skeleton = _ => why;
        nonBase = _ => true;
        var diagnostics = 0;
        var baseline = Baseline();
        Assert.True(baseline.Spawn(Plan() with
        {
            SkeletonDiagnostic = target =>
            {
                diagnostics++;
                Assert.Null(target.OwnershipLost());
                return "skeleton diagnostic (SK-1; synthetic).";
            },
        }));
        RunUntil(baseline, HumanActorPhase.Visible);
        for (var update = 0; update < 20; update++)
            baseline.OnFrameworkUpdate();

        Assert.Null(baseline.Stop);
        Assert.Equal(HumanActorPhase.Visible, baseline.Phase);
        Assert.Equal(1, Shows());
        Assert.Equal(1, diagnostics);
        var warning = lines.IndexOf(Prefix + "skeleton warning, not a stop: " + why + "; the base partial equals the entry's and both summaries " +
            "are complete, so only the other partials differ; the remaining checks continue.");
        Assert.True(warning >= 0, string.Join(" | ", lines));
        Assert.Equal(Prefix + "skeleton diagnostic (SK-1; synthetic).", lines[warning + 1]);
        Assert.Single(lines, line => line.StartsWith(Prefix + "skeleton warning", StringComparison.Ordinal));
        // The warning comes after phase 2 and the settle window, before the show.
        Assert.True(lines.FindIndex(line => line.StartsWith(Prefix + "Penumbra phase 2 confirmed: ", StringComparison.Ordinal)) < warning);
        Assert.True(warning < lines.FindIndex(line => line.StartsWith(Prefix + "visible: shown last", StringComparison.Ordinal)));
        Assert.DoesNotContain(lines, line => line.StartsWith(Prefix + "visible: ", StringComparison.Ordinal) &&
            line.Contains("Skeleton matched on the actor", StringComparison.Ordinal));
    }

    [Fact]
    public void ABaseSkeletonThatDiffersAfterGlamourerStillHaltsEvenWhenClassifiedNonBase()
    {
        // SK-2 keeps the exact base: the classification never outranks the plan's own base comparison.
        var applied = false;
        glamourer.DuringApply = () => applied = true;
        baseSkeleton = _ => applied ? "the actor's base skeleton differs from the entry's (partial 0 differs in names)" : null;
        skeleton = _ => applied ? "the actor's skeleton summary differs from the entry's (partial 0 differs in names)" : null;
        nonBase = _ => true;
        var baseline = Baseline();
        Assert.True(baseline.Spawn(Plan()));
        RunUntil(baseline, HumanActorPhase.Visible);
        Assert.Equal("skeleton: the actor's skeleton summary differs from the entry's (partial 0 differs in names)", baseline.Stop);
        Assert.DoesNotContain(lines, line => line.Contains("skeleton warning", StringComparison.Ordinal));
        Assert.Contains("glamourer revert 200", scene.Calls);
        Assert.DoesNotContain("alpha 200 1", scene.Calls);
        Assert.False(scene.Exists(200));
    }

    [Fact]
    public void AFailingNonBaseClassificationHaltsAsBefore()
    {
        skeleton = _ => "the actor's skeleton summary differs from the entry's (partial 3 differs in names)";
        nonBase = _ => throw new InvalidOperationException("synthetic");
        var baseline = Baseline();
        Assert.True(baseline.Spawn(Plan()));
        RunUntil(baseline, HumanActorPhase.Visible);
        Assert.Equal("skeleton: the actor's skeleton summary differs from the entry's (partial 3 differs in names)", baseline.Stop);
        Assert.DoesNotContain(lines, line => line.Contains("skeleton warning", StringComparison.Ordinal));
        Assert.False(scene.Exists(200));
    }

    [Fact]
    public void ABaseDifferenceAfterAWarningHaltsTheActorBeforeTheShow()
    {
        // Once warned, the base partial is still compared on every update until the show.
        var check = new FakeShowCheck { Pending = true };
        showCheck = check;
        var warned = false;
        skeleton = _ => "the actor's skeleton summary differs from the entry's (partial 3 differs in names)";
        nonBase = _ => true;
        baseSkeleton = _ => warned ? "the actor's base skeleton differs from the entry's (partial 0 differs in names)" : null;
        var baseline = Baseline();
        Assert.True(baseline.Spawn(Plan()));
        for (var update = 0; update < 1000 && !warned; update++)
        {
            baseline.OnFrameworkUpdate();
            warned = lines.Exists(line => line.Contains("skeleton warning", StringComparison.Ordinal));
        }
        Assert.True(warned, string.Join(" | ", lines));
        Assert.Null(baseline.Stop);
        baseline.OnFrameworkUpdate();
        Assert.Equal("skeleton: the actor's skeleton summary differs from the entry's (partial 3 differs in names)", baseline.Stop);
        Assert.Equal(0, Shows());
        Assert.False(scene.Exists(200));
    }

    [Fact]
    public void ANonBaseWarningWithAnEntryProfileAppliesReadsBackAndRemovesItByItsReceipt()
    {
        // SK-2 with Customize+: the profile is applied after the warning, checked before the show and deleted by its receipt.
        skeleton = _ => "the actor's skeleton summary differs from the entry's (partial 3 differs in names)";
        nonBase = _ => true;
        var baseline = Visible(profile: EntryProfile());
        var warning = lines.FindIndex(line => line.StartsWith(Prefix + "skeleton warning, not a stop: ", StringComparison.Ordinal));
        Assert.True(warning >= 0);
        Assert.Equal(1, customizePlus.Applies);
        Assert.Single(customizePlus.Profiles);
        Assert.True(IndexOf("customize+ apply 200") < IndexOf("alpha 200 1"));
        Assert.True(baseline.Remove());
        Assert.Contains("customize+ delete", scene.Calls);
        Assert.Empty(customizePlus.Profiles);
        Assert.False(scene.Exists(200));
    }

    [Fact]
    public void ANonBaseWarningIsLoggedAgainOnAReconfirmationAndTheActorIsShownAgain()
    {
        var check = new FakeShowCheck();
        showCheck = check;
        skeleton = _ => "the actor's skeleton summary differs from the entry's (partial 3 differs in names)";
        nonBase = _ => true;
        var baseline = Visible();
        drawObject = 0x7100;
        baseline.OnFrameworkUpdate();
        Assert.Equal(HumanActorPhase.Reconfirming, baseline.Phase);
        RunUntil(baseline, HumanActorPhase.Visible);
        Assert.Null(baseline.Stop);
        Assert.Equal(2, Shows());
        Assert.Single(lines, line => line.StartsWith(Prefix + "skeleton warning, not a stop: ", StringComparison.Ordinal));
        Assert.Single(lines, line => line.StartsWith(Prefix + "reconfirm skeleton warning, not a stop: ", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.StartsWith(Prefix + "visible again: ", StringComparison.Ordinal) &&
            line.Contains("the base skeleton with the other partials logged as a warning", StringComparison.Ordinal));
    }

    [Fact]
    public void ASavedHairAndGearThatDifferFromThePlayersCurrentOnesPassPhaseOneAndAreConfirmedAfterGlamourer()
    {
        // Before Glamourer the copy wears the player's current hair and gear: its whole skeleton
        // differs (hair partial) and the entry's gear redirect is not reported yet; only the base matches.
        var applied = false;
        glamourer.DuringApply = () => applied = true;
        skeleton = _ => applied ? null : "the actor's skeleton summary differs from the entry's (partial 2 differs in names)";
        penumbra.ActorOmits.Add(FakeHumanActorPenumbra.TopModel);
        penumbra.ActorOmitsReads = 1;
        var baseline = Visible();
        Assert.Contains(lines, line => line.StartsWith(Prefix + "Penumbra phase 1 confirmed: 2 of 2 required redirect(s) reported", StringComparison.Ordinal) &&
            line.Contains("1 redirect(s) not yet reported (checked again after Glamourer)", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.StartsWith(Prefix + "Penumbra phase 2 confirmed: 4 of 4 packaged path(s) resolved to the package",
            StringComparison.Ordinal));
        Assert.True(IndexOf("glamourer apply 200") < IndexOf("alpha 200 1"));
        Assert.Null(baseline.Stop);
    }

    private sealed class FakeShowCheck : IHumanActorShowCheck
    {
        public int Begun { get; private set; }
        public bool Pending { get; set; }
        public string? Answer { get; set; }
        public Action? DuringPoll { get; set; }

        public void Begin() => Begun++;

        public string? Poll(out bool pending)
        {
            DuringPoll?.Invoke();
            pending = Pending;
            return Pending ? null : Answer;
        }
    }

    [Fact]
    public void ADeformerChangeFoundBeforeTheShowHaltsTheActorWhileHidden()
    {
        var check = new FakeShowCheck { Answer = "deformer differs from the current one (GAP-K4)" };
        showCheck = check;
        var baseline = Baseline();
        Assert.True(baseline.Spawn(Plan()));
        RunUntil(baseline, HumanActorPhase.Visible);
        Assert.Equal(1, check.Begun);
        Assert.Equal("show check: deformer differs from the current one (GAP-K4)", baseline.Stop);
        Assert.DoesNotContain("alpha 200 1", scene.Calls);
        Assert.Contains("glamourer revert 200", scene.Calls);
        Assert.False(scene.Exists(200));
    }

    [Fact]
    public void AShowCheckStillRunningDelaysTheShowAndIsBounded()
    {
        var check = new FakeShowCheck { Pending = true };
        showCheck = check;
        var baseline = Baseline();
        Assert.True(baseline.Spawn(Plan()));
        RunUntil(baseline, HumanActorPhase.Settling);
        for (var i = 0; i < HumanActorBaseline.GlamourerQuiet + 10; i++)
            baseline.OnFrameworkUpdate();
        Assert.Equal(HumanActorPhase.Settling, baseline.Phase);
        Assert.DoesNotContain("alpha 200 1", scene.Calls);
        check.Pending = false;
        RunUntil(baseline, HumanActorPhase.Visible);
        Assert.Equal(HumanActorPhase.Visible, baseline.Phase);

        using var stuck = new HumanCatalogueSpawnTests();
        stuck.showCheck = new FakeShowCheck { Pending = true };
        var never = stuck.Baseline();
        Assert.True(never.Spawn(stuck.Plan()));
        RunUntil(never, HumanActorPhase.Visible, 1000);
        Assert.Equal($"show check: no answer within {HumanActorBaseline.RedrawLimit} updates", never.Stop);
        Assert.DoesNotContain("alpha 200 1", stuck.scene.Calls);
    }

    /// <summary>The spawn reference with both weapon slots, as Glamourer exports them for a human.</summary>
    private static readonly string WeaponReference = Reference.Replace("\"Equipment\":{", "\"Equipment\":{" +
        "\"MainHand\":{\"ItemId\":101,\"Apply\":true,\"ApplyStain\":true,\"Stain\":0,\"Stain2\":0}," +
        "\"OffHand\":{\"ItemId\":102,\"Crest\":true,\"Apply\":true,\"ApplyStain\":true,\"ApplyCrest\":true,\"Stain\":0,\"Stain2\":0}," +
        "\"Hands\":{\"ItemId\":9,\"Apply\":true,\"ApplyStain\":true,\"Stain\":0,\"Stain2\":0},", StringComparison.Ordinal);

    [Fact]
    public void AWeaponGlamourerLeavesAsTheReceiversIsToleratedUnderPolicyW1AndTheActorIsShown()
    {
        // B's job cannot hold A's weapons: Glamourer leaves B's own in both hands and applies everything else.
        glamourer.StateJson = WeaponReference.Replace("\"ItemId\":101", "\"ItemId\":201", StringComparison.Ordinal)
            .Replace("\"ItemId\":102,\"Crest\":true", "\"ItemId\":202", StringComparison.Ordinal);
        var baseline = Baseline();
        Assert.True(baseline.Spawn(Plan(reference: WeaponReference)), string.Join(" | ", lines));
        RunUntil(baseline, HumanActorPhase.Visible);
        Assert.Null(baseline.Stop);
        Assert.Equal(HumanActorPhase.Visible, baseline.Phase);
        Assert.Contains(lines, line => line.Contains("readback equal to the stored reference in every applied field", StringComparison.Ordinal) &&
            line.EndsWith("weapon scope W-1: MainHand and OffHand not compared (2 slot entries left out; Glamourer's weapon compatibility " +
                "applies); main- and off-hand material entries not compared (0 valid weapon key(s) left out); every other equipment slot, " +
                "meta state, material entry and customization strict.", StringComparison.Ordinal));
        // Names and counts only: no item id or other value reaches the log.
        Assert.DoesNotContain(lines, line => line.Contains("ItemId", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("\"Hands\":{\"ItemId\":9", "\"Hands\":{\"ItemId\":10", "Equipment.Hands.ItemId")]
    [InlineData("\"Body\":{\"ItemId\":7,\"Apply\":true}", "\"Body\":{\"ItemId\":7}", "Equipment.Body.Apply")]
    [InlineData("\"Equipment\":{", "\"Equipment\":{\"Feet\":{\"ItemId\":3,\"Apply\":true},", "Equipment.Feet")]
    public void ANonWeaponEquipmentMismatchStillStopsHiddenAndNamesOnlyTheField(string from, string to, string field)
    {
        // Policy W-1 relaxes the weapons only, even when they differ too.
        glamourer.StateJson = WeaponReference.Replace("\"ItemId\":101", "\"ItemId\":201", StringComparison.Ordinal)
            .Replace(from, to, StringComparison.Ordinal);
        var baseline = Baseline();
        Assert.True(baseline.Spawn(Plan(reference: WeaponReference)));
        RunUntil(baseline, HumanActorPhase.Visible);
        Assert.Equal($"glamourer: the readback differs from the stored reference in Equipment (fields: {field}); the state is uncertain", baseline.Stop);
        Assert.DoesNotContain("alpha 200 1", scene.Calls);
        Assert.False(scene.Exists(200));
        Assert.DoesNotContain(lines, line => line.Contains("ItemId\":", StringComparison.Ordinal));
    }

    // ---------- Weapon materials under W-1; folder counts in the resource diagnostics ----------

    /// <summary>The weapon reference with one human and one main-hand material, both enabled.</summary>
    private static readonly string WeaponMaterialReference = WeaponReference[..^1] +
        ",\"Materials\":{\"01000203\":{\"Enabled\":true,\"DiffuseR\":1},\"02000000\":{\"Enabled\":true,\"DiffuseR\":1}}}";

    [Fact]
    public void AWeaponMaterialGlamourerLeavesAsTheReceiversIsToleratedAndCountedAndTheActorIsShown()
    {
        // The receiver's own weapon: no main-hand material in the readback, another weapon item.
        glamourer.StateJson = WeaponMaterialReference.Replace("\"ItemId\":101", "\"ItemId\":201", StringComparison.Ordinal)
            .Replace(",\"02000000\":{\"Enabled\":true,\"DiffuseR\":1}", "", StringComparison.Ordinal);
        var baseline = Baseline();
        Assert.True(baseline.Spawn(Plan(reference: WeaponMaterialReference)), string.Join(" | ", lines));
        RunUntil(baseline, HumanActorPhase.Visible);
        Assert.Null(baseline.Stop);
        Assert.Equal(HumanActorPhase.Visible, baseline.Phase);
        Assert.Contains(lines, line => line.Contains("readback equal to the stored reference in every applied field", StringComparison.Ordinal) &&
            line.Contains("main- and off-hand material entries not compared (1 valid weapon key(s) left out)", StringComparison.Ordinal));
        // Counts only: no material key reaches the log.
        Assert.DoesNotContain(lines, line => line.Contains("02000000", StringComparison.Ordinal));
    }

    [Fact]
    public void AHumanMaterialMismatchStillStopsHiddenAndNamesOnlyTheEntry()
    {
        glamourer.StateJson = WeaponMaterialReference
            .Replace("\"01000203\":{\"Enabled\":true,\"DiffuseR\":1}", "\"01000203\":{\"Enabled\":true,\"DiffuseR\":0.5}", StringComparison.Ordinal)
            .Replace(",\"02000000\":{\"Enabled\":true,\"DiffuseR\":1}", "", StringComparison.Ordinal);
        var baseline = Baseline();
        Assert.True(baseline.Spawn(Plan(reference: WeaponMaterialReference)));
        RunUntil(baseline, HumanActorPhase.Visible);
        Assert.Equal("glamourer: the readback differs from the stored reference in Materials (fields: Materials.01000203); the state is uncertain", baseline.Stop);
        Assert.DoesNotContain("alpha 200 1", scene.Calls);
        Assert.False(scene.Exists(200));
    }

    [Fact]
    public void AMissingRequiredRedirectInPhaseOneIsCountedByFolderOnly()
    {
        penumbra.ActorOmits.Add(FakeHumanActorPenumbra.Skeleton);
        var baseline = Baseline();
        Assert.True(baseline.Spawn(Plan()));
        RunUntil(baseline, HumanActorPhase.Dressing);
        Assert.Equal("phase 1: 1 of 2 required redirect(s) were not reported for the actor after the redraw (missing by folder: human 1)", baseline.Stop);
    }

    [Fact]
    public void ADeferredRedirectInPhaseOneIsCountedByFolderAndAPhaseOneWithNoneSaysNothingMore()
    {
        penumbra.ActorOmits.Add(FakeHumanActorPenumbra.TopModel);
        penumbra.ActorOmitsReads = 1;
        Visible();
        Assert.Contains(lines, line => line.StartsWith(Prefix + "Penumbra phase 1 confirmed: 2 of 2 required redirect(s) reported", StringComparison.Ordinal) &&
            line.EndsWith("player's collection unchanged; not yet reported by folder: equipment 1.", StringComparison.Ordinal));

        using var all = new HumanCatalogueSpawnTests();
        all.Visible();
        Assert.Contains(all.lines, line => line.StartsWith(Prefix + "Penumbra phase 1 confirmed: 2 of 2 required redirect(s) reported", StringComparison.Ordinal) &&
            line.EndsWith("player's collection unchanged.", StringComparison.Ordinal));
        Assert.DoesNotContain(all.lines, line => line.Contains("by folder", StringComparison.Ordinal));
    }

    [Fact]
    public void AMissingRedirectInPhaseTwoIsCountedByFolderAndStillStops()
    {
        penumbra.ActorOmits.Add(FakeHumanActorPenumbra.TopModel);
        var baseline = Baseline();
        Assert.True(baseline.Spawn(Plan()));
        RunUntil(baseline, HumanActorPhase.Visible);
        Assert.Equal("phase 2: 1 of 3 packaged redirect(s) were not reported for the actor after the redraw " +
            "(0 swap(s) not reported; missing by folder: equipment 1)", baseline.Stop);
        Assert.DoesNotContain("alpha 200 1", scene.Calls);
        Assert.False(scene.Exists(200));
    }

    [Fact]
    public void AWeaponFolderRedirectNeverReportedStillStopsPhaseTwo()
    {
        // The redirect requirement is unchanged. A file in a weapon folder may be any part's, so it is still required.
        const string weaponModel = "chara/weapon/w0101/obj/body/b0001/model/w0101b0001.mdl";
        var package = new HumanActorPenumbraPackage(
            new Dictionary<string, string>(Package().Paths, StringComparer.OrdinalIgnoreCase) { [weaponModel] = Blob("wpn") }, 4, 1, 0, 0);
        var baseline = Baseline(package: () => (package, EntryMeta, null));
        Assert.True(baseline.Spawn(Plan()), string.Join(" | ", lines));
        RunUntil(baseline, HumanActorPhase.Visible);
        Assert.Contains(lines, line => line.StartsWith(Prefix + "Penumbra phase 1 confirmed: 2 of 2 required redirect(s) reported", StringComparison.Ordinal) &&
            line.EndsWith("player's collection unchanged; not yet reported by folder: weapon 1.", StringComparison.Ordinal));
        Assert.Equal("phase 2: 1 of 4 packaged redirect(s) were not reported for the actor after the redraw " +
            "(0 swap(s) not reported; missing by folder: weapon 1)", baseline.Stop);
        Assert.DoesNotContain("alpha 200 1", scene.Calls);
        Assert.False(scene.Exists(200));
        Assert.DoesNotContain(lines, line => line.Contains("w0101", StringComparison.Ordinal));
    }

    [Fact]
    public void AReadbackThatDiffersIsUncertainNeverShownAndRevertedWithTheEntrysFlags()
    {
        glamourer.StateJson = Reference.Replace("\"ItemId\":7", "\"ItemId\":8", StringComparison.Ordinal);
        var baseline = Baseline();
        Assert.True(baseline.Spawn(Plan()));
        RunUntil(baseline, HumanActorPhase.Visible);
        Assert.Equal("glamourer: the readback differs from the stored reference in Equipment (fields: Equipment.Body.ItemId); the state is uncertain", baseline.Stop);
        Assert.DoesNotContain("alpha 200 1", scene.Calls);
        Assert.Equal(0x06UL, glamourer.Log.Single(entry => entry.Call == "revert").Flags);
        Assert.False(scene.Exists(200));
    }

    [Fact]
    public void TheTestScaleAppliesHv4sProfileBeforeTheShowAndIsDeletedFirst()
    {
        var baseline = Visible(testScale: true);
        var profile = Assert.Single(customizePlus.Profiles);
        Assert.Equal(HumanActorCustomizePlusStage.PayloadJson, profile.Value.Json);
        Assert.Equal(scene.At(200).Name, profile.Value.Name);
        Assert.True(IndexOf("customize+ apply 200") < IndexOf("alpha 200 1"));
        var from = scene.Calls.Count;
        Assert.True(baseline.Remove());
        Assert.Equal("customize+ delete", scene.Calls[from + 1]);
        Assert.Empty(customizePlus.Profiles);
    }

    // ---- The entry's own Customize+ profile, before the show ----

    [Fact]
    public void AnEntryProfileIsAppliedOnceAfterTheSkeletonMatchBeforeTheShowAndDeletedFirstByItsReceipt()
    {
        var payload = EntryProfile();
        var baseline = Visible(profile: payload);
        var profile = Assert.Single(customizePlus.Profiles);
        Assert.Equal(payload.Json, profile.Value.Json);
        Assert.NotEqual(HumanActorCustomizePlusStage.PayloadJson, profile.Value.Json);
        Assert.Equal(scene.At(200).Name, profile.Value.Name);
        Assert.Equal(1, customizePlus.Applies);
        Assert.True(IndexOf("customize+ apply 200") < IndexOf("alpha 200 1"));
        Assert.Equal(1, Shows());
        Assert.Contains(lines, line => line.StartsWith(Prefix + "customize+: entry profile applied, receipt ", StringComparison.Ordinal) &&
            line.Contains(", 3 bone(s) (2 base, 0 other partial, 1 absent); parent -1; ", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, line => line.Contains("j_kosi", StringComparison.Ordinal) || line.Contains(payload.Json, StringComparison.Ordinal));
        var from = scene.Calls.Count;
        Assert.True(baseline.Remove());
        Assert.Equal("customize+ delete", scene.Calls[from + 1]);
        Assert.Empty(customizePlus.Profiles);
    }

    [Fact]
    public void TheOwnerChangingTheirNormalProfileWhileAnActorIsPlacedNeitherStopsItsRemovalNorBlocksTheNextSpawn()
    {
        // The owner's own Customize+ profiles stay independently editable while
        // a saved actor with its stored profile is placed. The comparison after the removal is diagnostic only.
        var payload = EntryProfile();
        var baseline = Visible(profile: payload);
        customizePlus.OwnerFingerprint = "active 0:roleplay; list 2:roleplay";
        Assert.True(baseline.Remove(), string.Join(" | ", lines));
        Assert.Null(baseline.Stop);
        Assert.Empty(customizePlus.Profiles);
        Assert.Equal(HumanCustomizePlusState.Removed, customizePlusStage!.State);
        Assert.Equal(0, customizePlusStage.CleanupFailures);
        Assert.Contains(lines, line => line.StartsWith(Prefix + "customize+ cleanup: removed by receipt ", StringComparison.Ordinal));
        Assert.Contains(Prefix + "customize+ note: the owner's normal profiles changed between the apply and the removal (diagnostic only, " +
            "not a stop); nothing corrected.", lines);
        Assert.Contains(Prefix + "removed: deleted, slot empty yes.", lines);
        // RSC never restores or writes the owner's profiles.
        Assert.Equal("active 0:roleplay; list 2:roleplay", customizePlus.OwnerFingerprint);

        // The next spawn, with its stored profile, is still allowed and shows its actor with the profile applied again.
        Assert.True(baseline.Spawn(Plan(profile: payload)), string.Join(" | ", lines));
        Assert.Null(baseline.LastSpawnRefusal);
        RunUntil(baseline, HumanActorPhase.Visible);
        Assert.Null(baseline.Stop);
        Assert.Equal(HumanActorPhase.Visible, baseline.Phase);
        Assert.Equal(2, customizePlus.Applies);
        Assert.Equal(payload.Json, Assert.Single(customizePlus.Profiles).Value.Json);
    }

    [Theory]
    [InlineData("replaced", false)]
    [InlineData("replaced", true)]
    [InlineData("removed", false)]
    [InlineData("removed", true)]
    [InlineData("parent", false)]
    [InlineData("parent", true)]
    [InlineData("generation", false)]
    [InlineData("generation", true)]
    public void AnActorOrPluginChangeInsideTheOwnerProfileReadIsCheckedAgainAndNothingIsAppliedToTheStaleIndex(string how, bool throws)
    {
        // The read is a provider call. Whether it answers or throws, the actor, its Customize+ parent and the
        // plugin generation are checked again after it, and the apply is never made on the checks from before it.
        customizePlus.OwnerThrows = throws;
        customizePlus.DuringOwner = () =>
        {
            switch (how)
            {
                case "replaced":
                    ReplaceWithTheSameName();
                    break;
                case "removed":
                    scene.DeleteComObject(scene.ComIndexOf(scene.At(200).Address));
                    break;
                case "parent":
                    customizePlus.Parents[200] = 0;
                    break;
                default:
                    customizePlus.Generation++;
                    break;
            }
        };
        var baseline = Baseline();
        Assert.True(baseline.Spawn(Plan(profile: EntryProfile())), string.Join(" | ", lines));
        RunUntil(baseline, HumanActorPhase.Visible);

        Assert.Contains("customize+ owner", scene.Calls);
        Assert.Equal(0, customizePlus.Applies);
        Assert.DoesNotContain("customize+ apply 200", scene.Calls);
        Assert.Empty(customizePlus.Profiles);
        Assert.Equal(0, Shows());
        Assert.NotNull(baseline.Stop);
        Assert.StartsWith("customize+: ", baseline.Stop, StringComparison.Ordinal);
        Assert.EndsWith(" (after the owner-profile read before the apply); no apply was made", baseline.Stop, StringComparison.Ordinal);
        if (how == "generation")
            Assert.Contains("a plugin loaded or unloaded since the gate", baseline.Stop, StringComparison.Ordinal);
        // Nothing was applied, so nothing is left to remove by receipt.
        Assert.NotEqual(HumanCustomizePlusState.Uncertain, customizePlusStage!.State);
        Assert.NotEqual(HumanCustomizePlusState.Applied, customizePlusStage.State);
        Assert.Equal(0, customizePlusStage.CleanupFailures);
        Assert.Equal(throws, lines.Contains(Prefix + "customize+ note: the owner's normal profiles could not be read before the apply " +
            "(InvalidOperationException); no comparison will be made (diagnostic only, not a stop)."));
    }

    [Fact]
    public void AnEntryProfileStaysAppliedThroughASuccessfulReconfirmationAndIsNeverAppliedAgain()
    {
        var check = new FakeShowCheck();
        showCheck = check;
        var baseline = Visible(profile: EntryProfile());
        drawObject = 0x7100;
        baseline.OnFrameworkUpdate();
        Assert.Equal(HumanActorPhase.Reconfirming, baseline.Phase);
        RunUntil(baseline, HumanActorPhase.Visible);
        Assert.Null(baseline.Stop);
        Assert.Equal(HumanActorPhase.Visible, baseline.Phase);
        Assert.Equal(2, Shows());
        // The show's check, again: the profile is still the one applied, by its receipt; nothing is applied again.
        Assert.Equal(1, customizePlus.Applies);
        Assert.Single(customizePlus.Profiles);
        Assert.True(baseline.Remove());
        Assert.Empty(customizePlus.Profiles);
    }

    [Fact]
    public void AFailedSkeletonReconfirmationWithAnEntryProfileHaltsHiddenAndDeletesItByItsReceipt()
    {
        var check = new FakeShowCheck();
        showCheck = check;
        var baseline = Visible(profile: EntryProfile());
        drawObject = 0x7100;
        baseline.OnFrameworkUpdate();
        Assert.Equal(HumanActorPhase.Reconfirming, baseline.Phase);
        var hidden = scene.Calls.Count;
        skeleton = _ => "the actor's skeleton differs from the entry's (synthetic)";
        RunUntil(baseline, HumanActorPhase.Visible, 1000);
        Assert.NotNull(baseline.Stop);
        Assert.StartsWith("reconfirm skeleton: the actor's skeleton differs", baseline.Stop, StringComparison.Ordinal);
        Assert.DoesNotContain("alpha 200 1", scene.Calls.Skip(hidden));
        Assert.Equal(1, Shows());
        Assert.False(scene.Exists(200));
        Assert.Equal(1, customizePlus.Applies);
        Assert.Contains("customize+ delete", scene.Calls.Skip(hidden));
        Assert.Empty(customizePlus.Profiles);
    }

    [Fact]
    public void AnEntryProfileThatIsRefusedHaltsTheActorBeforeTheShow()
    {
        customizePlus.ApplyAnswer = HumanActorCustomizePlusStage.CorruptedProfile;
        var baseline = Baseline();
        Assert.True(baseline.Spawn(Plan(profile: EntryProfile())), string.Join(" | ", lines));
        RunUntil(baseline, HumanActorPhase.Visible, 1000);
        Assert.NotNull(baseline.Stop);
        Assert.StartsWith("customize+: the apply was refused (CorruptedProfile); no profile was created", baseline.Stop, StringComparison.Ordinal);
        Assert.Equal(0, Shows());
        Assert.Empty(customizePlus.Profiles);
    }

    /// <summary>A finite shared placement, with one of X, Y, Z (0 to 2) or the yaw (3) replaced by <paramref name="value"/>.</summary>
    private static HumanActorPlacement PlacementWith(int axis, float value)
    {
        var position = new System.Numerics.Vector3(14f, 0.5f, -1f);
        var yaw = -1.25f;
        switch (axis)
        {
            case 0: position.X = value; break;
            case 1: position.Y = value; break;
            case 2: position.Z = value; break;
            default: yaw = value; break;
        }
        return new HumanActorPlacement(position, yaw);
    }

    [Theory]
    [InlineData(0, float.NaN)]
    [InlineData(0, float.PositiveInfinity)]
    [InlineData(0, float.NegativeInfinity)]
    [InlineData(1, float.NaN)]
    [InlineData(1, float.PositiveInfinity)]
    [InlineData(1, float.NegativeInfinity)]
    [InlineData(2, float.NaN)]
    [InlineData(2, float.PositiveInfinity)]
    [InlineData(2, float.NegativeInfinity)]
    [InlineData(3, float.NaN)]
    [InlineData(3, float.PositiveInfinity)]
    [InlineData(3, float.NegativeInfinity)]
    public void D8ANonFiniteSharedPlacementIsRefusedBeforeAnythingIsCreated(int axis, float value)
    {
        var baseline = Baseline();

        Assert.False(baseline.Spawn(Plan() with { Placement = PlacementWith(axis, value) }));

        Assert.Equal("the placement is not finite", baseline.LastSpawnRefusal);
        Assert.Contains(Prefix + "refused: the placement is not finite.", lines);
        Assert.Null(baseline.Stop);
        Assert.DoesNotContain("create", scene.Calls);
        Assert.DoesNotContain(scene.Calls, call => call.StartsWith("place", StringComparison.Ordinal));
        Assert.Equal(0, baseline.LiveCount);
        // Not latched: a finite placement spawns afterwards.
        Assert.True(baseline.Spawn(Plan() with { Placement = PlacementWith(axis, 0f) }), string.Join(" | ", lines));
        Assert.Null(baseline.LastSpawnRefusal);
    }

    [Theory]
    [InlineData(0, float.NaN)]
    [InlineData(0, float.PositiveInfinity)]
    [InlineData(0, float.NegativeInfinity)]
    [InlineData(1, float.NaN)]
    [InlineData(1, float.PositiveInfinity)]
    [InlineData(1, float.NegativeInfinity)]
    [InlineData(2, float.NaN)]
    [InlineData(2, float.PositiveInfinity)]
    [InlineData(2, float.NegativeInfinity)]
    [InlineData(3, float.NaN)]
    [InlineData(3, float.PositiveInfinity)]
    [InlineData(3, float.NegativeInfinity)]
    public void D8ANonFinitePlacementReadBackAtTheSpawnIsAStopAndTheActorIsCleanedUp(int axis, float value)
    {
        // "difference > tolerance" is false for NaN, so the spawn's read-back is tested positively, as Move's is.
        var baseline = Baseline();
        scene.PlacementReadsAs = PlacementWith(axis, value);

        Assert.False(baseline.Spawn(Plan() with { Placement = PlacementWith(axis, 0f) }));

        Assert.Equal("placement: the placement did not read back", baseline.Stop);
        Assert.Contains(lines, line => line.Contains("STOP at placement: the placement did not read back", StringComparison.Ordinal));
        Assert.False(scene.Exists(200));
        Assert.Equal(0, baseline.LiveCount);
    }

    [Fact]
    public void TheTestScaleAndAnEntryProfileTogetherAreRefusedBeforeAnythingIsCreated()
    {
        var baseline = Baseline();
        Assert.False(baseline.Spawn(Plan(testScale: true, profile: EntryProfile())));
        Assert.Contains(lines, line => line.Contains("the test scale and an entry's profile are mutually exclusive", StringComparison.Ordinal));
        Assert.DoesNotContain("create", scene.Calls);
        Assert.Equal(0, customizePlus.Applies);
    }

    [Fact]
    public void WithoutCustomizePlusTheDetachIsRecordedAndAnyPluginChangeHaltsTheActor()
    {
        customizePlus.Version = null;
        customizePlus.Api = null;
        var baseline = Visible();
        Assert.DoesNotContain(scene.Calls, call => call.StartsWith("customize+ setparent", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.StartsWith(Prefix + "customize+: not loaded; no copy-parent entry to clear", StringComparison.Ordinal));
        customizePlus.Generation++;
        baseline.OnFrameworkUpdate();
        Assert.Equal("customize+: a plugin loaded or unloaded since the gate", baseline.Stop);
        Assert.False(scene.Exists(200));
    }

    [Fact]
    public void AGlamourerRebuildBetweenThePhasesIsWaitedFor()
    {
        glamourer.DuringApply = () => scene.DrawAppears = false;
        var baseline = Baseline();
        Assert.True(baseline.Spawn(Plan()));
        RunUntil(baseline, HumanActorPhase.Settling);
        Assert.Equal(HumanActorPhase.Settling, baseline.Phase);
        for (var i = 0; i < 5; i++)
            baseline.OnFrameworkUpdate();
        // No new draw object yet: phase 2 is not read, and the actor is not shown.
        Assert.Equal(HumanActorPhase.Settling, baseline.Phase);
        Assert.DoesNotContain(lines, line => line.Contains("Penumbra phase 2 confirmed", StringComparison.Ordinal));
        scene.DrawAppears = true;
        RunUntil(baseline, HumanActorPhase.Visible);
        Assert.Equal(HumanActorPhase.Visible, baseline.Phase);
        Assert.Contains(lines, line => line.Contains("Penumbra phase 2 confirmed", StringComparison.Ordinal));
    }

    [Fact]
    public void PhaseTwoIsNotReadUntilTheGlamourerQuietWindowHasPassed()
    {
        var baseline = Baseline();
        Assert.True(baseline.Spawn(Plan()));
        RunUntil(baseline, HumanActorPhase.Settling);
        for (var i = 1; i < HumanActorBaseline.GlamourerQuiet; i++)
            baseline.OnFrameworkUpdate();
        Assert.Equal(HumanActorPhase.Settling, baseline.Phase);
        Assert.DoesNotContain(lines, line => line.Contains("Penumbra phase 2 confirmed", StringComparison.Ordinal));
        RunUntil(baseline, HumanActorPhase.Visible);
        Assert.Equal(HumanActorPhase.Visible, baseline.Phase);
    }

    [Fact]
    public void ARebuildAfterPhaseTwoClearsItAndItIsReadAgainOnTheNewDrawObject()
    {
        // The draw object is lost after phase 2 (at the test-scale apply); on the new one a redirect is never reported.
        customizePlus.DuringApply = () => scene.DrawAppears = false;
        var baseline = Baseline();
        Assert.True(baseline.Spawn(Plan(testScale: true)));
        RunUntil(baseline, HumanActorPhase.Visible, 200);
        Assert.Contains(lines, line => line.Contains("Penumbra phase 2 confirmed", StringComparison.Ordinal));
        penumbra.ActorOmits.Add(FakeHumanActorPenumbra.TopModel);
        scene.DrawAppears = true;
        RunUntil(baseline, HumanActorPhase.Visible);
        Assert.StartsWith("phase 2: 1 of 3 packaged redirect(s) were not reported", baseline.Stop, StringComparison.Ordinal);
        Assert.DoesNotContain("alpha 200 1", scene.Calls);
        Assert.False(scene.Exists(200));
    }

    [Fact]
    public void TheLabelIsNotPartOfThePlanAndTheActorCarriesAFreshSyntheticName()
    {
        Assert.DoesNotContain(typeof(HumanActorSpawnPlan).GetProperties(), property => property.PropertyType == typeof(string));
        Visible();
        var name = scene.At(200).Name!;
        Assert.True(HumanPuppetName.IsWellFormed(name));
        Assert.NotEqual(FakeHumanActorScene.PlayerName, name);
        Assert.DoesNotContain(scene.Calls, call => call.Contains("Rsc One", StringComparison.Ordinal));
    }

    [Fact]
    public void ASpawnWithAPlanNeedsEveryStage()
    {
        var hv1 = new HumanActorBaseline(scene, () => null, lines.Add);
        Assert.False(hv1.Spawn(Plan()));
        Assert.Contains("RSC HV-1 refused: a spawn from an entry needs the Penumbra, Glamourer and Customize+ stages and W-3.", lines);
        Assert.DoesNotContain("create", scene.Calls);
    }

    // File retention during cleanup

    private (HumanCatalogueSpawnSession Session, HumanCatalogueHoldSet Holds, HumanCatalogueSpawnReady Ready, List<string> Journal) Session(
        IHumanActorBackend? backend = null, IReadOnlyList<string>? summary = null)
    {
        var fixture = HumanCatalogueFixture.Create(summary: summary);
        folders.Add(fixture.Folder);
        var store = new HumanCatalogueStore(fixture.Root);
        var (ready, refusal) = HumanCatalogueSpawnPreparation.PrepareAsync(HumanCatalogueFixture.Label, false, store, fixture.Current(), default)
            .GetAwaiter().GetResult();
        Assert.True(ready is not null, refusal);
        var journal = new List<string>();
        var holds = new HumanCatalogueHoldSet(fixture.Root, new HumanCatalogueProcess(4242, 99), lines.Add, Prefix)
        {
            MarkerWriter = (_, _) => true,
            JournalWriter = (_, _, hashes) =>
            {
                journal.Add(string.Join(",", hashes));
                return true;
            },
        };
        HumanCatalogueSpawnSession? made = null;
        var baseline = Baseline(backend, () => made!.CurrentPackage());
        made = new HumanCatalogueSpawnSession(baseline, penumbraStage!, holds);
        return (made, holds, ready!, journal);
    }

    private HumanActorBaseline BaselineOf(HumanCatalogueSpawnSession spawn) =>
        (HumanActorBaseline)typeof(HumanCatalogueSpawnSession).GetField("baseline", System.Reflection.BindingFlags.NonPublic |
            System.Reflection.BindingFlags.Instance)!.GetValue(spawn)!;

    private static void Tick(HumanActorBaseline baseline, HumanCatalogueSpawnSession spawn, int updates)
    {
        for (var i = 0; i < updates; i++)
        {
            baseline.OnFrameworkUpdate();
            spawn.Settle();
        }
    }

    [Fact]
    public void FailedProviderCleanupRetainsFilesEvenWhenTheActorIsGone()
    {
        var (spawn, holds, ready, _) = Session();
        var baseline = BaselineOf(spawn);
        Assert.True(spawn.Start(ready, Plan()));
        Tick(baseline, spawn, 100);
        Assert.Equal(HumanActorPhase.Visible, baseline.Phase);
        glamourer.Throws.Add("revert");
        Assert.True(baseline.Remove());
        Assert.True(baseline.ProviderCleanupFailed);
        spawn.Settle();
        Assert.Equal(ready.Holds.Count, holds.Retained);
    }

    [Fact]
    public void ACleanRemovalReleasesTheHoldsLastAfterBothConfirmations()
    {
        var (spawn, holds, ready, journal) = Session();
        var baseline = BaselineOf(spawn);
        Assert.True(spawn.Start(ready, Plan()));
        Tick(baseline, spawn, 100);
        Assert.Equal(HumanActorPhase.Visible, baseline.Phase);
        Assert.Equal(ready.Holds.Count, holds.Active);
        Assert.All(ready.Holds, hold => Assert.True(hold.Stream.CanRead));
        Assert.True(baseline.Remove());
        spawn.Settle();
        Assert.Equal(0, holds.Active);
        Assert.Equal(0, holds.Retained);
        Assert.All(ready.Holds, hold => Assert.False(hold.Stream.CanRead));
        Assert.Empty(journal);
        var removed = lines.FindIndex(line => line.StartsWith(Prefix + "removed: deleted", StringComparison.Ordinal));
        var released = lines.IndexOf(Prefix + $"holds released last: {ready.Holds.Count} file(s), after the actor's deletion and the collection's removal were confirmed.");
        Assert.True(removed >= 0 && released > removed);
    }

    /// <summary>The plan's skeleton checks as the plugin wires them, against a synthetic actor summary.</summary>
    private void CompareWith(HumanCatalogueSpawnReady ready, Func<IReadOnlyList<string>> actor)
    {
        baseSkeleton = _ => HumanCatalogueSkeletonSummary.BaseMismatch(ready.Entry.SkeletonSummary, actor());
        skeleton = _ => HumanCatalogueSkeletonSummary.Mismatch(ready.Entry.SkeletonSummary, actor());
        nonBase = _ => HumanCatalogueSkeletonSummary.NonBaseOnly(ready.Entry.SkeletonSummary, actor());
    }

    [Fact]
    public void AnEntryWithAnEmptyNonBaseSlotSpawnsConfirmsBothPhasesShowsLastAndReleasesTheHoldsLast()
    {
        var (spawn, holds, ready, journal) = Session(summary: HumanCatalogueFixture.FiveSlotSummary);
        Assert.Equal(HumanCatalogueFixture.FiveSlotSummary, ready.Entry.SkeletonSummary);
        CompareWith(ready, () => HumanCatalogueFixture.FiveSlotSummary);
        var baseline = BaselineOf(spawn);
        Assert.True(spawn.Start(ready, Plan()));
        Tick(baseline, spawn, 100);
        Assert.Null(baseline.Stop);
        Assert.Equal(HumanActorPhase.Visible, baseline.Phase);
        Assert.Equal(1, Shows());
        var phaseOne = lines.FindIndex(line => line.StartsWith(Prefix + "Penumbra phase 1 confirmed: ", StringComparison.Ordinal));
        var skeletonLine = lines.IndexOf(Prefix + "phase 1: the actor's base skeleton equals the entry's; the rest of the look is checked after " +
            "Glamourer; still alpha 0; Glamourer next.");
        var phaseTwo = lines.FindIndex(line => line.StartsWith(Prefix + "Penumbra phase 2 confirmed: ", StringComparison.Ordinal));
        var shown = lines.FindIndex(line => line.StartsWith(Prefix + "visible: shown last", StringComparison.Ordinal));
        Assert.True(phaseOne >= 0 && phaseOne < skeletonLine && skeletonLine < phaseTwo && phaseTwo < shown, string.Join(" | ", lines));
        Assert.True(IndexOf("glamourer apply 200") < IndexOf("alpha 200 1"));
        Assert.Equal(ready.Holds.Count, holds.Active);

        Assert.True(baseline.Remove());
        spawn.Settle();
        Assert.Equal(0, holds.Active);
        Assert.Equal(0, holds.Retained);
        Assert.All(ready.Holds, hold => Assert.False(hold.Stream.CanRead));
        Assert.Empty(journal);
        var removed = lines.FindIndex(line => line.StartsWith(Prefix + "removed: deleted", StringComparison.Ordinal));
        var released = lines.IndexOf(Prefix + $"holds released last: {ready.Holds.Count} file(s), after the actor's deletion and the collection's removal were confirmed.");
        Assert.True(removed >= 0 && released > removed);
    }

    [Theory]
    [InlineData("the actor has a resource in the entry's empty slot")]
    [InlineData("the actor's slot is empty where the entry has one")]
    public void AnEmptySlotOnOneSideOnlyIsAWarningThenTheActorIsShownRemovedAndItsHoldsReleased(string how)
    {
        // A difference only in a non-base partial, with both summaries complete, is logged, not a stop.
        const string filled = "skeleton 4: bones 9, names 00000000000000a4, parents 00000000000000b4, reference pose 00000000000000c4";
        IReadOnlyList<string> withFour = [.. HumanCatalogueFixture.FiveSlotSummary.Take(5), filled];
        var actorHasFour = how.StartsWith("the actor has", StringComparison.Ordinal);
        var (spawn, holds, ready, journal) = Session(summary: actorHasFour ? HumanCatalogueFixture.FiveSlotSummary : withFour);
        CompareWith(ready, () => actorHasFour ? withFour : HumanCatalogueFixture.FiveSlotSummary);
        var baseline = BaselineOf(spawn);
        Assert.True(spawn.Start(ready, Plan()));
        Tick(baseline, spawn, 600);
        Assert.Null(baseline.Stop);
        Assert.Equal(HumanActorPhase.Visible, baseline.Phase);
        Assert.Equal(1, Shows());
        var warning = Assert.Single(lines, line => line.StartsWith(Prefix + "skeleton warning, not a stop: the actor's skeleton summary differs from the entry's (",
            StringComparison.Ordinal));
        Assert.Contains("partial 3 same; partial 4 differs", warning, StringComparison.Ordinal);
        Assert.Contains(lines, line => line.StartsWith(Prefix + "visible: shown last", StringComparison.Ordinal) &&
            line.Contains("Base skeleton matched on the actor; other partials differed (the skeleton warning above)", StringComparison.Ordinal));
        Assert.True(lines.IndexOf(warning) < lines.FindIndex(line => line.StartsWith(Prefix + "visible: shown last", StringComparison.Ordinal)));
        Assert.Single(glamourer.Log, entry => entry.Call == "apply");

        Assert.True(baseline.Remove());
        spawn.Settle();
        Assert.False(scene.Exists(200));
        Assert.Contains("glamourer revert 200", scene.Calls);
        Assert.Equal(0, holds.Active);
        Assert.Equal(0, holds.Retained);
        Assert.Empty(journal);
        var removed = lines.FindIndex(line => line.StartsWith(Prefix + "removed: deleted", StringComparison.Ordinal));
        var released = lines.IndexOf(Prefix + $"holds released last: {ready.Holds.Count} file(s), after the actor's deletion and the collection's removal were confirmed.");
        Assert.True(removed >= 0 && released > removed);
    }

    [Theory]
    [InlineData("a later partial unread")]
    [InlineData("a partial line missing")]
    public void AnIncompleteActorSummaryWithAnEqualBaseStillHaltsTheActorHiddenAndReverted(string how)
    {
        // SK-2 is fail-closed: an incomplete summary is never classified as a non-base difference.
        IReadOnlyList<string> unread = [.. HumanCatalogueFixture.FiveSlotSummary.Take(4), "skeleton 3: unreadable", .. HumanCatalogueFixture.FiveSlotSummary.Skip(5)];
        IReadOnlyList<string> missing = [.. HumanCatalogueFixture.FiveSlotSummary.Take(5)];
        var actor = how == "a later partial unread" ? unread : missing;
        var (spawn, holds, ready, journal) = Session(summary: HumanCatalogueFixture.FiveSlotSummary);
        CompareWith(ready, () => actor);
        Assert.Null(HumanCatalogueSkeletonSummary.BaseMismatch(ready.Entry.SkeletonSummary, actor));
        Assert.False(HumanCatalogueSkeletonSummary.NonBaseOnly(ready.Entry.SkeletonSummary, actor));
        var baseline = BaselineOf(spawn);
        Assert.True(spawn.Start(ready, Plan()));
        Tick(baseline, spawn, 600);
        Assert.StartsWith("skeleton: the actor's skeleton summary differs from the entry's (", baseline.Stop, StringComparison.Ordinal);
        Assert.DoesNotContain(lines, line => line.Contains("skeleton warning", StringComparison.Ordinal));
        Assert.Contains("glamourer revert 200", scene.Calls);
        Assert.Equal(0, Shows());
        Assert.False(scene.Exists(200));
        Assert.Equal(0, holds.Active);
        Assert.Empty(journal);
    }

    [Fact]
    public async Task AnUnconfirmedCollectionRemovalRetainsTheHoldsWithTheJournalAndRefusesTheNextSpawn()
    {
        var (spawn, holds, ready, journal) = Session();
        var baseline = BaselineOf(spawn);
        Assert.True(spawn.Start(ready, Plan()));
        Tick(baseline, spawn, 100);
        penumbra.DeleteAnswer = false;
        baseline.Remove();
        spawn.Settle();
        Assert.Equal(0, holds.Active);
        Assert.Equal(ready.Holds.Count, holds.Retained);
        Assert.All(ready.Holds, hold => Assert.True(hold.Stream.CanRead));
        Assert.Equal(string.Join(",", ready.Holds.Select(hold => hold.Hash).Order(StringComparer.Ordinal)),
            string.Join(",", journal.Single().Split(',').Order(StringComparer.Ordinal)));
        Assert.Contains(lines, line => line.StartsWith(Prefix + $"holds retained: {ready.Holds.Count} file(s) stay open and protected " +
            "(the collection's removal was not confirmed); retention journal written", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, line => line.Contains("holds released last", StringComparison.Ordinal));

        // No new spawn while holds are retained; the new spawn's own holds are closed.
        var fixture = HumanCatalogueFixture.Create();
        folders.Add(fixture.Folder);
        var (again, _) = await HumanCatalogueSpawnPreparation.PrepareAsync(HumanCatalogueFixture.Label, false, new HumanCatalogueStore(fixture.Root),
            fixture.Current(), default);
        Assert.False(spawn.Start(again!, Plan()));
        Assert.All(again!.Holds, hold => Assert.False(hold.Stream.CanRead));
        Assert.Equal(ready.Holds.Count, holds.Retained);
    }

    [Fact]
    public void ALostActorRetainsTheHolds()
    {
        var (spawn, holds, ready, journal) = Session();
        var baseline = BaselineOf(spawn);
        Assert.True(spawn.Start(ready, Plan()));
        Tick(baseline, spawn, 100);
        scene.Replace(200);
        Tick(baseline, spawn, 1);
        Assert.Equal(0, baseline.LiveCount);
        Assert.Equal(ready.Holds.Count, holds.Retained);
        Assert.Single(journal);
        Assert.Contains(lines, line => line.Contains("(the actor's deletion was not confirmed)", StringComparison.Ordinal));
    }

    [Fact]
    public void AnActorDeletionThatDoesNotReadBackRetainsTheHolds()
    {
        var (spawn, holds, ready, _) = Session(new UndeletableBackend(scene));
        var baseline = BaselineOf(spawn);
        Assert.True(spawn.Start(ready, Plan()));
        Tick(baseline, spawn, 100);
        Assert.False(baseline.Remove());
        spawn.Settle();
        Assert.Equal(1, baseline.UnconfirmedDeletions);
        Assert.Equal(ready.Holds.Count, holds.Retained);
    }

    /// <summary>
    /// The human host's places as the HV-6 run counts them once its human is no
    /// longer followed (HumanSharedActorRun.Occupied): the baseline's live actor
    /// plus its unresolved objects (unconfirmed deletions and residue).
    /// </summary>
    private static int HumanPlaces(HumanActorBaseline baseline) =>
        HumanCoexistence.HumanPlaces(HumanCoexistence.HumanTracking.None, false, baseline.LiveCount, baseline.UnconfirmedDeletions + baseline.Residue);

    /// <summary>
    /// The HV-6 run's tracking across frames, as HumanSharedActorRun.Occupied
    /// reads it, and PluginConnection's per-frame release check on its result.
    /// </summary>
    private sealed class HumanFrames(HumanActorBaseline baseline)
    {
        private int last;
        public HumanCoexistence.HumanTracking Tracking { get; set; }
        public bool Prepared { get; set; }
        public ActorLocalObjectHost? Creatures { get; set; }
        public int Notices { get; private set; }
        public int Places =>
            HumanCoexistence.HumanPlaces(Tracking, Prepared, baseline.LiveCount, baseline.UnconfirmedDeletions + baseline.Residue);

        /// <summary>One frame's check: the notice only when the places actually drop.</summary>
        public int Frame()
        {
            var now = Places;
            if (HumanCoexistence.PlacesFreed(last, now))
            {
                Notices++;
                Creatures!.OtherActorReleased();
            }
            last = now;
            return now;
        }
    }

    /// <summary>A human followed through fetching and preparing, then spawned, beside one creature fewer than the limit; one creature waits.</summary>
    private (HumanFrames Frames, ActorLocalObjectHost Creatures, ActorLocalObjectHostTests.FakeBackend CreatureScene, RSyncStageCraft.Core.Protocol.ActorState Waiting, Func<int> Freed)
        FollowedThroughSpawn(HumanCatalogueSpawnSession spawn, HumanCatalogueSpawnReady ready, HumanActorBaseline baseline)
    {
        var frames = new HumanFrames(baseline) { Tracking = HumanCoexistence.HumanTracking.Pending };
        var creatureScene = new ActorLocalObjectHostTests.FakeBackend();
        var creatures = ActorLocalObjectHostTests.Host(creatureScene, activeLimit: RSyncStageCraft.Core.Protocol.ActorCapacityPolicy.ActiveMaximumActorsPerScene, otherActors: () => frames.Places);
        frames.Creatures = creatures;
        var freed = 0;
        creatures.CapacityFreed += () => freed++;
        Assert.Equal(1, frames.Frame()); // fetching: its allocation is pending
        for (var index = 0; index < RSyncStageCraft.Core.Protocol.ActorCapacityPolicy.ActiveMaximumActorsPerScene - 1; index++)
            ActorLocalObjectHostTests.Draw(creatures, creatureScene, ActorLocalObjectHostTests.Actor());
        var waiting = ActorLocalObjectHostTests.Actor();
        Assert.Equal(ActorLocalObjectHost.LimitReason, creatures.SpawnOwned(ActorLocalObjectHostTests.Request(waiting)).Error);
        frames.Prepared = true;
        Assert.Equal(1, frames.Frame()); // prepared: still one reservation
        Assert.Equal(ActorLocalObjectHost.LimitReason, creatures.SpawnOwned(ActorLocalObjectHostTests.Request(waiting)).Error);
        frames.Prepared = false;
        frames.Tracking = HumanCoexistence.HumanTracking.Started;
        Assert.True(spawn.Start(ready, Plan()));
        for (var update = 0; update < 100; update++)
        {
            baseline.OnFrameworkUpdate();
            spawn.Settle();
            Assert.Equal(1, frames.Frame());
        }
        Assert.Equal(HumanActorPhase.Visible, baseline.Phase);
        Assert.Equal((0, 0), (frames.Notices, freed));
        return (frames, creatures, creatureScene, waiting, () => freed);
    }

    [Theory]
    [InlineData("ownership lost in the frame")]
    [InlineData("unconfirmed deletion")]
    public void AFailedHumanStillTrackedIsCountedOnceSoNoReleaseIsAnnouncedWhenItsRecordClears(string how)
    {
        // Visible (Started, live 1) -> failure while still tracked (live 0, unresolved 1)
        // -> the next tick clears the record (unresolved 1). The place stays at one in every frame.
        var (spawn, _, ready, _) = Session(how == "unconfirmed deletion" ? new UndeletableBackend(scene) : null);
        var baseline = BaselineOf(spawn);
        var (frames, creatures, creatureScene, waiting, freed) = FollowedThroughSpawn(spawn, ready, baseline);
        var creates = creatureScene.Calls.Count(call => call.StartsWith("Create", StringComparison.Ordinal));

        if (how == "unconfirmed deletion")
        {
            // Modelled order: in production an unconfirmed deletion while still tracked comes from a halt inside the
            // frame (Halt -> Delete); Drop clears the record first. The counting rule under test is the same.
            Assert.False(baseline.Remove());
        }
        else
        {
            scene.Replace(200);
            baseline.OnFrameworkUpdate();
        }
        spawn.Settle();
        Assert.Equal(0, baseline.LiveCount);
        Assert.Equal(1, baseline.UnconfirmedDeletions + baseline.Residue);
        Assert.Equal(HumanCoexistence.HumanTracking.Started, frames.Tracking);
        Assert.Equal(1, frames.Frame()); // the failure frame: the record and the evidence are the same actor

        var humanCalls = scene.Calls.Count;
        frames.Tracking = HumanCoexistence.HumanTracking.None; // the next tick's EndedByItself
        Assert.Equal(1, frames.Frame());
        for (var update = 0; update < 10; update++)
        {
            baseline.OnFrameworkUpdate();
            spawn.Settle();
            Assert.Equal(1, frames.Frame());
        }

        // No false notice, no creature reset, and no allocation against the unresolved last place.
        Assert.Equal((0, 0), (frames.Notices, freed()));
        Assert.Equal(ActorLocalObjectHost.LimitReason, creatures.SpawnOwned(ActorLocalObjectHostTests.Request(waiting)).Error);
        Assert.Equal(creates, creatureScene.Calls.Count(call => call.StartsWith("Create", StringComparison.Ordinal)));
        Assert.Equal(RSyncStageCraft.Core.Protocol.ActorCapacityPolicy.ActiveMaximumActorsPerScene - 1, creatures.OwnedCount);
        // The uncertain human object is never written or deleted again (the baseline holds no actor, so this guards
        // against a regression rather than exercising a new path).
        Assert.Equal(humanCalls, scene.Calls.Count);
    }

    [Fact]
    public void AConfirmedDeletionWhileStillTrackedNotifiesOnceAndTheRecordClearingAddsNothing()
    {
        var (spawn, _, ready, _) = Session();
        var baseline = BaselineOf(spawn);
        var (frames, creatures, _, waiting, freed) = FollowedThroughSpawn(spawn, ready, baseline);

        Assert.True(baseline.Remove());
        spawn.Settle();
        Assert.Equal((0, 0, 0), (baseline.LiveCount, baseline.UnconfirmedDeletions, baseline.Residue));
        Assert.Equal(0, frames.Frame()); // still tracked: the record holds no place of its own
        Assert.Equal((1, 1), (frames.Notices, freed()));
        frames.Tracking = HumanCoexistence.HumanTracking.None;
        Assert.Equal(0, frames.Frame());
        Assert.Equal((1, 1), (frames.Notices, freed()));
        Assert.Equal(ApplyPortStatus.AwaitingPayload, creatures.SpawnOwned(ActorLocalObjectHostTests.Request(waiting)).Status);
        Assert.Equal(RSyncStageCraft.Core.Protocol.ActorCapacityPolicy.ActiveMaximumActorsPerScene, creatures.OwnedCount);
    }

    [Theory]
    [InlineData("unconfirmed deletion")]
    [InlineData("ownership lost")]
    public void AnUnresolvedHumanKeepsItsPlaceSoNoCreatureIsAdmittedAndNothingIsAnnounced(string how)
    {
        var (spawn, _, ready, _) = Session(how == "unconfirmed deletion" ? new UndeletableBackend(scene) : null);
        var baseline = BaselineOf(spawn);
        Assert.True(spawn.Start(ready, Plan()));
        Tick(baseline, spawn, 100);
        Assert.Equal(HumanActorPhase.Visible, baseline.Phase);

        // Human first: it and the limit's other creatures fill every place; the next creature is refused before any allocation.
        var creatureScene = new ActorLocalObjectHostTests.FakeBackend();
        var creatures = ActorLocalObjectHostTests.Host(creatureScene, activeLimit: RSyncStageCraft.Core.Protocol.ActorCapacityPolicy.ActiveMaximumActorsPerScene, otherActors: () => HumanPlaces(baseline));
        for (var index = 0; index < RSyncStageCraft.Core.Protocol.ActorCapacityPolicy.ActiveMaximumActorsPerScene - 1; index++)
            ActorLocalObjectHostTests.Draw(creatures, creatureScene, ActorLocalObjectHostTests.Actor());
        var waiting = ActorLocalObjectHostTests.Actor();
        Assert.Equal(ActorLocalObjectHost.LimitReason, creatures.SpawnOwned(ActorLocalObjectHostTests.Request(waiting)).Error);
        var freed = 0;
        creatures.CapacityFreed += () => freed++;
        var last = HumanPlaces(baseline);

        // The human goes, but its object's occupancy is not resolved.
        if (how == "unconfirmed deletion")
        {
            Assert.False(baseline.Remove());
            spawn.Settle();
            Assert.Equal(1, baseline.UnconfirmedDeletions);
        }
        else
        {
            scene.Replace(200);
            Tick(baseline, spawn, 1);
            Assert.Equal(1, baseline.Residue);
        }
        Assert.Equal(0, baseline.LiveCount);

        // The plugin's frame check (PluginConnection): announced only when the places actually drop.
        var creates = creatureScene.Calls.Count(call => call.StartsWith("Create", StringComparison.Ordinal));
        var humanCalls = scene.Calls.Count;
        var now = HumanPlaces(baseline);
        Assert.Equal(1, now);
        if (HumanCoexistence.PlacesFreed(last, now))
            creatures.OtherActorReleased();
        Assert.Equal(0, freed);
        Assert.Equal(ActorLocalObjectHost.LimitReason, creatures.SpawnOwned(ActorLocalObjectHostTests.Request(waiting)).Error);
        Assert.Equal(creates, creatureScene.Calls.Count(call => call.StartsWith("Create", StringComparison.Ordinal)));
        Assert.Equal(RSyncStageCraft.Core.Protocol.ActorCapacityPolicy.ActiveMaximumActorsPerScene - 1, creatures.OwnedCount);

        // The creatures and the unresolved human object leave no place for a new human either.
        Assert.Equal(HumanCoexistence.SceneFull,
            HumanCoexistence.HumanAdmissionRefusal(creatures.OwnedCount + creatures.UnresolvedPlaces, baseline.UnconfirmedDeletions + baseline.Residue));
        Assert.Null(HumanCoexistence.HumanAdmissionRefusal(RSyncStageCraft.Core.Protocol.ActorCapacityPolicy.ActiveMaximumActorsPerScene - 2, baseline.UnconfirmedDeletions + baseline.Residue));

        // Creatures arriving after the unresolved human object: a fresh creature host admits one fewer than the limit, never the limit.
        var laterScene = new ActorLocalObjectHostTests.FakeBackend();
        var later = ActorLocalObjectHostTests.Host(laterScene, activeLimit: RSyncStageCraft.Core.Protocol.ActorCapacityPolicy.ActiveMaximumActorsPerScene, otherActors: () => HumanPlaces(baseline));
        for (var index = 0; index < RSyncStageCraft.Core.Protocol.ActorCapacityPolicy.ActiveMaximumActorsPerScene - 1; index++)
            ActorLocalObjectHostTests.Draw(later, laterScene, ActorLocalObjectHostTests.Actor());
        var laterCreates = laterScene.Calls.Count(call => call.StartsWith("Create", StringComparison.Ordinal));
        Assert.Equal(ActorLocalObjectHost.LimitReason, later.SpawnOwned(ActorLocalObjectHostTests.Request(ActorLocalObjectHostTests.Actor())).Error);
        Assert.Equal(laterCreates, laterScene.Calls.Count(call => call.StartsWith("Create", StringComparison.Ordinal)));

        // The uncertain object is never written or deleted again.
        Tick(baseline, spawn, 10);
        Assert.Equal(humanCalls, scene.Calls.Count);
    }

    [Fact]
    public void AConfirmedHumanRemovalFreesItsPlaceAndRetriesTheRefusedCreature()
    {
        var (spawn, _, ready, _) = Session();
        var baseline = BaselineOf(spawn);
        Assert.True(spawn.Start(ready, Plan()));
        Tick(baseline, spawn, 100);
        var creatureScene = new ActorLocalObjectHostTests.FakeBackend();
        var creatures = ActorLocalObjectHostTests.Host(creatureScene, activeLimit: RSyncStageCraft.Core.Protocol.ActorCapacityPolicy.ActiveMaximumActorsPerScene, otherActors: () => HumanPlaces(baseline));
        for (var index = 0; index < RSyncStageCraft.Core.Protocol.ActorCapacityPolicy.ActiveMaximumActorsPerScene - 1; index++)
            ActorLocalObjectHostTests.Draw(creatures, creatureScene, ActorLocalObjectHostTests.Actor());
        var waiting = ActorLocalObjectHostTests.Actor();
        Assert.Equal(ActorLocalObjectHost.LimitReason, creatures.SpawnOwned(ActorLocalObjectHostTests.Request(waiting)).Error);
        var freed = 0;
        creatures.CapacityFreed += () => freed++;
        var last = HumanPlaces(baseline);

        Assert.True(baseline.Remove());
        spawn.Settle();
        Assert.Equal((0, 0), (baseline.UnconfirmedDeletions, baseline.Residue));
        var now = HumanPlaces(baseline);
        Assert.Equal(0, now);
        if (HumanCoexistence.PlacesFreed(last, now))
            creatures.OtherActorReleased();
        Assert.Equal(1, freed);
        Assert.Equal(ApplyPortStatus.AwaitingPayload, creatures.SpawnOwned(ActorLocalObjectHostTests.Request(waiting)).Status);
        Assert.Equal(RSyncStageCraft.Core.Protocol.ActorCapacityPolicy.ActiveMaximumActorsPerScene, creatures.OwnedCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARefusalOrHaltBeforePenumbraReleasesTheHolds(bool atTheIdentity)
    {
        // An entry that is not playable is refused before creation; an identity that does not read back halts.
        if (atTheIdentity)
        {
            AuRaReceiver();
            scene.CustomizeWriteIgnored = true;
        }
        var (spawn, holds, ready, journal) = Session();
        Assert.False(spawn.Start(ready, atTheIdentity ? Plan() : Plan(race: 2)));
        Assert.Equal(atTheIdentity, BaselineOf(spawn).Stop is not null);
        Assert.Equal(0, holds.Active + holds.Retained);
        Assert.Empty(journal);
        Assert.All(ready.Holds, hold => Assert.False(hold.Stream.CanRead));
    }

    private int Shows() => scene.Calls.Count(call => call == "alpha 200 1");

    [Theory]
    [InlineData("replaced")]
    [InlineData("lost")]
    public void ARedrawAfterTheShowHidesTheActorOnTheUpdateItIsSeen(string how)
    {
        var baseline = Visible();
        baseline.OnFrameworkUpdate();
        Assert.Equal(HumanActorPhase.Visible, baseline.Phase);
        var before = scene.Calls.Count;
        if (how == "replaced")
            drawObject = 0x7100;
        else
            scene.At(200).DrawEnabled = false;
        baseline.OnFrameworkUpdate();
        Assert.Equal(HumanActorPhase.Reconfirming, baseline.Phase);
        Assert.Equal(["alpha 200 0"], scene.Calls.Skip(before).Where(call => call.StartsWith("alpha 200", StringComparison.Ordinal)));
        Assert.Equal(0f, scene.At(200).Alpha);
        Assert.Contains(lines, line => line.StartsWith(Prefix + $"redraw seen while visible: the human draw object was {how} 2 update(s) after the show; " +
            "alpha 0 on the update it was seen", StringComparison.Ordinal));
        Assert.Null(baseline.Stop);
    }

    [Fact]
    public void ASuccessfulReconfirmationShowsTheActorAgainWithNothingAppliedAgain()
    {
        var check = new FakeShowCheck();
        showCheck = check;
        var baseline = Visible();
        var applies = glamourer.Log.Count(entry => entry.Call == "apply");
        var reads = glamourer.Log.Count(entry => entry.Call == "getjson");
        var mods = penumbra.Created.Count;
        drawObject = 0x7100;
        baseline.OnFrameworkUpdate();
        var hidden = scene.Calls.Count;
        // Replaced again while hidden: everything is read on the newest one.
        baseline.OnFrameworkUpdate();
        drawObject = 0x7200;
        RunUntil(baseline, HumanActorPhase.Visible);
        Assert.Null(baseline.Stop);
        Assert.Equal(HumanActorPhase.Visible, baseline.Phase);
        Assert.Equal("alpha 200 1", scene.Calls.Skip(hidden).Last(call => call.StartsWith("alpha 200", StringComparison.Ordinal)));
        Assert.Equal(2, Shows());
        // Confirmed again, never applied again.
        Assert.Equal(applies, glamourer.Log.Count(entry => entry.Call == "apply"));
        Assert.Equal(reads + 1, glamourer.Log.Count(entry => entry.Call == "getjson"));
        Assert.Equal(mods, penumbra.Created.Count);
        Assert.DoesNotContain(glamourer.Log, entry => entry.Call == "revert");
        Assert.Equal(2, check.Begun);
        Assert.Contains(lines, line => line.StartsWith(Prefix + "Penumbra reconfirmed after the redraw", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.StartsWith(Prefix + "glamourer: read back again after the redraw (no apply)", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.StartsWith(Prefix + "visible again: reconfirmation 1 held on the current draw object", StringComparison.Ordinal) &&
            line.EndsWith("nothing applied again; alpha 1.", StringComparison.Ordinal));
        // The newest draw object is now the one watched.
        baseline.OnFrameworkUpdate();
        Assert.Equal(HumanActorPhase.Visible, baseline.Phase);
    }

    [Theory]
    [InlineData("skeleton", "reconfirm skeleton: the actor's skeleton differs", true)]
    [InlineData("glamourer", "reconfirm glamourer: the readback differs from the stored reference in Equipment (fields: Equipment.Body.ItemId); the state is uncertain", true)]
    [InlineData("deformer", "reconfirm show check: deformer differs from the current one (GAP-K4)", true)]
    [InlineData("resolution", "reconfirm phase 2: ", true)]
    [InlineData("penumbra parent", "reconfirm phase 2: the actor's Penumbra parent is no longer -1", false)]
    [InlineData("customize+ parent", "reconfirm customize+: the actor's Customize+ parent does not read -1", true)]
    [InlineData("home world", "reconfirm show: the actor's home world is not the selected world", false)]
    [InlineData("generation", "reconfirm glamourer: a plugin loaded or unloaded since the gate", false)]
    [InlineData("no draw object", "reconfirm: no human draw object within 300 updates of the redraw", true)]
    public void AFailedReconfirmationNeverShowsTheActorAgainAndFollowsTheCleanup(string how, string stop, bool reverted)
    {
        var check = new FakeShowCheck();
        showCheck = check;
        var baseline = Visible();
        drawObject = 0x7100;
        baseline.OnFrameworkUpdate();
        Assert.Equal(HumanActorPhase.Reconfirming, baseline.Phase);
        var hidden = scene.Calls.Count;
        switch (how)
        {
            case "skeleton":
                skeleton = _ => "the actor's skeleton differs from the entry's (synthetic)";
                break;
            case "glamourer":
                glamourer.StateJson = Reference.Replace("\"ItemId\":7", "\"ItemId\":8", StringComparison.Ordinal);
                break;
            case "deformer":
                check.Answer = "deformer differs from the current one (GAP-K4)";
                break;
            case "resolution":
                penumbra.ActorResolvesElsewhere = FakeHumanActorPenumbra.TopModel;
                break;
            case "penumbra parent":
                penumbra.Parents[200] = 5;
                break;
            case "customize+ parent":
                customizePlus.Parents[200] = 5;
                break;
            case "home world":
                scene.At(200).World = 1234;
                break;
            case "generation":
                glamourer.Generation++;
                break;
            case "no draw object":
                scene.At(200).DrawEnabled = false;
                break;
        }
        RunUntil(baseline, HumanActorPhase.Visible, 1000);
        Assert.NotNull(baseline.Stop);
        Assert.StartsWith(stop, baseline.Stop, StringComparison.Ordinal);
        Assert.DoesNotContain("alpha 200 1", scene.Calls.Skip(hidden));
        Assert.Equal(1, Shows());
        Assert.False(scene.Exists(200));
        Assert.Equal(reverted ? 1 : 0, glamourer.Log.Count(entry => entry.Call == "revert"));
        if (reverted)
            Assert.Equal(0x06UL, glamourer.Log.Single(entry => entry.Call == "revert").Flags);
        Assert.Equal(1, glamourer.Log.Count(entry => entry.Call == "apply"));
    }

    [Theory]
    [InlineData("visible")]
    [InlineData("with the redraw")]
    [InlineData("reconfirming")]
    public void AnOwnershipLossIsNeverWrittenAndFollowsTheLossPath(string when)
    {
        var baseline = Visible();
        if (when == "reconfirming")
        {
            drawObject = 0x7100;
            baseline.OnFrameworkUpdate();
            Assert.Equal(HumanActorPhase.Reconfirming, baseline.Phase);
        }
        else if (when == "with the redraw")
        {
            drawObject = 0x7100;
        }
        var before = scene.Calls.Count;
        scene.Replace(200);
        baseline.OnFrameworkUpdate();
        // Another object now sits at index 200: nothing is written to it (the collection is still released by its id).
        Assert.DoesNotContain(scene.Calls.Skip(before), call => call.Contains(" 200", StringComparison.Ordinal));
        Assert.Equal(1f, scene.At(200).Alpha);
        Assert.NotNull(baseline.Stop);
        Assert.StartsWith("ownership: ", baseline.Stop, StringComparison.Ordinal);
        Assert.Equal(1, baseline.Residue);
        Assert.Equal(0, baseline.LiveCount);
        Assert.DoesNotContain(glamourer.Log, entry => entry.Call == "revert");
        Assert.DoesNotContain(lines, line => line.Contains("redraw seen while visible", StringComparison.Ordinal) && when != "reconfirming");
    }

    [Fact]
    public void ADrawObjectReplacedJustBeforeEveryShowIsReadAgainAndBounded()
    {
        var check = new FakeShowCheck();
        showCheck = check;
        var baseline = Visible();
        drawObject = 0x7100;
        baseline.OnFrameworkUpdate();
        var hidden = scene.Calls.Count;
        // Each time the show is about to happen, the draw object has been replaced again.
        check.DuringPoll = () => drawObject += 0x100;
        RunUntil(baseline, HumanActorPhase.Visible, 1000);
        Assert.NotNull(baseline.Stop);
        Assert.Equal($"reconfirm: the human draw object was still being replaced {HumanActorBaseline.RedrawLimit} updates after the redraw", baseline.Stop);
        Assert.DoesNotContain("alpha 200 1", scene.Calls.Skip(hidden));
        Assert.False(scene.Exists(200));
        Assert.Equal(0x06UL, glamourer.Log.Single(entry => entry.Call == "revert").Flags);
    }

    [Fact]
    public void AnUnloadDuringReconfirmationUsesTheExistingCleanupWithoutWaiting()
    {
        var baseline = Visible();
        drawObject = 0x7100;
        baseline.OnFrameworkUpdate();
        Assert.Equal(HumanActorPhase.Reconfirming, baseline.Phase);
        baseline.Unload();
        Assert.False(scene.Exists(200));
        Assert.Equal(0, baseline.LiveCount);
        Assert.Equal(0x06UL, glamourer.Log.Single(entry => entry.Call == "revert").Flags);
        Assert.Equal(1, Shows());
    }

    [Fact]
    public void ASpawnFromAnEntryNeedsTheDrawObjectRead()
    {
        var baseline = Baseline();
        Assert.False(baseline.Spawn(Plan() with { DrawObject = null }));
        Assert.Contains(Prefix + "refused: a spawn from an entry needs the draw-object read.", lines);
        Assert.DoesNotContain("create", scene.Calls);
    }

    /// <summary>The scene, except that a deletion is recorded and not done: the slot never reads back empty.</summary>
    private sealed class UndeletableBackend(FakeHumanActorScene scene) : IHumanActorBackend
    {
        public bool IsAvailable => scene.IsAvailable;
        public nint LocalPlayer => scene.LocalPlayer;
        public int ObjectTableLength => scene.ObjectTableLength;
        public HumanPuppetFacts ReadFacts(nint address) => scene.ReadFacts(address);
        public nint[] ComEntriesSnapshot() => scene.ComEntriesSnapshot();
        public int CreateCharacter() => scene.CreateCharacter();
        public nint ComEntry(int comIndex) => scene.ComEntry(comIndex);
        public nint ComObjectByIndex(int comIndex) => scene.ComObjectByIndex(comIndex);
        public int ComIndexOf(nint address) => scene.ComIndexOf(address);
        public nint ObjectTableEntry(int globalIndex) => scene.ObjectTableEntry(globalIndex);
        public HumanPuppetScanEntry? ScanEntry(int globalIndex) => scene.ScanEntry(globalIndex);
        public void WriteName(nint actor, string name) => scene.WriteName(actor, name);
        public void WriteHomeWorld(nint actor, ushort homeWorld) => scene.WriteHomeWorld(actor, homeWorld);
        public void WriteAppearance(nint actor, byte[] customize) => scene.WriteAppearance(actor, customize);
        public void CopyCharacter(nint actor, nint source) => scene.CopyCharacter(actor, source);
        public HumanActorPlacement? ReadPlacement(nint address) => scene.ReadPlacement(address);
        public void Place(nint actor, HumanActorPlacement placement) => scene.Place(actor, placement);
        public HumanActorPlacement? ReadDrawnPlacement(nint address) => scene.ReadDrawnPlacement(address);
        public void PlaceDrawn(nint actor, HumanActorPlacement placement) => scene.PlaceDrawn(actor, placement);
        public void MakeUntargetable(nint actor) => scene.MakeUntargetable(actor);
        public void SetAlpha(nint actor, float alpha) => scene.SetAlpha(actor, alpha);
        public bool IsReadyToDraw(nint actor) => scene.IsReadyToDraw(actor);
        public void EnableDraw(nint actor) => scene.EnableDraw(actor);
        public void DisableDraw(nint actor) => scene.DisableDraw(actor);
        public void DeleteComObject(int comIndex) => scene.Calls.Add($"delete ignored {comIndex}");
    }
}
