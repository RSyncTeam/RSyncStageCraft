using System.Globalization;
using System.Numerics;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Core.Furniture;

/// <summary>Game file paths of a housing item, derived from its local model key.</summary>
public static class FurnitureModelPaths
{
    public static string Folder(FurnitureSource source, ushort modelKey) =>
        $"bgcommon/hou/{Area(source)}/general/{Key(modelKey)}";

    /// <summary>The item's layout (shared group): every part the game places for it.</summary>
    public static string Layout(FurnitureSource source, ushort modelKey) =>
        $"{Folder(source, modelKey)}/asset/{Prefix(source)}_b0_m{Key(modelKey)}.sgb";

    public static string MainModel(FurnitureSource source, ushort modelKey) =>
        $"{Folder(source, modelKey)}/bgparts/{Prefix(source)}_b0_m{Key(modelKey)}.mdl";

    private static string Area(FurnitureSource source) =>
        source == FurnitureSource.Outdoor ? "outdoor" : "indoor";

    private static string Prefix(FurnitureSource source) =>
        source == FurnitureSource.Outdoor ? "gar" : "fun";

    private static string Key(ushort modelKey) =>
        modelKey.ToString("D4", CultureInfo.InvariantCulture);
}

public enum FurnitureLayoutInstanceKind
{
    /// <summary>A plain background model (an .mdl).</summary>
    Model,
    /// <summary>
    /// A non-visual helper the game uses for interaction or collision (sit
    /// and target markers, collision boxes, clickable ranges, ...). Nothing
    /// is drawn for it, so leaving it out loses nothing visible.
    /// </summary>
    Helper,
    /// <summary>Anything that is or may be visible or audible: a light, effect, sound, dynamic group, animation, ...</summary>
    Other,
    Group,
    Sound,
    Visual,
}

/// <summary>One entry of an item's layout file, with its local transform.</summary>
public readonly record struct FurnitureLayoutInstance(
    FurnitureLayoutInstanceKind Kind,
    string? AssetPath,
    Vector3State Translation,
    Vector3State Rotation,
    Vector3State Scale,
    string Type = "")
{
    public FurnitureVisual? Visual { get; init; }

    /// <summary>The entry's type as the layout names it (for reports).</summary>
    public string TypeName => Type.Length > 0 ? Type : Kind.ToString();
}

/// <summary>Local, read-only access to the client's own game files.</summary>
public interface IFurnitureAssetReader
{
    bool FileExists(string gamePath);

    /// <summary>The layout's instances, or null if it cannot be read.</summary>
    IReadOnlyList<FurnitureLayoutInstance>? ReadLayout(string gamePath);

    /// <summary>
    /// The item's default housing stain from its layout (the stain the game
    /// shows when the item is not dyed), or 0 when it has none.
    /// </summary>
    byte ReadDefaultStain(string gamePath) => 0;
}

public enum FurnitureSupportStatus
{
    Supported,
    InvalidIdentity,
    NotInCatalog,
    Ambiguous,
    LayoutUnreadable,
    /// <summary>The layout cannot be drawn completely as static housing models.</summary>
    Multipart,
    /// <summary>The single model is offset, rotated or scaled within the item.</summary>
    TransformedPart,
    ModelMissing,
    RuntimeUnavailable,
}

internal readonly record struct FurnitureModelPart(string Path, Vector3 Offset, Quaternion Rotation, Vector3 Scale);

public sealed record FurnitureSupport(
    FurnitureSupportStatus Status,
    FurnitureCatalogRow? Row = null,
    string? ModelPath = null,
    string? Layout = null)
{
    /// <summary>What blocks the item, e.g. "2 BG, LayLight" (empty when supported).</summary>
    public string? Detail { get; init; }

    /// <summary>
    /// The item's own default stain from its layout (0 = none): what the game
    /// shows for the undyed item. RSC's Default (stain 0) draws with it.
    /// </summary>
    public byte DefaultStain { get; init; }

    /// <summary>Local rendering omits audio for an otherwise supported furnishing.</summary>
    public bool SoundUnavailable { get; init; }

    internal IReadOnlyList<Attachment> Attachments { get; init; } = [];
    public int EmbeddedLights => Attachments.Count(x => x.Visual is FurnitureVisual.Point);
    public int EmbeddedEffects => Attachments.Count(x => x.Visual is FurnitureVisual.Effect);

    internal IReadOnlyList<FurnitureModelPart> Parts { get; init; } = [];
    /// <summary>Local assets passed structural checks. Never use this as placement authorization.</summary>
    public bool IsPathEligible => Parts.Count > 0 && Status is FurnitureSupportStatus.Supported or FurnitureSupportStatus.RuntimeUnavailable;
    public bool IsSupported => Status == FurnitureSupportStatus.Supported && Parts.Count > 0;

    /// <summary>The multipart text a player sees; the parts go to the log.</summary>
    public const string MultipartText =
        "This layout contains parts RSC cannot draw together.";

    public const string ModelMissingText =
        "Its model file is missing on this client; repair the game files in the launcher.";

    /// <summary>
    /// For the log: the player text, except that a multipart item names its
    /// parts (technical detail kept out of the player text).
    /// </summary>
    public string DescribeForLog() => Status == FurnitureSupportStatus.Multipart && Detail is { Length: > 0 } parts
        ? $"Multipart item: {parts}"
        : Status == FurnitureSupportStatus.Multipart
            ? "Multipart item"
            : Describe();

    public string Describe() => Status switch
    {
        FurnitureSupportStatus.Supported => "Supported",
        FurnitureSupportStatus.InvalidIdentity => "Not a furniture identity",
        FurnitureSupportStatus.NotInCatalog => "Unknown item on this client",
        FurnitureSupportStatus.Ambiguous => "Item maps to several models",
        FurnitureSupportStatus.LayoutUnreadable => "Item layout could not be read",
        FurnitureSupportStatus.Multipart => MultipartText,
        FurnitureSupportStatus.TransformedPart => "Item model is offset within the item (not supported yet)",
        FurnitureSupportStatus.ModelMissing => ModelMissingText,
        FurnitureSupportStatus.RuntimeUnavailable => "This item needs embedded visuals unavailable on this client.",
        _ => Status.ToString(),
    };
}

/// <summary>
/// Resolve every static model before spawning. Reject incomplete layouts
/// rather than showing only the parts this client understands.
/// Results are cached per identity (the game files do not change while the
/// client runs).
/// </summary>
public sealed class FurnitureSupportResolver
{
    public const int MaximumCachedResults = 8192;
    // Bound native allocations and game-thread work per logical spawn.
    public const int MaximumModelParts = 64;
    public const int MaximumAttachments = 4;
    // Count the root and each repeated group occurrence, including all helper entries.
    public const int MaximumLayoutDepth = 8;
    public const int MaximumLayoutGroups = 32;
    public const int MaximumLayoutEntries = 512;

    private readonly FurnitureCatalog catalog;
    private readonly IFurnitureAssetReader assets;
    private readonly object gate = new();
    private readonly Dictionary<string, FurnitureSupport> cache = new(StringComparer.Ordinal);
    private long generation;
    internal long Generation { get { lock (gate) return generation; } }

    internal void Rescan()
    {
        lock (gate)
        {
            generation++;
            cache.Clear();
        }
    }

    private readonly VisualCapabilities capabilities;

    public FurnitureSupportResolver(FurnitureCatalog catalog, IFurnitureAssetReader assets)
        : this(catalog, assets, default) { }

    internal FurnitureSupportResolver(FurnitureCatalog catalog, IFurnitureAssetReader assets, VisualCapabilities capabilities)
    {
        this.capabilities = capabilities;
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(assets);
        this.catalog = catalog;
        this.assets = assets;
    }

    public FurnitureCatalog Catalog => catalog;

    // Final send admission is cache-only. Never call game services from a transport continuation.
    internal bool CanCreate(ObjectCreatePayload item)
    {
        if (item is not FurnitureCreatePayload furniture) return true;
        lock (gate)
            return cache.TryGetValue(furniture.FurnitureIdentity, out var result) &&
                result is { IsSupported: true, Parts.Count: 1 };
    }

    internal bool CanImport(IReadOnlyList<ObjectCreatePayload> objects, CancellationToken cancellation = default)
    {
        foreach (var item in objects)
        {
            cancellation.ThrowIfCancellationRequested();
            if (item is FurnitureCreatePayload f &&
                Resolve(f.FurnitureIdentity, cancellation) is not { IsSupported: true, Parts.Count: 1 }) return false;
            if (!CanCreate(item)) return false;
        }
        return true;
    }

    public FurnitureSupport Resolve(string? identity) => Resolve(identity, default);

    internal FurnitureSupport Resolve(string? identity, CancellationToken cancellation) =>
        Resolve(identity, cancellation, null);

    internal FurnitureSupport Resolve(string? identity, CancellationToken cancellation, long? expectedGeneration)
    {
        if (identity is null || !FurnitureIdentity.IsCanonical(identity))
            return new(FurnitureSupportStatus.InvalidIdentity);
        long started;
        lock (gate)
        {
            started = generation;
            if (expectedGeneration.HasValue && expectedGeneration.Value != started)
                return new(FurnitureSupportStatus.LayoutUnreadable);
            if (cache.TryGetValue(identity, out var cached))
                return cached;
        }

        cancellation.ThrowIfCancellationRequested();
        var resolved = ResolveUncached(identity, cancellation);
        // Count expanded occurrences, including repeated paths and nested static groups.
        // Keep the complete plan for diagnostics. Never truncate to a primary model.
        if (resolved is { IsSupported: true, Parts.Count: > 1 })
            resolved = resolved with { Status = FurnitureSupportStatus.Multipart, Detail = resolved.Layout };
        cancellation.ThrowIfCancellationRequested();
        lock (gate)
        {
            if (started != generation) return new(FurnitureSupportStatus.LayoutUnreadable);
            // A concurrent spawn and catalogue read must agree even if one read failed.
            if (cache.TryGetValue(identity, out var published)) return published;
            if (resolved.Row != null && cache.Count < MaximumCachedResults)
                cache.TryAdd(identity, resolved);
        }
        return resolved;
    }

    private FurnitureSupport ResolveUncached(string identity, CancellationToken cancellation)
    {
        var lookup = catalog.Find(identity);
        switch (lookup.Status)
        {
            case FurnitureLookupStatus.Found:
                break;
            case FurnitureLookupStatus.Ambiguous:
                return new(FurnitureSupportStatus.Ambiguous);
            case FurnitureLookupStatus.NotInCatalog:
                return new(FurnitureSupportStatus.NotInCatalog);
            default:
                return new(FurnitureSupportStatus.InvalidIdentity);
        }

        var row = lookup.Row!;
        IReadOnlyList<FurnitureLayoutInstance>? layout;
        try
        {
            layout = assets.ReadLayout(FurnitureModelPaths.Layout(row.Source, row.ModelKey));
        }
        catch (Exception)
        {
            layout = null;
        }
        if (layout is null)
            return new(FurnitureSupportStatus.LayoutUnreadable, row);
        if (layout.Count > MaximumLayoutEntries)
            return new(FurnitureSupportStatus.Multipart, row) { Detail = "layout entry limit" };
        var summary = Summarize(layout);
        var parts = layout.Where(entry => entry.Kind != FurnitureLayoutInstanceKind.Helper).ToArray();
        var models = new List<FurnitureModelPart>();
        var attachments = new List<Attachment>();
        var hasSound = false;
        var ancestry = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            FurnitureModelPaths.Layout(row.Source, row.ModelKey),
        };
        int remaining = MaximumLayoutEntries, groups = 1;
        var failure = FurnitureSupportStatus.Multipart;
        if (!Visit(layout, Vector3.Zero, Quaternion.Identity, 1))
            return new(failure, row, Layout: summary)
            {
                Detail = parts.Length == 0 ? "no model" : Summarize(parts),
            };

        bool Visit(IReadOnlyList<FurnitureLayoutInstance> entries, Vector3 origin, Quaternion parent, float scale)
        {
            if (entries.Count > remaining) return false;
            remaining -= entries.Count;
            var start = models.Count;
            foreach (var part in entries)
            {
                cancellation.ThrowIfCancellationRequested();
                if (part.Kind == FurnitureLayoutInstanceKind.Helper) continue;
                if (part.Kind == FurnitureLayoutInstanceKind.Sound)
                {
                    hasSound = true;
                    continue;
                }
                if (part.Kind is not (FurnitureLayoutInstanceKind.Model or FurnitureLayoutInstanceKind.Group or FurnitureLayoutInstanceKind.Visual))
                    return false;
                var group = part.Kind == FurnitureLayoutInstanceKind.Group;
                var path = part.AssetPath?.Trim();
                if (part.Kind != FurnitureLayoutInstanceKind.Visual && (string.IsNullOrEmpty(path) ||
                    !path.StartsWith("bgcommon/hou/", StringComparison.OrdinalIgnoreCase) ||
                    !path.EndsWith(group ? ".sgb" : ".mdl", StringComparison.OrdinalIgnoreCase) ||
                    path.Contains('\\') || path.Contains(':') || path.Any(char.IsControl) ||
                    path.Split('/').Any(segment => segment is "" or "." or "..")))
                    return false;

                var offset = new Vector3(part.Translation.X, part.Translation.Y, part.Translation.Z);
                var size = new Vector3(part.Scale.X, part.Scale.Y, part.Scale.Z);
                if (!FurnitureTransforms.IsValidPosition(offset) || !part.Rotation.IsFinite ||
                    !part.Scale.IsPositive || !FurnitureTransforms.IsValidPosition(size))
                    return false;
                offset = origin + Vector3.Transform(offset * scale, parent);
                size *= scale;
                var angles = part.Rotation;
                var rotation = Quaternion.Normalize(parent * Quaternion.CreateFromYawPitchRoll(angles.Y, angles.X, angles.Z));
                if (!FurnitureTransforms.IsValidPosition(offset) || !FurnitureTransforms.IsValidPosition(size) ||
                    size.X <= 0 || size.Y <= 0 || size.Z <= 0 || !float.IsFinite(rotation.LengthSquared()))
                    return false;

                if (part.Kind == FurnitureLayoutInstanceKind.Visual)
                {
                    // No nested effects or lights until group state and inherited scale are proven.
                    if (ancestry.Count != 1 || attachments.Count >= MaximumAttachments ||
                        models.Count + attachments.Count >= MaximumModelParts || part.Visual is not { } visual ||
                        visual is FurnitureVisual.Point && size != Vector3.One || !visual.Eligible(assets))
                        return false;
                    attachments.Add(new(visual, offset, rotation, size));
                    continue;
                }
                if (path == null) return false;
                if (group)
                {
                    // Nonuniform parent scale can introduce shear that our model pose cannot represent.
                    if (part.Scale.X != part.Scale.Y || part.Scale.X != part.Scale.Z ||
                        ancestry.Count >= MaximumLayoutDepth || ++groups > MaximumLayoutGroups || remaining == 0 ||
                        !ancestry.Add(path)) return false;
                    IReadOnlyList<FurnitureLayoutInstance>? child;
                    try { child = assets.ReadLayout(path); }
                    catch (Exception ex) when (ex is not OutOfMemoryException) { return false; }
                    if (child == null || !Visit(child, offset, rotation, size.X)) return false;
                    ancestry.Remove(path); // A repeated sibling is a separate occurrence.
                    continue;
                }

                if (models.Count + attachments.Count >= MaximumModelParts) return false;
                try
                {
                    if (assets.FileExists(path))
                    {
                        models.Add(new(path, offset, rotation, size));
                        continue;
                    }
                }
                catch (Exception ex) when (ex is not OutOfMemoryException) { /* Treat as missing. */ }
                failure = FurnitureSupportStatus.ModelMissing;
                return false;
            }
            return models.Count > start;
        }

        cancellation.ThrowIfCancellationRequested();
        byte defaultStain;
        try
        {
            defaultStain = assets.ReadDefaultStain(FurnitureModelPaths.Layout(row.Source, row.ModelKey));
        }
        catch (Exception)
        {
            defaultStain = 0;
        }
        var runtime = attachments.All(a => capabilities.Allows(a.Visual));
        return new(runtime ? FurnitureSupportStatus.Supported : FurnitureSupportStatus.RuntimeUnavailable, row, models.Count == 1 ? models[0].Path : null, summary)
        {
            DefaultStain = defaultStain,
            SoundUnavailable = runtime && hasSound,
            Parts = models.AsReadOnly(),
            Attachments = attachments.AsReadOnly(),
        };
    }

    /// <summary>"BG, 2 ChairMarker": entry types with counts, in first-seen order.</summary>
    private static string Summarize(IEnumerable<FurnitureLayoutInstance> entries) =>
        string.Join(", ", entries
            .GroupBy(entry => entry.TypeName)
            .Select(group => group.Count() == 1 ? group.Key : $"{group.Count()} {group.Key}"));
}
