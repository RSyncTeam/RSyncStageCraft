using FurnitureSource = RSyncStageCraft.Core.Protocol.FurnitureSource;
using RSyncStageCraft.Adapters;
using RSyncStageCraft.Core.Furniture;
using Lumina.Data.Parsing.Layer;

namespace RSyncStageCraft.Tests;

public sealed class FurnitureAdapterTests
{
    [Fact]
    public void RivieraChairAndLegacyBgEncodingsRemainEligible()
    {
        Assert.True(DalamudFurnitureAssets.CompatibleModel(new() { IsVisible = 1 }));
        Assert.True(DalamudFurnitureAssets.CompatibleModel(new() { IsVisible = 0 }));
        Assert.False(DalamudFurnitureAssets.CompatibleModel(new() { IsVisible = 2 }));
    }

    [Fact]
    public void AlternateOrIncompleteLayersAreNotMerged()
    {
        Assert.True(DalamudFurnitureAssets.StaticLayer(new()));
        Assert.False(DalamudFurnitureAssets.StaticLayer(new() { VersionMask = 1 }));
        Assert.False(DalamudFurnitureAssets.StaticLayer(new() { FestivalID = 1 }));
        Assert.False(DalamudFurnitureAssets.StaticLayer(new() { InstanceObjectCount = 1 }));
    }

    [Fact]
    public void NestedOverridesAndMotionAreNotStatic()
    {
        Assert.True(DalamudFurnitureAssets.StaticGroup(new()));
        Assert.False(DalamudFurnitureAssets.StaticGroup(new() { OverriddenMembersCount = 1 }));
        Assert.False(DalamudFurnitureAssets.StaticGroup(new() { RandomTimelineAutoPlay = 1 }));
        Assert.False(DalamudFurnitureAssets.StaticGroup(new() { BoundCLientPathInstanceId = 1 }));
    }

    [Fact]
    public void TrophyEnableMetadataDoesNotMakeAStaticLayerConditional()
    {
        Assert.True(DalamudFurnitureAssets.StaticLayer(new()
        {
            InstanceObjectCount = 1, InstanceObjects = [Entry(LayerEntryType.BG, 0)],
            ObSetEnableReferencedListCount = 1,
            OBSetEnableReferencedList = [new() { AssetType = LayerEntryType.BG, OBSetEnable = 0, OBSetEmissiveEnable = 1 }],
        }));
        Assert.False(DalamudFurnitureAssets.StaticLayer(new() { ObSetEnableReferencedListCount = 1 }));
    }

    [Fact]
    public void ParsedIdlePathIsNotMotionAndActualActionsStillBlock()
    {
        var child = new LayerCommon.SharedGroupInstanceObject
        {
            _MovePathSettings = 92,
            MovePathSettings = new() { Time = 30 },
        };
        Assert.True(DalamudFurnitureAssets.StaticGroup(child));
        child.MovePathSettings.AutoPlay = 1;
        Assert.False(DalamudFurnitureAssets.StaticGroup(child));
        child.MovePathSettings = new() { Mode = MovePathMode.SharedGroupAction };
        Assert.False(DalamudFurnitureAssets.StaticGroup(child));
    }

    [Fact]
    public void RangeAndAudioAreDistinctFromVisualOrUnknownEntries()
    {
        Assert.Equal(FurnitureLayoutInstanceKind.Helper, DalamudFurnitureAssets.KindOf(LayerEntryType.SphereCastRange));
        Assert.Equal(FurnitureLayoutInstanceKind.Sound, DalamudFurnitureAssets.KindOf(LayerEntryType.Sound));
        foreach (var type in new[] { LayerEntryType.VFX, LayerEntryType.LayLight, LayerEntryType.Timeline,
            LayerEntryType.SoundEnvSet, LayerEntryType.SharedGroup, LayerEntryType.BG, (LayerEntryType)255 })
            Assert.Equal(FurnitureLayoutInstanceKind.Other, DalamudFurnitureAssets.KindOf(type));
    }

    [Fact]
    public void ConditionalReferencesAndUnverifiedTimelinesRemainBlocked()
    {
        Assert.False(DalamudFurnitureAssets.StaticLayer(new()
        {
            ObSetEnableReferencedListCount = 1,
            OBSetEnableReferencedList = [new() { AssetType = LayerEntryType.BG, OBSetEnable = 1 }],
        }));
        Assert.False(DalamudFurnitureAssets.StaticGroup(new()
        {
            InitialDoorState = DoorState.Auto, InitialRotationState = RotationState.Rounding,
            RandomTimelineAutoPlay = 1, RandomTimelineLoopPlayback = 1,
            _MovePathSettings = 92, MovePathSettings = new() { Time = 30 },
        }));
        Assert.False(DalamudFurnitureAssets.StaticGroup(new()
        {
            MovePathSettings = new() { VerticalSwingRange = [0, 1] },
        }));
    }

    [Fact]
    public void UnknownMismatchedAndExcessReferencesStayBlocked()
    {
        Assert.False(DalamudFurnitureAssets.StaticLayer(new()
        {
            OBSetReferencedList = [new()],
        }));
        Assert.False(DalamudFurnitureAssets.StaticLayer(new()
        {
            ObSetEnableReferencedListCount = 1,
            OBSetEnableReferencedList = [new() { AssetType = LayerEntryType.VFX }],
        }));
        Assert.False(DalamudFurnitureAssets.StaticLayer(new()
        {
            ObSetEnableReferencedListCount = 513,
            OBSetEnableReferencedList = Enumerable.Repeat(new LayerCommon.OBSetEnableReferenced
                { AssetType = LayerEntryType.BG }, 513).ToArray(),
        }));
    }

    private sealed class SyntheticAssets(IReadOnlyList<FurnitureLayoutInstance> entries, string model)
        : IFurnitureAssetReader
    {
        public bool FileExists(string path) => path == model;
        public IReadOnlyList<FurnitureLayoutInstance> ReadLayout(string path) => entries;
    }

    [Fact]
    public void BackgroundRangeSoundAndMixedVisualsUseTheProductionConversion()
    {
        var row = new FurnitureCatalogRow(FurnitureSource.Indoor, 6513, 4, "Riviera Chair");
        var path = FurnitureModelPaths.MainModel(row.Source, row.ModelKey);
        var bg = new LayerCommon.InstanceObject
        {
            AssetType = LayerEntryType.BG,
            Object = new LayerCommon.BGInstanceObject { AssetPath = path, IsVisible = 0 },
        };
        bg.Transform.Scale.X = bg.Transform.Scale.Y = bg.Transform.Scale.Z = 1;
        var model = DalamudFurnitureAssets.ConvertEntry(bg);
        var range = DalamudFurnitureAssets.ConvertEntry(new() { AssetType = LayerEntryType.SphereCastRange });
        var audio = DalamudFurnitureAssets.ConvertEntry(new() { AssetType = LayerEntryType.Sound });
        var vfx = DalamudFurnitureAssets.ConvertEntry(new() { AssetType = LayerEntryType.VFX });
        FurnitureSupport Resolve(params FurnitureLayoutInstance[] entries) =>
            new FurnitureSupportResolver(new FurnitureCatalog([row]), new SyntheticAssets(entries, path)).Resolve(row.Identity);

        Assert.True(Resolve(model).IsSupported);
        Assert.False(Resolve(range).IsSupported);
        Assert.True(Resolve(model, range).IsSupported);
        Assert.False(Resolve(model, range).SoundUnavailable);
        Assert.True(Resolve(model, range, audio).SoundUnavailable);
        Assert.False(Resolve(model, audio, vfx).IsSupported);
    }

    private static LayerCommon.InstanceObject Entry(LayerEntryType type, uint id) =>
        new() { AssetType = type, InstanceId = id };

    private static LayerCommon.OBSetEnableReferenced Reference(LayerEntryType type, uint id,
        byte enabled = 0, byte emissive = 1) =>
        new() { AssetType = type, InstanceId = id, OBSetEnable = enabled, OBSetEmissiveEnable = emissive };

    private static bool Valid(LayerCommon.InstanceObject[] objects, params LayerCommon.OBSetEnableReferenced[] references) =>
        DalamudFurnitureAssets.StaticLayer(new()
        {
            InstanceObjectCount = objects.Length, InstanceObjects = objects,
            ObSetEnableReferencedListCount = references.Length, OBSetEnableReferencedList = references,
        });

    [Theory]
    [InlineData(23875, 725)]
    [InlineData(24490, 614)]
    [InlineData(39424, 279)]
    public void PreviouslySupportedMarkerReferencesResolveWithEveryModel(int itemId, int modelKey)
    {
        var chair = itemId == 39424;
        var row = new FurnitureCatalogRow(chair ? FurnitureSource.Outdoor : FurnitureSource.Indoor,
            (uint)itemId, (ushort)modelKey, "Synthetic furnishing");
        var model = FurnitureModelPaths.MainModel(row.Source, row.ModelKey);
        var marker = chair ? LayerEntryType.ChairMarker : LayerEntryType.TargetMarker;
        var markerId = chair ? 7u : 11u;
        uint[] ids = chair ? [1, 8, 9, 10, 11] : [1];
        var objects = ids.Select(id =>
        {
            var part = Entry(LayerEntryType.BG, id);
            part.Object = new LayerCommon.BGInstanceObject { AssetPath = model };
            part.Transform.Scale.X = part.Transform.Scale.Y = part.Transform.Scale.Z = 1;
            return part;
        }).Append(Entry(marker, markerId)).ToArray();
        var refs = new List<LayerCommon.OBSetEnableReferenced> { Reference(marker, markerId) };
        if (chair) refs.AddRange(ids.Select(id => Reference(LayerEntryType.BG, id)));
        Assert.True(Valid(objects, refs.ToArray()));
        var support = new FurnitureSupportResolver(new FurnitureCatalog([row]),
            new SyntheticAssets(objects.Select(DalamudFurnitureAssets.ConvertEntry).ToArray(), model)).Resolve(row.Identity);
        Assert.Equal(ids.Length == 1, support.IsSupported);
        Assert.Equal(ids.Length == 1 ? FurnitureSupportStatus.Supported : FurnitureSupportStatus.Multipart, support.Status);
        Assert.False(support.SoundUnavailable);
    }

    [Fact]
    public void VerifiedSoundAndRangeFlagsAreLocalToEachTarget()
    {
        var bg = Entry(LayerEntryType.BG, 7);
        var range = Entry(LayerEntryType.SphereCastRange, 7);
        var sound = Entry(LayerEntryType.Sound, 8);
        Assert.True(Valid([bg, range, sound], Reference(range.AssetType, 7), Reference(bg.AssetType, 7),
            Reference(sound.AssetType, 8, emissive: 0)));
        Assert.True(Valid([bg, sound], Reference(sound.AssetType, 8), Reference(bg.AssetType, 7, emissive: 0)));
        Assert.False(Valid([range], Reference(range.AssetType, 7, emissive: 0)));
        Assert.False(Valid([bg, sound], Reference(sound.AssetType, 8, enabled: 1)));
        Assert.False(Valid([bg, sound], Reference(sound.AssetType, 8, emissive: 2)));
    }

    [Theory]
    [InlineData(LayerEntryType.BG)]
    [InlineData(LayerEntryType.Sound)]
    [InlineData(LayerEntryType.TargetMarker)]
    [InlineData(LayerEntryType.ChairMarker)]
    [InlineData(LayerEntryType.SphereCastRange)]
    public void RequireOneMatchingTargetInThisLayer(LayerEntryType type)
    {
        var target = Entry(type, 11);
        var reference = Reference(type, 11);
        Assert.True(Valid([target], reference));
        Assert.False(Valid([], reference));
        Assert.False(Valid([Entry(type, 12)], reference));
        Assert.False(Valid([Entry(LayerEntryType.PositionMarker, 11)], reference));
        Assert.False(Valid([target, target], reference));
        Assert.False(Valid([target], reference, reference));
        if (type is not (LayerEntryType.BG or LayerEntryType.Sound))
            Assert.False(Valid([target], Reference(type, 11, emissive: 0)));
        Assert.False(Valid([target], Reference(type, 11, enabled: 1)));
        Assert.False(Valid([target], Reference(type, 11, emissive: 2)));
    }

    [Fact]
    public void MatchingUnsupportedTypesStillBlockTheLayer()
    {
        foreach (var type in new[] { LayerEntryType.LayLight, LayerEntryType.VFX, LayerEntryType.SharedGroup,
            LayerEntryType.SoundEnvSet, LayerEntryType.PositionMarker, LayerEntryType.Timeline, (LayerEntryType)255 })
            Assert.False(Valid([Entry(type, 7)], Reference(type, 7)));
    }

    [Fact]
    public void OnlyAutoplayLocalEffectsAndSimplePointLightsHaveAttachmentPlans()
    {
        var effect = new LayerCommon.VFXInstanceObject { IsAutoPlay = 1, AssetPath = "vfx/test/item.avfx" };
        var light = new LayerCommon.LightInstanceObject
        {
            LightType = LightType.Point, PointLightType = PointLightType.Sphere,
            RangeRate = 1, Attenuation = 8, DiffuseColorHDRI = new() { Red = 255, Intensity = 2 },
        };
        var fx = Entry(LayerEntryType.VFX, 11);
        fx.Object = effect;
        Assert.IsType<FurnitureVisual.Effect>(DalamudFurnitureAssets.ConvertEntry(fx).Visual);
        effect.IsAutoPlay = 0;
        fx.Object = effect;
        Assert.Equal(FurnitureLayoutInstanceKind.Other, DalamudFurnitureAssets.ConvertEntry(fx).Kind);
        var lamp = Entry(LayerEntryType.LayLight, 12);
        lamp.Object = light;
        var point = Assert.IsType<FurnitureVisual.Point>(DalamudFurnitureAssets.ConvertEntry(lamp).Visual);
        Assert.Equal(8, point.Attenuation);
        Assert.Equal(2, point.Intensity);
        light.CharacterShadowEnabled = 1;
        lamp.Object = light;
        Assert.Equal(FurnitureLayoutInstanceKind.Other, DalamudFurnitureAssets.ConvertEntry(lamp).Kind);
        light.CharacterShadowEnabled = 0;
        light.LightType = LightType.Spot;
        lamp.Object = light;
        Assert.Null(DalamudFurnitureAssets.ConvertEntry(lamp).Visual);
    }

    [Fact]
    public void ScannerRetainsOverlappingExclusionsWithoutRelaxingVisualAdmission()
    {
        var lamp = Entry(LayerEntryType.LayLight, 10);
        lamp.Object = new LayerCommon.LightInstanceObject
        {
            LightType = LightType.Point, PointLightType = PointLightType.Sphere,
            RangeRate = 2, BGShadowEnabled = 1, MergeGroupID = 1,
        };
        Assert.Equal(DalamudFurnitureAssets.Exclusion.Shadow | DalamudFurnitureAssets.Exclusion.RangeRate |
            DalamudFurnitureAssets.Exclusion.Merge, DalamudFurnitureAssets.VisualExclusions(lamp));
        Assert.Null(DalamudFurnitureAssets.ConvertEntry(lamp).Visual);
        var fx = Entry(LayerEntryType.VFX, 11);
        fx.Object = new LayerCommon.VFXInstanceObject { IsAutoPlay = 0, IsNoFarClip = 1 };
        Assert.Equal(DalamudFurnitureAssets.Exclusion.ConditionalPlayback | DalamudFurnitureAssets.Exclusion.Clipping,
            DalamudFurnitureAssets.VisualExclusions(fx));
        Assert.Null(DalamudFurnitureAssets.ConvertEntry(fx).Visual);
    }

    [Fact]
    public void NoNativeCallsAreAvailableForUnverifiedAttachments()
    {
        var backend = new FurnitureVisualBackend();
        FurnitureVisual[] plans =
        [
            new FurnitureVisual.Point(System.Numerics.Vector3.One, 1, 2, false),
            new FurnitureVisual.Effect("vfx/test.avfx", System.Numerics.Vector4.One, 0, 0, 0, 0, 0, 0),
        ];
        foreach (var visual in plans)
        {
            Assert.False(FurnitureVisualBackend.Verified.Allows(visual));
            Assert.Equal(nint.Zero, backend.Create(visual));
            Assert.False(backend.Apply(0, visual, default, default, default));
            Assert.Throws<InvalidOperationException>(() => backend.Show(0, visual));
            Assert.Throws<InvalidOperationException>(() => backend.Destroy(0, visual));
        }
    }
}
