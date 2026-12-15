using RSyncStageCraft.Core.Appearance;

namespace RSyncStageCraft.Core.Actors.Humans;

/// <summary>
/// What a phase-2 skeleton halt hands its diagnostic, on
/// the game thread, while the actor still exists and before the halt's
/// cleanup. <c>OwnershipLost</c> runs the baseline's ownership checks again
/// (null while the actor is still provably RSC's); the diagnostic calls it
/// around its Penumbra call. <c>UpdatesSinceApply</c> counts the updates since
/// the Glamourer apply.
/// </summary>
public sealed record HumanSkeletonDiagnosticTarget(nint Address, int GlobalIndex, int UpdatesSinceApply, Func<string?> OwnershipLost)
{
    /// <summary>Never the address.</summary>
    public override string ToString() => "SK-1 target";
}

/// <summary>A live object's identity as the object table and its own ids give it.</summary>
public readonly record struct HumanSkeletonDiagnosticIdentity(int GlobalIndex, ulong GameObjectId, uint EntityId);

/// <summary>
/// The diagnostic's reads, each read only and memory only.
/// <c>LocalPlayer</c> reads the object table only (never through an address);
/// <c>Identity</c> reads the object at an address the caller has just seen in
/// the table; the skeleton reads dereference the address they are given.
/// </summary>
public interface IHumanSkeletonDiagnosticReads
{
    /// <summary>The object table's local-player entry, or 0.</summary>
    nint LocalPlayer { get; }

    /// <summary>The object's index and ids, or null when it cannot be read.</summary>
    HumanSkeletonDiagnosticIdentity? Identity(nint address);

    /// <summary>Each partial's resource file name in slot order (null for an empty slot), or null.</summary>
    IReadOnlyList<string?>? SkeletonFiles(nint address);

    /// <summary>The object's skeleton summary in the stored form, or null.</summary>
    IReadOnlyList<string>? SkeletonSummary(nint address);

    /// <summary>Penumbra's per-object maps for two indices in one call, or null.</summary>
    (IReadOnlyList<AppearanceResourceEntry>? First, IReadOnlyList<AppearanceResourceEntry>? Second)? ResourcePaths(int first, int second);
}

/// <summary>
/// Pure text for the skeleton diagnostic line. For each
/// partial, by index, it names the resource the actor and the player loaded,
/// as the existing classifier describes the game path(s) the loaded file
/// serves in Penumbra's per-object map, with its kind (vanilla, redirected or
/// swapped); and whether the player's current partial equals the entry's
/// stored one. It names what was loaded, not why two sides differ: equal
/// descriptors do not prove equal contents, and an index is never a role.
/// Unmatched and unread facts stay explicit. Never a file-system path, a mod
/// name or any file's contents.
/// </summary>
public static class HumanSkeletonDiagnostic
{
    public const string Lead = "skeleton diagnostic (SK-1";

    /// <summary>
    /// The line. <paramref name="actorFiles"/> and <paramref name="playerFiles"/>
    /// are each partial's resource file name in slot order (null for a slot
    /// with no resource), or null when not read; each map is Penumbra's
    /// per-object map for that side, or null with its note.
    /// <paramref name="playerSummary"/> is the player's current summary in the
    /// stored form, or null when not read.
    /// </summary>
    public static string Describe(int updatesSinceApply, IReadOnlyList<string> stored,
        IReadOnlyList<string?>? actorFiles, IReadOnlyList<AppearanceResourceEntry>? actorMap, string actorMapNote,
        IReadOnlyList<string?>? playerFiles, IReadOnlyList<AppearanceResourceEntry>? playerMap, string playerMapNote,
        IReadOnlyList<string>? playerSummary)
    {
        ArgumentNullException.ThrowIfNull(stored);
        ArgumentNullException.ThrowIfNull(actorMapNote);
        ArgumentNullException.ThrowIfNull(playerMapNote);
        var storedCount = stored.Count(line => line.StartsWith("skeleton ", StringComparison.Ordinal) && Index(line) is not null);
        var count = Math.Max(storedCount, Math.Max(actorFiles?.Count ?? 0, playerFiles?.Count ?? 0));
        var parts = new List<string>(count + 2)
        {
            FormattableString.Invariant(
                $"partials: actor {Count(actorFiles)}, player now {Count(playerFiles)}, entry {storedCount}"),
        };
        for (var index = 0; index < count; index++)
        {
            var actor = actorFiles is null ? "not read" : index < actorFiles.Count ? Loaded(actorFiles[index], actorMap) : "no partial";
            var player = playerFiles is null ? "not read" : index < playerFiles.Count ? Loaded(playerFiles[index], playerMap) : "no partial";
            parts.Add(FormattableString.Invariant($"partial {index}: actor {actor}; player now {player}, equal to the entry's {Equal(index, stored, playerSummary)}"));
        }
        parts.Add($"actor map {actorMapNote}; player map {playerMapNote}");
        return FormattableString.Invariant($"{Lead}; updates since the apply {updatesSinceApply}; it names what each side loaded, not why they differ): ") +
            string.Join("; ", parts) + ".";
    }

    /// <summary>
    /// SK-1's reads in order, on the game thread at a phase-2 skeleton halt,
    /// after the baseline's ownership checks held: the actor's partials' file
    /// names; the local player and its identity; the actor's ownership again;
    /// one Penumbra call for both; the actor's ownership again (an actor map
    /// read across a loss is not used); the same local player again (the table's
    /// entry at the same address with the same index and ids), and only then
    /// the player's own partials and summary. A player that changed or cannot
    /// be confirmed after the call has its map discarded and its skeleton not
    /// read. Nothing is read from the actor after the call. Each read's
    /// failure is "not read", never an exception.
    /// </summary>
    public static string Collect(HumanSkeletonDiagnosticTarget target, IReadOnlyList<string> stored, IHumanSkeletonDiagnosticReads reads)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(stored);
        ArgumentNullException.ThrowIfNull(reads);

        var actorFiles = Guarded(() => reads.SkeletonFiles(target.Address));
        var player = Guarded(() => reads.LocalPlayer);
        var identity = player == 0 ? null : Guarded(() => reads.Identity(player));

        IReadOnlyList<AppearanceResourceEntry>? actorMap = null;
        IReadOnlyList<AppearanceResourceEntry>? playerMap = null;
        IReadOnlyList<string?>? playerFiles = null;
        IReadOnlyList<string>? playerSummary = null;
        string actorNote;
        string playerNote;
        if (Guarded(target.OwnershipLost, "the check failed") is { } before)
        {
            actorNote = $"not read: ownership not held before the Penumbra call ({before})";
            playerNote = "not read";
        }
        else if (identity is not { } seen)
        {
            actorNote = "not read: no player identity";
            playerNote = "not read: no player identity";
        }
        else
        {
            var maps = Guarded(() => reads.ResourcePaths(target.GlobalIndex, seen.GlobalIndex));
            if (Guarded(target.OwnershipLost, "the check failed") is { } after)
                actorNote = $"not used: ownership not held after the Penumbra call ({after})";
            else
            {
                actorMap = maps?.First;
                actorNote = maps is null ? "not read: the call failed" : actorMap is null ? "not read: none or incomplete" : "read";
            }
            if (!SamePlayer(reads, player, seen))
                playerNote = "unavailable: the player changed or could not be confirmed after the Penumbra call; its skeleton was not read";
            else
            {
                playerMap = maps?.Second;
                playerNote = maps is null ? "not read: the call failed" : playerMap is null ? "not read: none or incomplete" : "read";
                playerFiles = Guarded(() => reads.SkeletonFiles(player));
                playerSummary = Guarded(() => reads.SkeletonSummary(player));
            }
        }
        return Describe(target.UpdatesSinceApply, stored, actorFiles, actorMap, actorNote, playerFiles, playerMap, playerNote, playerSummary);
    }

    /// <summary>The table's local-player entry is still that address, and the object there still has that index and those ids.</summary>
    private static bool SamePlayer(IHumanSkeletonDiagnosticReads reads, nint player, HumanSkeletonDiagnosticIdentity seen)
    {
        if (Guarded(() => reads.LocalPlayer) != player)
            return false;
        return Guarded(() => reads.Identity(player)) is { } now && now == seen;
    }

    /// <summary>One read; its failure is the fallback, never an exception.</summary>
    private static T? Guarded<T>(Func<T?> read, T? otherwise = default)
    {
        try
        {
            return read();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return otherwise;
        }
    }

    /// <summary>
    /// One partial's loaded resource: the descriptors of the game paths its
    /// file serves in the map, each with its kind, sorted and joined with
    /// <c>" / "</c>; or what could not be established. A leading Penumbra
    /// <c>|…|</c> tag is removed before the lookup. A file-system name is never returned.
    /// </summary>
    public static string Loaded(string? fileName, IReadOnlyList<AppearanceResourceEntry>? map)
    {
        if (fileName is null)
            return "no resource";
        var name = WithoutTag(fileName);
        if (name.Length == 0)
            return "unnamed resource";
        if (map is not null)
        {
            var served = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var entry in map)
            {
                if (entry.ActualPath is null || entry.GamePaths is null || !SamePath(WithoutTag(entry.ActualPath), name))
                    continue;
                foreach (var gamePath in entry.GamePaths)
                    if (gamePath is not null && HumanPuppetT3Observations.IsSkeletonResource(gamePath))
                        served.Add($"{HumanPuppetT3Observations.Descriptor(gamePath)}, {HumanPuppetT3Observations.Kind(WithoutTag(entry.ActualPath), gamePath)}");
            }
            if (served.Count > 0)
                return string.Join(" / ", served);
        }
        if (HumanPuppetT3Observations.IsFileSystemPath(name))
            return map is null ? "redirected, map not read" : "redirected, not matched";
        // A game path by its own name: classified, but not confirmed by the map.
        return $"{HumanPuppetT3Observations.Descriptor(name)}, by name only, {(map is null ? "map not read" : "not matched")}";
    }

    /// <summary>The name after a leading <c>|…|</c> tag, when there is one.</summary>
    private static string WithoutTag(string name)
    {
        if (name.Length > 1 && name[0] == '|' && name.IndexOf('|', 1) is var close and > 0)
            return name[(close + 1)..];
        return name;
    }

    /// <summary>Equal ignoring case and the separator.</summary>
    private static bool SamePath(string left, string right) =>
        string.Equals(left.Replace('\\', '/'), right.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase);

    /// <summary><c>yes</c> or <c>no</c> for the player's line against the entry's, or why neither.</summary>
    private static string Equal(int index, IReadOnlyList<string> stored, IReadOnlyList<string>? playerSummary)
    {
        var lead = FormattableString.Invariant($"skeleton {index}: ");
        var mine = stored.FirstOrDefault(line => line.StartsWith(lead, StringComparison.Ordinal));
        if (mine is null)
            return "no stored line";
        if (playerSummary is null)
            return "not read";
        var theirs = playerSummary.FirstOrDefault(line => line.StartsWith(lead, StringComparison.Ordinal));
        return theirs is null ? "no current line" : string.Equals(mine, theirs, StringComparison.Ordinal) ? "yes" : "no";
    }

    private static int? Index(string line)
    {
        var colon = line.IndexOf(": ", StringComparison.Ordinal);
        return colon > "skeleton ".Length && int.TryParse(line.AsSpan("skeleton ".Length, colon - "skeleton ".Length), out var index) ? index : null;
    }

    private static string Count(IReadOnlyList<string?>? files) =>
        files is null ? "not read" : files.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
}
