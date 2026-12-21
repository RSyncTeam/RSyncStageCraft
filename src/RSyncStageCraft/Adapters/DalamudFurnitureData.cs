using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine.Group;
using Lumina.Data.Files;
using Lumina.Data.Parsing.Layer;
using Lumina.Excel.Sheets;
using RSyncStageCraft.Core.Furniture;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Adapters;

/// <summary>
/// Reads the housing catalogue and item layouts from the game's own files on
/// disk (IDataManager). Read-only and local: nothing here touches the network.
/// The catalogue mapping (item row ID plus indoor/outdoor to model key) follows
/// Izzy's Furniture.
/// </summary>
internal static class DalamudFurnitureData
{
    internal static FurnitureCatalog LoadCatalog(IDataManager data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var rows = new List<FurnitureCatalogRow>(4096);
        foreach (var row in data.GetExcelSheet<HousingFurniture>())
        {
            if (row.RowId == 0 || row.ModelKey == 0 || !row.Item.TryGetValue(out var item) || item.RowId == 0)
                continue;
            var name = item.Name.ExtractText();
            if (!string.IsNullOrWhiteSpace(name))
                rows.Add(new FurnitureCatalogRow(FurnitureSource.Indoor, item.RowId, row.ModelKey, name, item.Icon, item.DyeCount));
        }
        foreach (var row in data.GetExcelSheet<HousingYardObject>())
        {
            if (row.RowId == 0 || row.ModelKey == 0 || !row.Item.TryGetValue(out var item) || item.RowId == 0)
                continue;
            var name = item.Name.ExtractText();
            if (!string.IsNullOrWhiteSpace(name))
                rows.Add(new FurnitureCatalogRow(FurnitureSource.Outdoor, item.RowId, row.ModelKey, name, item.Icon, item.DyeCount));
        }
        return new FurnitureCatalog(rows);
    }

    /// <summary>
    /// The housing stains this client can draw: the <c>Stain</c> sheet
    /// filtered by the rules in <see cref="FurnitureStainPalette.Build"/>,
    /// with each colour from the game's own object-stain table (ClientStructs'
    /// <c>SharedGroupLayoutInstance.GetObjectStainColorByIndex</c>; no hooks
    /// and no RSC-owned signature). Sheet name and colour are for display.
    /// </summary>
    internal static unsafe FurnitureStainPalette LoadStains(IDataManager data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var sheet = new List<FurnitureStainSheetRow>(256);
        foreach (var row in data.GetExcelSheet<Stain>())
        {
            sheet.Add(new FurnitureStainSheetRow(
                row.RowId,
                row.Name.ExtractText(),
                row.Color,
                row.IsHousingApplicable,
                row.Shade * 1000 + row.SubOrder));
        }
        return FurnitureStainPalette.Build(
            sheet,
            SharedGroupLayoutInstance.ObjectStainCount,
            id =>
            {
                var color = SharedGroupLayoutInstance.GetObjectStainColorByIndex(id);
                return color == null ? null : new FurnitureStainColor(color->R, color->G, color->B, color->A);
            });
    }
}

/// <summary>Local game files for furniture: existence checks and item layouts (.sgb).</summary>
internal sealed class DalamudFurnitureAssets(IDataManager data) : IFurnitureAssetReader
{
    public bool FileExists(string gamePath)
    {
        try
        {
            return data.FileExists(gamePath);
        }
        catch (Exception)
        {
            return false;
        }
    }

    public IReadOnlyList<FurnitureLayoutInstance>? ReadLayout(string gamePath)
    {
        SgbFile? file;
        try
        {
            file = data.GetFile<SgbFile>(gamePath);
        }
        catch (Exception)
        {
            return null;
        }
        if (file?.LayerGroups is not { } groups)
            return null;

        var instances = new List<FurnitureLayoutInstance>();
        var remainingReferences = FurnitureSupportResolver.MaximumLayoutEntries;
        foreach (var group in groups)
        {
            foreach (var layer in group.Layers ?? [])
            {
                if (layer.ObSetEnableReferencedListCount > remainingReferences || !StaticLayer(layer)) return null;
                remainingReferences -= layer.ObSetEnableReferencedListCount;
                foreach (var instance in layer.InstanceObjects ?? [])
                {
                    if (instances.Count >= FurnitureSupportResolver.MaximumLayoutEntries) return null;
                    instances.Add(ConvertEntry(instance));
                }
            }
        }
        return instances;
    }

    internal static FurnitureLayoutInstance ConvertEntry(LayerCommon.InstanceObject instance)
    {
        var transform = instance.Transform;
        var (kind, path) = (instance.AssetType, instance.Object) switch
        {
            (LayerEntryType.BG, LayerCommon.BGInstanceObject bg) when CompatibleModel(bg) =>
                (FurnitureLayoutInstanceKind.Model, bg.AssetPath),
            (LayerEntryType.SharedGroup, LayerCommon.SharedGroupInstanceObject child) when StaticGroup(child) =>
                (FurnitureLayoutInstanceKind.Group, child.AssetPath),
            _ => (KindOf(instance.AssetType), null),
        };
        var visual = Embedded(instance);
        return new(visual == null ? kind : FurnitureLayoutInstanceKind.Visual, path,
            new(transform.Translation.X, transform.Translation.Y, transform.Translation.Z),
            new(transform.Rotation.X, transform.Rotation.Y, transform.Rotation.Z),
            new(transform.Scale.X, transform.Scale.Y, transform.Scale.Z),
            instance.AssetType.ToString()) { Visual = visual };
    }

    // The offline scanner uses these same predicates to distinguish overlapping exclusions.
    // No flag changes runtime capabilities or permits a partially rendered item.
    [Flags]
    internal enum Exclusion
    {
        None = 0, MissingPayload = 1, ConditionalPlayback = 2, Clipping = 4,
        Shape = 8, Projection = 16, Shadow = 32, Specular = 64, Merge = 128, RangeRate = 256,
    }

    internal static Exclusion VisualExclusions(LayerCommon.InstanceObject instance)
    {
        var reasons = Exclusion.None;
        if (instance.AssetType == LayerEntryType.VFX)
        {
            if (instance.Object is not LayerCommon.VFXInstanceObject fx) return Exclusion.MissingPayload;
            if (fx.IsAutoPlay != 1) reasons |= Exclusion.ConditionalPlayback;
            if (fx.IsNoFarClip != 0) reasons |= Exclusion.Clipping;
        }
        if (instance.AssetType == LayerEntryType.LayLight)
        {
            if (instance.Object is not LayerCommon.LightInstanceObject light) return Exclusion.MissingPayload;
            if (light.LightType != LightType.Point || light.PointLightType != PointLightType.Sphere)
                reasons |= Exclusion.Shape;
            if (!string.IsNullOrEmpty(light.TexturePath) || light.FollowsDirectionalLight != 0)
                reasons |= Exclusion.Projection;
            if (light.BGShadowEnabled != 0 || light.CharacterShadowEnabled != 0) reasons |= Exclusion.Shadow;
            if (light.SpecularEnabled > 1) reasons |= Exclusion.Specular;
            if (light.MergeGroupID != 0) reasons |= Exclusion.Merge;
            if (light.RangeRate != 1) reasons |= Exclusion.RangeRate;
        }
        return reasons;
    }

    private static FurnitureVisual? Embedded(LayerCommon.InstanceObject instance)
    {
        if (VisualExclusions(instance) != Exclusion.None) return null;
        if (instance.AssetType == LayerEntryType.VFX && instance.Object is LayerCommon.VFXInstanceObject fx)
        {
            var c = fx.Color;
            return new FurnitureVisual.Effect(fx.AssetPath, new(c.Red / 255f, c.Green / 255f,
                c.Blue / 255f, c.Alpha / 255f), fx.SoftParticleFadeRange, fx.FadeNearStart,
                fx.FadeNearEnd, fx.FadeFarStart, fx.FadeFarEnd, fx.ZCorrect);
        }
        if (instance.AssetType != LayerEntryType.LayLight || instance.Object is not LayerCommon.LightInstanceObject light)
            return null;
        var color = light.DiffuseColorHDRI;
        return new FurnitureVisual.Point(new(color.Red / 255f, color.Green / 255f, color.Blue / 255f),
            color.Intensity, light.Attenuation, light.SpecularEnabled == 1);
    }

    // The pinned reader reports zero even on the single BG of Riviera Chair.
    // Neither known encoding alone establishes hidden geometry.
    internal static bool CompatibleModel(LayerCommon.BGInstanceObject model) => model.IsVisible is 0 or 1;

    internal static bool StaticLayer(LayerCommon.Layer layer) =>
        layer.VersionMask is 0 or ushort.MaxValue && layer.FestivalID == 0 && layer.FestivalPhaseID == 0 &&
        layer.IsTemporary == 0 && layer.LayerSetReferences is not { Length: > 0 } &&
        layer.ObSetReferencedListCount == 0 && layer.OBSetReferencedList is not { Length: > 0 } &&
        layer.ObSetEnableReferencedListCount <= FurnitureSupportResolver.MaximumLayoutEntries &&
        layer.ObSetEnableReferencedListCount == (layer.OBSetEnableReferencedList?.Length ?? 0) &&
        layer.InstanceObjectCount <= FurnitureSupportResolver.MaximumLayoutEntries &&
        layer.InstanceObjectCount == (layer.InstanceObjects?.Length ?? 0) &&
        ReferencesMatch(layer);

    private static bool ReferencesMatch(LayerCommon.Layer layer)
    {
        if (layer.OBSetEnableReferencedList is not { Length: > 0 } references) return true;
        if (layer.InstanceObjects is not { Length: > 0 } objects) return false;

        // The same numeric ID may name different entry types. Never resolve across layers.
        var matched = new Dictionary<(LayerEntryType Type, uint Id), bool>(references.Length);
        foreach (var reference in references)
        {
            var allowed = reference.AssetType switch
            {
                LayerEntryType.BG or LayerEntryType.Sound => reference.OBSetEmissiveEnable <= 1,
                LayerEntryType.TargetMarker or LayerEntryType.ChairMarker or LayerEntryType.SphereCastRange =>
                    reference.OBSetEmissiveEnable == 1,
                _ => false,
            };
            if (!allowed || reference.OBSetEnable != 0 ||
                !matched.TryAdd((reference.AssetType, reference.InstanceId), false))
                return false;
        }

        var remaining = matched.Count;
        foreach (var instance in objects)
        {
            var key = (instance.AssetType, instance.InstanceId);
            if (!matched.TryGetValue(key, out var seen)) continue;
            if (seen) return false;
            matched[key] = true;
            remaining--;
        }
        return remaining == 0;
    }

    // Explicit state, paths or member overrides require native behavior we cannot reproduce.
    internal static bool StaticGroup(LayerCommon.SharedGroupInstanceObject group) =>
        group.OverriddenMembersCount == 0 && group.SGOverriddenMembers is not { Length: > 0 } &&
        group.InitialDoorState == default && group.InitialRotationState == default &&
        group.InitialTransformState == default && group.InitialColorState == default &&
        group.RandomTimelineAutoPlay == 0 && group.RandomTimelineLoopPlayback == 0 &&
        group.BoundCLientPathInstanceId == 0 && group._MovePathSettings >= 0 &&
        Idle(group.MovePathSettings);

    // _MovePathSettings points to the record. The parsed record describes actual motion.
    private static bool Idle(LayerCommon.MovePathSettings path) =>
        path.Mode == MovePathMode.None && path.AutoPlay == 0 && path.Loop == 0 && path.Reverse == 0 &&
        path.Rotation == RotationType.NoRotate && path.AccelerateTime == 0 && path.DecelerateTime == 0 &&
        Zero(path.VerticalSwingRange) && Zero(path.HorizontalSwingRange) && Zero(path.SwingMoveSpeedRange) &&
        Zero(path.SwingRotation) && Zero(path.SwingRotationSpeedRange);

    private static bool Zero(float[]? values) => values == null || Array.TrueForAll(values, v => v == 0);

    /// <summary>
    /// The layout's housing default colour (<c>HousingSettings.DefaultColorID</c>
    /// of the .sgb scene chunk), the stain the game applies to the undyed
    /// item. 0 when absent or outside the object stain table.
    /// </summary>
    public byte ReadDefaultStain(string gamePath)
    {
        try
        {
            var id = data.GetFile<SgbFile>(gamePath)?.ChunkHeader.HousingSettings?.DefaultColorID ?? 0;
            return id is > 0 and < SharedGroupLayoutInstance.ObjectStainCount ? (byte)id : (byte)0;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    /// <summary>
    /// Entry types that draw and sound nothing: interaction markers,
    /// collision and ranges. Sound is reported separately. Lights, effects, nested
    /// groups without static validation, timelines and unknown types block placement.
    /// </summary>
    internal static FurnitureLayoutInstanceKind KindOf(LayerEntryType type) => type switch
    {
        LayerEntryType.Sound => FurnitureLayoutInstanceKind.Sound,
        // SphereCastRangeLayoutInstance is a range volume, not a model or effect.
        LayerEntryType.SphereCastRange or
        LayerEntryType.PositionMarker or
        LayerEntryType.ChairMarker or
        LayerEntryType.TargetMarker or
        LayerEntryType.CollisionBox or
        LayerEntryType.ClickableRange or
        LayerEntryType.PrefetchRange or
        LayerEntryType.HelperObject or
        LayerEntryType.ControlPoint or
        LayerEntryType.EventRange or
        LayerEntryType.GimmickRange or
        LayerEntryType.DoorRange or
        LayerEntryType.MapRange or
        LayerEntryType.ExitRange or
        LayerEntryType.PopRange or
        LayerEntryType.NaviMeshRange or
        LayerEntryType.QuestMarker or
        LayerEntryType.RoutePath or
        LayerEntryType.ClientPath or
        LayerEntryType.ServerPath => FurnitureLayoutInstanceKind.Helper,
        _ => FurnitureLayoutInstanceKind.Other,
    };
}
