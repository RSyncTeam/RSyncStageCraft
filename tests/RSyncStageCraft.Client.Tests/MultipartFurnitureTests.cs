using RSyncStageCraft.Core.Location;
using System.Numerics;
using RSyncStageCraft.Core.Connection;
using RSyncStageCraft.Core.Furniture;
using RSyncStageCraft.Core.Protocol;
using RSyncStageCraft.Core.Receiver;
using RSyncStageCraft.Core.Receiver.Ports;

namespace RSyncStageCraft.Tests;

public sealed class MultipartFurnitureTests
{
    [Fact]
    public void SingleOffsetModelAndHelperUseTheSamePivotAndScaleAsAGroup()
    {
        Layout(Side, FakeFurnitureAssets.Helper("ChairMarker"));
        var spawned = host.SpawnOwned(Request(state));
        Assert.True(spawned.Succeeded);
        var part = Assert.Single(backend.Live.Values);
        Near(new(12, 1, 4), part.Position);
        Near(new(.5f, 1, 2), part.Scale);
        var preview = host.BeginPreview(state);
        Assert.True(preview.Started);
        Assert.True(host.MovePreview(preview.Id, new(4, 5, 6), Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2)));
        Near(new(4, 5, 4), part.Position);
        Near(Vector3.UnitX, Vector3.Transform(Vector3.UnitY, part.Rotation));
        host.CancelPreview(preview.Id);
        Near(new(12, 1, 4), part.Position);
        Assert.True(host.ReleaseOwned(spawned.Value).Succeeded);
        Assert.Empty(backend.Live);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RepeatedModelsAreDeferredBeforePickerRenderAndWholeImport(bool nested)
    {
        var model = FakeFurnitureAssets.Model(Model);
        if (nested)
        {
            assets.Layouts[Child] = [model];
            Layout(Group(Child), Group(Child));
        }
        else Layout(model, model);
        var one = new FurnitureCatalogRow(Row.Source, 6001, 14, "One");
        assets.AddSingleModel(one);
        var resolver = new FurnitureSupportResolver(new FurnitureCatalog([Row, one]), assets);
        var favorites = new HashSet<string> { Row.Identity, one.Identity };
        using var picker = new FurnitureCatalogBrowser(resolver);
        picker.SetFilter("", FurnitureSourceFilter.All, favorites);
        while (picker.Remaining > 0) picker.Advance();
        Assert.Equal(one, Assert.Single(picker.Rows));
        Assert.False(picker.Select(Row));
        Assert.Contains(Row.Identity, favorites);
        Assert.Equal(2, resolver.Resolve(Row.Identity).Parts.Count);
        var renderer = new FakeFurnitureBackend();
        var remote = new FurnitureLocalObjectHost(resolver, renderer);
        Assert.Equal(ApplyPortStatus.PermanentFailure, remote.SpawnOwned(Request(state)).Status);
        Assert.Equal(ApplyPortStatus.PermanentFailure, remote.SpawnOwned(Request(state)).Status);
        Assert.Equal(0, renderer.Created);
        Assert.Equal(0, remote.OwnedCount);
        var original = state with { SceneId = LocationScenes.SceneFor(TestLocations.Default) };
        var other = original with { ObjectId = new(Guid.NewGuid()), FurnitureIdentity = one.Identity };
        var file = SharedLayout.Capture(TestLocations.Default, [other, original], LayoutScope.Location, new HashSet<RscObjectId>(), null)!;
        var bytes = file.Encode();
        var saved = SharedLayout.Decode(bytes);
        var operations = new SceneOperations(() => throw new InvalidOperationException("No status probe"),
            (_, _, _, _) => throw new InvalidOperationException("No partial submission"), resolver);
        foreach (var target in new Vector3?[] { null, new(30, 5, 10) })
        {
            var preview = saved.Place(TestLocations.Default, target, 0)!;
            Assert.Equal(2, preview.Objects.Count);
            Assert.True(resolver.CanCreate(preview.Objects[0]));
            Assert.False(resolver.CanImport(preview.Objects));
            Assert.Equal(ServerCommandStatus.Invalid, (await operations.ImportAsync(TestLocations.Default, preview, true)).Status);
        }
        Assert.False(operations.HasUncertainOperation);
        Assert.Equal(bytes, saved.Encode());
        Assert.True(remote.SpawnOwned(Request(other)).Succeeded);
        Assert.Single(renderer.Live);
    }

    private static readonly FurnitureCatalogRow Row = new(FurnitureSource.Indoor, 6000, 12, "Shelf", DyeCount: 1);
    private static readonly FurnitureLayoutInstance Audio = FakeFurnitureAssets.Helper("Sound") with
        { Kind = FurnitureLayoutInstanceKind.Sound };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SilentSupportPropagatesOnlyAfterEveryModelResolves(bool nested)
    {
        var model = FakeFurnitureAssets.Model(Model);
        if (nested)
        {
            assets.Layouts[Child] = [Side, Audio];
            Layout(model, Group(Child));
        }
        else Layout(model, Side, Audio, Audio);
        var resolver = new FurnitureSupportResolver(new FurnitureCatalog([Row]), assets);
        var support = resolver.Resolve(Row.Identity);
        Assert.False(support.IsSupported);
        Assert.Equal(FurnitureSupportStatus.Multipart, support.Status);
        Assert.True(support.SoundUnavailable);
        Assert.Same(support, resolver.Resolve(Row.Identity));
        Assert.Equal(2, support.Parts.Count);
        var spawn = host.SpawnOwned(Request(state));
        Assert.True(spawn.Succeeded);
        Assert.Equal(1, host.OwnedCount);
        Assert.Equal(2, backend.Live.Count);
        Assert.True(host.ReleaseOwned(spawn.Value).Succeeded);
        Assert.Empty(backend.Live);
    }

    [Theory]
    [InlineData("SoundOnly")]
    [InlineData("VFX")]
    [InlineData("LayLight")]
    [InlineData("Missing")]
    [InlineData("EmptyChild")]
    [InlineData("Entries")]
    public void SoundNeverMasksIncompleteVisualsOrBypassesLimits(string scenario)
    {
        var model = FakeFurnitureAssets.Model(Model);
        switch (scenario)
        {
            case "SoundOnly": Layout(Audio); break;
            case "Missing": Layout(model, Audio, Side); assets.Files.Remove(Panel); break;
            case "EmptyChild": assets.Layouts[Child] = [Audio]; Layout(model, Group(Child)); break;
            case "Entries": Layout([model, .. Enumerable.Repeat(Audio, 512)]); break;
            default: Layout(model, Audio, FakeFurnitureAssets.Other() with { Type = scenario }); break;
        }
        var support = new FurnitureSupportResolver(new FurnitureCatalog([Row]), assets).Resolve(Row.Identity);
        Assert.False(support.IsSupported);
        Assert.False(support.SoundUnavailable);
        Assert.False(host.SpawnOwned(Request(state)).Succeeded);
        Assert.Equal(0, backend.Created);
    }

    private static readonly string Child = FurnitureModelPaths.Layout(Row.Source, 13);
    private static FurnitureLayoutInstance Group(string path) =>
        FakeFurnitureAssets.Model(path) with { Kind = FurnitureLayoutInstanceKind.Group };

    [Fact]
    public void RepeatedNestedGroupsComposeAroundParentAndReleaseTogether()
    {
        assets.Layouts[Child] = [Side];
        var group = Group(Child) with { Scale = new(2, 2, 2), Rotation = new(0, MathF.PI / 2, 0) };
        Layout(group, group with { Translation = new(1, 0, 0) });
        var spawned = host.SpawnOwned(Request(state));
        Assert.True(spawned.Succeeded);
        Assert.Equal(1, host.OwnedCount);
        var parts = backend.Live.Values.OrderBy(p => p.Position.X).ToArray();
        Assert.Equal(2, parts.Length);
        Near(new(10, 1, 0), parts[0].Position);
        Near(new(11, 1, 0), parts[1].Position);
        Near(Vector3.UnitX, Vector3.Transform(Vector3.UnitY, parts[0].Rotation));
        Near(new(1, 2, 4), parts[0].Scale);
        Assert.True(host.ReleaseOwned(spawned.Value).Succeeded);
        Assert.Empty(backend.Live);
    }

    [Theory]
    [InlineData("cycle")]
    [InlineData("mixed")]
    [InlineData("traversal")]
    [InlineData("missing")]
    [InlineData("scale")]
    [InlineData("empty")]
    [InlineData("parts")]
    [InlineData("entries")]
    [InlineData("depth")]
    [InlineData("groups")]
    public void UnsafeNestedContentRejectsTheWholeFurnishing(string reason)
    {
        var group = Group(Child);
        assets.Layouts[Child] = [Side];
        switch (reason)
        {
            case "cycle": assets.Layouts[Child] = [Group(FurnitureModelPaths.Layout(Row.Source, Row.ModelKey))]; break;
            case "mixed": assets.Layouts[Child] = [Side, FakeFurnitureAssets.Other()]; break;
            case "traversal": group = Group("bgcommon/hou/../invalid.sgb"); break;
            case "missing": assets.Layouts.Remove(Child); break;
            case "scale": group = group with { Scale = new(1, 2, 1) }; break;
            case "empty": assets.Layouts[Child] = []; break;
            case "parts": assets.Layouts[Child] = Enumerable.Repeat(Side, 64).ToArray(); break;
            case "entries": assets.Layouts[Child] = [.. Enumerable.Repeat(FakeFurnitureAssets.Helper("ChairMarker"), 512), Side]; break;
            case "depth":
                for (ushort key = 13; key < 22; key++)
                    assets.Layouts[FurnitureModelPaths.Layout(Row.Source, key)] =
                        [Group(FurnitureModelPaths.Layout(Row.Source, (ushort)(key + 1)))];
                assets.Layouts[FurnitureModelPaths.Layout(Row.Source, 22)] = [Side];
                break;
            case "groups": assets.Layouts[Child] = Enumerable.Repeat(Group(FurnitureModelPaths.Layout(Row.Source, 14)), 32).ToArray();
                assets.Layouts[FurnitureModelPaths.Layout(Row.Source, 14)] = [Side]; break;
        }
        Layout(FakeFurnitureAssets.Model(Model), group);
        Assert.False(host.SpawnOwned(Request(state)).Succeeded);
        Assert.Equal(0, backend.Created);
        Assert.Empty(backend.Live);
        if (reason == "cycle") Assert.Equal(2, assets.LayoutReads);
        if (reason == "traversal") Assert.Equal(1, assets.LayoutReads);
    }

    private static readonly string Model = FurnitureModelPaths.MainModel(Row.Source, Row.ModelKey);
    private static readonly string Panel = FurnitureModelPaths.MainModel(Row.Source, 13);
    private static readonly FurnitureLayoutInstance Side = FakeFurnitureAssets.Model(Panel, new(2, 0, 0)) with
    {
        Rotation = new(MathF.PI / 2, 0, 0),
        Scale = new(0.5f, 1, 2),
    };

    private readonly FakeFurnitureAssets assets = new();
    private readonly GroupSimulator backend = new();
    private readonly FurnitureLocalObjectHost host;
    private readonly FurnitureState state = new(new(Guid.NewGuid()), new(1), new("a"), TestLocations.SharedScene,
        Row.Identity, new(10, 1, 4), new(0, 0, 0, 1)) { Location = TestLocations.Default };

    public MultipartFurnitureTests()
    {
        assets.Files.UnionWith([Model, Panel]);
        Layout(FakeFurnitureAssets.Model(Model), FakeFurnitureAssets.Helper("ChairMarker"), Side);
        host = new(new FurnitureSupportResolver(new FurnitureCatalog([Row]), assets), backend,
            new FurnitureStainPalette([new FurnitureStainEntry(5, "Pink", 0xE6C6B9, new(1, 2, 3, 255))]));
    }

    private void Layout(params FurnitureLayoutInstance[] layout) =>
        assets.Layouts[FurnitureModelPaths.Layout(Row.Source, Row.ModelKey)] = layout;

    private LocalObjectSpawnRequest Request(FurnitureState item) =>
        new(new LocalObjectApplyToken(new(1, 1, 1), item.ObjectId, new(1)),
            LocalObjectSpawnIdentity.FromState(item), 1, item);

    private static void Near(Vector3 expected, Vector3 actual) =>
        Assert.InRange(Vector3.Distance(expected, actual), 0, 0.0001f);

    [Fact]
    public void OnePivotMovesAndRotatesBothModelsAndCancelRestoresBoth()
    {
        var spawned = host.SpawnOwned(Request(state));
        Assert.True(spawned.Succeeded);
        Assert.Equal(1, host.OwnedCount);
        Assert.Equal(2, backend.Live.Count);
        var center = Assert.Single(backend.Live.Values, item => item.ModelPath == Model);
        var side = Assert.Single(backend.Live.Values, item => item.ModelPath == Panel);
        Near(new(12, 1, 4), side.Position);
        Near(new(0.5f, 1, 2), side.Scale);
        var drag = host.BeginPreview(state);
        Assert.True(drag.Started);
        var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2);
        for (var i = 0; i < 10; i++)
            Assert.True(host.MovePreview(drag.Id, new(4, 5, 6), turn));
        Near(new(4, 5, 6), center.Position);
        Near(new(4, 5, 4), side.Position);
        Near(Vector3.UnitX, Vector3.Transform(Vector3.UnitY, side.Rotation));
        Near(Vector3.UnitY, Vector3.Transform(Vector3.UnitY, center.Rotation));
        var edit = host.EndPreview(drag.Id);
        Assert.True(edit.Changed);
        Assert.Equal(state, edit.Basis);
        Near(center.Position, edit.Position);
        host.CancelPreview(drag.Id);
        Near(new(10, 1, 4), center.Position);
        Near(new(12, 1, 4), side.Position);
        Near(Vector3.UnitZ, Vector3.Transform(Vector3.UnitY, side.Rotation));
        Assert.Equal(2, backend.Created);
    }

    [Fact]
    public void RemoteUpdateSupersedesDragAndAnOldDeleteCannotTouchTheReplacement()
    {
        var handle = host.SpawnOwned(Request(state)).Value;
        var drag = host.BeginPreview(state);
        Assert.True(host.MovePreview(drag.Id, Vector3.Zero, Quaternion.Identity));
        var moved = state with { Revision = new(2), Position = new(5, 4, 3), Rotation = new(0, 1, 0, 0) };
        Assert.True(host.ApplyOwned(handle, moved).Succeeded);
        Assert.Equal(FurniturePreviewStatus.Superseded, host.PreviewStatus(drag.Id));
        host.CancelPreview(drag.Id);
        Assert.Contains(backend.Live.Values, item => item.Position == new Vector3(5, 4, 3));
        Assert.Contains(backend.Live.Values, item => item.Position == new Vector3(3, 4, 3));
        var active = host.BeginPreview(moved);
        Assert.True(active.Started);
        Assert.True(host.ReleaseOwned(handle).Succeeded);
        Assert.Empty(backend.Live);
        Assert.Equal(2, backend.Destroyed.Count);
        Assert.True(host.SpawnOwned(Request(moved)).Succeeded);
        Assert.False(host.MovePreview(active.Id, Vector3.One, Quaternion.Identity));
        Assert.True(host.ReleaseOwned(handle).Succeeded);
        Assert.Equal(2, backend.Live.Count);
        Assert.Equal(1, host.Shutdown());
        Assert.Empty(backend.Live);
    }

    [Fact]
    public void RepeatedModelPathsAreSeparatePartsEvenWhileLoading()
    {
        Layout(FakeFurnitureAssets.Model(Model), FakeFurnitureAssets.Model(Model, new(0, 2, 0)));
        backend.ChecksUntilLoaded = 1;
        var spawn = host.SpawnOwned(Request(state));
        Assert.Equal(ApplyPortStatus.AwaitingPayload, spawn.Status);
        Assert.Equal(2, backend.Live.Count);
        Assert.All(backend.Live.Values, part => Assert.False(part.Shown));
        Assert.Equal(1, host.DestroyAll());
        Assert.Empty(backend.Live);
        Assert.False(host.ApplyOwned(spawn.Value, state).Succeeded);
    }

    [Fact]
    public void NothingIsShownUntilTheLastModelAndDyeAreReady()
    {
        var dyed = state with { Stain = 5 };
        backend.ChecksUntilLoaded = 1;
        backend.StainChecksUntilReady = 1;
        var spawn = host.SpawnOwned(Request(dyed));
        var side = Assert.Single(backend.Live.Values, item => item.ModelPath == Panel);
        side.ChecksLeft = 1;
        for (var i = 0; i < 2; i++)
        {
            Assert.Equal(ApplyPortStatus.AwaitingPayload, host.ApplyOwned(spawn.Value, dyed).Status);
            Assert.False(host.IsDrawn(state.ObjectId));
            Assert.Equal(0, backend.Shows);
        }
        Assert.True(host.ApplyOwned(spawn.Value, dyed).Succeeded);
        Assert.True(host.IsDrawn(state.ObjectId));
        Assert.All(backend.Live.Values, item => Assert.True(item.Shown && item.Stain is not null));
        Assert.True(host.ApplyOwned(spawn.Value, dyed).Succeeded);
        Assert.Equal(2, backend.Shows);
        Assert.Equal(4, backend.StainCalls.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FailedSecondCreationFreesTheFirstPart(bool throws)
    {
        if (throws)
        {
            backend.ThrowCreateAt = 2;
            Assert.Throws<InvalidOperationException>(() => host.SpawnOwned(Request(state)));
        }
        else
        {
            backend.FailCreateAt = 2;
            Assert.Equal(ApplyPortStatus.TransientFailure, host.SpawnOwned(Request(state)).Status);
        }
        Assert.Single(backend.Destroyed);
        Assert.Empty(backend.Live);
        Assert.Equal(0, host.OwnedCount);
    }

    [Fact]
    public void PreviewFaultRetiresOnlyItsOwnGroup()
    {
        var receipt = host.SpawnOwned(Request(state)).Value;
        var other = host.SpawnOwned(Request(state with { ObjectId = new(Guid.NewGuid()) })).Value;
        var retired = 0;
        host.InstanceRetired += () => retired++;
        var drag = host.BeginPreview(state);
        backend.ThrowTransformAt = backend.TransformWrites + 2;
        Assert.False(host.MovePreview(drag.Id, Vector3.One, Quaternion.Identity));
        Assert.Equal(1, retired);
        Assert.Equal(FurniturePreviewStatus.Faulted, host.PreviewStatus(drag.Id));
        Assert.True(host.ReleaseOwned(receipt).Succeeded);
        Assert.Equal(2, backend.Live.Count);
        Assert.True(host.IsDrawn(other.ObjectId));
        backend.ThrowDestroyAt = 3;
        Assert.True(host.ReleaseOwned(other).Succeeded);
        Assert.Empty(backend.Live);
        Assert.Equal(4, backend.Destroyed.Count);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("invalid")]
    [InlineData("effect")]
    [InlineData("oversized")]
    [InlineData("unsafePath")]
    [InlineData("scale")]
    [InlineData("badSingle")]
    public void InvalidPartRejectsTheWholeLayoutBeforeAllocation(string problem)
    {
        switch (problem)
        {
            case "missing": assets.Files.Remove(Panel); break;
            case "invalid": Layout(Side, Side with { Rotation = new(float.NaN, 0, 0) }); break;
            case "effect": Layout(Side, Side, FakeFurnitureAssets.Other()); break;
            case "oversized": Layout(Enumerable.Repeat(Side, FurnitureSupportResolver.MaximumModelParts + 1).ToArray()); break;
            case "unsafePath":
                const string path = "bgcommon/hou/../outside.mdl";
                assets.Files.Add(path);
                Layout(Side, Side with { AssetPath = path });
                break;
            case "badSingle": Layout(Side with { Translation = new(float.NaN, 0, 0) }); break;
            case "scale": Layout(Side, Side with { Scale = new(1, 0, 1) }); break;
        }
        Assert.Equal(ApplyPortStatus.PermanentFailure, host.SpawnOwned(Request(state)).Status);
        Assert.Equal(0, backend.Created);
        Assert.Single(host.Unsupported);
    }
    private const string EffectPath = "vfx/test/synthetic.avfx";
    private static readonly FurnitureVisual.Effect Fx = new(EffectPath, Vector4.One, 0, 0, 0, 0, 0, 0);
    private static readonly FurnitureVisual.Point Bulb = new(Vector3.One, 1, 8, true);
    private static FurnitureLayoutInstance Attach(FurnitureVisual visual) =>
        FakeFurnitureAssets.Helper("visual") with { Kind = FurnitureLayoutInstanceKind.Visual,
            Translation = new(2, 0, 0), Visual = visual };

    private sealed class Visuals : IFurnitureVisualBackend
    {
        internal readonly Dictionary<nint, Vector3> Positions = [];
        internal int Created, Shown, Destroyed, FailAt;
        internal bool Ready = true;
        internal bool Fault, FailShow, ThrowCreate, ThrowDestroy;
        public nint Create(FurnitureVisual visual)
        {
            if (Created + 1 == FailAt) return 0;
            Positions.Add(++Created, default);
            if (ThrowCreate && Created == 2) throw new InvalidOperationException();
            return Created;
        }
        public bool Apply(nint instance, FurnitureVisual visual, Vector3 point, Quaternion rotation, Vector3 scale)
        {
            if (Fault) throw new InvalidOperationException();
            Assert.True(Positions.ContainsKey(instance));
            Positions[instance] = point;
            return Ready;
        }
        public void Show(nint instance, FurnitureVisual visual)
        {
            if (++Shown == 2 && FailShow) throw new InvalidOperationException();
        }
        public void Destroy(nint instance, FurnitureVisual visual)
        {
            if (ThrowDestroy && instance == 1) throw new InvalidOperationException();
            Assert.True(Positions.Remove(instance));
            Destroyed++;
        }
    }

    private FurnitureLocalObjectHost WithVisuals(Visuals visuals)
    {
        assets.Files.Add(EffectPath);
        return new(new FurnitureSupportResolver(new FurnitureCatalog([Row]), assets, new(true, true, path => path == EffectPath, true)), backend,
            FurnitureStainPalette.Empty, visuals);
    }

    [Fact]
    public void EmbeddedComponentsMoveWaitAndReleaseWithTheirSingleOwner()
    {
        Layout(FakeFurnitureAssets.Model(Model), Attach(Fx), Attach(Bulb), Audio);
        var visuals = new Visuals { Ready = false };
        var local = WithVisuals(visuals);
        var result = local.SpawnOwned(Request(state));
        Assert.Equal(ApplyPortStatus.AwaitingPayload, result.Status);
        Assert.Equal(0, visuals.Shown);
        Assert.Equal(0, backend.Shows);
        visuals.Ready = true;
        Assert.True(local.ApplyOwned(result.Value, state).Succeeded);
        Assert.Equal(2, visuals.Shown);
        Assert.Equal(1, backend.Shows);
        var drag = local.BeginPreview(state);
        Assert.True(local.MovePreview(drag.Id, new(4, 5, 6), Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2)));
        Assert.All(visuals.Positions.Values, position => Near(new(4, 5, 4), position));
        local.CancelPreview(drag.Id);
        Assert.All(visuals.Positions.Values, position => Near(new(12, 1, 4), position));
        Assert.True(local.ReleaseOwned(result.Value).Succeeded);
        Assert.True(local.ReleaseOwned(result.Value).Succeeded);
        Assert.Equal(2, visuals.Destroyed);
        Assert.Empty(backend.Live);
        Assert.False(local.ApplyOwned(result.Value, state).Succeeded);
    }

    [Theory]
    [InlineData("model")]
    [InlineData("second")]
    [InlineData("preview")]
    [InlineData("loading")]
    public void AttachmentFailureOrTeardownRetiresTheWholeItem(string mode)
    {
        Layout(FakeFurnitureAssets.Model(Model), Attach(Bulb), Attach(Fx));
        var visuals = new Visuals { Ready = mode != "loading", FailAt = mode == "second" ? 2 : 0 };
        backend.FailCreate = mode == "model";
        var local = WithVisuals(visuals);
        var result = local.SpawnOwned(Request(state));
        if (mode == "preview")
        {
            Assert.True(result.Succeeded);
            var drag = local.BeginPreview(state);
            visuals.Fault = true;
            Assert.False(local.MovePreview(drag.Id, Vector3.Zero, Quaternion.Identity));
        }
        else if (mode == "loading") Assert.Equal(1, local.Shutdown());
        else Assert.Equal(ApplyPortStatus.TransientFailure, result.Status);
        Assert.Equal(0, local.OwnedCount);
        Assert.Equal(visuals.Created, visuals.Destroyed);
        Assert.Empty(visuals.Positions);
        Assert.Empty(backend.Live);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UncertainNativeOwnershipPermanentlyChargesOneSlot(bool duringCreation)
    {
        Layout(FakeFurnitureAssets.Model(Model), Attach(Fx), Attach(Bulb));
        var visuals = new Visuals { ThrowCreate = duringCreation, ThrowDestroy = !duringCreation };
        var local = WithVisuals(visuals);
        if (duringCreation)
            Assert.Throws<InvalidOperationException>(() => local.SpawnOwned(Request(state)));
        else
        {
            var first = local.SpawnOwned(Request(state));
            Assert.True(first.Succeeded);
            Assert.NotNull(local.ReleaseOwned(first.Value).Error);
            Assert.Null(local.ReleaseOwned(first.Value).Error);
        }
        local.DestroyAll();
        Assert.Equal(1, local.QuarantinedAttachments);
        Assert.Single(visuals.Positions);
        Assert.Equal(1, visuals.Destroyed);
        for (var i = 0; i < 31; i++)
            Assert.True(local.SpawnOwned(Request(state with { ObjectId = new(Guid.NewGuid()) })).Succeeded);
        Assert.Equal(63, visuals.Positions.Count);
        Assert.Equal(ApplyPortStatus.TransientFailure,
            local.SpawnOwned(Request(state with { ObjectId = new(Guid.NewGuid()) })).Status);
        local.Shutdown();
        Assert.Single(visuals.Positions);
    }

    [Fact]
    public void LocalVisualBudgetRecoversAfterDeletion()
    {
        Layout(FakeFurnitureAssets.Model(Model), Attach(Fx), Attach(Fx), Attach(Bulb), Attach(Bulb));
        var visuals = new Visuals();
        var local = WithVisuals(visuals);
        var first = local.SpawnOwned(Request(state));
        Assert.True(first.Succeeded);
        for (var i = 1; i < 16; i++)
            Assert.True(local.SpawnOwned(Request(state with { ObjectId = new(Guid.NewGuid()) })).Succeeded);
        Assert.Equal(64, visuals.Positions.Count);
        var pending = state with { ObjectId = new(Guid.NewGuid()) };
        Assert.Equal(ApplyPortStatus.TransientFailure, local.SpawnOwned(Request(pending)).Status);
        Assert.Equal(LocalObjectReportKind.Failed, Assert.Single(local.Unsupported).Kind);
        Assert.True(local.ReleaseOwned(first.Value).Succeeded);
        Assert.True(local.SpawnOwned(Request(pending)).Succeeded);
        Assert.Empty(local.Unsupported);
        Assert.Equal(16, local.Shutdown());
        Assert.Empty(visuals.Positions);
    }

    [Theory]
    [InlineData("vfx/../bad.avfx")]
    [InlineData("vfx/test/missing.avfx")]
    [InlineData("chara/test.avfx")]
    [InlineData("vfx/test/bad.mdl")]
    public void InvalidAttachmentPathsNeverPartiallySpawn(string path)
    {
        if (!path.Contains("missing")) assets.Files.Add(path);
        Layout(FakeFurnitureAssets.Model(Model), Attach(Fx with { Path = path }));
        var visuals = new Visuals();
        Assert.False(WithVisuals(visuals).SpawnOwned(Request(state)).Succeeded);
        Assert.Equal(0, visuals.Created);
        Assert.Equal(0, backend.Created);
    }
    [Fact]
    public void FailureShowingSecondComponentReturnsExactReleasableReceipt()
    {
        Layout(FakeFurnitureAssets.Model(Model), Attach(Fx), Attach(Bulb));
        var visuals = new Visuals { FailShow = true };
        var local = WithVisuals(visuals);
        var result = local.SpawnOwned(Request(state));
        Assert.Equal(ApplyPortStatus.TransientFailure, result.Status);
        Assert.Equal(LocalObjectReportKind.Failed, Assert.Single(local.Unsupported).Kind);
        Assert.True(local.ReleaseOwned(result.Value).Succeeded);
        Assert.Empty(visuals.Positions);
        Assert.Empty(backend.Live);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RuntimeSupportRequiresIndependentAudioOrLightProof(bool effect)
    {
        Layout(FakeFurnitureAssets.Model(Model), Attach(effect ? Fx : Bulb));
        assets.Files.Add(EffectPath);
        var catalog = new FurnitureCatalog([Row]);
        var caps = new VisualCapabilities(true, true, path => path == "vfx/different.avfx");
        var support = new FurnitureSupportResolver(catalog, assets, caps).Resolve(Row.Identity);
        Assert.Equal(FurnitureSupportStatus.RuntimeUnavailable, support.Status);
        Assert.True(support.IsPathEligible);
        Assert.False(support.SoundUnavailable);
        Assert.False(support.IsSupported);
    }

    [Fact]
    public void OfflineAssetEligibilityCannotOverrideRuntimeOrPickerGates()
    {
        Layout(FakeFurnitureAssets.Model(Model), Attach(Fx), Attach(Bulb), Audio);
        assets.Files.Add(EffectPath);
        foreach (var caps in new[] { new VisualCapabilities(true, false), new(false, true), default })
        {
            var resolver = new FurnitureSupportResolver(new FurnitureCatalog([Row]), assets, caps);
            var result = resolver.Resolve(Row.Identity);
            Assert.True(result.IsPathEligible);
            Assert.False(result.IsSupported);
            Assert.False(result.SoundUnavailable);
            Assert.Equal(1, result.EmbeddedLights);
            Assert.Equal(1, result.EmbeddedEffects);
            var browser = new FurnitureCatalogBrowser(resolver);
            browser.Advance();
            Assert.Empty(browser.Rows);
            Assert.False(browser.Select(Row));
        }
        Assert.False(host.SpawnOwned(Request(state)).Succeeded);
        Assert.Equal(0, backend.Created);
    }

    [Fact]
    public void TooManyAttachmentsOrOutOfBoundsLightRejectTheWholePlan()
    {
        foreach (var invalid in new[] { Bulb with { Attenuation = 65 }, Bulb with { Intensity = float.NaN } })
        {
            Layout(FakeFurnitureAssets.Model(Model), Attach(invalid));
            Assert.False(WithVisuals(new()).SpawnOwned(Request(state)).Succeeded);
        }
        Layout(FakeFurnitureAssets.Model(Model), Attach(Fx), Attach(Fx), Attach(Fx), Attach(Fx), Attach(Fx));
        Assert.False(WithVisuals(new()).SpawnOwned(Request(state)).Succeeded);
        Assert.Equal(0, backend.Created);
    }
}
