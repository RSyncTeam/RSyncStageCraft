#nullable enable
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using RSyncStageCraft.Ui;

namespace RSyncStageCraft.Tests;

/// <summary>
/// Release holds no user-reachable development tooling. No build holds a
/// Debug Tools window, self-test controller, registration or spike UI.
/// The human product path (saved looks, the shared human run and
/// its checks) is the same in both builds and runs without the dev-plugin
/// condition. No build holds a developer runner, console command or the T3-1
/// puppet host (checked as positive absence below), apart from the weapon
/// visibility probe: Debug only, composed only for a dev plugin, with its own
/// command. A Debug build loaded as a dev plugin differs from a
/// Release build only in the creature actors' development diagnostics and that
/// probe.
///
/// Every test runs in both CI jobs, so presence and absence are checked in both builds.
/// </summary>
public sealed class ReleaseDebugSeparationTests
{
#if RSC_DEVELOPMENT
    private const bool Debug = true;
#else
    private const bool Debug = false;
#endif

    private static readonly PluginMetadata Plugin = new(typeof(DevelopmentBuild).Assembly.Location);
    private static readonly PluginMetadata Client = new(typeof(RSyncStageCraft.Core.RSyncStageCraftRuntime).Assembly.Location);

    [Fact]
    public void TheTestsAndThePluginWereBuiltInTheSameConfiguration()
    {
        Assert.Equal(Debug, DevelopmentBuild.Enabled);
        Assert.Equal(Debug, DevelopmentBuild.ToolsEnabled(isDevPlugin: true));
        Assert.False(DevelopmentBuild.ToolsEnabled(isDevPlugin: false));
    }

    // The five tabs and the Settings sections are the same in both builds;
    // there is no Development section and no way to open Debug Tools.
    [Fact]
    public void TheMainWindowNavigationIsTheSameInBothBuilds()
    {
        Assert.Equal<(string, MainTab)>(
            [
                ("Scene here", MainTab.SceneHere),
                ("Furniture & lights", MainTab.FurnitureAndLights),
                ("Actors", MainTab.Actors),
                ("Appearances", MainTab.Appearances),
                ("Settings", MainTab.Settings),
            ],
            PluginNavigation.Tabs);
        Assert.Equal(5, Enum.GetNames<MainTab>().Length);

        Assert.Equal<(string, SettingsSection)>(
            [
                ("Connection", SettingsSection.Connection),
                ("General", SettingsSection.General),
                ("Storage", SettingsSection.Storage),
                ("Appearance transfers", SettingsSection.Transfers),
                ("Plugin dependencies", SettingsSection.Plugins),
                ("Diagnostics", SettingsSection.Diagnostics),
            ],
            PluginNavigation.SettingsSections);
        Assert.Equal(6, Enum.GetNames<SettingsSection>().Length);
        Assert.DoesNotContain("Development", Enum.GetNames<SettingsSection>());
        Assert.False(Plugin.HasType("RSyncStageCraft.Ui.PluginWindowKind"));
    }

    [Fact]
    public void NoBuildHasADebugToolsWindow()
    {
        Assert.DoesNotContain(Plugin.TypeNames, name => name.EndsWith("PluginTestSettingsWindow", StringComparison.Ordinal));
        Assert.False(Plugin.HasMethod("RSyncStageCraft.Ui.PluginUi", "OpenSettings"));
        Assert.False(Plugin.HasField("RSyncStageCraft.Ui.PluginUi", "settingsWindow"));
        Assert.True(Plugin.HasType("RSyncStageCraft.Ui.PluginUi+PluginMainWindow"));
        Assert.False(Plugin.HasField("RSyncStageCraft.Ui.PluginUi+PluginMainWindow", "openDebugTools"));
    }

    [Fact]
    public void NoSelfTestControllerOrSelfTestExists()
    {
        Assert.DoesNotContain(Plugin.TypeNames, name => name.Contains("SelfTest", StringComparison.Ordinal));
        Assert.Empty(Plugin.Callers(target =>
            target.Type.Contains("SelfTest", StringComparison.Ordinal) ||
            target.Name.Contains("SelfTest", StringComparison.Ordinal)));
    }

    [Fact]
    public void NoSpikeTypeMemberOrCallExists()
    {
        Assert.DoesNotContain(Plugin.TypeNames, name => name.Contains("Spike", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(Plugin.Callers(target =>
            target.Type.Contains("Spike", StringComparison.OrdinalIgnoreCase) ||
            target.Name.Contains("Spike", StringComparison.OrdinalIgnoreCase)));
        foreach (var field in new[] { "spikeArmed", "replaceArmed", "spikeTimelineId", "spikeTimelineSearch", "spikeTimelineResults" })
            Assert.False(Plugin.HasField("RSyncStageCraft.Ui.ActorWindow", field));
    }

    [Fact]
    public void OnlyTheProductionCompositionSwitchesDevelopmentDiagnostics()
    {
        // Nothing outside Core sets the host's development switch; the plugin
        // passes it once, through DevelopmentBuild, at composition.
        Assert.DoesNotContain(Plugin.Callers(target =>
                target.Type == "RSyncStageCraft.Core.Actors.ActorLocalObjectHost" && target.Name == "set_DevelopmentToolsEnabled"),
            caller => !caller.Type.StartsWith("RSyncStageCraft.Core.", StringComparison.Ordinal));
    }

    [Fact]
    public void ThePluginComposesActorsThroughTheDevelopmentSwitch()
    {
        // The creature actors' diagnostics are the only development switch left, at one composition site.
        var callers = Plugin.Callers(target => target.Type == "RSyncStageCraft.DevelopmentBuild" && target.Name == "ToolsEnabled").ToArray();
        Assert.Equal(new[] { new MethodName("RSyncStageCraft.PluginConnection", ".ctor") }, callers);
    }

    [Fact]
    public void TheRetiredCaptureIsGoneAndOnlyTheCataloguePlannerBuildsCaptureOptions()
    {
        // The older "Capture my current character" path (format 1, state only) is retired in both builds.
        // The plugin constructs no capture options and no capture reader; the authoring object keeps the transfer client
        // and the name rule only. Calls into the Client assembly are member references to type references, which
        // Callers does not resolve, so they are read through ReferenceCallers.
        const string options = "RSyncStageCraft.Core.Appearance.AppearanceCaptureOptions";
        Assert.Empty(Plugin.ReferenceCallers(target => target.Type == options &&
            target.Name is ".ctor" or "set_AllowSkeletonGroups" or "set_AllowDeformer" or "<Clone>$"));
        Assert.Empty(Plugin.ReferenceCallers(target => target.Type == "RSyncStageCraft.Core.Appearance.GameAppearanceCaptureReader" && target.Name == ".ctor"));
        var client = typeof(RSyncStageCraft.Core.RSyncStageCraftRuntime).Assembly;
        var authoring = client.GetType("RSyncStageCraft.Core.Appearance.AppearanceAuthoring")!;
        Assert.Null(authoring.GetMethod("CaptureCurrentCharacterAsync"));
        Assert.Null(authoring.GetMethod("UploadAsync"));
        Assert.NotNull(authoring.GetMethod("IsValidName"));
        Assert.Null(client.GetType("RSyncStageCraft.Core.Appearance.AppearanceUploadTarget"));
        Assert.Null(client.GetType("RSyncStageCraft.Core.Appearance.AppearanceCaptureOutcome"));
        // The saved-design source and its inert fields are gone.
        Assert.False(Enum.IsDefined(typeof(RSyncStageCraft.Core.Appearance.AppearanceCaptureSource), "SavedDesign"));
        Assert.Null(typeof(RSyncStageCraft.Core.Appearance.AppearanceCaptureRead).GetProperty("DesignName"));
        Assert.Null(typeof(RSyncStageCraft.Core.Appearance.AppearanceCaptureRead).GetProperty("DesignId"));
        Assert.Null(typeof(RSyncStageCraft.Core.Appearance.AppearanceCapturePlan).GetProperty("DesignName"));
        foreach (var label in new[] { "Capture my current character", "Confirm and upload", "Revision of one of my entries" })
            Assert.DoesNotContain(label, Plugin.UserStrings);
        Assert.False(Plugin.HasMethod("RSyncStageCraft.Ui.AppearanceWindow", "DrawCapture"));
        Assert.False(Plugin.HasType("RSyncStageCraft.Ui.AppearanceGate"));
        // In the Client, outside the options record itself, only the catalogue planner's static constructor builds
        // capture options (skeleton group and deformer on, for its own plan).
        Assert.Equal(new[] { new MethodName(HumanPuppetNamespace + "HumanCataloguePlanner", ".cctor") },
            Client.Callers(target => target.Type == options && target.Name == ".ctor").Where(caller => caller.Type != options).ToArray());
    }

    [Fact]
    public void NothingInThePluginReceivesASkeletonGroup()
    {
        // Receiving a skeleton group through the W1 receiver is not wired: no
        // plugin method constructs, copies, reads or sets the receive options,
        // calls HoldBundleAsync, touches a bundle hold or uses the
        // skeleton-group receiver. (HV-6 receives a format-3 human package
        // through the appearance cache instead.)
        const string options = "RSyncStageCraft.Core.Appearance.AppearanceReceiveOptions";
        const string hold = "RSyncStageCraft.Core.Appearance.AppearanceBundleHold";
        const string client = "RSyncStageCraft.Core.Appearance.AppearanceTransferClient";
        Assert.Empty(Plugin.ReferenceCallers(target => target.Type is options or hold ||
            (target.Type == client && target.Name == "HoldBundleAsync") ||
            SkeletonGroupReceiverTypes.Contains(target.Type)));
        // Nor does the plugin name the receiver's types at all: no field,
        // parameter, local, call or implementation of the host port.
        Assert.Empty(Plugin.ReferencedTypeNames.Intersect(SkeletonGroupReceiverTypes, StringComparer.Ordinal));
    }

    /// <summary>The skeleton-group receiver and everything only it uses; not wired to any plugin code.</summary>
    private static readonly string[] SkeletonGroupReceiverTypes =
    [
        "RSyncStageCraft.Core.Appearance.SkeletonGroupReceiver",
        "RSyncStageCraft.Core.Appearance.ISkeletonGroupAssignmentPort",
        "RSyncStageCraft.Core.Appearance.ActorSlotKey",
        "RSyncStageCraft.Core.Appearance.SkeletonGroupReceiveResult",
        "RSyncStageCraft.Core.Appearance.SkeletonGroupReceiveStatus",
        "RSyncStageCraft.Core.Appearance.SkeletonGroupReceiveStep",
    ];

    /// <summary>The human Client namespace.</summary>
    private const string HumanPuppetNamespace = "RSyncStageCraft.Core.Actors.Humans.";

    /// <summary>The removed developer code: in no build.</summary>
    private static readonly string[] RemovedPluginTypes =
    [
        "RSyncStageCraft.HumanPuppetT3Run",
        "RSyncStageCraft.HumanActorBaselineRun",
        "RSyncStageCraft.HumanActorPenumbraRun",
        "RSyncStageCraft.HumanActorGlamourerRun",
        "RSyncStageCraft.HumanActorCustomizePlusRun",
        "RSyncStageCraft.HumanCatalogueSpawnRun",
        "RSyncStageCraft.Adapters.HumanPuppetNativeBackend",
        "RSyncStageCraft.Adapters.HumanParentMapIpc",
        "RSyncStageCraft.Adapters.HumanPenumbraReadIpc",
        "RSyncStageCraft.Adapters.HumanGlamourerReadIpc",
        "RSyncStageCraft.Adapters.HumanPuppetT3Probe",
    ];

    private static readonly string[] RemovedClientTypes =
    [
        "HumanPuppetHost", "HumanPuppetT3Sequence", "IHumanT3Probe", "IHumanPuppetBackend", "IHumanParentMapPort", "IHumanPenumbraPort",
        "IHumanGlamourerReadPort", "HumanPuppetKindPair", "HumanPuppetKindRestore", "HumanPuppetW2", "HumanPuppetWorld", "HumanCatalogueSpawnCommand",
    ];

    [Fact]
    public void NoBuildHasADeveloperRunnerItsCommandOrThePuppetHost()
    {
        // Positive absence in both builds, with the product path present, so the check is not vacuous.
        foreach (var type in RemovedPluginTypes)
            Assert.False(Plugin.HasType(type), type);
        var client = typeof(RSyncStageCraft.Core.RSyncStageCraftRuntime).Assembly;
        foreach (var type in RemovedClientTypes)
            Assert.Null(client.GetType(HumanPuppetNamespace + type));
        Assert.NotNull(client.GetType(Hv1BaselineType));
        Assert.True(Plugin.HasType(Hv6RunType));
        Assert.DoesNotContain(Plugin.TypeNames, name => name.Contains("HumanPuppet", StringComparison.Ordinal));
        foreach (var command in new[] { "/rsct31", "/rschv1", "/rschv2", "/rschv3", "/rschv4", "/rschv5" })
            Assert.DoesNotContain(Plugin.UserStrings, value => value.Contains(command, StringComparison.Ordinal));
        // Only the main-window shortcut ships. The weapon probe remains Debug-only.
        Assert.Contains("/rsc", Plugin.UserStrings);
        var commandCalls = Plugin.ReferenceCallers(target =>
            target.Type is "Dalamud.Plugin.Services.ICommandManager" or "Dalamud.Game.Command.CommandInfo").ToArray();
#if RSC_DEVELOPMENT
        Assert.Contains(commandCalls, InWeaponProbe);
        commandCalls = commandCalls.Where(caller => !InWeaponProbe(caller)).ToArray();
#endif
        Assert.Equal(Sorted([new MethodName("RSyncStageCraft.Ui.PluginUi", ".ctor"),
            new MethodName("RSyncStageCraft.Ui.MainWindowCommand", ".ctor")]), Sorted(commandCalls));
        // T3-1's collection reads are gone; the parent maps are read and written only by the product adapters.
        foreach (var subscriber in new[] { "GetCollection", "GetCollections" })
            Assert.DoesNotContain("Penumbra.Api.IpcSubscribers." + subscriber, Plugin.ReferencedTypeNames);
        // The kind restore was the puppet host's alone.
        Assert.Empty(Plugin.ReferenceCallers(target => target.Name == "RestoreKind"));
        Assert.Empty(Client.Callers(target => target.Name == "RestoreKind"));
        // The local test spawn and its test-scale step are gone from the catalogue run.
        foreach (var method in new[] { "OnCommand", "SpawnSceneExit", "SceneExit", "get_LiveCount" })
            Assert.False(Plugin.HasMethod(Hv5RunType, method), method);
        foreach (var text in new[] { "spawn-test-scale", "Spawn saved look locally", "Spawn at test scale" })
            Assert.DoesNotContain(Plugin.UserStrings, value => value.Contains(text, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("CreateTemporaryCollection")]
    [InlineData("AssignTemporaryCollection")]
    [InlineData("DeleteTemporaryCollection")]
    [InlineData("AddTemporaryMod")]
    [InlineData("RemoveTemporaryMod")]
    [InlineData("SetCollectionForObject")]
    [InlineData("SetCollection")]
    [InlineData("RedrawAll")]
    public void NoBuildReferencesAPenumbraWrite(string subscriber)
    {
        if (Hv2PenumbraWrites.Contains(subscriber))
        {
            // Both builds, the human Penumbra stage only: exactly this subscriber (not one whose name
            // merely starts with it, such as a mod for every collection), called only by its adapter.
            Assert.Equal(new[] { "Penumbra.Api.IpcSubscribers." + subscriber }, Plugin.ReferencedTypeNames
                .Where(name => name.StartsWith("Penumbra.Api.IpcSubscribers." + subscriber, StringComparison.Ordinal)).ToArray());
            var callers = Plugin.ReferenceCallers(target => target.Type.StartsWith("Penumbra.Api.IpcSubscribers." + subscriber, StringComparison.Ordinal))
                .ToArray();
            Assert.NotEmpty(callers);
            Assert.All(callers, caller => Assert.True(InHv2Adapter(caller), caller.ToString()));
            // Any Penumbra member named like the write, on any type, is called from the adapter only.
            var named = Plugin.ReferenceCallers(target => target.Type.StartsWith("Penumbra.", StringComparison.Ordinal) &&
                target.Name.StartsWith(subscriber, StringComparison.Ordinal)).ToArray();
            Assert.DoesNotContain(named, caller => !InHv2Adapter(caller));
            Assert.DoesNotContain(Plugin.UserStrings, value => value.StartsWith("Penumbra." + subscriber, StringComparison.Ordinal));
            return;
        }
        // Both builds: no other collection write and no redraw (the human stage redraws through the game, not
        // Penumbra): no such Penumbra.Api subscriber (or one whose name starts with it), no call to one, and no
        // such IPC label.
        Assert.DoesNotContain(Plugin.ReferencedTypeNames, name =>
            name.StartsWith("Penumbra.Api.IpcSubscribers." + subscriber, StringComparison.Ordinal));
        Assert.Empty(Plugin.ReferenceCallers(target => target.Type.StartsWith("Penumbra.", StringComparison.Ordinal) &&
            (target.Type.StartsWith("Penumbra.Api.IpcSubscribers." + subscriber, StringComparison.Ordinal) ||
             target.Name.StartsWith(subscriber, StringComparison.Ordinal))));
        Assert.DoesNotContain(Plugin.UserStrings, value => value.StartsWith("Penumbra." + subscriber, StringComparison.Ordinal));
    }

    private const string PlayerRedrawType = "RSyncStageCraft.Adapters.PlayerRedrawIpc";

    [Fact]
    public void OnlyRedrawMyCharacterCallsPenumbrasObjectRedrawOnceFromItsAdapter()
    {
        // Both builds: Redraw my character is Penumbra's RedrawObject, exactly that subscriber (not a
        // legacy by-index or by-name one, nor RedrawAll), called only by its adapter's one method; only the catalogue
        // run constructs the adapter, and only the run (and what the compiler nests in it) calls its redraw. No
        // IPC label is written by RSC, and no redraw event is subscribed.
        const string prefix = "Penumbra.Api.IpcSubscribers.";
        Assert.Equal(new[] { prefix + "RedrawObject" }, Plugin.ReferencedTypeNames
            .Where(name => name.StartsWith(prefix + "Redraw", StringComparison.Ordinal)).ToArray());
        var callers = Plugin.ReferenceCallers(target => target.Type.StartsWith(prefix + "RedrawObject", StringComparison.Ordinal)).ToArray();
        Assert.NotEmpty(callers);
        Assert.All(callers, caller => Assert.True(caller.Type == PlayerRedrawType || caller.Type.StartsWith(PlayerRedrawType + "+", StringComparison.Ordinal),
            caller.ToString()));
        Assert.DoesNotContain(Plugin.ReferenceCallers(target => target.Type.StartsWith("Penumbra.", StringComparison.Ordinal) &&
            target.Name.StartsWith("Redraw", StringComparison.Ordinal)), caller => caller.Type != PlayerRedrawType);
        Assert.Equal(new[] { new MethodName(Hv5RunType, ".ctor") },
            Plugin.Callers(target => target.Type == PlayerRedrawType && target.Name == ".ctor").Distinct().ToArray());
        var redraws = Plugin.Callers(target => target.Type == PlayerRedrawType && target.Name == "Redraw").ToArray();
        Assert.NotEmpty(redraws);
        Assert.All(redraws, caller => Assert.StartsWith(Hv5RunType, caller.Type, StringComparison.Ordinal));
        Assert.DoesNotContain(Plugin.UserStrings, value => value.StartsWith("Penumbra.Redraw", StringComparison.Ordinal));
        Assert.DoesNotContain(Plugin.ReferencedTypeNames, name => name.StartsWith(prefix + "GameObjectRedrawn", StringComparison.Ordinal));
        Assert.Contains(RedrawButtonLabel, Plugin.UserStrings);
    }

    private const string RedrawButtonLabel = "Redraw my character";

    private const string TextureConverterType = "RSyncStageCraft.Adapters.PenumbraTextureConverter";

    [Fact]
    public void OnlyTheTextureConverterCallsPenumbrasConversion()
    {
        // Both builds: Penumbra's ConvertTextureFile is referenced only by its adapter, the data variant
        // (ConvertTextureData) by nothing, and the adapter is composed once, by the catalogue run's constructor.
        const string subscriber = "Penumbra.Api.IpcSubscribers.ConvertTextureFile";
        Assert.Contains(subscriber, Plugin.ReferencedTypeNames);
        Assert.DoesNotContain("Penumbra.Api.IpcSubscribers.ConvertTextureData", Plugin.ReferencedTypeNames);
        var callers = Plugin.ReferenceCallers(target => target.Type == subscriber).ToArray();
        Assert.NotEmpty(callers);
        Assert.All(callers, caller => Assert.True(caller.Type == TextureConverterType ||
            caller.Type.StartsWith(TextureConverterType + "+", StringComparison.Ordinal), caller.ToString()));
        Assert.Equal(new[] { new MethodName(Hv5RunType, ".ctor") },
            Plugin.Callers(target => target.Type == TextureConverterType && target.Name == ".ctor").Distinct().ToArray());
        Assert.DoesNotContain(Plugin.UserStrings, value => value.StartsWith("Penumbra.ConvertTexture", StringComparison.Ordinal));
    }

    [Fact]
    public void EveryPenumbraSubscriberReferencedIsOnTheAllowlist()
    {
        // An allowlist, not only a denylist: any Penumbra.Api subscriber not
        // named here (another write, a redraw, a mod or settings change) fails.
        // The same list in both builds, exactly the calls the product path uses.
        const string prefix = "Penumbra.Api.IpcSubscribers.";
        var allowed = new HashSet<string>(StringComparer.Ordinal)
        {
            "ApiVersion", "GetGameObjectResourcePaths", "GetModDirectory",
            // The human stage's reads: its manipulations, the object's collection and both parent-map ends.
            "GetMetaManipulations", "GetCollectionForObject", "GetCutsceneParentIndex", "SetCutsceneParentIndex",
            // Redraw my character only (kept to its adapter by OnlyRedrawMyCharacterCallsPenumbrasObjectRedrawOnceFromItsAdapter).
            "RedrawObject",
            // The one reviewed addition, texture conversion into RSC's own workspace
            // (kept to its adapter by OnlyTheTextureConverterCallsPenumbrasConversion).
            "ConvertTextureFile",
        };
        // The human stage's writes (kept to its adapter by NoBuildReferencesAPenumbraWrite).
        allowed.UnionWith(Hv2PenumbraWrites);
        var referenced = Plugin.ReferencedTypeNames.Where(name => name.StartsWith(prefix, StringComparison.Ordinal))
            .Select(name => name[prefix.Length..]).ToArray();
        Assert.NotEmpty(referenced);
        Assert.DoesNotContain(referenced, name => !allowed.Contains(name));
        foreach (var write in Hv2PenumbraWrites)
            Assert.Contains(write, referenced);
    }

    private const string Hv1NativeType = "RSyncStageCraft.Adapters.HumanActorNativeBackend";
    private const string Hv1BaselineType = HumanPuppetNamespace + "HumanActorBaseline";
    private const string SkeletonNativeType = "RSyncStageCraft.Adapters.HumanSkeletonNative";

    [Fact]
    public void OnlyTheSharedRunComposesTheNativeAdapterAndTheBaseline()
    {
        // In both builds, one composition site. The shared human run (HV-6) alone constructs the
        // native adapter and the baseline; the skeleton readers are static and read only.
        var client = typeof(RSyncStageCraft.Core.RSyncStageCraftRuntime).Assembly;
        Assert.NotNull(client.GetType(Hv1BaselineType));
        Assert.NotNull(client.GetType(HumanPuppetNamespace + "IHumanActorBackend"));
        Assert.True(Plugin.HasType(Hv1NativeType));
        Assert.True(Plugin.HasType(SkeletonNativeType));
        // Debug: the weapon visibility probe composes its own, once, in its constructor.
        Assert.Equal(WithProbe(new MethodName(Hv6RunType, ".ctor")),
            Sorted(Plugin.Callers(target => target.Type == Hv1NativeType && target.Name == ".ctor")));
        // One baseline per human pipeline, composed only by the shared run's Compose.
        Assert.Equal(WithProbe(new MethodName(Hv6RunType, "Compose")),
            Sorted(Plugin.ReferenceCallers(target => target.Type == Hv1BaselineType && target.Name == ".ctor")));
        foreach (var reader in new[] { "HumanDrawObject", "SkeletonSummary", "SkeletonFiles", "SkeletonBoneNames", "Hash" })
            Assert.True(Plugin.HasMethod(SkeletonNativeType, reader), reader);
    }

    private const string Hv2PenumbraType = "RSyncStageCraft.Adapters.HumanActorPenumbraIpc";
    private const string Hv2StageType = HumanPuppetNamespace + "HumanActorPenumbraStage";

    /// <summary>The human stage's Penumbra writes: only in its adapter. No redraw: the stage undraws and draws through the game.</summary>
    private static readonly string[] Hv2PenumbraWrites =
    [
        "CreateTemporaryCollection", "AssignTemporaryCollection", "DeleteTemporaryCollection", "AddTemporaryMod", "RemoveTemporaryMod",
    ];

    /// <summary>The caller is the Penumbra adapter, or a type the compiler nests in it.</summary>
    private static bool InHv2Adapter(MethodName caller) =>
        caller.Type == Hv2PenumbraType || caller.Type.StartsWith(Hv2PenumbraType + "+", StringComparison.Ordinal);

    [Fact]
    public void OnlyTheHumanRunsComposeThePenumbraAdapterAndOnlyTheSharedRunItsStage()
    {
        // Both builds: the catalogue run constructs the adapter for its manipulations read only (no stage, so no
        // Penumbra write); the shared run constructs the adapter and the stage. Every Penumbra call, read or
        // write, is in that adapter.
        var client = typeof(RSyncStageCraft.Core.RSyncStageCraftRuntime).Assembly;
        Assert.NotNull(client.GetType(Hv2StageType));
        Assert.NotNull(client.GetType(HumanPuppetNamespace + "IHumanActorPenumbra"));
        Assert.True(Plugin.HasType(Hv2PenumbraType));
        foreach (var subscriber in Hv2PenumbraWrites.Append("GetMetaManipulations"))
            Assert.Contains("Penumbra.Api.IpcSubscribers." + subscriber, Plugin.ReferencedTypeNames);
        // Neither build subscribes to Penumbra's redraw event: nothing waits on a redraw queued in Penumbra.
        Assert.DoesNotContain(Plugin.ReferencedTypeNames, name => name.StartsWith("Penumbra.Api.IpcSubscribers.GameObjectRedrawn", StringComparison.Ordinal));
        Assert.Equal(AdapterComposers(), Sorted(Plugin.Callers(target => target.Type == Hv2PenumbraType && target.Name == ".ctor")));
        // Each pipeline's own stage, composed only by the shared run's Compose (and, Debug only, the probe's constructor).
        Assert.Equal(StageComposers(), Sorted(Plugin.ReferenceCallers(target => target.Type == Hv2StageType && target.Name == ".ctor")));
        var metaCallers = Plugin.ReferenceCallers(target => target.Type == "Penumbra.Api.IpcSubscribers.GetMetaManipulations").ToArray();
        Assert.NotEmpty(metaCallers);
        Assert.All(metaCallers, caller => Assert.True(InHv2Adapter(caller), caller.ToString()));
    }

    private const string Hv3GlamourerType = "RSyncStageCraft.Adapters.HumanActorGlamourerIpc";
    private const string Hv3StageType = HumanPuppetNamespace + "HumanActorGlamourerStage";

    /// <summary>The human stage's Glamourer state calls, by object index: only in its adapter.</summary>
    private static readonly string[] Hv3GlamourerCalls = ["UnlockState", "ApplyState", "GetState", "RevertState"];

    /// <summary>The caller is the Glamourer adapter, or a type the compiler nests in it.</summary>
    private static bool InHv3Adapter(MethodName caller) =>
        caller.Type == Hv3GlamourerType || caller.Type.StartsWith(Hv3GlamourerType + "+", StringComparison.Ordinal);

    [Theory]
    [InlineData("ApplyState")]
    [InlineData("UnlockState")]
    [InlineData("GetState")]
    [InlineData("RevertState")]
    [InlineData("ApplyStateName")]
    [InlineData("UnlockStateName")]
    [InlineData("GetStateName")]
    [InlineData("GetStateBase64Name")]
    [InlineData("UnlockAll")]
    [InlineData("RevertStateName")]
    [InlineData("RevertToAutomation")]
    [InlineData("RevertToAutomationName")]
    [InlineData("ReapplyState")]
    [InlineData("ReapplyStateName")]
    [InlineData("ApplyDesign")]
    [InlineData("ApplyDesignName")]
    [InlineData("SetItem")]
    [InlineData("SetItemName")]
    [InlineData("SetMetaState")]
    [InlineData("SetMetaStateName")]
    [InlineData("DeletePlayerState")]
    public void NoBuildReferencesAGlamourerStateWrite(string subscriber)
    {
        if (Hv3GlamourerCalls.Contains(subscriber))
        {
            // Both builds, the human stage only: exactly this by-index subscriber (never its by-name variant,
            // which the other cases forbid), called only by the Glamourer adapter.
            Assert.Equal(new[] { "Glamourer.Api.IpcSubscribers." + subscriber }, Plugin.ReferencedTypeNames
                .Where(name => name.EndsWith("." + subscriber, StringComparison.Ordinal)).ToArray());
            var callers = Plugin.ReferenceCallers(target => target.Type == "Glamourer.Api.IpcSubscribers." + subscriber).ToArray();
            Assert.NotEmpty(callers);
            Assert.All(callers, caller => Assert.True(InHv3Adapter(caller), caller.ToString()));
            Assert.DoesNotContain(Plugin.ReferenceCallers(target => target.Type.StartsWith("Glamourer.", StringComparison.Ordinal) &&
                target.Name == subscriber), caller => !InHv3Adapter(caller));
            Assert.DoesNotContain(Plugin.UserStrings, value => value.StartsWith("Glamourer." + subscriber, StringComparison.Ordinal));
            return;
        }
        // H-12, both builds: no other state-writing Glamourer path, no
        // by-name call, no design application and no DeletePlayerState:
        // the plugin names no such Glamourer.Api subscriber, calls no member
        // of one, and holds no such IPC label.
        Assert.DoesNotContain(Plugin.ReferencedTypeNames, name => name.EndsWith("." + subscriber, StringComparison.Ordinal));
        Assert.Empty(Plugin.ReferenceCallers(target => target.Type.StartsWith("Glamourer.", StringComparison.Ordinal) &&
            (target.Type.EndsWith("." + subscriber, StringComparison.Ordinal) || target.Name == subscriber)));
        Assert.DoesNotContain(Plugin.UserStrings, value => value.StartsWith("Glamourer." + subscriber, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("AddDesign")]
    [InlineData("GetDesignList")]
    [InlineData("GetDesignListExtended")]
    [InlineData("GetDesignBase64")]
    public void NoBuildUsesGlamourersSavedDesignLibrary(string subscriber)
    {
        // Cleanup 1: Load saved Glamourer designs, Capture design (state only)
        // and Make a copy are retired in both builds, with their adapters.
        Assert.DoesNotContain(Plugin.ReferencedTypeNames, name => name == "Glamourer.Api.IpcSubscribers." + subscriber);
        Assert.Empty(Plugin.ReferenceCallers(target => target.Type == "Glamourer.Api.IpcSubscribers." + subscriber));
        Assert.DoesNotContain(Plugin.UserStrings, value => value.StartsWith("Glamourer." + subscriber, StringComparison.Ordinal));
        Assert.False(Plugin.HasType("RSyncStageCraft.Adapters.DalamudGlamourerDesignIpc"));
        var client = typeof(RSyncStageCraft.Core.RSyncStageCraftRuntime).Assembly;
        Assert.Null(client.GetType("RSyncStageCraft.Core.Appearance.AppearanceCopier"));
        Assert.Null(client.GetType("RSyncStageCraft.Core.Appearance.IGlamourerDesignIpc"));
        foreach (var label in new[] { "Load saved Glamourer designs", "Capture design (state only)", "Create the copy" })
            Assert.DoesNotContain(Plugin.UserStrings, value => value.Contains(label, StringComparison.Ordinal));
    }

    [Fact]
    public void EveryGlamourerSubscriberReferencedIsOnTheAllowlistAndNoneIsAnEvent()
    {
        // An allowlist, not only a denylist: any other Glamourer.Api
        // subscriber (a write, a by-name call, an event) fails.
        // The same list in both builds.
        const string prefix = "Glamourer.Api.IpcSubscribers.";
        var allowed = new HashSet<string>(StringComparer.Ordinal)
        {
            // Cleanup 1: the saved-design library calls (AddDesign, GetDesignList,
            // GetDesignListExtended, GetDesignBase64) are gone from both builds.
            "ApiVersion", "GetStateBase64", "CanUnlock",
        };
        allowed.UnionWith(Hv3GlamourerCalls);
        var referenced = Plugin.ReferencedTypeNames.Where(name => name.StartsWith(prefix, StringComparison.Ordinal))
            .Select(name => name[prefix.Length..]).ToArray();
        Assert.NotEmpty(referenced);
        Assert.DoesNotContain(referenced, name => !allowed.Contains(name));
        // No build subscribes to a Glamourer event: no RSC code runs inside a Glamourer call.
        Assert.Empty(Plugin.ReferenceCallers(target => target.Type.StartsWith("Glamourer.", StringComparison.Ordinal) && target.Name == "Subscriber"));
        Assert.DoesNotContain(Plugin.ReferencedTypeNames, name => name.StartsWith("Glamourer.", StringComparison.Ordinal) &&
            (name.Contains("StateChanged", StringComparison.Ordinal) || name.Contains("StateFinalized", StringComparison.Ordinal) ||
             name.Contains("GPoseChanged", StringComparison.Ordinal) || name.Contains("EventSubscriber", StringComparison.Ordinal)));
    }

    [Fact]
    public void OnlyTheHumanRunsComposeTheGlamourerAdapterAndOnlyTheSharedRunItsStage()
    {
        // Both builds: the catalogue run constructs the adapter for its structured state read with key 0 only (no
        // stage, so no Glamourer write); the shared run constructs the adapter and the stage. The adapter reads no
        // state as base64 and makes no design call.
        var client = typeof(RSyncStageCraft.Core.RSyncStageCraftRuntime).Assembly;
        Assert.NotNull(client.GetType(Hv3StageType));
        Assert.NotNull(client.GetType(HumanPuppetNamespace + "IHumanActorGlamourer"));
        Assert.True(Plugin.HasType(Hv3GlamourerType));
        foreach (var subscriber in Hv3GlamourerCalls)
            Assert.Contains("Glamourer.Api.IpcSubscribers." + subscriber, Plugin.ReferencedTypeNames);
        Assert.Equal(AdapterComposers(), Sorted(Plugin.Callers(target => target.Type == Hv3GlamourerType && target.Name == ".ctor")));
        // Each pipeline's own stage, composed only by the shared run's Compose (and, Debug only, the probe's constructor).
        Assert.Equal(StageComposers(), Sorted(Plugin.ReferenceCallers(target => target.Type == Hv3StageType && target.Name == ".ctor")));
        Assert.DoesNotContain(Plugin.ReferenceCallers(target => target.Type.StartsWith("Glamourer.", StringComparison.Ordinal) &&
            (target.Type.Contains("Base64", StringComparison.Ordinal) || target.Type.Contains("Design", StringComparison.Ordinal))), InHv3Adapter);
    }

    private const string Hv4CustomizePlusType = "RSyncStageCraft.Adapters.HumanActorCustomizePlusIpc";
    private const string Hv4StageType = HumanPuppetNamespace + "HumanActorCustomizePlusStage";

    /// <summary>The human stage's Customize+ profile labels.</summary>
    private static readonly string[] Hv4CustomizePlusLabels =
    [
        "CustomizePlus.Profile.SetTemporaryProfileOnCharacter", "CustomizePlus.Profile.DeleteTemporaryProfileByUniqueId",
    ];

    [Fact]
    public void OnlyTheHumanRunsComposeTheCustomizePlusAdapterAndOnlyTheSharedRunItsStage()
    {
        // Both builds: the catalogue run constructs the adapter for the capture's profile read only, and no stage;
        // the shared run constructs the adapter and the stage.
        var client = typeof(RSyncStageCraft.Core.RSyncStageCraftRuntime).Assembly;
        Assert.NotNull(client.GetType(Hv4StageType));
        Assert.NotNull(client.GetType(HumanPuppetNamespace + "IHumanActorCustomizePlus"));
        Assert.True(Plugin.HasType(Hv4CustomizePlusType));
        foreach (var label in Hv4CustomizePlusLabels)
            Assert.Contains(label, Plugin.UserStrings);
        Assert.Equal(AdapterComposers(), Sorted(Plugin.Callers(target => target.Type == Hv4CustomizePlusType && target.Name == ".ctor")));
        // Each pipeline's own stage, composed only by the shared run's Compose (and, Debug only, the probe's constructor).
        Assert.Equal(StageComposers(), Sorted(Plugin.ReferenceCallers(target => target.Type == Hv4StageType && target.Name == ".ctor")));
    }

    private const string Hv5RunType = "RSyncStageCraft.HumanCatalogueRun";

    /// <summary>The catalogue's Client types: label, entry, store, planner, capture and the owner-approved profile.</summary>
    private static readonly string[] Hv5ClientTypes =
    [
        HumanPuppetNamespace + "HumanCatalogueLabel", HumanPuppetNamespace + "HumanCatalogueEntry", HumanPuppetNamespace + "HumanCatalogueEntryCodec",
        HumanPuppetNamespace + "HumanCatalogueStore", HumanPuppetNamespace + "HumanCataloguePlanner", HumanPuppetNamespace + "HumanCatalogueCapture",
        // The owner-approved Customize+ profile.
        HumanPuppetNamespace + "HumanCatalogueProfile", HumanPuppetNamespace + "HumanCatalogueProfileReader",
        HumanPuppetNamespace + "IHumanCatalogueProfileReads", HumanPuppetNamespace + "HumanCatalogueProfileAnswer",
        HumanPuppetNamespace + "HumanCatalogueProfileCounts", HumanPuppetNamespace + "HumanCatalogueProfileRead",
        HumanPuppetNamespace + "HumanCatalogueCaptureCommand", HumanPuppetNamespace + "HumanCustomizePlusPayload",
    ];

    /// <summary>Stored Customize+ profile content label.</summary>
    private const string ProfileContentLabel = "CustomizePlus.Profile.GetByUniqueId";

    [Fact]
    public void TheCatalogueRunIsComposedOnceAndReadsOnlyThroughItsAllowlist()
    {
        // Both builds: one composition site, the connection's constructor, with no dev-plugin condition. The run
        // constructs no stage, baseline or native backend: its capture spawns and applies nothing.
        var client = typeof(RSyncStageCraft.Core.RSyncStageCraftRuntime).Assembly;
        foreach (var type in Hv5ClientTypes)
            Assert.NotNull(client.GetType(type));
        Assert.True(Plugin.HasType(Hv5RunType));
        Assert.True(Plugin.HasMethod(Hv3GlamourerType, "StateJson"));
        // The profile content read's label is present (the compiler stores a literal once, so this
        // is presence, not a count of uses); no other label begins with it, and Customize+'s private method name is not a label.
        Assert.Contains(ProfileContentLabel, Plugin.UserStrings);
        Assert.True(Plugin.HasField(Hv4CustomizePlusType, "profileContent"));
        Assert.DoesNotContain(Plugin.UserStrings, value => value.StartsWith(ProfileContentLabel, StringComparison.Ordinal) && value != ProfileContentLabel);
        Assert.DoesNotContain(Plugin.UserStrings, value => value.StartsWith("CustomizePlus.Profile.GetProfileByUniqueId", StringComparison.Ordinal));
        Assert.True(Plugin.HasMethod(Hv4CustomizePlusType, "ActiveProfile"));
        // The skeleton group planner is Client-internal: the plugin never calls it.
        Assert.Empty(Plugin.ReferenceCallers(target => target.Name == "PlanSkeletonGroupAsync"));
        Assert.Equal(new[] { new MethodName("RSyncStageCraft.PluginConnection", ".ctor") },
            Plugin.Callers(target => target.Type == Hv5RunType && target.Name == ".ctor").Distinct().ToArray());
        Assert.DoesNotContain(Plugin.ReferenceCallers(target => target.Type == Hv1BaselineType || target.Type == Hv2StageType ||
            target.Type == Hv3StageType || target.Type == Hv4StageType), caller => caller.Type.StartsWith(Hv5RunType, StringComparison.Ordinal));
        // Every plugin adapter member the run (or what the compiler nests in it) calls is on this read-only
        // allowlist (apart from Redraw my character's one Penumbra redraw of the player's own object):
        // no stage, other write, spawn, native write or collection member is reachable from it. The only
        // Customize+ member is the adapter's constructor; its profile reads are reached only through the Client's
        // profile reader.
        static bool InHv5Run(MethodName caller) => caller.Type.StartsWith(Hv5RunType, StringComparison.Ordinal);
        var allowed = new HashSet<MethodName>
        {
            new("RSyncStageCraft.Adapters.DalamudAppearanceIpc", ".ctor"),
            new("RSyncStageCraft.Adapters.DalamudAppearanceIpc", "PenumbraState"),
            new("RSyncStageCraft.Adapters.DalamudAppearanceIpc", "GlamourerState"),
            new("RSyncStageCraft.Adapters.DalamudAppearanceIpc", "GetModDirectory"),
            new("RSyncStageCraft.Adapters.DalamudAppearanceIpc", "GetGameObjectResourcePaths"),
            new("RSyncStageCraft.Adapters.DalamudAppearanceIpc", "GetStateBase64"),
            new("RSyncStageCraft.Adapters.DalamudAppearancePlayerLocator", ".ctor"),
            new("RSyncStageCraft.Adapters.DalamudAppearancePlayerLocator", "LocalPlayer"),
            new("RSyncStageCraft.Adapters.DalamudAppearancePlayerLocator", "IsStill"),
            new("RSyncStageCraft.Adapters.DalamudAppearancePlayerLocator", "CharacterRace"),
            new("RSyncStageCraft.Adapters.DalamudAppearancePlayerLocator", "JobOf"),
            new(Hv2PenumbraType, ".ctor"),
            new(Hv2PenumbraType, "MetaManipulations"),
            new(Hv3GlamourerType, ".ctor"),
            new(Hv3GlamourerType, "StateJson"),
            new(SkeletonNativeType, "SkeletonSummary"),
            new(SkeletonNativeType, "SkeletonBoneNames"),
            new(Hv4CustomizePlusType, ".ctor"),
            new("RSyncStageCraft.Adapters.DalamudGameVersion", "Read"),
            // Redraw my character, the run's one write to the game, through Penumbra.
            new(PlayerRedrawType, ".ctor"),
            new(PlayerRedrawType, "Redraw"),
            // The run composes the texture converter; its calls are made by the Client's conversion, through its port.
            new(TextureConverterType, ".ctor"),
            // The reviewed retention cleanup wiring. The run reads only the plugin's journal-cleanup property
            // (handed to the journal's load-time check); no other StorageNative member is allowed.
            new("RSyncStageCraft.Adapters.StorageNative", "get_JournalCleanup"),
        };
        var adapterCalls = Plugin.CalledBy(InHv5Run).Where(target => target.Type.StartsWith("RSyncStageCraft.Adapters.", StringComparison.Ordinal))
            .Distinct().ToArray();
        Assert.DoesNotContain(adapterCalls, target => !allowed.Contains(target));
        Assert.Contains(new MethodName(Hv2PenumbraType, "MetaManipulations"), adapterCalls);
        Assert.Contains(new MethodName(Hv3GlamourerType, "StateJson"), adapterCalls);
        Assert.Contains(new MethodName("RSyncStageCraft.Adapters.StorageNative", "get_JournalCleanup"), adapterCalls);
        // The run reaches Penumbra, Glamourer and Customize+ only through those adapters.
        Assert.DoesNotContain(Plugin.CalledBy(InHv5Run), target => target.Type.StartsWith("Penumbra.", StringComparison.Ordinal) ||
            target.Type.StartsWith("Glamourer.", StringComparison.Ordinal) || target.Type.StartsWith("CustomizePlus", StringComparison.Ordinal));
        // Only the run (and what the compiler nests in it) calls the structured state read.
        var structured = Plugin.Callers(target => target.Type == Hv3GlamourerType && target.Name == "StateJson").ToArray();
        Assert.NotEmpty(structured);
        Assert.All(structured, caller => Assert.StartsWith(Hv5RunType, caller.Type, StringComparison.Ordinal));
        // The plugin never calls the profile read itself; in the Client only the profile reader does, and only the
        // capture's run (and what the compiler nests in it) calls the reader and the bone-name read.
        Assert.Empty(Plugin.Callers(target => target.Name == "ActiveProfile"));
        Assert.Equal(new[] { new MethodName(HumanPuppetNamespace + "HumanCatalogueProfileReader", "Read") },
            Client.Callers(target => target.Name == "ActiveProfile").Distinct().ToArray());
        var readers = Plugin.Callers(target => target.Type == HumanPuppetNamespace + "HumanCatalogueProfileReader" ||
            target.Name == "SkeletonBoneNames").ToArray();
        Assert.NotEmpty(readers);
        Assert.All(readers, caller => Assert.StartsWith(Hv5RunType, caller.Type, StringComparison.Ordinal));
    }

    /// <summary>The spawn's Client types the shared run uses: the plan, the entry's Glamourer state, the holds, the journal, the session and the preparation.</summary>
    private static readonly string[] Hv5SpawnClientTypes =
    [
        HumanPuppetNamespace + "HumanActorSpawnPlan", HumanPuppetNamespace + "HumanGlamourerPayload", HumanPuppetNamespace + "HumanGlamourerComparison",
        HumanPuppetNamespace + "HumanCatalogueHold", HumanPuppetNamespace + "HumanCatalogueJournal", HumanPuppetNamespace + "HumanCatalogueHoldSet",
        HumanPuppetNamespace + "HumanCatalogueSpawnSession", HumanPuppetNamespace + "HumanCatalogueSpawnPreparation",
        HumanPuppetNamespace + "HumanCatalogueSkeletonSummary", HumanPuppetNamespace + "IHumanActorShowCheck",
        HumanPuppetNamespace + "HumanCatalogueDeformerRecheck",
        HumanPuppetNamespace + "HumanCatalogueRetentionMarker", HumanPuppetNamespace + "HumanGlamourerComparisonResult",
        HumanPuppetNamespace + "HumanCustomizeInitialization",
    ];

    [Fact]
    public void TheSpawnsHoldsAndDrawObjectReadAreTheSharedRunsAlone()
    {
        // Both builds: the local test spawn is gone; the shared run alone composes the stages for an entry, hands
        // the draw-object read to a plan, and only the hold set detaches a handle (D13 a).
        var client = typeof(RSyncStageCraft.Core.RSyncStageCraftRuntime).Assembly;
        foreach (var type in Hv5SpawnClientTypes)
            Assert.NotNull(client.GetType(type));
        Assert.True(Plugin.HasMethod(Hv3GlamourerType, "GetStateJson"));
        var detachers = Client.ReferenceCallers(target => target.Name == "SetHandleAsInvalid").ToArray();
        Assert.Equal(new[] { new MethodName(HumanPuppetNamespace + "HumanCatalogueHoldSet", "DetachHandle") }, detachers);
        Assert.Empty(Plugin.ReferenceCallers(target => target.Name == "SetHandleAsInvalid"));
        // The read-only draw-object read, handed to a plan only by the shared run (and what the compiler nests in it).
        Assert.True(Plugin.HasMethod(SkeletonNativeType, "HumanDrawObject"));
        var drawReaders = Plugin.Callers(target => target.Type == SkeletonNativeType && target.Name == "HumanDrawObject").ToArray();
        Assert.NotEmpty(drawReaders);
        // Debug: and the weapon visibility probe's plan (a Release build has no probe type, as its own test checks).
        Assert.All(drawReaders, caller => Assert.True(caller.Type.StartsWith(Hv6RunType, StringComparison.Ordinal) || InWeaponProbe(caller),
            caller.ToString()));
        // The entry's structured state is read back only through the Glamourer stage, and the adapter's key-0 read.
        Assert.Equal(new[] { new MethodName(Hv3GlamourerType, "StateJson") },
            Plugin.Callers(target => target.Type == Hv3GlamourerType && target.Name == "GetStateJson").Distinct().ToArray());
    }

    private const string Hv4WorldDataType = "RSyncStageCraft.Adapters.HumanActorWorldData";

    [Fact]
    public void TheHomeWorldWriteAndW3sReadsAreInBothBuildsAndOnlyTheSpawnWrites()
    {
        // Both builds: only the baseline's spawn calls the home world write, no plugin method calls it,
        // only the native adapter implements it, and only the shared run constructs the World reads. That the spawn
        // writes only with W-3 composed is a runtime branch, proved by the synthetic tests, not here.
        const string backend = HumanPuppetNamespace + "IHumanActorBackend";
        var client = typeof(RSyncStageCraft.Core.RSyncStageCraftRuntime).Assembly;
        Assert.NotNull(client.GetType(backend)?.GetMethod("WriteHomeWorld"));
        Assert.NotNull(client.GetType(HumanPuppetNamespace + "HumanActorW3"));
        Assert.NotNull(client.GetType(HumanPuppetNamespace + "IHumanActorWorldSource"));
        Assert.True(Plugin.HasMethod(Hv1NativeType, "WriteHomeWorld"));
        Assert.True(Plugin.HasType(Hv4WorldDataType));
        Assert.Empty(Plugin.ReferenceCallers(target => target.Name == "WriteHomeWorld"));
        // The write sits in a lambda inside the spawn: the caller is the spawn's compiler-generated method.
        var writer = Assert.Single(Client.Callers(target => target.Name == "WriteHomeWorld"));
        Assert.StartsWith(Hv1BaselineType, writer.Type, StringComparison.Ordinal);
        Assert.StartsWith("<Spawn>", writer.Name, StringComparison.Ordinal);
        // Debug: and the weapon visibility probe's constructor.
        Assert.Equal(WithProbe(new MethodName(Hv6RunType, ".ctor")),
            Sorted(Plugin.Callers(target => target.Type == Hv4WorldDataType && target.Name == ".ctor")));
    }

    [Fact]
    public void TheIdentityWriteIsInBothBuildsAndOnlyTheSpawnWrites()
    {
        // Both builds: only the baseline's spawn calls the whole-customize write, no plugin method calls
        // it and only the native adapter implements it. That it runs only with a plan, after the copies and before
        // the first draw, is a runtime branch, proved by the synthetic tests, not here.
        const string backend = HumanPuppetNamespace + "IHumanActorBackend";
        var client = typeof(RSyncStageCraft.Core.RSyncStageCraftRuntime).Assembly;
        Assert.NotNull(client.GetType(backend)?.GetMethod("WriteAppearance"));
        Assert.Null(client.GetType(backend)?.GetMethod("WriteIdentity"));
        Assert.True(Plugin.HasMethod(Hv1NativeType, "WriteAppearance"));
        Assert.False(Plugin.HasMethod(Hv1NativeType, "WriteIdentity"));
        Assert.Empty(Plugin.ReferenceCallers(target => target.Name == "WriteAppearance"));
        var writer = Assert.Single(Client.Callers(target => target.Type == backend && target.Name == "WriteAppearance"));
        Assert.StartsWith(Hv1BaselineType, writer.Type, StringComparison.Ordinal);
        Assert.StartsWith("<Spawn>", writer.Name, StringComparison.Ordinal);
        Assert.Equal(writer, Assert.Single(Client.Callers(target => target.Name == "WriteAppearance")));
    }

    [Fact]
    public void TheDrawnMoveIsInBothBuildsAndOnlyTheMoveWritesIt()
    {
        // Both builds: only the baseline's move calls the draw object's placement
        // write, no plugin method calls it, and only the native adapter implements it, so the spawn's placement
        // before the first draw never writes a draw object. That the move writes it only while a human draw object
        // exists, and reads it back, is a runtime branch, proved by the synthetic tests.
        const string backend = HumanPuppetNamespace + "IHumanActorBackend";
        var client = typeof(RSyncStageCraft.Core.RSyncStageCraftRuntime).Assembly;
        Assert.NotNull(client.GetType(backend)?.GetMethod("PlaceDrawn"));
        Assert.NotNull(client.GetType(backend)?.GetMethod("ReadDrawnPlacement"));
        Assert.True(Plugin.HasMethod(Hv1NativeType, "PlaceDrawn"));
        Assert.True(Plugin.HasMethod(Hv1NativeType, "ReadDrawnPlacement"));
        Assert.Empty(Plugin.ReferenceCallers(target => target.Name == "PlaceDrawn"));
        // The write sits in a lambda inside the move: the caller is the move's compiler-generated method.
        var writer = Assert.Single(Client.Callers(target => target.Type == backend && target.Name == "PlaceDrawn"));
        Assert.StartsWith(Hv1BaselineType, writer.Type, StringComparison.Ordinal);
        Assert.StartsWith("<Move>", writer.Name, StringComparison.Ordinal);
        Assert.Equal(writer, Assert.Single(Client.Callers(target => target.Name == "PlaceDrawn")));
    }

    [Fact]
    public void TheSharedActorLimitIsComposedInBothBuilds()
    {
        // Coexistence, both builds: the plugin's composition passes the shared human's places to the creature host,
        // the creature host's unresolved places to the shared run, and its frame calls the release notice.
        const string host = "RSyncStageCraft.Core.Actors.ActorLocalObjectHost";
        var client = typeof(RSyncStageCraft.Core.RSyncStageCraftRuntime).Assembly;
        Assert.NotNull(client.GetType(host)?.GetMethod("OtherActorReleased"));
        Assert.NotNull(client.GetType(host)?.GetProperty("UnresolvedPlaces"));
        Assert.True(Plugin.HasMethod(Hv6RunType, "get_Occupied"));
        var released = Plugin.ReferenceCallers(target => target.Type == host && target.Name == "OtherActorReleased").ToArray();
        var occupied = Plugin.Callers(target => target.Type == Hv6RunType && target.Name == "get_Occupied").ToArray();
        var unresolved = Plugin.ReferenceCallers(target => target.Type == host && target.Name == "get_UnresolvedPlaces").ToArray();
        Assert.Equal(new[] { new MethodName("RSyncStageCraft.PluginConnection", "OnFrameworkUpdate") }, released);
        // The plugin's composition reads the shared run's places for the creature host. The shared run's own
        // admission reads them too (AdmitNew passes them to the admission planner), and no other method does.
        Assert.Contains(occupied, caller => caller.Type.StartsWith("RSyncStageCraft.PluginConnection", StringComparison.Ordinal));
        Assert.Equal(new[] { new MethodName(Hv6RunType, "AdmitNew") },
            occupied.Where(caller => !caller.Type.StartsWith("RSyncStageCraft.PluginConnection", StringComparison.Ordinal)).Distinct().ToArray());
        Assert.NotEmpty(unresolved);
        Assert.All(unresolved, caller => Assert.StartsWith("RSyncStageCraft.PluginConnection", caller.Type, StringComparison.Ordinal));
    }

    private const string Hv6RunType = "RSyncStageCraft.HumanSharedActorRun";

    /// <summary>HV-6's Client types: the facts, the package and its builder, the received entry, the preparation and the steps.</summary>
    private static readonly string[] Hv6ClientTypes =
    [
        HumanPuppetNamespace + "HumanSharedFacts", HumanPuppetNamespace + "HumanSharedPackage", HumanPuppetNamespace + "HumanSharedPackageBuilder",
        HumanPuppetNamespace + "HumanSharedEntry", HumanPuppetNamespace + "HumanSharedSpawnPreparation", HumanPuppetNamespace + "HumanSharedCommand",
        HumanPuppetNamespace + "HumanSharedStep", HumanPuppetNamespace + "HumanSharedPublisher",
    ];

    private const string HostPortType = "RSyncStageCraft.Core.Actors.IHumanActorHostPort";
    private const string UnavailableHostType = "RSyncStageCraft.Core.Actors.UnavailableHumanActorHost";

    [Fact]
    public void TheProtocol8HumanHostPortIsBoundToTheSharedHostInBothBuilds()
    {
        // Both builds receive protocol 8's shared humans into the desired set and tick a host. The connection binds
        // the unavailable host first (it draws nothing, and stays bound if the shared host cannot be composed) and
        // then the shared run's host; the editor's human sends exist in both builds.
        var client = typeof(RSyncStageCraft.Core.RSyncStageCraftRuntime).Assembly;
        Assert.NotNull(client.GetType(HostPortType));
        Assert.NotNull(client.GetType(UnavailableHostType));
        Assert.NotNull(client.GetType("RSyncStageCraft.Core.Receiver.HumanActorDesiredSet"));
        Assert.Equal(new[] { new MethodName("RSyncStageCraft.PluginConnection", ".ctor") },
            Plugin.ReferenceCallers(target => target.Type == UnavailableHostType && target.Name == ".ctor").ToArray());
        Assert.Contains(Plugin.ReferenceCallers(target => target.Type == HostPortType && target.Name == "Tick"),
            caller => caller.Type == "RSyncStageCraft.PluginConnection");
        var editor = client.GetType("RSyncStageCraft.Core.Furniture.FurnitureEditor")!;
        Assert.NotNull(editor.GetMethod("PlaceHumanAsync"));
        Assert.NotNull(editor.GetMethod("SetHumanTransformAsync"));
        Assert.NotNull(editor.GetMethod("SetHumanDisplayAsync"));
        Assert.True(Plugin.HasType(Hv6RunType));
        Assert.True(Plugin.HasMethod(Hv5RunType, "get_SharedHost"));
    }

    [Fact]
    public void TheHv6SharedHumanHostAndItsStepsAreInBothBuilds()
    {
        // HV-6, both builds: one composition site. The catalogue run constructs the shared host, which alone
        // composes its stages and sends the human creates and transforms.
        var client = typeof(RSyncStageCraft.Core.RSyncStageCraftRuntime).Assembly;
        foreach (var type in Hv6ClientTypes)
            Assert.NotNull(client.GetType(type));
        Assert.True(Plugin.HasType(Hv6RunType));
        Assert.True(Plugin.HasType("RSyncStageCraft.HumanSharedServices"));
        Assert.Contains("RSC HV-6", Plugin.UserStrings);
        Assert.Equal(new[] { new MethodName(Hv5RunType, ".ctor") },
            Plugin.Callers(target => target.Type == Hv6RunType && target.Name == ".ctor").Distinct().ToArray());
        static bool InHv6Run(MethodName caller) => caller.Type.StartsWith(Hv6RunType, StringComparison.Ordinal);
        var senders = Plugin.ReferenceCallers(target => target.Name is "PlaceHumanAsync" or "SetHumanTransformAsync").ToArray();
        Assert.NotEmpty(senders);
        Assert.All(senders, caller => Assert.True(InHv6Run(caller), caller.ToString()));
        // The host reaches Penumbra, Glamourer and Customize+ only through the adapters.
        Assert.DoesNotContain(Plugin.CalledBy(InHv6Run), target => target.Type.StartsWith("Penumbra.", StringComparison.Ordinal) ||
            target.Type.StartsWith("Glamourer.", StringComparison.Ordinal) || target.Type.StartsWith("CustomizePlus", StringComparison.Ordinal));
        // It reads no Customize+ profile content, no bone names and captures nothing: the profile it applies is the bundle's.
        Assert.DoesNotContain(Plugin.CalledBy(InHv6Run), target => target.Name is "ActiveProfile" or "SkeletonBoneNames" ||
            target.Type == HumanPuppetNamespace + "HumanCatalogueProfileReader" || target.Type == HumanPuppetNamespace + "HumanCatalogueCapture");
        // It never uses the W1 receiver's hold (it holds through the appearance cache).
        Assert.DoesNotContain(Plugin.CalledBy(InHv6Run), target => target.Name == "HoldBundleAsync");
    }

    private static readonly string[] I1ClientTypes =
    [
        HumanPuppetNamespace + "HumanUploadGate", HumanPuppetNamespace + "HumanLookUploadStatus", HumanPuppetNamespace + "HumanLookUploadOutcome",
        HumanPuppetNamespace + "HumanLookRow", HumanPuppetNamespace + "HumanLookCatalogue", HumanPuppetNamespace + "HumanCoexistence",
        HumanPuppetNamespace + "HumanActorsHere", HumanPuppetNamespace + "HumanHostStatusKind", HumanPuppetNamespace + "HumanHostObjectStatus",
        HumanPuppetNamespace + "HumanHostStatusSnapshot", HumanPuppetNamespace + "HumanHostStatusInputs", HumanPuppetNamespace + "HumanHostStatus",
        HumanPuppetNamespace + "HumanGizmoPhase", HumanPuppetNamespace + "HumanGizmoView", HumanPuppetNamespace + "HumanGizmoController",
        HumanPuppetNamespace + "HumanActorDraft", HumanPuppetNamespace + "HumanActorDraftApply",
        HumanPuppetNamespace + "HumanPlaceGuard", HumanPuppetNamespace + "HumanLookSelection",
        HumanPuppetNamespace + "HumanLookUploadPublishStatus", HumanPuppetNamespace + "HumanLookUploadPublishOutcome",
        HumanPuppetNamespace + "HumanLookUploadPublish",
    ];

    private const string ObjectControlsType = "RSyncStageCraft.Ui.ObjectControlsWindow";
    private const string ObjectControlsTitle = "Object controls###RSyncStageCraftObjectControls";
    private const string SelectionCoordinatorType = "RSyncStageCraft.Ui.SelectionCoordinator";

    private static readonly string[] I1UiTypes =
    [
        "RSyncStageCraft.Ui.HumanActorsSection", "RSyncStageCraft.Ui.HumanGizmoOverlay", "RSyncStageCraft.Ui.HumanLookChoice",
        "RSyncStageCraft.Ui.HumanLookControls",
    ];

    [Fact]
    public void TheHumanActorsWorkflowExistsInBothBuilds()
    {
        // The human product path is in both builds, for the client helpers, the UI and the connection's members.
        var client = typeof(RSyncStageCraft.Core.RSyncStageCraftRuntime).Assembly;
        foreach (var type in I1ClientTypes)
            Assert.True(client.GetType(type) is not null, type);
        foreach (var type in I1UiTypes)
            Assert.True(Plugin.HasType(type), type);
        Assert.True(Plugin.HasMethod("RSyncStageCraft.PluginConnection", "get_HumanShared"));
        Assert.True(Plugin.HasMethod("RSyncStageCraft.PluginConnection", "get_HumanGizmo"));
        Assert.True(Plugin.HasMethod("RSyncStageCraft.PluginConnection", "get_HumanLooks"));
        Assert.True(Plugin.HasField("RSyncStageCraft.Ui.ActorWindow", "humans"));
        Assert.True(Plugin.HasField("RSyncStageCraft.Ui.AppearanceWindow", "formats"));
        Assert.True(Plugin.HasField("RSyncStageCraft.Ui.PluginUi", "humanGizmoOverlay"));
        Assert.True(Plugin.HasMethod(Hv6RunType, "PlaceLookAsync"));
        Assert.True(Plugin.HasMethod(Hv6RunType, "get_HostStatus"));
        foreach (var text in new[] { "Place actor", "Human", "Creature", "Spawn from my appearance", "Spawn from saved appearance",
                     "Sync my appearance", "Apply saved appearance", "Replace appearance", "Refresh saved appearances", "Save My Appearance" })
            Assert.True(Plugin.UserStrings.Contains(text), text);
        // Neither build includes "(Debug)" section titles or the title "Place a human".
        // Upload & Publish replaced the "Upload entry" button in both builds.
        foreach (var text in new[] { "Human actors (Debug)", "Human looks (Debug)", "Place a human", "Upload entry" })
            Assert.False(Plugin.UserStrings.Contains(text), text);
    }

    [Fact]
    public void TheActorsTabComposesOneListAndSeparateHumanAndCreaturePickers()
    {
        const string actors = "RSyncStageCraft.Ui.ActorWindow";
        // ImGui is an external API: its calls are member references, read through ReferenceCallers.
        Assert.DoesNotContain(Plugin.ReferenceCallers(target => target.Type == "Dalamud.Bindings.ImGui.ImGui" && target.Name == "CollapsingHeader"),
            caller => caller.Type == actors && caller.Name == "Draw");
        foreach (var (name, method) in new[] { ("RadioButton", "Draw"), ("OpenPopup", "DrawCatalogue") })
            Assert.Contains(Plugin.ReferenceCallers(target => target.Type == "Dalamud.Bindings.ImGui.ImGui" && target.Name == name),
                caller => caller.Type == actors && caller.Name == method);
        Assert.Contains(Plugin.Callers(target => target.Type == actors && target.Name == "DrawCatalogue"),
            caller => caller.Type == actors && caller.Name == "Draw");
        Assert.Contains(Plugin.Callers(target => target.Type == "RSyncStageCraft.Ui.ActorsHereCounts" && target.Name == "Text"),
            caller => caller.Type == actors && caller.Name == "DrawPlaced");
        // The selected actor's part is one method. OC: drawn only through DrawSelectedHere,
        // which only Object controls draws (one editor per frame; the tab shows "Editing in Object controls").
        Assert.Equal(new[] { new MethodName(actors, "DrawSelectedHere") },
            Plugin.Callers(target => target.Type == actors && target.Name == "DrawSelection").ToArray());
        Assert.Equal(new[] { new MethodName(ObjectControlsType, "Draw") },
            Plugin.Callers(target => target.Type == actors && target.Name == "DrawSelectedHere").ToArray());
        // The old separate human section is gone; its parts are drawn by the Actors tab (both builds).
        Assert.False(Plugin.HasMethod("RSyncStageCraft.Ui.HumanActorsSection", "Draw"));
        const string section = "RSyncStageCraft.Ui.HumanActorsSection";
        foreach (var (part, caller) in new[] { ("Begin", "Draw"), ("DrawStatus", "DrawMessages"), ("DrawPlace", "Draw"),
                     ("DrawSelected", "DrawSelection"), ("Begin", "DrawSelectedHere") })
            Assert.Contains(Plugin.Callers(target => target.Type == section && target.Name == part),
                method => method.Type == actors && method.Name == caller);
        // The selection's later take-over is gone (the coordinator routes by kind), and the five-row list draws one
        // human row at a time from its virtualized row callback.
        Assert.False(Plugin.HasMethod(section, "SyncSelection"));
        Assert.False(Plugin.HasMethod(section, "DrawRows"));
        Assert.Contains(Plugin.Callers(target => target.Type == section && target.Name == "DrawRow"),
            method => method.Type.StartsWith(actors, StringComparison.Ordinal) && method.Name.StartsWith("<DrawPlaced>", StringComparison.Ordinal));
        Assert.Contains(Plugin.Callers(target => target.Type == "RSyncStageCraft.Ui.VirtualList" && target.Name == "Draw"),
            method => method.Type == actors && method.Name == "DrawPlaced");
        // In the Actors tab the human gizmo's pump is called from Begin only (the overlay keeps its own call).
        // The controller is in the Client assembly: its calls are member references, read through ReferenceCallers.
        Assert.Equal(new[] { new MethodName(section, "Begin") },
            Plugin.ReferenceCallers(target => target.Type == HumanPuppetNamespace + "HumanGizmoController" && target.Name == "Pump")
                .Where(method => method.Type.StartsWith(section, StringComparison.Ordinal) || method.Type.StartsWith(actors, StringComparison.Ordinal))
                .Distinct().ToArray());
    }

    [Fact]
    public void SceneListsKeepTheirEditorsAndTheLocalFurniturePreviewPrecedesPlacement()
    {
        // Scene here no longer draws an editor; it shows "Editing in Object controls" and Open in
        // its tab keeps the tab switch. Its rows select through the coordinator.
        const string scene = "RSyncStageCraft.Ui.SceneHereTab";
        const string furniture = "RSyncStageCraft.Ui.FurnitureWindow";
        const string actors = "RSyncStageCraft.Ui.ActorWindow";
        Assert.DoesNotContain(Plugin.Callers(target => target.Name == "DrawSelectedHere"),
            caller => caller.Type.StartsWith(scene, StringComparison.Ordinal));
        Assert.Equal(new[] { new MethodName(ObjectControlsType, "Draw") },
            Plugin.Callers(target => target.Type == furniture && target.Name == "DrawSelectedHere").ToArray());
        Assert.Contains(Plugin.Callers(target => target.Type == "RSyncStageCraft.Ui.ObjectControlsPlaceholder" && target.Name == "Draw"),
            caller => caller.Type == scene && caller.Name == "DrawEditor");
        Assert.Contains(Plugin.Callers(target => target.Type == "RSyncStageCraft.Ui.MainWindowNavigation" && target.Name == "RequestSelect"),
            caller => caller.Type == scene && caller.Name == "DrawEditor");
        // A row click selects through the coordinator: the editor line's button is Scene here's only tab switch.
        Assert.All(Plugin.Callers(target => target.Type == "RSyncStageCraft.Ui.MainWindowNavigation" && target.Name == "RequestSelect")
                .Where(caller => caller.Type.StartsWith(scene, StringComparison.Ordinal)),
            caller => Assert.Equal(new MethodName(scene, "DrawEditor"), caller));
        Assert.Contains(Plugin.Callers(target => target.Type == SelectionCoordinatorType && target.Name == "Select"),
            caller => caller.Type.StartsWith(scene, StringComparison.Ordinal) && caller.Name.StartsWith("<DrawRows>", StringComparison.Ordinal));
        Assert.Contains(Plugin.Callers(target => target.Type == "RSyncStageCraft.Ui.SceneHere" && target.Name == "Split"),
            caller => caller.Type == scene && caller.Name == "Draw");
        // Every select path goes through the coordinator: in the UI only its targets reach a gizmo controller's Select.
        Assert.All(Plugin.ReferenceCallers(target => target.Name == "Select" &&
                    target.Type is "RSyncStageCraft.Core.Furniture.FurnitureGizmoController" or HumanPuppetNamespace + "HumanGizmoController")
                .Where(caller => caller.Type.StartsWith("RSyncStageCraft.Ui.", StringComparison.Ordinal)),
            caller => Assert.StartsWith("RSyncStageCraft.Ui.ConnectionSelectionTargets", caller.Type, StringComparison.Ordinal));
        Assert.Contains(Plugin.ReferenceCallers(target => target.Type == "RSyncStageCraft.Core.Furniture.FurnitureGizmoController" && target.Name == "Select"),
            caller => caller.Type == "RSyncStageCraft.Ui.ConnectionSelectionTargets" && caller.Name == "SelectObject");
        Assert.Contains(Plugin.ReferenceCallers(target => target.Type == HumanPuppetNamespace + "HumanGizmoController" && target.Name == "Select"),
            caller => caller.Type == "RSyncStageCraft.Ui.ConnectionSelectionTargets" && caller.Name == "SelectHuman");
        Assert.Contains(Plugin.Callers(target => target.Type == SelectionCoordinatorType && target.Name == "Select"),
            caller => caller.Type == ObjectControlsType && caller.Name == "CloseNow");
        // The furniture editors are drawn only through DrawSelectedHere (not below the tab's list any more).
        foreach (var target in new[] { "DrawProperties", "DrawLightProperties" })
            Assert.Equal(new[] { new MethodName(furniture, "DrawSelectedHere") },
                Plugin.Callers(method => method.Type == furniture && method.Name == target).ToArray());
        Assert.Contains("Open in its tab", Plugin.UserStrings);
        Assert.DoesNotContain(Plugin.ReferenceCallers(target => target.Type == "Dalamud.Bindings.ImGui.ImGui" && target.Name == "CollapsingHeader"),
            caller => caller.Type == furniture && caller.Name == "Draw");
        var preview = Plugin.Sequence(new MethodName(furniture, "DrawCatalogue"));
        var pickerIndex = preview.ToList().IndexOf(new MethodName(furniture, "DrawPicker"));
        Assert.InRange(pickerIndex, 0, preview.ToList().IndexOf(new MethodName(furniture, "DrawCatalogueSelection")) - 1);
        Assert.Contains(Plugin.ReferenceCallers(target => target.Name == "OpenPopup"),
            caller => caller.Type == furniture && caller.Name == "DrawCatalogue");
        Assert.Equal(new[] { new MethodName(furniture, "DrawCatalogueSelection") },
            Plugin.ReferenceCallers(target => target.Name == "PlaceAsync").Where(caller => caller.Type.StartsWith(furniture, StringComparison.Ordinal)).Distinct().ToArray());
        Assert.Equal(new[] { new MethodName(furniture, "Draw") },
            Plugin.Callers(target => target.Type == furniture && target.Name == "DrawCatalogue").Distinct().ToArray());
        Assert.Equal(new[] { new MethodName(furniture, "DrawCatalogueSelection") },
            Plugin.Callers(target => target.Type == furniture && target.Name == "DrawPlaceLight").Distinct().ToArray());
        Assert.Contains("Place furniture", Plugin.UserStrings);
        Assert.DoesNotContain("Place where I stand", Plugin.UserStrings);
        // Place actor here is drawn by the catalogue before its results.
        Assert.Contains(Plugin.Callers(target => target.Type == actors && target.Name == "DrawCatalogueSelection"),
            caller => caller.Type == actors && caller.Name == "DrawCatalogue");
    }

    [Fact]
    public void ObjectControlsClosesBeforeAnyEditorAndThePerFrameChecksAndTheClaimComeBeforeTheOverlays()
    {
        // OC, both builds. The calls are read in IL order.
        const string furniture = "RSyncStageCraft.Ui.FurnitureWindow";
        const string actors = "RSyncStageCraft.Ui.ActorWindow";
        const string ui = "RSyncStageCraft.Ui.PluginUi";
        static int Last(IReadOnlyList<MethodName> calls, string type, string name)
        {
            var index = calls.ToList().FindLastIndex(call => call.Type == type && call.Name == name);
            Assert.True(index >= 0, $"{type}.{name} is not called");
            return index;
        }

        // A press on the native X discards the owning editor's edit and deselects before either editor.
        const string windowState = "RSyncStageCraft.Ui.ImGuiWindowState";
        var draw = Plugin.Sequence(new MethodName(ObjectControlsType, "Draw"));
        var cancel = First(draw, ObjectControlsType, "CloseNow");
        Assert.True(First(draw, windowState, "TitleBarClosePressed") < cancel);
        Assert.True(cancel < First(draw, actors, "DrawSelectedHere"));
        Assert.True(cancel < First(draw, furniture, "DrawSelectedHere"));
        var close = Plugin.Sequence(new MethodName(ObjectControlsType, "CloseNow"));
        Assert.True(Last(close, actors, "DiscardEdits") < First(close, SelectionCoordinatorType, "Select"));
        Assert.True(Last(close, furniture, "DiscardEdits") < First(close, SelectionCoordinatorType, "Select"));
        var closers = Plugin.Callers(target => target.Type == ObjectControlsType && target.Name == "CloseNow").ToArray();
        Assert.Contains(new MethodName(ObjectControlsType, "Draw"), closers);
        Assert.Contains(new MethodName(ObjectControlsType, "OnClose"), closers);
        // Require activation of this window's X, not just a click in its vicinity.
        var pressed = Plugin.Sequence(new MethodName(windowState, "TitleBarClosePressed"));
        Assert.True(First(pressed, windowState, "Pressed") < First(pressed, "Dalamud.Bindings.ImGui.ImGuiP", "GetActiveID"));
        First(pressed, "Dalamud.Bindings.ImGui.ImGui", "GetID");
        First(Plugin.Sequence(new MethodName(windowState, "Pressed")), "Dalamud.Bindings.ImGui.ImGui", "IsMouseClicked");

        // The plugin's draw: last frame's rectangles kept, the here rule, the observers, Object controls' rectangle and the
        // claim, then the overlays, then the windows.
        var frame = Plugin.Sequence(new MethodName(ui, "Draw"));
        var order = new[]
        {
            First(frame, "RSyncStageCraft.Ui.RscWindowTracker", "BeginFrame"),
            First(frame, SelectionCoordinatorType, "ObserveHere"),
            First(frame, actors, "ObserveSelection"),
            First(frame, furniture, "ObserveSelection"),
            First(frame, ObjectControlsType, "Prepare"),
            First(frame, ui, "ClaimPress"),
            First(frame, "RSyncStageCraft.Ui.FurnitureGizmoOverlay", "Draw"),
            First(frame, "RSyncStageCraft.Ui.HumanGizmoOverlay", "Draw"),
            First(frame, "Dalamud.Interface.Windowing.WindowSystem", "Draw"),
        };
        Assert.Equal<int>(order.Order(), order);

        // Each overlay skips before it pushes any style or begins its window, and reaches ImGuizmo only through the pass.
        foreach (var overlay in new[] { "RSyncStageCraft.Ui.FurnitureGizmoOverlay", "RSyncStageCraft.Ui.HumanGizmoOverlay" })
        {
            var calls = Plugin.Sequence(new MethodName(overlay, "Draw"));
            var skip = First(calls, "RSyncStageCraft.Ui.GizmoInputClaim", "SkipGizmo");
            Assert.True(skip < First(calls, "Dalamud.Interface.Utility.Raii.ImRaii", "PushStyle"), overlay);
            Assert.True(skip < First(calls, "RSyncStageCraft.Ui.GizmoPass", "Run"), overlay);
            Assert.DoesNotContain(calls, call => call.Type is "RSyncStageCraft.Ui.IGizmoNative" or "RSyncStageCraft.Ui.DalamudGizmoNative");
        }
        // Only the seam calls ImGuizmo, and its one Enable is the existing Enable(true) (GizmoNative.cs; the source scan
        // in ObjectControlsTests checks the argument).
        Assert.All(Plugin.ReferenceCallers(target => target.Type == "Dalamud.Bindings.ImGuizmo.ImGuizmo"),
            caller => Assert.Equal("RSyncStageCraft.Ui.DalamudGizmoNative", caller.Type));
        Assert.Equal(new[] { new MethodName("RSyncStageCraft.Ui.DalamudGizmoNative", "EnableInput") },
            Plugin.ReferenceCallers(target => target.Type == "Dalamud.Bindings.ImGuizmo.ImGuizmo" && target.Name == "Enable").ToArray());

        // The hold reads this frame's observations (never Dalamud's last-frame IsHovered), and
        // the windows ImGui began but did not draw (collapsed) are recorded after the windows.
        var held = Plugin.Sequence(new MethodName(ObjectControlsType, "Held"));
        First(held, "RSyncStageCraft.Ui.ObjectControlsHold", "Held");
        First(held, "RSyncStageCraft.Ui.ImGuiWindowState", "Mouse");
        First(held, "RSyncStageCraft.Ui.RscWindowTracker", "LastRect");
        // The rectangle term is off during either gizmo's drag (both phases are read).
        First(held, "RSyncStageCraft.Core.Furniture.FurnitureGizmoController", "get_View");
        First(held, HumanPuppetNamespace + "HumanGizmoController", "get_View");
        Assert.DoesNotContain(held, call => call.Name == "get_IsHovered");
        var drawnWindows = First(frame, "Dalamud.Interface.Windowing.WindowSystem", "Draw");
        Assert.True(drawnWindows < First(frame, "RSyncStageCraft.Ui.RscWindowTracker", "ObserveBegun"));
        Assert.True(drawnWindows < First(frame, "RSyncStageCraft.Ui.ImGuiWindowState", "BegunThisFrame"));
        // Only open windows are observed (Dalamud's fade-out stand-in after a close is not a live window).
        var openRead = frame.ToList().FindIndex(drawnWindows, call => call.Type == "Dalamud.Interface.Windowing.Window" && call.Name == "get_IsOpen");
        Assert.True(openRead > drawnWindows && openRead < First(frame, "RSyncStageCraft.Ui.RscWindowTracker", "ObserveBegun"));
        // The placement is given the gizmo's reach, measured with the camera the target was projected with.
        var project = Plugin.Sequence(new MethodName(ObjectControlsType, "Project"));
        Assert.True(First(project, "RSyncStageCraft.Core.Furniture.GizmoCameraMath", "TryProject") <
            First(project, "RSyncStageCraft.Ui.GizmoScreenExtent", "Radius"));
        var placeNow = Plugin.Sequence(new MethodName(ObjectControlsType, "PlaceNow"));
        Assert.True(First(placeNow, ObjectControlsType, "Project") < First(placeNow, "RSyncStageCraft.Ui.ObjectControlsPlacement", "Place"));

        // The here rule runs only from the plugin's draw (whether or not a window is open), never from a window's Draw.
        Assert.Equal(new[] { new MethodName(ui, "Draw") },
            Plugin.Callers(target => target.Type == SelectionCoordinatorType && target.Name == "ObserveHere").ToArray());
        // The gizmos follow Object controls only; the navigation's main-window rules are gone.
        Assert.Equal(new[] { new MethodName(ObjectControlsType, "get_GizmoShown") },
            Plugin.Callers(target => target.Type == "RSyncStageCraft.Ui.GizmoVisibility" && target.Name == "Shown").ToArray());
        Assert.False(Plugin.HasMethod("RSyncStageCraft.Ui.MainWindowNavigation", "GizmoVisible"));
        Assert.False(Plugin.HasMethod("RSyncStageCraft.Ui.MainWindowNavigation", "HumanGizmoVisible"));
        foreach (var overlay in new[] { "RSyncStageCraft.Ui.FurnitureGizmoOverlay", "RSyncStageCraft.Ui.HumanGizmoOverlay" })
            Assert.DoesNotContain(Plugin.ReferenceCallers(target => target.Name == "get_IsOpen"),
                caller => caller.Type.StartsWith(overlay, StringComparison.Ordinal));
        // Object controls resets its scrub fields each frame, places itself in PreDraw, and Open in its tab opens the main
        // window before it makes the tab request.
        First(draw, "RSyncStageCraft.Ui.ScrubControls", "BeginFrame");
        var preDraw = Plugin.Sequence(new MethodName(ObjectControlsType, "PreDraw"));
        Assert.True(First(preDraw, ObjectControlsType, "RefreshIdentity") < First(preDraw, ObjectControlsType, "ObserveDrag"));
        var identity = Plugin.Sequence(new MethodName(ObjectControlsType, "RefreshIdentity"));
        Assert.True(First(identity, "RSyncStageCraft.Ui.ObjectControlsTitle", "For") <
            First(identity, "Dalamud.Interface.Windowing.Window", "set_WindowName"));
        First(preDraw, ObjectControlsType, "ObserveDrag");
        First(preDraw, "Dalamud.Interface.Windowing.Window", "set_Position");
        Assert.False(Plugin.HasMethod(ObjectControlsType, "OpenInTab"));
        Assert.DoesNotContain(Plugin.ReferenceCallers(target => target.Name == "RequestSelect"),
            caller => caller.Type == ObjectControlsType);
        foreach (var label in new[] { "Details##actor-details", "Details##human-details", "Open in its tab##rsc-object-controls-tab" })
            Assert.DoesNotContain(label, Plugin.UserStrings);
        foreach (var editor in new[] { actors, furniture })
            Assert.DoesNotContain(Plugin.Sequence(new MethodName(editor, "DrawSelectedHere")), call => call.Name == "DrawMessages");

        var placeholders = Plugin.Callers(target => target.Type == "RSyncStageCraft.Ui.ObjectControlsPlaceholder" && target.Name == "Draw").ToArray();
        Assert.Contains(new MethodName(actors, "DrawPlaced"), placeholders);
        Assert.Contains(new MethodName(furniture, "DrawPlaced"), placeholders);
        Assert.Contains(new MethodName("RSyncStageCraft.Ui.SceneHereTab", "DrawEditor"), placeholders);

        // The new labels are in both builds.
        Assert.DoesNotContain("Close##rsc-object-controls-close", Plugin.UserStrings);
        foreach (var text in new[] { ObjectControlsTitle, "Editing in Object controls", "#CLOSE",
                     "The selected object is no longer here.", "Furnishings & lights" })
            Assert.True(Plugin.UserStrings.Contains(text), text);
    }

    [Fact]
    public void OneShowGizmoToggleReplacesTheModeRadiosAndTheGizmosAreComposedCombined()
    {
        // No mode radios; every gizmo controller is composed in the combined mode.
        Assert.Contains("Show gizmo", Plugin.UserStrings);
        Assert.DoesNotContain("Move and turn", Plugin.UserStrings);
        Assert.False(Plugin.HasMethod("RSyncStageCraft.Ui.GizmoModes", "Radios"));
        foreach (var editor in new[] { "RSyncStageCraft.Ui.ActorWindow", "RSyncStageCraft.Ui.FurnitureWindow" })
            Assert.Contains(Plugin.Callers(target => target.Type == "RSyncStageCraft.Ui.GizmoModes" && target.Name == "Toggle"),
                caller => caller.Type == editor && caller.Name == "DrawGizmoControls");
        Assert.Contains(Plugin.ReferenceCallers(target => target.Type == "RSyncStageCraft.Core.Furniture.FurnitureGizmoController" && target.Name == "SetMode"),
            caller => caller.Type == "RSyncStageCraft.PluginConnection" && caller.Name == ".ctor");
        // The toggle never sets a mode from the UI.
        Assert.DoesNotContain(Plugin.ReferenceCallers(target => target.Name == "SetMode"),
            caller => caller.Type.StartsWith("RSyncStageCraft.Ui.", StringComparison.Ordinal));
        // Hiding during a drag discards it through the existing cancel (EndDrag would commit it).
        Assert.Contains(Plugin.ReferenceCallers(target => target.Type == "RSyncStageCraft.Core.Furniture.FurnitureGizmoController" && target.Name == "Cancel"),
            caller => caller.Type == "RSyncStageCraft.Ui.FurnitureGizmoOverlay" && caller.Name == "Draw");
        Assert.Contains(Plugin.Callers(target => target.Type == "RSyncStageCraft.Ui.GizmoModes" && target.Name == "Toggle"),
            caller => caller.Type == "RSyncStageCraft.Ui.HumanActorsSection" && caller.Name == "DrawProperties");
        Assert.Contains(Plugin.ReferenceCallers(target => target.Type == HumanPuppetNamespace + "HumanGizmoController" && target.Name == "SetMode"),
            caller => caller.Type == "RSyncStageCraft.PluginConnection" && caller.Name == ".ctor");
    }

    [Fact]
    public void FurnitureAndLightDeletionTakesTwoClicksAndResetsLikeActors()
    {
        // The existing delete command behind Confirm delete, reset by the per-frame observation.
        const string furniture = "RSyncStageCraft.Ui.FurnitureWindow";
        const string confirmation = "RSyncStageCraft.Ui.ActorDeleteConfirmation";
        foreach (var editor in new[] { "DrawProperties", "DrawLightProperties" })
            Assert.Contains(Plugin.Callers(target => target.Type == confirmation && target.Name == "Draw"),
                caller => caller.Type == furniture && caller.Name == editor);
        Assert.Contains(Plugin.Callers(target => target.Type == furniture && target.Name == "ObserveSelection"),
            caller => caller.Type == "RSyncStageCraft.Ui.PluginUi" && caller.Name == "Draw");
        Assert.Contains(Plugin.Callers(target => target.Type == confirmation && target.Name == "ObserveSelection"),
            caller => caller.Type == furniture && caller.Name == "ObserveSelection");
        Assert.Contains(Plugin.Callers(target => target.Type == furniture && target.Name == "PlacedHere"),
            caller => caller.Type == furniture && caller.Name == "ObserveSelection");
        // Place Furniture is drawn by the catalogue, before its search.
        Assert.Contains(Plugin.Callers(target => target.Type == furniture && target.Name == "DrawCatalogueSelection"),
            caller => caller.Type == furniture && caller.Name == "DrawCatalogue");
        // Item 6: Facing and Scale are value bars (the chevron field is gone).
        Assert.False(Plugin.HasMethod("RSyncStageCraft.Ui.ScrubControls", "Facing"));
        Assert.Contains(Plugin.Callers(target => target.Type == "RSyncStageCraft.Ui.ScrubControls" && target.Name == "FacingBar"),
            caller => caller.Type == furniture && caller.Name == "DrawProperties");
        Assert.Contains(Plugin.Callers(target => target.Type == "RSyncStageCraft.Ui.ScrubControls" && target.Name == "Bar"),
            caller => caller.Type == "RSyncStageCraft.Ui.ActorWindow" && caller.Name == "DrawProperties");
        // A light's Brightness and Range are value bars too; the scrub field they used is gone.
        Assert.Contains(Plugin.Callers(target => target.Type == "RSyncStageCraft.Ui.ScrubControls" && target.Name == "Bar"),
            caller => caller.Type == furniture && caller.Name == "DrawLightProperties");
        Assert.False(Plugin.HasMethod("RSyncStageCraft.Ui.ScrubControls", "Value"));
    }

    [Fact]
    public void ObjectMenuIsOnlyWiredToPlacedRowsAndSelectsOnlyDuringExecution()
    {
        const string menu = "RSyncStageCraft.Ui.ObjectRowMenu";
        var rows = Plugin.Callers(target => target.Type == menu && target.Name == "Row").Distinct().ToArray();
        Assert.Equal(4, rows.Length);
        Assert.Contains(rows, item => item.Type.StartsWith("RSyncStageCraft.Ui.FurnitureWindow", StringComparison.Ordinal)
            && item.Name.StartsWith("<DrawPlaced>", StringComparison.Ordinal));
        Assert.Contains(rows, item => item.Type.StartsWith("RSyncStageCraft.Ui.SceneHereTab", StringComparison.Ordinal)
            && item.Name.StartsWith("<DrawRows>", StringComparison.Ordinal));
        Assert.Contains(new MethodName("RSyncStageCraft.Ui.HumanActorsSection", "DrawRow"), rows);
        Assert.Contains(new MethodName("RSyncStageCraft.Ui.ActorWindow", "DrawNonHumanRow"), rows);
        var calls = Plugin.Callers(target => target.Type == SelectionCoordinatorType && target.Name == "Select")
            .Where(item => item.Type.StartsWith(menu, StringComparison.Ordinal)).Distinct();
        Assert.Equal(new MethodName(menu, "Execute"), Assert.Single(calls));
        Assert.Contains(new MethodName(menu, "Draw"), Plugin.Callers(target =>
            target.Type == "RSyncStageCraft.Ui.ActorDeleteConfirmation" && target.Name == "Draw"));
        var execute = Plugin.CalledBy(caller => caller.Type == menu && caller.Name == "Execute").ToArray();
        foreach (var handler in new[] { "RunActorAction", "RunHumanActorAction", "RunFurnitureAction", "RunLightAction" })
            Assert.Contains(execute, target => target.Name == handler);
        Assert.Contains(new MethodName("RSyncStageCraft.Ui.RowTarget", "Allows"), execute);
        Assert.Contains(new MethodName(menu, "Current"), execute);
    }

    [Fact]
    public void DyeSearchStaysLocalAndThePickerUsesTheExistingStainPath()
    {
        const string editor = "RSyncStageCraft.Ui.FurnitureWindow";
        var picker = Plugin.CalledBy(caller => caller.Type == editor && caller.Name == "DrawDye").ToArray();
        Assert.Contains(new MethodName(editor, "MatchesDye"), picker);
        Assert.Contains(new MethodName(editor, "PickDye"), picker);
        Assert.Contains(new MethodName("RSyncStageCraft.Ui.SceneSearch", "Draw"), picker);
        Assert.Equal(new MethodName(editor, "PickDye"), Assert.Single(Plugin.ReferenceCallers(target =>
            target.Type == "RSyncStageCraft.Core.Furniture.FurnitureGizmoController" && target.Name == "ApplyStain").Distinct()));
        Assert.DoesNotContain(Plugin.CalledBy(caller => caller.Type == editor && caller.Name == "MatchesDye"),
            target => target.Name is "PickDye" or "ApplyStain" or "Select");
    }

    [Fact]
    public void ApplyAndResetAreReplacedByApplyOnReleaseAndUndoRedoInEveryEditor()
    {
        // Each finished field commits once; an editor that is not drawn discards its edit (EditCommitSessionTests).
        // No Apply or Reset; Undo and Redo in each action row; finished fields commit through EditCommitSession.
        const string furniture = "RSyncStageCraft.Ui.FurnitureWindow";
        const string actors = "RSyncStageCraft.Ui.ActorWindow";
        const string session = "RSyncStageCraft.Core.Furniture.EditCommitSession";
        const string history = "RSyncStageCraft.Core.Furniture.TransformHistory";
        // In either build, no plugin editor should load an "Apply" button label.
        // The client library uses "Apply" as a Glamourer JSON property for protocol 8
        // visibility edits and other Glamourer readers. That use is unrelated to the UI.
        // Appearance changes require explicit submission. This button must never be in a transform editor.
        var appearanceApply = Assert.Single(Plugin.StringLoaders("Apply##appearance-update"));
        Assert.Equal("RSyncStageCraft.Ui.HumanActorsSection", appearanceApply.Type);
        Assert.Equal("DrawSource", appearanceApply.Name);
        Assert.Empty(Plugin.StringLoaders("Apply"));
        Assert.DoesNotContain("Apply", Plugin.UserStrings);
        const string edit = "RSyncStageCraft.Core.Actors.Humans.WeaponVisibilityEdit";
        Assert.Contains(Client.StringLoaders("Apply"), loader => loader.Type == edit ||
            loader.Type.StartsWith(edit + "+", StringComparison.Ordinal));
        Assert.DoesNotContain("Reset", Plugin.UserStrings);
        Assert.DoesNotContain("Not applied yet.", Plugin.UserStrings);
        Assert.Contains("Undo", Plugin.UserStrings);
        Assert.Contains("Redo", Plugin.UserStrings);
        var drawHistory = Plugin.Callers(target => target.Type == "RSyncStageCraft.Ui.EditControls" && target.Name == "DrawHistory").ToArray();
        Assert.Contains(new MethodName(furniture, "DrawProperties"), drawHistory);
        Assert.Contains(new MethodName(furniture, "DrawLightProperties"), drawHistory);
        Assert.Contains(new MethodName(actors, "DrawProperties"), drawHistory);
        // Cancellation before commit: each editor's per-frame observation, then its step after the fields.
        var observe = Plugin.ReferenceCallers(target => target.Type == session && target.Name == "Observe").ToArray();
        Assert.Contains(new MethodName(furniture, "ObserveSelection"), observe);
        Assert.Contains(new MethodName(actors, "ObserveSelection"), observe);
        var step = Plugin.ReferenceCallers(target => target.Type == session && target.Name == "Step").ToArray();
        Assert.Contains(new MethodName(furniture, "StepEdit"), step);
        Assert.Contains(new MethodName(actors, "StepEdit"), step);
        Assert.Contains(Plugin.ReferenceCallers(target => target.Type == "Dalamud.Bindings.ImGui.ImGui" && target.Name == "IsKeyPressed"),
            caller => caller.Type == "RSyncStageCraft.Ui.EditControls" && caller.Name == "EndFields");
        // Completion is the edited field's own: each field control records itself, and no UI waits on "any item active".
        var recorders = Plugin.Callers(target => target.Type == "RSyncStageCraft.Ui.EditControls" && target.Name == "RecordField").ToArray();
        Assert.Contains(new MethodName("RSyncStageCraft.Ui.ScrubControls", "Field"), recorders);
        Assert.Contains(new MethodName("RSyncStageCraft.Ui.ScrubControls", "Bar"), recorders);
        Assert.Contains(new MethodName(furniture, "DrawLightProperties"), recorders);
        Assert.DoesNotContain(Plugin.ReferenceCallers(target => target.Type == "Dalamud.Bindings.ImGui.ImGui" && target.Name == "IsAnyItemActive"),
            caller => caller.Type.StartsWith("RSyncStageCraft.Ui.", StringComparison.Ordinal));
        var begin = Plugin.Callers(target => target.Type == "RSyncStageCraft.Ui.EditControls" && target.Name == "BeginFields").ToArray();
        Assert.Contains(new MethodName(furniture, "DrawProperties"), begin);
        Assert.Contains(new MethodName(furniture, "DrawLightProperties"), begin);
        Assert.Contains(new MethodName(actors, "DrawProperties"), begin);
        // The history is observed every frame, cleared on unload, and fed only by the controllers' receipts.
        var draw = new MethodName("RSyncStageCraft.Ui.PluginUi", "Draw");
        Assert.Contains(draw, Plugin.ReferenceCallers(target => target.Type == history && target.Name == "ObserveContext"));
        Assert.Contains(draw, Plugin.ReferenceCallers(target => target.Type == history && target.Name == "Observe"));
        var clear = Plugin.ReferenceCallers(target => target.Type == history && target.Name == "Clear").ToArray();
        Assert.Contains(new MethodName("RSyncStageCraft.Ui.PluginUi", "Dispose"), clear);
        Assert.Contains(new MethodName("RSyncStageCraft.PluginConnection", "Shutdown"), clear);
        Assert.Contains(Plugin.ReferenceCallers(target => target.Type == "RSyncStageCraft.Core.Furniture.FurnitureGizmoController" && target.Name == "set_Confirmed"),
            caller => caller.Type == "RSyncStageCraft.PluginConnection" && caller.Name == ".ctor");
        // Move to me takes each controller's apply path (one edit with a receipt), not a direct editor command.
        Assert.Contains(new MethodName(furniture, "DrawProperties"),
            Plugin.Callers(target => target.Type == furniture && target.Name == "RunFurnitureAction"));
        Assert.Contains(Plugin.ReferenceCallers(target => target.Type == "RSyncStageCraft.Core.Furniture.FurnitureGizmoController" && target.Name == "ApplyTransform"),
            caller => caller.Type.StartsWith(furniture, StringComparison.Ordinal) && caller.Name.StartsWith("<RunFurnitureAction>", StringComparison.Ordinal));
        Assert.Contains(new MethodName(furniture, "DrawLightProperties"),
            Plugin.Callers(target => target.Type == furniture && target.Name == "RunLightAction"));
        Assert.Contains(Plugin.ReferenceCallers(target => target.Type == "RSyncStageCraft.Core.Furniture.FurnitureGizmoController" && target.Name == "ApplyLight"),
            caller => caller.Type.StartsWith(furniture, StringComparison.Ordinal) && caller.Name.StartsWith("<RunLightAction>", StringComparison.Ordinal));
        Assert.Contains(new MethodName(actors, "DrawProperties"),
            Plugin.Callers(target => target.Type == actors && target.Name == "RunActorAction"));
        Assert.Contains(Plugin.ReferenceCallers(target => target.Type == "RSyncStageCraft.Core.Furniture.FurnitureGizmoController" && target.Name == "ApplyActor"),
            caller => caller.Type.StartsWith(actors, StringComparison.Ordinal) && caller.Name.StartsWith("<RunActorAction>", StringComparison.Ordinal));
        Assert.DoesNotContain(Plugin.ReferenceCallers(target => target.Type == "RSyncStageCraft.Core.Furniture.FurnitureEditor" &&
                target.Name is "NudgeAsync" or "SetLightAsync" or "SetActorTransformAsync"),
            caller => caller.Type.StartsWith("RSyncStageCraft.Ui.", StringComparison.Ordinal));
        const string humans = "RSyncStageCraft.Ui.HumanActorsSection";
        Assert.Contains(new MethodName(humans, "DrawProperties"), drawHistory);
        Assert.Contains(new MethodName(humans, "ObserveSelection"), observe);
        Assert.Contains(new MethodName(humans, "StepEdit"), step);
        Assert.Contains(new MethodName(humans, "DrawProperties"), begin);
        Assert.Contains(Plugin.ReferenceCallers(target => target.Type == HumanPuppetNamespace + "HumanGizmoController" && target.Name == "set_Confirmed"),
            caller => caller.Type == "RSyncStageCraft.PluginConnection" && caller.Name == ".ctor");
    }

    [Fact]
    public void ActorDeletionTakesTwoClicksInEveryOwnActorEditor()
    {
        // The existing delete sends sit behind Confirm delete; only the owner's own editor draws it.
        const string confirmation = "RSyncStageCraft.Ui.ActorDeleteConfirmation";
        Assert.Contains("Confirm delete", Plugin.UserStrings);
        Assert.Contains(Plugin.Callers(target => target.Type == confirmation && target.Name == "Draw"),
            caller => caller.Type == "RSyncStageCraft.Ui.ActorWindow" && caller.Name == "DrawProperties");
        // The selection-change path disarms it every frame from the plugin's draw, whichever editor is drawn.
        Assert.Contains(Plugin.Callers(target => target.Type == "RSyncStageCraft.Ui.ActorWindow" && target.Name == "ObserveSelection"),
            caller => caller.Type == "RSyncStageCraft.Ui.PluginUi" && caller.Name == "Draw");
        Assert.Contains(Plugin.Callers(target => target.Type == confirmation && target.Name == "ObserveSelection"),
            caller => caller.Type == "RSyncStageCraft.Ui.ActorWindow" && caller.Name == "ObserveSelection");
        // The observation checks the target against this scene's desired actors (a removed target disarms).
        Assert.Contains(Plugin.Callers(target => target.Type == "RSyncStageCraft.Ui.ActorWindow" && target.Name == "NonHumanHere"),
            caller => caller.Type == "RSyncStageCraft.Ui.ActorWindow" && caller.Name == "ObserveSelection");
        Assert.Contains(Plugin.Callers(target => target.Type == confirmation && target.Name == "Draw"),
            caller => caller.Type == "RSyncStageCraft.Ui.HumanActorsSection" && caller.Name == "DrawProperties");
        Assert.Contains(Plugin.Callers(target => target.Type == "RSyncStageCraft.Ui.HumanActorsSection" && target.Name == "ObserveSelection"),
            caller => caller.Type == "RSyncStageCraft.Ui.ActorWindow" && caller.Name == "ObserveSelection");
        Assert.Contains(Plugin.Callers(target => target.Type == confirmation && target.Name == "ObserveSelection"),
            caller => caller.Type == "RSyncStageCraft.Ui.HumanActorsSection" && caller.Name == "ObserveSelection");
        Assert.Contains(Plugin.Callers(target => target.Type == "RSyncStageCraft.Ui.HumanActorsSection" && target.Name == "Here"),
            caller => caller.Type == "RSyncStageCraft.Ui.HumanActorsSection" && caller.Name == "ObserveSelection");
    }

    [Fact]
    public void PlayerCaptureUsesTheSameHostCheckForTheSavePopupSubmissionAndEveryPlayerRead()
    {
        var callers = Plugin.Callers(target => target.Type == Hv5RunType && target.Name == "get_PlayerCaptureBlock").ToArray();
        foreach (var method in new[] { "Tick", "Run", "ReadOnFramework" })
            Assert.Contains(callers, caller => caller.Type == Hv5RunType && caller.Name == method);
        Assert.Contains(Plugin.Callers(target => target.Type == "RSyncStageCraft.Ui.AppearanceDebugSnapshot" &&
            target.Name == "get_PlayerCaptureBlock"), caller => caller.Type == "RSyncStageCraft.Ui.HumanLookControls");
    }

    [Fact]
    public void SaveAndListAreAllowedWhileConnectedAndTheLocalTestSpawnIsGone()
    {
        // Capture and list use only game-state checks. Neither operation depends on
        // the local test spawn or a server session.
        Assert.False(Plugin.HasMethod(Hv5RunType, "SceneExit"));
        Assert.False(Plugin.HasMethod(Hv5RunType, "SpawnSceneExit"));
        var capture = Plugin.Callers(target => target.Type == Hv5RunType && target.Name == "CaptureSceneExit").ToArray();
        Assert.Contains(capture, caller => caller.Type == Hv5RunType && caller.Name == "Run");
        Assert.Contains(capture, caller => caller.Type == Hv5RunType && caller.Name == "ReadOnFramework");
    }

    [Fact]
    public void TheHumanActorsUiSendsOnlyThroughTheHv6RunAndReadsNoGameOrProvider()
    {
        static bool InUi(MethodName caller) =>
            I1UiTypes.Any(type => caller.Type.StartsWith(type, StringComparison.Ordinal)) ||
            caller.Type.StartsWith("RSyncStageCraft.Ui.ActorWindow", StringComparison.Ordinal) ||
            caller.Type.StartsWith("RSyncStageCraft.Ui.ObjectRowMenu", StringComparison.Ordinal) ||
            caller.Type.StartsWith("RSyncStageCraft.Ui.AppearanceWindow", StringComparison.Ordinal) ||
            caller.Type.StartsWith("RSyncStageCraft.Ui.SceneHereTab", StringComparison.Ordinal) ||
            caller.Type.StartsWith("RSyncStageCraft.Ui.ObjectControls", StringComparison.Ordinal) ||
            caller.Type.StartsWith(SelectionCoordinatorType, StringComparison.Ordinal) ||
            caller.Type.StartsWith("RSyncStageCraft.Ui.ConnectionSelectionTargets", StringComparison.Ordinal);
        var calls = Plugin.CalledBy(InUi).ToArray();
        // No human create or transform is sent from the UI itself (the HV-6 run is the only sender, as before).
        Assert.DoesNotContain(calls, target => target.Name is "PlaceHumanAsync" or "SetHumanTransformAsync");
        // No native, provider, baseline or capture read from the UI.
        Assert.DoesNotContain(calls, target => target.Type == Hv1NativeType || target.Type == Hv1BaselineType ||
            target.Type.StartsWith("Penumbra.", StringComparison.Ordinal) || target.Type.StartsWith("Glamourer.", StringComparison.Ordinal) ||
            target.Type.StartsWith("CustomizePlus", StringComparison.Ordinal) ||
            target.Name is "ActiveProfile" or "SkeletonBoneNames" or "GetStateJson" or "StateJson" or "ReadNow" or "CaptureAsync");
        // New sharing commands use the coordinated catalogue task, never a manual published bundle.
        Assert.Contains(calls, target => target.Type == Hv5RunType && target.Name == "StartActor");
        Assert.DoesNotContain(calls, target => target.Name is "PlaceLookAsync" or "ReplaceLookAsync" or "SpawnLookAsync" or "StageAsync");
        Assert.Contains(calls, target => target.Type == Hv6RunType && target.Name == "DeleteHumanAsync");
        Assert.Contains(Plugin.ReferenceCallers(target => target.Type == Hv6RunType && target.Name == "SendTransformAsync"),
            caller => caller.Type == "RSyncStageCraft.PluginConnection" && caller.Name == ".ctor");
        // The status snapshot is built from the host's own fields: no native or provider call in its builder.
        var status = Plugin.CalledBy(caller => caller.Type == Hv6RunType && caller.Name == "PublishStatus").ToArray();
        Assert.NotEmpty(status);
        Assert.DoesNotContain(status, target => target.Type == Hv1NativeType || target.Type.StartsWith(HumanPuppetNamespace + "HumanActorPenumbra", StringComparison.Ordinal) ||
            target.Type.StartsWith(HumanPuppetNamespace + "HumanActorGlamourer", StringComparison.Ordinal) ||
            target.Type.StartsWith(HumanPuppetNamespace + "HumanActorCustomizePlus", StringComparison.Ordinal) ||
            (target.Type == Hv1BaselineType && target.Name is not ("get_Phase" or "get_Stop" or "get_LiveCount")) ||
            (target.Type == HumanPuppetNamespace + "HumanCatalogueHoldSet" && target.Name is not ("get_Active" or "get_Retained")) ||
            (target.Type == HumanPuppetNamespace + "HumanCatalogueSpawnSession") || target.Name == "ReadNow");
    }

    [Fact]
    public void TheActorsPlaceIsGuardedBeforeItsCreateByTheHostsCachedState()
    {
        // The Actors tab's create is sent only through the guard, which refuses with the cached reason first.
        const string guard = HumanPuppetNamespace + "HumanPlaceGuard";
        static bool InPlaceLook(MethodName caller) =>
            caller.Type.StartsWith(Hv6RunType + "+<PlaceLookAsync>", StringComparison.Ordinal) ||
            caller.Type.StartsWith(Hv6RunType, StringComparison.Ordinal) && caller.Name.StartsWith("<PlaceLookAsync>", StringComparison.Ordinal);
        Assert.Contains(Plugin.ReferenceCallers(target => target.Type == guard && target.Name == "PlaceAsync"), InPlaceLook);
        Assert.Contains(Plugin.Callers(target => target.Type == Hv6RunType && target.Name == "get_PlaceBlock"), InPlaceLook);
        Assert.Contains(Plugin.ReferenceCallers(target => target.Type == guard && target.Name == "Block"),
            caller => caller.Type == Hv6RunType && caller.Name == "get_PlaceBlock");
        // The place's state machine never sends the create itself: only the lambda handed to the guard does.
        var direct = Plugin.ReferenceCallers(target => target.Name == "PlaceHumanAsync").Where(InPlaceLook).ToArray();
        Assert.NotEmpty(direct);
        Assert.All(direct, caller => Assert.True(caller.Name.StartsWith("<PlaceLookAsync>", StringComparison.Ordinal), caller.ToString()));
        // The Actors tab shows the same cached reason; it reads no host field of its own.
        Assert.Contains(Plugin.Callers(target => target.Type == Hv6RunType && target.Name == "get_PlaceBlock"),
            caller => caller.Type.StartsWith("RSyncStageCraft.Ui.HumanActorsSection", StringComparison.Ordinal));
    }

    [Fact]
    public void TheAppearancesHumanLooksQueueTheExistingStepsAndRefreshAfterAnUpload()
    {
        // Save as human look and Upload entry are the queued capture and upload steps (their own checks run again there).
        // They live in the human-look controls, separated from the removed test panel.
        const string controls = "RSyncStageCraft.Ui.HumanLookControls";
        const string window = "RSyncStageCraft.Ui.AppearanceWindow";
        const string panel = "RSyncStageCraft.Ui.AppearanceLibraryPanel";
        Assert.Contains(Plugin.Callers(target => target.Type == panel && target.Name == "Draw"),
            caller => caller.Type == window && caller.Name == "Draw");
        Assert.DoesNotContain(Plugin.CalledBy(caller => caller.Type == window && caller.Name == "Draw"),
            target => target.Type == controls || target.Name == "DrawLegacyCatalogue");
        Assert.Contains(Plugin.Callers(target => target.Type == Hv5RunType && target.Name == "StartLibrary"),
            caller => caller.Type.StartsWith(panel,StringComparison.Ordinal));
        Assert.DoesNotContain(Plugin.CalledBy(caller => caller.Type.StartsWith(panel,StringComparison.Ordinal)),
            target => target.Name is "RequestStep" or "UploadAsync" or "PublishAsync");
        var steps = Plugin.Callers(target => target.Type == Hv5RunType && target.Name == "RequestStep").ToArray();
        Assert.Contains(steps, caller => caller.Type == controls && caller.Name == "DrawSave");
        Assert.Contains(steps, caller => caller.Type == controls && caller.Name == "DrawUpload");
        // The runner publishes its status only when asked: the controls ask while they are drawn, as the removed panel did.
        Assert.Contains(Plugin.Callers(target => target.Type == "RSyncStageCraft.Ui.AppearanceDebugState" && target.Name == "RequestStatus"),
            caller => caller.Type == controls && caller.Name == "Draw");
        // Appearances owns refreshes. Notifications only observe the completion counter.
        const string notices = "RSyncStageCraft.Ui.PlayerNotices";
        Assert.DoesNotContain(Plugin.CalledBy(caller => caller.Type == notices),
            call => call.Type == window || call.Type == Hv6RunType && call.Name != "get_UploadsEnded");
        Assert.Equal(
            new[] { new MethodName(window, "Entered"), new MethodName(window, "RefreshAfterHumanUpload"), new MethodName(notices, "Draw") },
            Plugin.Callers(target => target.Type == Hv6RunType && target.Name == "get_UploadsEnded")
                .OrderBy(caller => caller.Type, StringComparer.Ordinal).ThenBy(caller => caller.Name, StringComparer.Ordinal).ToArray());
        Assert.Contains(Plugin.Callers(target => target.Type == window && target.Name == "Refresh"),
            caller => caller.Type == window && caller.Name == "RefreshAfterHumanUpload");
        // Unpublish and Delete read the host's published snapshot only.
        Assert.Contains(Plugin.ReferenceCallers(target => target.Type == HumanPuppetNamespace + "HumanHostStatusSnapshot" && target.Name == "UsedHere"),
            caller => caller.Type == window && caller.Name == "DrawHumanLookOperations");
    }

    [Fact]
    public void UploadAndPublishRunsOnlyInItsOwnStepAndNeverPlacesUnpublishesOrDeletes()
    {
        // Upload & Publish: the combined action is the run's own step; the standalone upload step stays and never publishes.
        static bool In(MethodName caller, string method) =>
            caller.Type.StartsWith(Hv6RunType + "+<" + method + ">", StringComparison.Ordinal) ||
            caller.Type.StartsWith(Hv6RunType, StringComparison.Ordinal) && caller.Name.StartsWith("<" + method + ">", StringComparison.Ordinal);
        var runs = Plugin.ReferenceCallers(target => target.Type == HumanPuppetNamespace + "HumanLookUploadPublish" && target.Name == "RunAsync").ToArray();
        Assert.NotEmpty(runs);
        Assert.All(runs, caller => Assert.True(In(caller, "UploadPublishAsync"), caller.ToString()));
        // Neither upload step places, moves or deletes an actor, or unpublishes or deletes a bundle.
        var forbidden = Plugin.ReferenceCallers(target => target.Name is "PlaceHumanAsync" or "SetHumanTransformAsync" or "DeleteAsync" or
            "UnpublishAsync" or "DeleteBundleAsync").ToArray();
        Assert.DoesNotContain(forbidden, caller => In(caller, "UploadPublishAsync"));
        Assert.DoesNotContain(forbidden, caller => In(caller, "UploadAsync"));
        // The standalone upload's state machine still sends no publication edit.
        Assert.DoesNotContain(Plugin.ReferenceCallers(target => target.Name is "PublishAsync" or "RunAsync" or "UpdateBundleAsync"),
            caller => In(caller, "UploadAsync"));
    }

    [Fact]
    public void TheDebugTestPanelIsGoneAndTheHumanLookControlsAndTheirStateAreInBothBuilds()
    {
        // The test panel (role selector, share and local-simulation buttons, report and event list) is removed from both builds.
        Assert.False(Plugin.HasType("RSyncStageCraft.Ui.AppearanceDebugPanel"));
        Assert.False(Plugin.HasField("RSyncStageCraft.Ui.AppearanceWindow", "humanDebug"));
        foreach (var text in new[] { "Human appearance test (Debug)", "Copy test report", "Receiver (B)", "Owner (A)", "Share entry", "Place shared actor",
                     "Unshare entry", "Spawn saved look locally", "Spawn at test scale", "Recent test events", "Local simulation (disconnected)" })
            Assert.False(Plugin.UserStrings.Contains(text), text);
        // The controls and the runner's status channel are product code in both builds.
        foreach (var type in new[] { "HumanLookControls", "AppearanceDebugState", "AppearanceDebugSnapshot", "AppearanceDebugEntry", "AppearanceDebugLine" })
            Assert.True(Plugin.HasType("RSyncStageCraft.Ui." + type), type);
        Assert.True(Plugin.HasField("RSyncStageCraft.Ui.AppearanceWindow", "humanLooks"));
        Assert.True(Plugin.HasMethod("RSyncStageCraft.PluginConnection", "get_HumanAppearanceDebug"));
        // The runner's state keeps its report text (no UI offers it any more), without the old "(Debug)" header.
        Assert.Contains("RSC human appearance report\n", Plugin.UserStrings);
        Assert.DoesNotContain("RSC human appearance test (Debug)\n", Plugin.UserStrings);
    }

    [Fact]
    public void AppearanceButtonsUseTheStepQueueAndNeverCallProvidersOrNativeSpawns()
    {
        const string panel = "RSyncStageCraft.Ui.HumanLookControls";
        // The console command is gone, so the controls are the only callers of the step queue.
        Assert.False(Plugin.HasMethod(Hv5RunType, "OnCommand"));
        var callers = Plugin.Callers(target => target.Type == Hv5RunType && target.Name == "RequestStep").ToArray();
        Assert.NotEmpty(callers);
        Assert.All(callers, caller => Assert.Equal(panel, caller.Type));
        const string active = "RSyncStageCraft.Ui.AppearanceLibraryPanel";
        Assert.Contains(Plugin.Callers(target => target.Type == active && target.Name == "Draw"),
            caller => caller.Type == "RSyncStageCraft.Ui.AppearanceWindow" && caller.Name == "Draw");
        Assert.DoesNotContain(Plugin.Callers(target => target.Type == panel && target.Name == "Draw"),
            caller => caller.Type == "RSyncStageCraft.Ui.AppearanceWindow" && caller.Name == "Draw");
        var calls = Plugin.CalledBy(caller => caller.Type == panel || caller.Type.StartsWith(active,StringComparison.Ordinal)).ToArray();
        Assert.Contains(calls,target=>target.Type==Hv5RunType && target.Name=="StartLibrary");
        Assert.DoesNotContain(calls, target => target.Type == Hv1NativeType || target.Type.StartsWith("Penumbra.", StringComparison.Ordinal) ||
            target.Type.StartsWith("Glamourer.", StringComparison.Ordinal) || target.Type.StartsWith("CustomizePlus", StringComparison.Ordinal) ||
            target.Name is "CaptureAsync" or "PlaceHumanAsync" or "SetHumanTransformAsync" or "DeleteAsync" or
                "ActiveProfile" or "SkeletonBoneNames" or "GetStateJson" or "StateJson" or "ReadNow");
        // No Customize+ choice at Save or Upload; the saved-look management and the redraw are queued steps too.
        foreach (var removed in new[] { "Include my active Customize+ profile", "Save without Customize+", "Include the stored Customize+ profile",
                     "Upload without its stored profile" })
            Assert.DoesNotContain(removed, Plugin.UserStrings);
        foreach (var added in new[] { "Rename", "Save name", "Delete local copy", "Delete server copy", "Confirm delete", RedrawButtonLabel })
            Assert.Contains(added, Plugin.UserStrings);
        Assert.Contains(Plugin.Callers(target => target.Type == Hv5RunType && target.Name == "RequestStep"),
            caller => caller.Type == panel && caller.Name == "DrawManage");
        Assert.Contains(Plugin.Callers(target => target.Type == panel && target.Name == "DrawManage"),
            caller => caller.Type == panel && caller.Name == "DrawUpload");
        Assert.DoesNotContain(calls, target => target.Name is "RenameAsync" or "UseAsync" or "Redraw");
    }

    [Fact]
    public void OnlyTheSavePopupTakesASaveTicketAndOnlyTheRunnerReportsItsOutcome()
    {
        // The ticket is taken where Save as human look queues the capture step, and only the runner (its step's
        // refusals in Run and RequestStep, and the capture's own end) reports the outcome; the UI only reads it.
        const string controls = "RSyncStageCraft.Ui.HumanLookControls";
        const string state = "RSyncStageCraft.Ui.AppearanceDebugState";
        Assert.Equal(new[] { new MethodName(controls, "DrawSave") },
            Plugin.Callers(target => target.Type == state && target.Name == "NextSaveTicket").Distinct().ToArray());
        var reporters = Plugin.Callers(target => target.Type == state && target.Name == "SaveEnded").ToArray();
        Assert.NotEmpty(reporters);
        Assert.All(reporters, caller => Assert.True(caller.Type.StartsWith(Hv5RunType, StringComparison.Ordinal), caller.ToString()));
        Assert.Contains(reporters, caller => caller.Type == Hv5RunType && caller.Name == "RequestStep");
        Assert.Contains(reporters, caller => caller.Type.StartsWith(Hv5RunType + "+<CaptureAsync>", StringComparison.Ordinal));
        // BC7: a refused save's BC7 workspace lines are shown by
        // the capture's own end, and only there (once, with the refusal).
        var diagnostics = Plugin.ReferenceCallers(target => target.Type == "RSyncStageCraft.Core.Actors.Humans.HumanCatalogueCaptureResult" &&
            target.Name == "get_RefusalDiagnostics").Distinct().ToArray();
        Assert.NotEmpty(diagnostics);
        Assert.All(diagnostics, caller => Assert.True(caller.Type.StartsWith(Hv5RunType + "+<CaptureAsync>", StringComparison.Ordinal), caller.ToString()));
        foreach (var text in new[] { "Save a look...", "Saved looks", "Shared looks", "Move" })
            Assert.Contains(text, Plugin.UserStrings);
    }

    [Fact]
    public void StorageOnlyShowsAndOpensFoldersAndAFolderMoveIsTheOnlyNewServerEdit()
    {
        // Settings, Storage shows locations and use and opens a folder; it moves, copies, deletes, trims or writes nothing.
        // Its stored-file actions and "Clear old downloads" are records the background work or the next load carries out.
        // Its one write is the pending choice, through StorageLocationRun's Choose and Withdraw (checked below).
        // The confirmed explicit actions (clear unused or damaged
        // downloads, remove leftover temporary files, let RSC manage a root, clear a stale retention record) and Scan/Refresh
        // run through StorageLocationRun's own methods (listed in the next test); this section still calls no delete, trim,
        // refresh or file API itself.
        static bool InStorage(MethodName caller) => caller.Type.StartsWith("RSyncStageCraft.Ui.StorageSection", StringComparison.Ordinal);
        Assert.True(Plugin.HasType("RSyncStageCraft.Ui.StorageSection"));
        var calls = Plugin.CalledBy(InStorage).ToArray();
        Assert.DoesNotContain(calls, target =>
            target.Type is "System.IO.File" or "System.IO.FileInfo" or "System.IO.DirectoryInfo" or "System.IO.FileStream" ||
            target.Type == "System.IO.Directory" && target.Name != "Exists" ||
            target.Name is "RefreshAsync" or "TrimAsync" or "Trim" or "Clear" or "ClearAsync" or "Delete" or "DeleteAsync" or "RequestStep" or "List");
        // The only process the plugin starts is the file browser on a shown folder.
        Assert.Equal(new[] { new MethodName("RSyncStageCraft.Ui.StorageSection", "OpenFolder") },
            Plugin.ReferenceCallers(target => target.Type == "System.Diagnostics.Process" && target.Name == "Start").Distinct().ToArray());
        // The server quota is labelled as server storage in Appearances; the old bare label is gone.
        Assert.DoesNotContain(Plugin.UserStrings, value => value.StartsWith("Storage: ", StringComparison.Ordinal));
        // Every edit the Appearances tab sends is built in one of its own row methods (Rename, Move, Publish or Unpublish).
        var edits = Plugin.ReferenceCallers(target => target.Name == "UpdateBundleAsync" && target.Type.EndsWith("AppearanceTransferClient", StringComparison.Ordinal))
            .Where(caller => caller.Type.StartsWith("RSyncStageCraft.Ui.", StringComparison.Ordinal)).ToArray();
        Assert.NotEmpty(edits);
        Assert.All(edits, caller => Assert.True(caller.Type.StartsWith("RSyncStageCraft.Ui.AppearanceWindow", StringComparison.Ordinal) &&
            (caller.Name.Contains("<DrawOwnEntry>", StringComparison.Ordinal) || caller.Name.Contains("<DrawMove>", StringComparison.Ordinal)), caller.ToString()));
        Assert.Contains(edits, caller => caller.Name.Contains("<DrawMove>", StringComparison.Ordinal));
    }

    [Fact]
    public void TheCompressionNoteIsATooltipOnAnInfoMarker()
    {
        // The compression explanation is shown by the shared info marker's tooltip, not as a
        // paragraph. Routine explanations appear in tooltips, so Settings
        // uses multiple information markers. Check the markers for the
        // use lines (DrawUsage), Root directory and the hands-off mode (DrawLocation), Advanced's mode and copy note
        // (DrawAdvanced) and compression (DrawCompression); the compression note is still a marker's tooltip there.
        const string controls = "RSyncStageCraft.Ui.HumanLookControls";
        const string section = "RSyncStageCraft.Ui.StorageSection";
        Assert.Equal(new[] { "DrawAdvanced", "DrawCompression", "DrawLocation", "DrawUsage" },
            Plugin.Callers(target => target.Type == controls && target.Name == "Info")
                .Where(caller => caller.Type.StartsWith(section, StringComparison.Ordinal)).Select(caller => caller.Name).Distinct()
                .Order(StringComparer.Ordinal).ToArray());
        Assert.Contains(Plugin.Sequence(new MethodName(section, "DrawCompression")),
            call => call.Type == controls && call.Name == "Info");
        Assert.Contains("Compression (NTFS, optional)", Plugin.UserStrings);
    }

    [Fact]
    public void StorageChoosesAFolderInOneFieldAndEveryApplyRunsTheFullCheckScanAndSwitch()
    {
        // Storage settings
        const string section = "RSyncStageCraft.Ui.StorageSection";
        const string picker = "RSyncStageCraft.Ui.StorageFolderPicker";
        const string view = "RSyncStageCraft.Ui.StorageFolderPickerView";
        const string folders = "RSyncStageCraft.Ui.StorageFolderSource";
        const string run = "RSyncStageCraft.StorageLocationRun";

        // No earlier locations anywhere in the interface (the location records themselves are kept).
        Assert.DoesNotContain(Plugin.ReferenceCallers(target => target.Type == run && target.Name == "KnownLocations"),
            caller => caller.Type.StartsWith("RSyncStageCraft.Ui.", StringComparison.Ordinal));
        Assert.DoesNotContain(Plugin.UserStrings, value => value.Contains("Locations used before", StringComparison.OrdinalIgnoreCase));

        // Use folder, Enter and Restore default go through Apply, and the full check (CheckRoot, the drive and link checks)
        // runs only in CheckAndScan, before the read-only scan; the switch runs only from Switch.
        Assert.Equal(new[] { new MethodName(section, "CheckAndScan") }, Plugin.ReferenceCallers(target => target.Type == run && target.Name == "CheckRoot")
            .Where(caller => caller.Type.StartsWith("RSyncStageCraft.Ui.", StringComparison.Ordinal)).Distinct().ToArray());
        First(Plugin.Sequence(new MethodName(section, "Apply")), section, "CheckAndScan");
        Assert.Equal(2, Plugin.Sequence(new MethodName(section, "DrawLocation")).Count(call => call.Type == section && call.Name == "Apply"));
        Assert.All(Plugin.ReferenceCallers(target => target.Type == run && target.Name == "ScanRoot")
                .Where(caller => caller.Type.StartsWith("RSyncStageCraft.Ui.", StringComparison.Ordinal)),
            caller => Assert.True(caller.Type.StartsWith(section, StringComparison.Ordinal) &&
                (caller.Type + "." + caller.Name).Contains("CheckAndScan", StringComparison.Ordinal), caller.ToString()));
        Assert.All(Plugin.ReferenceCallers(target => target.Type == run && target.Name == "SwitchAsync")
                .Where(caller => caller.Type.StartsWith("RSyncStageCraft.Ui.", StringComparison.Ordinal)),
            caller => Assert.True(caller.Type.StartsWith(section, StringComparison.Ordinal) &&
                (caller.Type + "." + caller.Name).Contains("<Switch>", StringComparison.Ordinal), caller.ToString()));
        // The per-frame check is string work only: the draft, its check and the use lines make no file system call and no
        // drive, link or emptiness check (those run on the click, through CheckRoot).
        Assert.DoesNotContain(Plugin.CalledBy(caller => caller.Type.StartsWith("RSyncStageCraft.Ui.StorageRootDraft", StringComparison.Ordinal) ||
                caller.Type.StartsWith("RSyncStageCraft.Ui.StorageUsageText", StringComparison.Ordinal)),
            target => target.Type.StartsWith("System.IO.", StringComparison.Ordinal) && target.Type != "System.IO.Path" ||
                target.Type == "RSyncStageCraft.Core.Storage.StorageDestination" && target.Name is not ("Normalize" or "Overlaps"));
        Assert.DoesNotContain(Plugin.CalledBy(caller => caller.Type.StartsWith("RSyncStageCraft.Ui.", StringComparison.Ordinal)), target =>
            target.Type == "RSyncStageCraft.Core.Storage.StorageDestination" && target.Name is "LocalFixedDrive" or "Refusal" or "EmptyTarget");

        // The picker only fills the draft: it calls no storage method, and its chosen folder is taken only by the section.
        Assert.DoesNotContain(Plugin.CalledBy(caller => caller.Type.StartsWith(picker, StringComparison.Ordinal) || caller.Type.StartsWith(view, StringComparison.Ordinal) ||
                caller.Type.StartsWith(folders, StringComparison.Ordinal)),
            target => target.Type == run || target.Type.StartsWith(section, StringComparison.Ordinal) || target.Type.StartsWith("RSyncStageCraft.Core.Storage.StorageLiveSwitch", StringComparison.Ordinal));
        Assert.Equal(new[] { new MethodName(section, "TakePicked") },
            Plugin.ReferenceCallers(target => target.Type == picker && target.Name == "TryTake").Distinct().ToArray());
        // RSC's own picker. Dalamud's file dialog (which reads folders inside
        // its own ImGui scopes) is not used at all.
        Assert.DoesNotContain(Plugin.ReferencedTypeNames, name => name.StartsWith("Dalamud.Interface.ImGuiFileDialog.", StringComparison.Ordinal));
        var registryReads = Plugin.ReferenceCallers(m => m.Type.StartsWith("Microsoft.Win32.Registry", StringComparison.Ordinal));
        Assert.Equal("Downloads", Assert.Single(registryReads).Name);
        Assert.DoesNotContain(Plugin.CalledBy(m => m.Name == "Downloads"),
            m => m.Type.StartsWith("Microsoft.Win32.Registry", StringComparison.Ordinal) && m.Name != "GetValue");
        // Only the source reads folders and drives; the window reads none and never reaches the source.
        Assert.All(Plugin.ReferenceCallers(target => target.Type is "System.IO.Directory" or "System.IO.DriveInfo" or "System.IO.DirectoryInfo")
                .Where(caller => caller.Type.StartsWith(picker, StringComparison.Ordinal) || caller.Type.StartsWith(view, StringComparison.Ordinal) ||
                    caller.Type.StartsWith(folders, StringComparison.Ordinal)),
            caller => Assert.True(caller.Type.StartsWith(folders, StringComparison.Ordinal), caller.ToString()));
        Assert.DoesNotContain(Plugin.CalledBy(caller => caller.Type.StartsWith(view, StringComparison.Ordinal)), target =>
            target.Type.StartsWith("System.IO.", StringComparison.Ordinal) && target.Type != "System.IO.Path" ||
            target.Type is "RSyncStageCraft.Ui.IStorageFolderSource" or folders);
        // The window ends what it begins (End in a finally block; the child and the rest are disposed scopes).
        var window = Plugin.Sequence(new MethodName(view, "Draw"));
        Assert.Equal(1, window.Count(call => call.Type == "Dalamud.Bindings.ImGui.ImGui" && call.Name == "Begin"));
        Assert.Equal(1, window.Count(call => call.Type == "Dalamud.Bindings.ImGui.ImGui" && call.Name == "End"));
        // The picker's draw reads only through Start (before the window) and Apply (after it); the window itself is drawn by
        // the view delegate between them (a call on a generic delegate, which this reader does not resolve), and Draw makes
        // no other read. The order is also checked by StorageUiTests (no read while the window is drawn).
        var pickerDraw = Plugin.Sequence(new MethodName(picker, "Draw"));
        Assert.True(First(pickerDraw, picker, "Start") < First(pickerDraw, picker, "Apply"));
        Assert.DoesNotContain(pickerDraw, call => call.Type == picker && call.Name is "Navigate" or "ShowDrives" ||
            call.Type is "RSyncStageCraft.Ui.IStorageFolderSource");
        // Opening only records the request: it reads nothing.
        Assert.DoesNotContain(Plugin.Sequence(new MethodName(picker, "Open")), call => call.Type == picker && call.Name is "Start" or "Navigate" or "ShowDrives" ||
            call.Type is "RSyncStageCraft.Ui.IStorageFolderSource");

        // The plugin's draw draws the picker last, after the windows and their observation; the claim takes every press while
        // it is open; the unload disposes it.
        const string ui = "RSyncStageCraft.Ui.PluginUi";
        var frame = Plugin.Sequence(new MethodName(ui, "Draw"));
        var drawn = frame.ToList().FindLastIndex(call => call.Type == picker && call.Name == "Draw");
        Assert.True(drawn > First(frame, "Dalamud.Interface.Windowing.WindowSystem", "Draw"));
        Assert.True(drawn > frame.ToList().FindLastIndex(call => call.Type == "RSyncStageCraft.Ui.RscWindowTracker" && call.Name == "ObserveBegun"));
        Assert.Equal(frame.Count - 1, drawn);
        var claim = Plugin.Sequence(new MethodName(ui, "ClaimPress"));
        Assert.True(First(claim, picker, "ClaimsPress") < First(claim, "RSyncStageCraft.Ui.GizmoInputClaim", "Claimed"));
        First(Plugin.Sequence(new MethodName(ui, "Dispose")), picker, "Dispose");
        // The section keeps the picker open only while it is drawn.
        First(Plugin.Sequence(new MethodName(section, "TakePicked")), picker, "KeepOpen");
        // A frame the section missed drops a pending scan result before any result is acted on.
        var sectionDraw = Plugin.Sequence(new MethodName(section, "Draw"));
        Assert.True(First(sectionDraw, "RSyncStageCraft.Ui.StorageRootDraft", "MissedFrames") < First(sectionDraw, section, "TakeFinished"));
        Assert.True(First(sectionDraw, section, "DropPendingScan") < First(sectionDraw, section, "DrawLocation"));
        // Restore default only arms a question; Apply follows only a Confirm that is still bound, and the
        // question is dropped by a missed frame (Settings closed or Storage hidden), the picker and every Apply.
        const string confirmation = "RSyncStageCraft.Ui.StorageDefaultConfirmation";
        Assert.True(First(sectionDraw, confirmation, "Cancel") < First(sectionDraw, section, "DrawLocation"));
        var location = Plugin.Sequence(new MethodName(section, "DrawLocation")).ToList();
        First(location, confirmation, "Arm");
        First(location, confirmation, "Observe");
        var confirmed = First(location, confirmation, "TryConfirm");
        Assert.True(confirmed < location.FindLastIndex(call => call.Type == section && call.Name == "Apply"));
        Assert.True(First(location, confirmation, "Observe") < First(location, confirmation, "Arm"));
        First(Plugin.Sequence(new MethodName(section, "OpenPicker")), confirmation, "Cancel");
        First(Plugin.Sequence(new MethodName(section, "TakePicked")), confirmation, "Cancel");
        Assert.Equal(0, First(Plugin.Sequence(new MethodName(section, "Apply")), confirmation, "Cancel"));

        foreach (var text in new[] { "Root directory##storage-root", "Use folder##storage-use", "Open folder##storage-open", "Scan/Refresh##storage-refresh",
                     "Restore default##storage-default", "Confirm##storage-default-confirm", "Cancel##storage-default-cancel", "Choose Storage Directory###rsc-storage-folder", "Use this folder", "Advanced##storage-advanced", "Details##storage-compression",
                     "Use as a separate copy##storage-separate-copy", "Copy my saved looks here" })
            Assert.True(Plugin.UserStrings.Contains(text), text);
    }

    [Fact]
    public void TheGameLogIsWrittenOnlyThroughTheSink()
    {
        // Every game-log write goes through the plugin's sink (Plugin.LogSink's three lambdas, in its
        // static initializer), so each line's level is decided by its call site's kind, never by a direct Information call.
        const string pluginLog = "Dalamud.Plugin.Services.IPluginLog";
        var writers = Plugin.ReferenceCallers(target => target.Type == pluginLog &&
            target.Name is "Information" or "Warning" or "Debug" or "Error" or "Verbose" or "Fatal").ToArray();
        Assert.NotEmpty(writers);
        Assert.All(writers, writer => Assert.True(writer.Type.StartsWith("RSyncStageCraft.Plugin", StringComparison.Ordinal) &&
            writer.Name.Contains("cctor", StringComparison.Ordinal), writer.ToString()));
        // The bootstrap line and the observation phases are routine; the run id is copied on demand from About.
        Assert.Contains("Copy diagnostic id##about-run-id", Plugin.UserStrings);
        // HV-5's diagnostics record keeps every line, and routine lines stay routine on the way to the game log.
        Assert.Contains(Plugin.CalledBy(caller => caller.Type == "RSyncStageCraft.HumanCatalogueRun" && caller.Name == ".ctor"),
            call => call.Type == "RSyncStageCraft.Core.Diagnostics.RscLog" && call.Name == "Wrap");
    }

    [Fact]
    public void ARenameOrDeleteResultIsLoggedAtTheKindItsOutcomeChose()
    {
        // ManageAsync reports a rename or
        // delete only through SayManaged, which routes routine outcomes to SayRoutine and problems to Say. The
        // result texts and their kind are decided in Core (HumanCatalogueManageCommand), where they are tested.
        const string manage = "RSyncStageCraft.Core.Actors.Humans.HumanCatalogueManageCommand";
        var machine = Plugin.TypeNames.Single(name => name.StartsWith(Hv5RunType, StringComparison.Ordinal) &&
            name.Contains("<ManageAsync>", StringComparison.Ordinal));
        var calls = Plugin.Sequence(new MethodName(machine, "MoveNext")).ToList();
        Assert.Contains(calls, call => call.Type == manage && call.Name == "RenameOutcome");
        Assert.Contains(calls, call => call.Type == manage && call.Name == "DeleteOutcome");
        Assert.DoesNotContain(calls, call => call.Type == manage && call.Name == "Deleted");
        Assert.Equal(2, calls.Count(call => call.Type == Hv5RunType && call.Name == "SayManaged"));
        var said = Plugin.Sequence(new MethodName(Hv5RunType, "SayManaged"));
        Assert.Contains(said, call => call.Type == Hv5RunType && call.Name == "SayRoutine");
        Assert.Contains(said, call => call.Type == Hv5RunType && call.Name == "Say");
        Assert.DoesNotContain(Plugin.UserStrings, value => value.Contains("renamed saved look", StringComparison.Ordinal) ||
            value.Contains("rename refused", StringComparison.Ordinal) || value.Contains("delete refused", StringComparison.Ordinal));
    }

    [Fact]
    public void TheOldCacheStopsDeletingBeforeTheSwitchCommitsAndIsRestoredIfItDoesNot()
    {
        // The old session's cache is made hands-off (its eviction gate taken, so a running trim
        // has ended) before the records are written, never after, and its mode is restored on the path without a commit.
        const string session = "RSyncStageCraft.Core.Storage.StorageSession";
        var machine = Plugin.TypeNames.Single(name => name.StartsWith("RSyncStageCraft.StorageLocationRun", StringComparison.Ordinal) &&
            name.Contains("<SwitchCoreAsync>", StringComparison.Ordinal));
        var calls = Plugin.Sequence(new MethodName(machine, "MoveNext")).ToList();
        var handsOff = calls.FindIndex(call => call.Type == session && call.Name == "MakeHandsOffAsync");
        var lastHandsOff = calls.FindLastIndex(call => call.Type == session && call.Name == "MakeHandsOffAsync");
        var commit = calls.FindIndex(call => call.Type == "RSyncStageCraft.Core.Storage.StorageLiveSwitch" && call.Name == "Commit");
        Assert.True(handsOff >= 0, "the old cache is never made hands-off");
        Assert.True(commit >= 0, "the switch never commits");
        Assert.True(lastHandsOff < commit, "the old cache is made hands-off after the commit");
        Assert.Contains(calls, call => call.Type == session && call.Name == "RestoreModeAsync");
    }

    [Fact]
    public void AWorkerIsAdmittedOnlyForTheSessionPublishedUnderTheGate()
    {
        // StartWorker decides admission from the session published under the gate, never from a
        // read of the session source made before it, and the switch publishes its session before its worker handoff.
        const string run = "RSyncStageCraft.StorageLocationRun";
        const string starts = "RSyncStageCraft.Core.Storage.StorageWorkerStarts";
        var start = Plugin.Sequence(new MethodName(run, "StartWorker")).ToList();
        Assert.Contains(start, call => call.Type == starts && call.Name == "MayStart");
        Assert.DoesNotContain(start, call => call.Type == "RSyncStageCraft.Core.Storage.StorageSessionSource" && call.Name == "get_Current");

        Assert.Contains(Plugin.Sequence(new MethodName(run, "ComposeAtLoad")), call => call.Type == starts && call.Name == "Publish");

        var machine = Plugin.TypeNames.Single(name => name.StartsWith(run, StringComparison.Ordinal) &&
            name.Contains("<SwitchCoreAsync>", StringComparison.Ordinal));
        var calls = Plugin.Sequence(new MethodName(machine, "MoveNext")).ToList();
        var publish = calls.FindIndex(call => call.Type == starts && call.Name == "Publish");
        var handOff = calls.FindIndex(call => call.Type == run && call.Name == "HandOffWorkerAsync");
        var makeCurrent = calls.FindIndex(call => call.Type == "RSyncStageCraft.Core.Storage.StorageSessionSource" && call.Name == "MakeCurrent");
        Assert.True(publish >= 0, "the switch never publishes its session");
        Assert.True(handOff >= 0, "the switch never hands the worker off");
        Assert.True(makeCurrent >= 0, "the switch never makes its session current");
        Assert.True(publish < handOff, "the switch publishes its session after its worker handoff");
        Assert.True(publish < makeCurrent, "the switch publishes its session after making it current");
        // Under the gate: the nearest monitor call before the publication enters it.
        var monitor = calls.FindLastIndex(publish, call => call.Type == "System.Threading.Monitor");
        Assert.True(monitor >= 0 && calls[monitor].Name == "Enter", "the switch publishes its session outside the gate");

        // The handoff leaves the current session's worker running when a deferred start admitted it.
        var handOffMachine = Plugin.TypeNames.Single(name => name.StartsWith(run, StringComparison.Ordinal) &&
            name.Contains("<HandOffWorkerAsync>", StringComparison.Ordinal));
        Assert.Contains(Plugin.Sequence(new MethodName(handOffMachine, "MoveNext")), call => call.Type == starts && call.Name == "NeedsHandOff");
    }

    [Fact]
    public void TheStoreIsPreparedAtLoadOnlyAfterFolderCompressionAndTheAutomaticListIsQuiet()
    {
        // The load's store (and its own-name clean-up) comes after folder compression, which creates the
        // store's blobs folder and decides its owner; ComposeAtLoad no longer makes the store.
        const string connection = "RSyncStageCraft.PluginConnection";
        const string run = "RSyncStageCraft.StorageLocationRun";
        var load = Plugin.Sequence(new MethodName(connection, ".ctor")).ToList();
        var compression = load.FindIndex(call => call.Type == run && call.Name == "ApplyFolderCompression");
        var prepare = load.FindIndex(call => call.Type == run && call.Name == "PrepareStoreAtLoad");
        Assert.True(compression >= 0 && prepare > compression, "the store is prepared before folder compression at load");
        Assert.DoesNotContain(Plugin.Sequence(new MethodName(run, "ComposeAtLoad")),
            call => call.Name is "PrepareStoreAtLoad" or "Store");

        // The automatic list after Scan/Refresh or a switch: a quiet request, followed through ListsDone; its refusals log nothing.
        const string controls = "RSyncStageCraft.Ui.HumanLookControls";
        var upload = Plugin.Sequence(new MethodName(controls, "DrawUpload")).ToList();
        Assert.Contains(upload, call => call.Type == Hv5RunType && call.Name == "RequestQuietList");
        Assert.Contains(upload, call => call.Type == Hv5RunType && call.Name == "get_ListsDone");
        Assert.DoesNotContain(Plugin.Sequence(new MethodName(Hv5RunType, "RequestQuietList")),
            call => call.Name is "Invoke" or "SaveEnded");
    }

    [Fact]
    public void AnAppearanceOperationUsesTheAuthoringItsDrawCaptured()
    {
        // Appearances' Run receives the authoring instance its action uses and never reads the
        // connection's current one again, so a data root switch between the draw and the run cannot validate one session
        // and send through another. (The compiler nests Run's async work in types and methods whose names contain "Run".)
        const string window = "RSyncStageCraft.Ui.AppearanceWindow";
        var fromRun = Plugin.CalledBy(caller => caller.Type.StartsWith(window, StringComparison.Ordinal) &&
            (caller.Name == "Run" || caller.Name.Contains("<Run>", StringComparison.Ordinal) || caller.Type.Contains("<Run>", StringComparison.Ordinal)))
            .ToArray();
        Assert.Contains(fromRun, target => target.Type == "RSyncStageCraft.PluginConnection" && target.Name == "EnterAppearanceAsync");
        Assert.DoesNotContain(fromRun, target => target.Type == "RSyncStageCraft.PluginConnection" && target.Name == "get_Appearance");
    }

    [Fact]
    public void AStorageMoveStartsOnlyAtLoadAndSettingsOnlyRecordsAPendingChoice()
    {
        // The location is resolved, and a move's worker begun, only while the connection is composed at load.
        var load = new[] { new MethodName("RSyncStageCraft.StorageLocationRun", ".ctor") };
        Assert.Equal(load, Plugin.ReferenceCallers(target =>
            target.Type == "RSyncStageCraft.Core.Storage.StorageStartupResolver" && target.Name == "Resolve").Distinct().ToArray());
        Assert.Equal(load, Plugin.ReferenceCallers(target =>
            target.Type == "RSyncStageCraft.Core.Storage.StorageMoveWorker" && target.Name == "Begin").Distinct().ToArray());
        Assert.Equal(new[] { new MethodName("RSyncStageCraft.PluginConnection", ".ctor") }, Plugin.ReferenceCallers(target =>
            target.Type == "RSyncStageCraft.StorageLocationRun" && target.Name == ".ctor").Distinct().ToArray());
        // The pending choice is written and withdrawn only through StorageLocationRun, which Settings, Storage calls.
        Assert.Equal(new[] { new MethodName("RSyncStageCraft.StorageLocationRun", "Choose") }, Plugin.ReferenceCallers(target =>
            target.Type == "RSyncStageCraft.Core.Storage.StoragePending" && target.Name == "Choose").Distinct().ToArray());
        Assert.Equal(new[] { new MethodName("RSyncStageCraft.StorageLocationRun", "Withdraw") }, Plugin.ReferenceCallers(target =>
            target.Type == "RSyncStageCraft.Core.Storage.StoragePending" && target.Name == "Withdraw").Distinct().ToArray());
        var fromStorage = Plugin.CalledBy(caller => caller.Type.StartsWith("RSyncStageCraft.Ui.StorageSection", StringComparison.Ordinal))
            .Where(target => target.Type == "RSyncStageCraft.StorageLocationRun").Select(target => target.Name).Distinct().ToArray();
        Assert.Contains("Choose", fromStorage);
        // The compression pass record is no longer chosen in Settings, Storage; compression
        // applies at once and runs in the background. Settings, Storage records the owner's choices through
        // StorageLocationRun only: a move, a take-over, a setup-folder removal, the stored-file actions
        // (4.3 to 4.7) and a "Clear old downloads" request, which is carried out only at a load.
        Assert.DoesNotContain("ChooseCompression", fromStorage);
        Assert.DoesNotContain("WithdrawCompression", fromStorage);
        // The next-reload redirect (ChooseRoot,
        // WithdrawRoot, Redirect) is gone. A data root is changed at once through the checked, scanned and confirmed switch
        // (HasLocationRecord, CheckRoot, ScanRoot, SwitchAsync), a new installation's first root is only recorded
        // (ChooseFirstRoot), a test build's leftover redirect is shown and dismissed, never applied, and Scan/Refresh and the
        // confirmed explicit actions run as storage operations through StorageLocationRun. No other method is allowed.
        Assert.DoesNotContain("ChooseRoot", fromStorage);
        Assert.DoesNotContain("WithdrawRoot", fromStorage);
        // "Locations used before" is gone, so
        // KnownLocations is no longer on the list below and is not called.
        Assert.DoesNotContain("KnownLocations", fromStorage);
        Assert.All(fromStorage, name => Assert.True(name is "Choose" or "Withdraw" or "TakeOver" or
            "TryFirstLoadAgain" or "RemoveSetupFolder" or "SetupFolders" or "ConfirmExistingFiles" or
            "NeedsUpgradeConfirmation" or "RequestCheck" or "ResetInterrupt" or "StopDecompression" or "WorkState" or "WorkText" or
            "OldDownloads" or "RequestClearDownloads" or "ClearDownloadsPending" or "WithdrawClearDownloads" or "WithdrawFirstLoadChoice" or
            "HasLocationRecord" or "ChooseFirstRoot" or "CheckRoot" or "ScanRoot" or "SwitchAsync" or "LeftoverRedirect" or "DismissRedirect" or
            "ScanAndRefreshAsync" or "ClearUnusedDownloadsAsync" or "RemoveDamagedDownloadsAsync" or "RemoveLeftoverTemporaryFilesAsync" or
            "ManageRootAsync" or "ClearStaleRetentionAsync" ||
            name.StartsWith("get_", StringComparison.Ordinal), name));
        // "Remove these saved looks" goes through the connection's one method, which uses the store's own removal,
        // and only Settings, Storage calls it.
        var removers = Plugin.ReferenceCallers(target =>
            target.Type == "RSyncStageCraft.PluginConnection" && target.Name == "RemoveStopLooks").Distinct().ToArray();
        Assert.NotEmpty(removers);
        Assert.All(removers, caller => Assert.True(caller.Type.StartsWith("RSyncStageCraft.Ui.StorageSection", StringComparison.Ordinal), caller.ToString()));
    }

    [Fact]
    public void ACompressionPassStartsOnlyAtLoadAndSettingsOnlyRecordsAChoice()
    {
        // The pass's worker is begun only at load, like a move's.
        Assert.Equal(new[] { new MethodName("RSyncStageCraft.StorageLocationRun", ".ctor") }, Plugin.ReferenceCallers(target =>
            target.Type == "RSyncStageCraft.Core.Storage.StorageCompressionWorker" && target.Name == "Begin").Distinct().ToArray());
        // The pass record is chosen and withdrawn only through StorageLocationRun.
        Assert.Equal(new[] { new MethodName("RSyncStageCraft.StorageLocationRun", "ChooseCompression") }, Plugin.ReferenceCallers(target =>
            target.Type == "RSyncStageCraft.Core.Storage.StorageCompressionPass" && target.Name == "Choose").Distinct().ToArray());
        Assert.Equal(new[] { new MethodName("RSyncStageCraft.StorageLocationRun", "WithdrawCompression") }, Plugin.ReferenceCallers(target =>
            target.Type == "RSyncStageCraft.Core.Storage.StorageCompressionPass" && target.Name == "Withdraw").Distinct().ToArray());
        // The folder attribute is applied only at load, after the cache's constructor (through StorageLocationRun).
        Assert.Equal(new[] { new MethodName("RSyncStageCraft.StorageLocationRun", "ApplyFolderCompression") }, Plugin.ReferenceCallers(target =>
            target.Type == "RSyncStageCraft.Core.Storage.StorageCompressionFolders" && target.Name == "Apply").Distinct().ToArray());
        // The folder attribute is also applied at once when the setting changes, from
        // StorageLocationRun's ApplySettingAsync (run one change at a time by ApplyCompressionNow), which PluginConnection's setter calls.
        // A switch applies it to the new data root once the
        // switch has committed, from StorageLocationRun's SwitchCoreAsync. No other caller is allowed.
        // The setting change's folder step moved, unchanged, into the
        // Client library's StoragePreferenceCoordinator, which reaches it only through StorageLocationRun's
        // IStoragePreferenceHost.ApplyFolders (in place of ApplySettingAsync).
        var appliers = Plugin.ReferenceCallers(target =>
            target.Type == "RSyncStageCraft.StorageLocationRun" && target.Name == "ApplyFolderCompression").Distinct().ToArray();
        Assert.Contains(new MethodName("RSyncStageCraft.PluginConnection", ".ctor"), appliers);
        Assert.Contains(appliers, caller => caller.Type == "RSyncStageCraft.StorageLocationRun" &&
            caller.Name.Contains("IStoragePreferenceHost.ApplyFolders", StringComparison.Ordinal));
        Assert.All(appliers, caller => Assert.True(caller == new MethodName("RSyncStageCraft.PluginConnection", ".ctor") ||
            caller.Type.StartsWith("RSyncStageCraft.StorageLocationRun", StringComparison.Ordinal) &&
            new[] { "IStoragePreferenceHost.ApplyFolders", "SwitchCoreAsync" }.Any(allowed =>
                caller.Type.Contains(allowed, StringComparison.Ordinal) || caller.Name.Contains(allowed, StringComparison.Ordinal)),
            caller.ToString()));
        Assert.Equal(new[] { new MethodName("RSyncStageCraft.PluginConnection", "SetCompressNewFiles") }, Plugin.ReferenceCallers(target =>
            target.Type == "RSyncStageCraft.StorageLocationRun" && target.Name == "ApplyCompressionNow").Distinct().ToArray());
        // Settings, Storage never calls the native class.
        Assert.DoesNotContain(Plugin.CalledBy(caller => caller.Type.StartsWith("RSyncStageCraft.Ui.", StringComparison.Ordinal)), target =>
            target.Type is "RSyncStageCraft.Adapters.StorageNative" or "RSyncStageCraft.Adapters.NativeFileCompression");
        // The setting is "Compress RSC files"; the next-load pass buttons are gone.
        foreach (var text in new[] { "Compress RSC files##storage-compress-new", "Decompress stored files", "Check stored files", "Clear old downloads" })
            Assert.Contains(text, Plugin.UserStrings);
        foreach (var text in new[] { "Compress existing files at next load", "Decompress existing files at next load" })
            Assert.DoesNotContain(text, Plugin.UserStrings);
    }

    [Fact]
    public void TheCompressionSettingIsReadFromItsAuthorityAndTheConfigurationIsOnlyItsMirror()
    {
        // No operational path reads Configuration.CompressNewFiles; this build's one
        // whole-configuration save writes it, from the authority's last-read value, and is the only caller of SavePluginConfig.
        const string connection = "RSyncStageCraft.PluginConnection";
        Assert.Empty(Plugin.ReferenceCallers(target => target.Type == "RSyncStageCraft.Configuration" && target.Name == "get_CompressNewFiles"));
        Assert.Equal(new[] { new MethodName(connection, "SaveConfiguration") }, Plugin.ReferenceCallers(target =>
            target.Type == "RSyncStageCraft.Configuration" && target.Name == "set_CompressNewFiles").Distinct().ToArray());
        Assert.Equal(new[] { new MethodName(connection, "SaveConfiguration") }, Plugin.ReferenceCallers(target =>
            target.Name == "SavePluginConfig").Distinct().ToArray());
        // At load the authority is loaded before the folder step, which still comes before the store is prepared.
        var load = Plugin.Sequence(new MethodName(connection, ".ctor")).ToList();
        var loaded = load.FindIndex(call => call.Type == "RSyncStageCraft.StorageLocationRun" && call.Name == "LoadPreference");
        var folders = load.FindIndex(call => call.Type == "RSyncStageCraft.StorageLocationRun" && call.Name == "ApplyFolderCompression");
        Assert.True(loaded >= 0 && folders > loaded, $"{loaded} {folders}");
        // Decompression must commit Off first. The plugin
        // queues it; the coordinator commits Off and records the request bound to that token (its own tests cover the order and
        // the token). No plugin code commits the preference or records a decompression request itself.
        const string run = "RSyncStageCraft.StorageLocationRun";
        Assert.Contains(Plugin.CalledBy(caller => caller.Type == connection && caller.Name == "DecompressStoredFiles"),
            target => target.Type == run && target.Name == "DecompressStoredFiles");
        Assert.Contains(Plugin.CalledBy(caller => caller.Type == run && caller.Name == "DecompressStoredFiles"),
            target => target.Type == "RSyncStageCraft.Core.Storage.StoragePreferenceCoordinator" && target.Name == "Decompress");
        Assert.Empty(Plugin.ReferenceCallers(target => target.Type == "RSyncStageCraft.Core.Storage.StorageWork" && target.Name == "RequestDecompression"));
        Assert.Empty(Plugin.ReferenceCallers(target => target.Type == "RSyncStageCraft.Core.Storage.StoragePreferences" && target.Name == "Choose"));
    }

    [Fact]
    public void AnUnloadKeepsTheStorageHoldsUntilStoredFileWorkHasExited()
    {
        // The slot, root hold and in-use hold are released only through the deferred release, after the
        // background worker and any setting change have wholly exited (also after the unload wait timed out).
        const string run = "RSyncStageCraft.StorageLocationRun";
        Assert.Equal(new[] { new MethodName(run, "ReleaseInUse") }, Plugin.ReferenceCallers(target =>
            target.Type == "RSyncStageCraft.Core.Storage.StorageDeferredRelease" && target.Name == "After").Distinct().ToArray());
        Assert.Equal(new[] { new MethodName(run, "ReleaseInUse") }, Plugin.ReferenceCallers(target =>
            target.Type == run && target.Name == "ReleaseHolds").Distinct().ToArray());
        // BC7: the deferred release also waits for a texture
        // conversion's settlement claimed before unload, and the catalogue run's unload (which detaches a lease not yet
        // claimed, or hands over a claimed one) runs before the storage run's final release.
        const string bc7Gate = "RSyncStageCraft.Core.Actors.Humans.HumanBc7Gate";
        Assert.Contains(Plugin.CalledBy(caller => caller.Type == run && caller.Name == "ReleaseInUse"),
            target => target.Type == bc7Gate && target.Name == "get_UnloadKeeper");
        Assert.Contains(Plugin.CalledBy(caller => caller.Type == Hv5RunType && caller.Name == "Shutdown"),
            target => target.Type == bc7Gate && target.Name == "DetachAtUnload");
        var unload = Plugin.Sequence(new MethodName("RSyncStageCraft.PluginConnection", "Shutdown")).ToList();
        var catalogueUnload = unload.FindIndex(call => call.Type == Hv5RunType && call.Name == "Shutdown");
        var finalRelease = unload.FindIndex(call => call.Type == run && call.Name == "ReleaseInUse");
        Assert.True(catalogueUnload >= 0 && finalRelease > catalogueUnload, $"{catalogueUnload} {finalRelease}");
        // Setting changes run only through the latest-choice runner (its own tests cover the ordering): ApplyCompressionNow starts no task itself.
        Assert.DoesNotContain(Plugin.CalledBy(caller => caller.Type.StartsWith(run, StringComparison.Ordinal) && caller.Name.Contains("ApplyCompressionNow", StringComparison.Ordinal)),
            target => target.Type == "System.Threading.Tasks.Task" && target.Name == "Run");
        // A change left waiting for the record lock stays pending through StorageSettingRetry
        // (its own tests cover the first window, the idle retries, a newer choice and unload).
        // Only the client library coordinator calls it. The coordinator tests cover this path,
        // and unload waits for the coordinator task.
        Assert.Empty(Plugin.ReferenceCallers(target =>
            target.Type == "RSyncStageCraft.Core.Storage.StorageSettingRetry" && target.Name == "RunAsync"));
        Assert.Contains(Plugin.CalledBy(caller => caller.Type == run && caller.Name == "Shutdown"),
            target => target.Type == "RSyncStageCraft.Core.Storage.StoragePreferenceCoordinator" && target.Name == "get_Running");
    }

    [Theory]
    [InlineData("CustomizePlus.Profile.DeleteTemporaryProfileOnCharacter")]
    [InlineData("CustomizePlus.Profile.AddPlayerCharacter")]
    [InlineData("CustomizePlus.Profile.RemovePlayerCharacter")]
    [InlineData("CustomizePlus.Profile.EnableByUniqueId")]
    [InlineData("CustomizePlus.Profile.DisableByUniqueId")]
    [InlineData("CustomizePlus.Profile.SetPriorityByUniqueId")]
    [InlineData("CustomizePlus.Profile.EnableTemplateByUniqueId")]
    [InlineData("CustomizePlus.Profile.DisableTemplateByUniqueId")]
    [InlineData("CustomizePlus.Profile.OnUpdate")]
    public void NoBuildHoldsACustomizePlusDeletionByIndexOrPersistentProfileLabel(string label) =>
        // No deletion by object index; and no persistent profile, character, priority or template write,
        // and no Customize+ event, in either build.
        Assert.DoesNotContain(Plugin.UserStrings, value => value.StartsWith(label, StringComparison.Ordinal));

    [Theory]
    [InlineData("Debug tools")]
    [InlineData("self-test")]
    [InlineData("spike")]
    [InlineData("Play for verification")]
    [InlineData("Observation run: ")]
    public void NoDevelopmentUiTextExists(string text) =>
        Assert.DoesNotContain(Plugin.UserStrings, value => value.Contains(text, StringComparison.OrdinalIgnoreCase));

    private const string WeaponProbeRunType = "RSyncStageCraft.WeaponProbeRun";

    /// <summary>The weapon visibility probe's types (Debug only), in the plugin's own namespace.</summary>
    private static readonly string[] WeaponProbeTypes =
    [
        WeaponProbeRunType, "RSyncStageCraft.WeaponProbeCommand", "RSyncStageCraft.WeaponProbeStep", "RSyncStageCraft.WeaponProbeMode",
        WeaponProbeAdmissionType, WeaponProbeRegistrationType,
        "RSyncStageCraft.LocalLookWork",
    ];

    private const string WeaponProbeAdmissionType = "RSyncStageCraft.WeaponProbeAdmission";
    private const string WeaponProbeRegistrationType = "RSyncStageCraft.WeaponProbeRegistration";

    /// <summary>The caller is a weapon visibility probe type, or a type the compiler nests in one.</summary>
    private static bool InWeaponProbe(MethodName caller) =>
        WeaponProbeTypes.Any(type => caller.Type == type || caller.Type.StartsWith(type + "+", StringComparison.Ordinal));

    private static MethodName[] Sorted(IEnumerable<MethodName> methods) =>
        methods.Distinct().OrderBy(method => method.Type, StringComparer.Ordinal).ThenBy(method => method.Name, StringComparer.Ordinal).ToArray();

    /// <summary><paramref name="composers"/>, and in a Debug build also the weapon visibility probe's constructor, sorted.</summary>
    private static MethodName[] WithProbe(params MethodName[] composers) =>
#if RSC_DEVELOPMENT
        Sorted(composers.Append(new MethodName(WeaponProbeRunType, ".ctor")));
#else
        Sorted(composers);
#endif

    /// <summary>The provider adapters' composers: the catalogue run and the shared run, and (Debug only) the probe.</summary>
    private static MethodName[] AdapterComposers() => WithProbe(new MethodName(Hv5RunType, ".ctor"), new MethodName(Hv6RunType, ".ctor"));

    /// <summary>The provider stages' composers: the shared run's Compose, and (Debug only) the probe's constructor.</summary>
    private static MethodName[] StageComposers() => WithProbe(new MethodName(Hv6RunType, "Compose"));

    private static int First(IReadOnlyList<MethodName> calls, string type, string name)
    {
        var index = calls.ToList().FindIndex(call => call.Type == type && call.Name == name);
        Assert.True(index >= 0, $"{type}.{name} is not called");
        return index;
    }

    [Fact]
    public void TheShortcutUsesTheExistingOfflineOpenPathBeforeWindowDrawing()
    {
        const string ui = "RSyncStageCraft.Ui.PluginUi";
        var draw = Plugin.Sequence(new MethodName(ui, "Draw"));
        var consume = First(draw, "RSyncStageCraft.Ui.MainWindowCommand", "TryConsume");
        var open = First(draw, ui, "OpenMain");
        Assert.True(consume < open);
        Assert.True(open < First(draw, "Dalamud.Interface.Windowing.WindowSystem", "Draw"));
        var calls = Plugin.Sequence(new MethodName(ui, "OpenMain"));
        Assert.True(First(calls, "Dalamud.Interface.Windowing.Window", "set_IsOpen") <
            First(calls, "Dalamud.Interface.Windowing.Window", "BringToFront"));
        Assert.DoesNotContain(calls, call => call.Type == "RSyncStageCraft.PluginConnection" ||
            call.Type.StartsWith("RSyncStageCraft.Core.Connection.", StringComparison.Ordinal));
    }

    [Fact]
    public void TheWeaponProbeIsDebugOnlyComposedOnlyByTheCatalogueRunAndOffline()
    {
#if !RSC_DEVELOPMENT
        // Release: positive absence of every probe type, field, string and the command.
        Assert.DoesNotContain(Plugin.TypeNames, name => name.StartsWith("RSyncStageCraft.WeaponProbe", StringComparison.Ordinal) ||
            name.StartsWith("RSyncStageCraft.WeaponVisibility", StringComparison.Ordinal) || name == "RSyncStageCraft.LocalLookWork");
        Assert.False(Plugin.HasField(Hv5RunType, "probe"));
        Assert.False(Plugin.HasField(Hv5RunType, "admission"));
        Assert.False(Plugin.HasMethod(Hv5RunType, "AbandonWeaponProbe"));
        Assert.True(Plugin.HasMethod("RSyncStageCraft.Plugin", "get_CommandManager"));
        foreach (var text in new[] { "/rscwv", "RSC WV", "wv-probe" })
            Assert.DoesNotContain(Plugin.UserStrings, value => value.Contains(text, StringComparison.Ordinal));
        Assert.True(Plugin.HasType(Hv5RunType));
        // Protocol 8 uses the client library's visibility edit for shared actors.
        Assert.True(Client.HasType("RSyncStageCraft.Core.Actors.Humans.WeaponVisibilityEdit"));
#else
        foreach (var type in WeaponProbeTypes)
            Assert.True(Plugin.HasType(type), type);
        Assert.True(Plugin.HasField(Hv5RunType, "probe"));
        // One composition site: the catalogue run's constructor, which the connection gives the command only for a dev plugin.
        Assert.Equal(new[] { new MethodName(Hv5RunType, ".ctor") }, Sorted(Plugin.Callers(target => target.Type == WeaponProbeRunType && target.Name == ".ctor")));
        var calls = Plugin.CalledBy(InWeaponProbe).Distinct().ToArray();
        // It reaches Penumbra, Glamourer and Customize+ only through the adapters, never Redraw my character's redraw.
        Assert.DoesNotContain(calls, target => target.Type.StartsWith("Penumbra.", StringComparison.Ordinal) ||
            target.Type.StartsWith("Glamourer.", StringComparison.Ordinal) || target.Type.StartsWith("CustomizePlus", StringComparison.Ordinal) ||
            target.Type == PlayerRedrawType);
        // Offline and local: no server send, no upload, no capture, no profile or bone-name read, and no setting saved.
        Assert.DoesNotContain(calls, target => target.Name is "PlaceHumanAsync" or "SetHumanTransformAsync" or "DeleteHumanAsync" or "PlaceLookAsync" or
            "SendTransformAsync" or "UploadBundleAsync" or "DownloadBundleAsync" or "ActiveProfile" or "SkeletonBoneNames" or "SavePluginConfig" or "Save" ||
            target.Type == HumanPuppetNamespace + "HumanCatalogueCapture" || target.Type == HumanPuppetNamespace + "HumanCatalogueProfileReader");
        // The saved-looks store is only read: its one call is the entry lookup after the removal (the preparation's reads are the Client's).
        Assert.Equal(new[] { new MethodName(HumanPuppetNamespace + "HumanCatalogueStore", "FindEntry") },
            Sorted(calls.Where(target => target.Type == HumanPuppetNamespace + "HumanCatalogueStore")));
        // The edited payload goes into the existing payload and plan types; the probe makes no Glamourer call itself.
        Assert.Contains(calls, target => target.Type == HumanPuppetNamespace + "HumanGlamourerPayload" && target.Name == ".ctor");
        Assert.Contains(calls, target => target.Type == HumanPuppetNamespace + "HumanCatalogueSpawnPreparation" && target.Name == "PrepareAsync");
        Assert.Contains("/rscwv", Plugin.UserStrings);
        Assert.Contains("wv-probe", Plugin.UserStrings);
        Assert.True(Plugin.HasMethod("RSyncStageCraft.Plugin", "get_CommandManager"));
#endif
    }

#if RSC_DEVELOPMENT
    /// <summary>The methods whose IL calls <paramref name="type"/>.<paramref name="name"/>, sorted.</summary>
    private static MethodName[] CallersOf(string type, string name) =>
        Sorted(Plugin.Callers(target => target.Type == type && target.Name == name));

    [Fact]
    public void TheLocalSavedLookGateIsTakenWhenQueuedCheckedAtTheFinalStepAndReleasedOnlyWhenIdleOnBothSides()
    {
        // RequestStep takes the catalogue lease. Run checks it before starting the task and Tick releases it.
        // The probe: taken in OnCommand, checked in Refusal (Request and Begin) and again in Begin at the spawn, released in Tick and when startup is abandoned.
        Assert.Equal(Sorted([new MethodName(Hv5RunType, "RequestStep"), new MethodName(Hv5RunType, "StartActor"), new MethodName(Hv5RunType, "StartLibrary"), new MethodName(WeaponProbeRunType, "OnCommand")]),
            CallersOf(WeaponProbeAdmissionType, "TryEnter"));
        Assert.Equal(Sorted([new MethodName(Hv5RunType, "Run"), new MethodName(Hv5RunType, "StartActor"), new MethodName(Hv5RunType, "StartLibrary"), new MethodName(WeaponProbeRunType, "Begin"), new MethodName(WeaponProbeRunType, "Refusal")]),
            CallersOf(WeaponProbeAdmissionType, "IsHeldBy"));
        Assert.Equal(Sorted([new MethodName(Hv5RunType, "Tick"), new MethodName(WeaponProbeRunType, "AbandonStartup"), new MethodName(WeaponProbeRunType, "Tick")]),
            CallersOf(WeaponProbeAdmissionType, "ReleaseIfIdle"));
        Assert.Equal(new[] { new MethodName(Hv5RunType, ".ctor") }, CallersOf(WeaponProbeAdmissionType, ".ctor"));
        Assert.Contains(new MethodName(WeaponProbeRunType, "Request"), CallersOf(WeaponProbeRunType, "Refusal"));
        Assert.Contains(new MethodName(WeaponProbeRunType, "Begin"), CallersOf(WeaponProbeRunType, "Refusal"));
    }

    [Fact]
    public void TheProbesStartupIsAllOrNothingAndUndoneWhenALaterStepThrows()
    {
        // The probe constructor creates one WeaponProbeRegistration to manage all callbacks.
        Assert.Equal(new[] { new MethodName(WeaponProbeRunType, ".ctor") }, CallersOf(WeaponProbeRegistrationType, ".ctor"));
        Assert.Equal(new[] { new MethodName(WeaponProbeRunType, "Start") }, CallersOf(WeaponProbeRegistrationType, "Start"));
        // The registration's own Start undoes on a throw, and its Undo removes the command last.
        Assert.Equal(Sorted([new MethodName(WeaponProbeRunType, "AbandonStartup"), new MethodName(WeaponProbeRunType, "Shutdown"),
                new MethodName(WeaponProbeRegistrationType, "Start")]),
            CallersOf(WeaponProbeRegistrationType, "Undo"));
        Assert.Equal(Sorted([new MethodName(WeaponProbeRunType, "Shutdown"), new MethodName(WeaponProbeRegistrationType, "Undo")]),
            CallersOf(WeaponProbeRegistrationType, "UndoCommand"));
        // The probe adds and removes its command and subscription nowhere else (only the registration's delegates, which the compiler nests in the probe).
        var registering = Plugin.ReferenceCallers(target => target.Type == "Dalamud.Plugin.Services.ICommandManager" ||
            (target.Type == "Dalamud.Plugin.IDalamudPluginInterface" && target.Name is "add_ActivePluginsChanged" or "remove_ActivePluginsChanged"))
            .Where(InWeaponProbe).ToArray();
        Assert.NotEmpty(registering);
        Assert.All(registering, caller => Assert.StartsWith(WeaponProbeRunType + "+", caller.Type, StringComparison.Ordinal));
        // The composing constructor starts the probe and abandons it when its last step throws; the connection abandons it when a later step throws.
        Assert.Equal(new[] { new MethodName(Hv5RunType, ".ctor") }, CallersOf(WeaponProbeRunType, "Start"));
        Assert.Equal(Sorted([new MethodName(Hv5RunType, ".ctor"), new MethodName(Hv5RunType, "AbandonWeaponProbe")]),
            CallersOf(WeaponProbeRunType, "AbandonStartup"));
        Assert.Equal(new[] { new MethodName("RSyncStageCraft.PluginConnection", ".ctor") }, CallersOf(Hv5RunType, "AbandonWeaponProbe"));
    }
#endif

    private readonly record struct MethodName(string Type, string Name);

    /// <summary>The plugin assembly read as metadata and IL; nothing is loaded or run.</summary>
    private sealed class PluginMetadata
    {
        private static readonly Dictionary<short, OpCode> OpCodesByValue = typeof(OpCodes)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Select(field => (OpCode)field.GetValue(null)!)
            .ToDictionary(code => code.Value);

        private readonly List<(MethodName Method, MethodName[] Calls)> bodies = [];
        private readonly List<(MethodName Method, MethodName[] Calls)> referenceBodies = [];
        private readonly List<(MethodName Method, string[] Strings)> stringBodies = [];
        private readonly HashSet<string> types = new(StringComparer.Ordinal);
        private readonly HashSet<MethodName> methods = [];
        private readonly Dictionary<MethodName, string> fields = [];

        public PluginMetadata(string path)
        {
            using var stream = File.OpenRead(path);
            using var pe = new PEReader(stream);
            var reader = pe.GetMetadataReader();
            var strings = new List<string>();
            var handle = MetadataTokens.UserStringHandle(1);
            while (!handle.IsNil)
            {
                strings.Add(reader.GetUserString(handle));
                handle = reader.GetNextHandle(handle);
            }
            UserStrings = strings;
            ReferencedTypeNames = reader.TypeReferences
                .Select(reference => reader.GetTypeReference(reference))
                .Select(reference => reader.GetString(reference.Namespace) + "." + reader.GetString(reference.Name))
                .ToHashSet(StringComparer.Ordinal);
            var provider = new TypeNameProvider();
            foreach (var typeHandle in reader.TypeDefinitions)
            {
                var type = reader.GetTypeDefinition(typeHandle);
                var typeName = TypeName(reader, typeHandle);
                types.Add(typeName);
                foreach (var fieldHandle in type.GetFields())
                {
                    var field = reader.GetFieldDefinition(fieldHandle);
                    fields[new(typeName, reader.GetString(field.Name))] = field.DecodeSignature(provider, null);
                }
                foreach (var methodHandle in type.GetMethods())
                {
                    var method = reader.GetMethodDefinition(methodHandle);
                    var name = new MethodName(typeName, reader.GetString(method.Name));
                    methods.Add(name);
                    if (method.RelativeVirtualAddress != 0)
                    {
                        var il = pe.GetMethodBody(method.RelativeVirtualAddress).GetILBytes()!;
                        var loaded = new List<string>();
                        bodies.Add((name, Calls(reader, il, Resolve, loaded)));
                        referenceBodies.Add((name, Calls(reader, il, ResolveWithReferences)));
                        stringBodies.Add((name, loaded.ToArray()));
                    }
                }
            }
        }

        public IReadOnlyList<string> UserStrings { get; }

        /// <summary>Every type another assembly defines that the plugin names, as namespace and name.</summary>
        public IReadOnlyCollection<string> ReferencedTypeNames { get; }
        public IReadOnlyCollection<string> TypeNames => types;

        public bool HasType(string name) => types.Contains(name);
        public bool HasMethod(string type, string name) => methods.Contains(new(type, name));
        public bool HasField(string type, string name) => fields.ContainsKey(new(type, name));

        public IReadOnlyList<string> FieldsOfType(string type, string fieldType) =>
            fields.Where(entry => entry.Key.Type == type && entry.Value == fieldType).Select(entry => entry.Key.Name).ToArray();

        /// <summary>Methods whose IL calls, constructs or takes the address of a matching method.</summary>
        public IEnumerable<MethodName> Callers(Func<MethodName, bool> target) =>
            bodies.Where(body => body.Calls.Any(target)).Select(body => body.Method).Distinct();

        /// <summary>
        /// The calls in one method's IL, in IL order (resolved as
        /// <see cref="ReferenceCallers"/> resolves them); overloads are joined in
        /// declaration order. Empty when no such method has a body.
        /// </summary>
        public IReadOnlyList<MethodName> Sequence(MethodName method) =>
            referenceBodies.Where(body => body.Method == method).SelectMany(body => body.Calls).ToArray();

        /// <summary>Every method (resolved as <see cref="ReferenceCallers"/> resolves it) that a matching method's IL calls.</summary>
        public IEnumerable<MethodName> CalledBy(Func<MethodName, bool> caller) =>
            referenceBodies.Where(body => caller(body.Method)).SelectMany(body => body.Calls);

        /// <summary>
        /// As <see cref="Callers"/>, but a call into another assembly (a member
        /// reference whose parent is a type reference) is also resolved, by
        /// namespace and name.
        /// </summary>
        public IEnumerable<MethodName> ReferenceCallers(Func<MethodName, bool> target) =>
            referenceBodies.Where(body => body.Calls.Any(target)).Select(body => body.Method).Distinct();

        /// <summary>Methods whose IL loads exactly <paramref name="value"/> as a string literal (ldstr).</summary>
        public IEnumerable<MethodName> StringLoaders(string value) =>
            stringBodies.Where(body => body.Strings.Contains(value, StringComparer.Ordinal)).Select(body => body.Method).Distinct();

        private static MethodName[] Calls(MetadataReader reader, byte[] il, Func<MetadataReader, EntityHandle, MethodName?> resolve,
            List<string>? strings = null)
        {
            var calls = new List<MethodName>();
            var offset = 0;
            while (offset < il.Length)
            {
                short value = il[offset++];
                if (value == 0xFE)
                    value = unchecked((short)(0xFE00 | il[offset++]));
                var code = OpCodesByValue[value];
                switch (code.OperandType)
                {
                    case OperandType.InlineMethod:
                        var token = BitConverter.ToInt32(il, offset);
                        if (resolve(reader, MetadataTokens.EntityHandle(token)) is { } called)
                            calls.Add(called);
                        offset += 4;
                        break;
                    case OperandType.InlineString:
                        // The token's low 24 bits are the literal's offset in the user-string heap.
                        strings?.Add(reader.GetUserString(MetadataTokens.UserStringHandle(BitConverter.ToInt32(il, offset) & 0x00FFFFFF)));
                        offset += 4;
                        break;
                    case OperandType.InlineNone:
                        break;
                    case OperandType.ShortInlineBrTarget:
                    case OperandType.ShortInlineI:
                    case OperandType.ShortInlineVar:
                        offset += 1;
                        break;
                    case OperandType.InlineVar:
                        offset += 2;
                        break;
                    case OperandType.InlineI8:
                    case OperandType.InlineR:
                        offset += 8;
                        break;
                    case OperandType.InlineSwitch:
                        var count = BitConverter.ToInt32(il, offset);
                        offset += 4 + 4 * count;
                        break;
                    default:
                        offset += 4;
                        break;
                }
            }
            return calls.ToArray();
        }

        private static MethodName? Resolve(MetadataReader reader, EntityHandle handle)
        {
            switch (handle.Kind)
            {
                case HandleKind.MethodDefinition:
                    var method = reader.GetMethodDefinition((MethodDefinitionHandle)handle);
                    return new(TypeName(reader, method.GetDeclaringType()), reader.GetString(method.Name));
                case HandleKind.MethodSpecification:
                    return Resolve(reader, reader.GetMethodSpecification((MethodSpecificationHandle)handle).Method);
                case HandleKind.MemberReference:
                    var member = reader.GetMemberReference((MemberReferenceHandle)handle);
                    return member.Parent.Kind == HandleKind.TypeDefinition
                        ? new(TypeName(reader, (TypeDefinitionHandle)member.Parent), reader.GetString(member.Name))
                        : null;
                default:
                    return null;
            }
        }

        private static MethodName? ResolveWithReferences(MetadataReader reader, EntityHandle handle)
        {
            switch (handle.Kind)
            {
                case HandleKind.MethodSpecification:
                    return ResolveWithReferences(reader, reader.GetMethodSpecification((MethodSpecificationHandle)handle).Method);
                case HandleKind.MemberReference:
                    var member = reader.GetMemberReference((MemberReferenceHandle)handle);
                    return member.Parent.Kind == HandleKind.TypeReference
                        ? new(TypeName(reader, (TypeReferenceHandle)member.Parent), reader.GetString(member.Name))
                        : Resolve(reader, handle);
                default:
                    return Resolve(reader, handle);
            }
        }

        private static string TypeName(MetadataReader reader, TypeReferenceHandle handle)
        {
            var type = reader.GetTypeReference(handle);
            var name = reader.GetString(type.Name);
            return type.ResolutionScope.Kind == HandleKind.TypeReference
                ? TypeName(reader, (TypeReferenceHandle)type.ResolutionScope) + "+" + name
                : (type.Namespace.IsNil ? "" : reader.GetString(type.Namespace) + ".") + name;
        }

        private static string TypeName(MetadataReader reader, TypeDefinitionHandle handle)
        {
            var type = reader.GetTypeDefinition(handle);
            var name = reader.GetString(type.Name);
            var declaring = type.GetDeclaringType();
            return declaring.IsNil
                ? (type.Namespace.IsNil ? "" : reader.GetString(type.Namespace) + ".") + name
                : TypeName(reader, declaring) + "+" + name;
        }

        /// <summary>Type names from field signatures, without resolving any assembly.</summary>
        private sealed class TypeNameProvider : ISignatureTypeProvider<string, object?>
        {
            public string GetArrayType(string elementType, ArrayShape shape) => elementType + "[*]";
            public string GetByReferenceType(string elementType) => elementType + "&";
            public string GetFunctionPointerType(MethodSignature<string> signature) => "fnptr";
            public string GetGenericInstantiation(string genericType, System.Collections.Immutable.ImmutableArray<string> typeArguments) =>
                genericType + "<" + string.Join(",", typeArguments) + ">";
            public string GetGenericMethodParameter(object? genericContext, int index) => "!!" + index;
            public string GetGenericTypeParameter(object? genericContext, int index) => "!" + index;
            public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) => unmodifiedType;
            public string GetPinnedType(string elementType) => elementType;
            public string GetPointerType(string elementType) => elementType + "*";
            public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();
            public string GetSZArrayType(string elementType) => elementType + "[]";
            public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) =>
                TypeName(reader, handle);
            public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
            {
                var type = reader.GetTypeReference(handle);
                return reader.GetString(type.Namespace) + "." + reader.GetString(type.Name);
            }
            public string GetTypeFromSpecification(MetadataReader reader, object? genericContext, TypeSpecificationHandle handle,
                byte rawTypeKind) => "spec";
        }
    }
}
