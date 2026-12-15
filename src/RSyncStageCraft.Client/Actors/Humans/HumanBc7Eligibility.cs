using RSyncStageCraft.Core.Appearance;

namespace RSyncStageCraft.Core.Actors.Humans;

/// <summary>One stored file's uses, from every game path that maps it: whether it is a texture, and a use that keeps it as it is.</summary>
/// <param name="Name">The first texture game path's file name (path-free), for progress and the details.</param>
/// <param name="UseProblem">Null when every use accepts BC7 bytes; otherwise the concrete conflicting use.</param>
public sealed record HumanBc7Use(string Name, string? UseProblem);

/// <summary>
/// Classify a stored file using all of its game paths.
/// A creator may keep textures in any subfolder and use one file
/// for multiple mappings. Inspect each mapping before deciding
/// whether conversion is safe. Directory names and equipment
/// categories do not determine texture eligibility.
/// <list type="bullet">
/// <item>A texture is a file every one of whose game paths ends in
/// <c>.tex</c>. A file also mapped to a non-texture path is kept, with that
/// reason (a defence only: the planner already refuses a mod file whose type
/// differs from a game path's). A file with no <c>.tex</c> path is not a
/// texture at all.</item>
/// <item>No folder, category or name is required: the format and structure
/// are decided from the file's own header (<see cref="HumanTexFile.Classify"/>).</item>
/// <item>The one use ruled out by name is the game's index map
/// (<c>…_id.tex</c>): its values select colour-table rows, and lossy
/// compression would change them. A file shared with an index map is kept,
/// with that reason. A custom-named index map cannot be recognised without
/// its material's sampler bindings, which this revision does not read.</item>
/// <item>A file shared by several texture uses converts once, and every one
/// of its game paths then names the converted bytes.</item>
/// </list>
/// Game paths are compared ignoring case.
/// </summary>
public static class HumanBc7Eligibility
{
    public const string TextureExtension = ".tex";

    /// <summary>The game's index-map suffix, before the extension.</summary>
    public const string IndexMapSuffix = "_id";

    public const string NotOnlyTexture = "also mapped to a game path that is not a texture";

    public const string IndexMap = "used as an index map (_id): lossy compression would change its index values";

    public const string SharedWithIndexMap = "shared with an index map (_id): lossy compression would change its index values";

    public static bool IsTextureGamePath(string? gamePath) =>
        gamePath is not null && gamePath.EndsWith(TextureExtension, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when <paramref name="gamePath"/> is a texture whose name ends in the index-map suffix.</summary>
    public static bool IsIndexMapGamePath(string? gamePath) =>
        IsTextureGamePath(gamePath) && gamePath![..^TextureExtension.Length].EndsWith(IndexMapSuffix, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The uses of every stored file in <paramref name="paths"/> that has at
    /// least one texture game path, by its hash. A file with none is absent
    /// (it is not a texture).
    /// </summary>
    public static IReadOnlyDictionary<ContentHash, HumanBc7Use> TextureUses(IReadOnlyList<HumanCataloguePath> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var byFile = new Dictionary<ContentHash, List<string>>();
        foreach (var path in paths)
        {
            if (path.Blob is not { } text || !ContentHash.TryParse(text, out var hash))
                continue;
            if (!byFile.TryGetValue(hash, out var list))
                byFile[hash] = list = [];
            list.Add(path.GamePath);
        }
        var uses = new Dictionary<ContentHash, HumanBc7Use>();
        foreach (var (hash, gamePaths) in byFile)
        {
            var textures = gamePaths.Where(IsTextureGamePath).Order(StringComparer.Ordinal).ToList();
            if (textures.Count == 0)
                continue;
            var name = textures[0][(textures[0].LastIndexOf('/') + 1)..];
            string? problem = null;
            if (textures.Count != gamePaths.Count)
                problem = NotOnlyTexture;
            else if (textures.Any(IsIndexMapGamePath))
                problem = textures.All(IsIndexMapGamePath) ? IndexMap : SharedWithIndexMap;
            uses[hash] = new HumanBc7Use(name, problem);
        }
        return uses;
    }
}
