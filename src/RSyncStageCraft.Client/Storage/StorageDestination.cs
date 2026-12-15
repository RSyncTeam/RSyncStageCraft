namespace RSyncStageCraft.Core.Storage;

/// <summary>
/// The checks a chosen appearance-data root must pass, when it is chosen
/// and again at the load that would move to it. It is absolute and local, on a
/// fixed drive, with no link or reparse point in any existing component, and
/// it neither contains nor lies inside the plugin's settings folder, the game,
/// Dalamud or plugin folders the plugin names, or the current root. Its
/// <c>saved-looks</c> folder is absent or empty. Penumbra's mod folder is not
/// part of this check.
/// </summary>
public static class StorageDestination
{
    public const int MaximumRootLength = 200;

    /// <summary>The trimmed, full root; null with a refusal when the text is not an absolute local folder path.</summary>
    public static string? Normalize(string? text, out string? refusal)
    {
        refusal = null;
        var trimmed = text?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            refusal = "Enter a folder.";
            return null;
        }
        if (trimmed.Length > MaximumRootLength)
        {
            refusal = $"That folder path is longer than {MaximumRootLength} characters.";
            return null;
        }
        if (trimmed.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || trimmed.Contains('?') || trimmed.Contains('*'))
        {
            refusal = "That folder path has characters a folder name cannot use.";
            return null;
        }
        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) || trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            refusal = "Network and device paths are not allowed; choose a folder on a local drive.";
            return null;
        }
        if (!Path.IsPathFullyQualified(trimmed))
        {
            refusal = "Enter a full path, starting with the drive.";
            return null;
        }
        try
        {
            return StorageLayout.Normalize(trimmed);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            refusal = "That folder path is not valid.";
            return null;
        }
    }

    /// <summary>Null when <paramref name="root"/> (already normalized) may receive the saved looks; otherwise why not.</summary>
    public static string? Refusal(string root, StorageLayout layout, string? activeRoot, IReadOnlyList<string> forbidden, Func<string, bool> isLocalFixed)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(forbidden);
        ArgumentNullException.ThrowIfNull(isLocalFixed);
        if (Normalize(root, out var refusal) is not { } full)
            return refusal;
        if (!isLocalFixed(full))
            return "That folder is not on a local fixed drive.";
        // No link or reparse point (or file) anywhere along the path that exists now.
        if (StorageFiles.LinkInPath(full))
            return "Part of that path is a link, a junction or a file; choose a folder reached without one.";
        var guarded = new List<string>(forbidden) { layout.ConfigDirectory };
        if (activeRoot is not null)
            guarded.Add(activeRoot);
        foreach (var other in guarded)
        {
            string otherFull;
            try
            {
                otherFull = StorageLayout.Normalize(other);
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }
            if (Overlaps(full, otherFull))
                return "That folder overlaps the plugin's settings, the game, Dalamud or the current saved looks location.";
        }
        // Both targets must be new: saved-looks (the copy's destination) and download-cache (it must start empty).
        return EmptyTarget(layout.Catalogue(full), StorageLayout.CatalogueFolder) ?? EmptyTarget(layout.Cache(full), StorageLayout.CacheFolder);
    }

    /// <summary>Null when <paramref name="target"/> is absent or an empty plain folder; otherwise why not.</summary>
    internal static string? EmptyTarget(string target, string name)
    {
        try
        {
            if (File.Exists(target))
                return $"That folder already holds a file named {name}.";
            if (!Directory.Exists(target))
                return null;
            if (!StorageFiles.IsPlainFolder(target))
                return $"That folder's {name} folder is a link.";
            if (Directory.EnumerateFileSystemEntries(target).Any())
                return $"That folder already has a {name} folder with something in it; choose another folder or empty it first.";
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return "That folder could not be checked.";
        }
    }

    /// <summary>
    /// <paramref name="forbidden"/> with Penumbra's mod folder added; null
    /// with a refusal when Penumbra does not report one, so a chosen root is
    /// never accepted without that check.
    /// </summary>
    public static IReadOnlyList<string>? WithModFolder(IReadOnlyList<string> forbidden, Func<string?> modFolder, out string? refusal)
    {
        ArgumentNullException.ThrowIfNull(forbidden);
        ArgumentNullException.ThrowIfNull(modFolder);
        refusal = null;
        string? mods;
        try
        {
            mods = modFolder();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            mods = null;
        }
        if (string.IsNullOrWhiteSpace(mods) || !Path.IsPathFullyQualified(mods))
        {
            refusal = "Penumbra's mod folder could not be read, so the folder could not be checked against it; load Penumbra and try again.";
            return null;
        }
        return [.. forbidden, mods];
    }

    /// <summary>True when one path is the other or lies inside it (case ignored).</summary>
    public static bool Overlaps(string left, string right) => Inside(left, right) || Inside(right, left);

    private static bool Inside(string inner, string outer)
    {
        if (string.Equals(inner, outer, StringComparison.OrdinalIgnoreCase))
            return true;
        var prefix = Path.EndsInDirectorySeparator(outer) ? outer : outer + Path.DirectorySeparatorChar;
        return inner.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            inner.StartsWith(outer + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The production drive check: the path's drive is a fixed local drive.</summary>
    public static bool LocalFixedDrive(string path)
    {
        try
        {
            var root = Path.GetPathRoot(path);
            return !string.IsNullOrEmpty(root) && new DriveInfo(root).DriveType == DriveType.Fixed;
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The production free-space read; null when it cannot be read.</summary>
    public static long? FreeBytes(string path)
    {
        try
        {
            var root = Path.GetPathRoot(path);
            return string.IsNullOrEmpty(root) ? null : new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

/// <summary>The owner's pending choice, written by Settings, Storage and acted on at the next load.</summary>
public static class StoragePending
{
    /// <summary>Records a move to <paramref name="root"/> (null: back to the default) for the next load; null when written, otherwise why not.</summary>
    public static string? Choose(StorageLayout layout, string? root, string? activeRoot, IReadOnlyList<string> forbidden, Func<string?> modFolder,
        Func<string, bool> isLocalFixed)
    {
        ArgumentNullException.ThrowIfNull(layout);
        string? full = null;
        if (root is not null)
        {
            full = StorageDestination.Normalize(root, out var refusal);
            if (full is null)
                return refusal;
            if (StorageLayout.SameRoot(full, activeRoot))
                return "Saved looks are already in that folder.";
            if (StorageDestination.WithModFolder(forbidden, modFolder, out refusal) is not { } guarded)
                return refusal;
            refusal = StorageDestination.Refusal(full, layout, activeRoot, guarded, isLocalFixed);
            if (refusal is not null)
                return refusal;
        }
        else if (activeRoot is null)
        {
            return "Saved looks are already in the default location.";
        }
        try
        {
            StorageFiles.Write(layout.PendingPath, new StoragePendingChoice(StoragePendingChoice.CurrentFormat, full));
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return $"The choice could not be saved ({exception.GetType().Name}).";
        }
    }

    /// <summary>Withdraws a pending choice; true when none remains.</summary>
    public static bool Withdraw(StorageLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        StorageFiles.TryDeleteFile(layout.PendingPath);
        return !File.Exists(layout.PendingPath);
    }

    /// <summary>The pending choice, if one can be read.</summary>
    public static StorageReadStatus Read(StorageLayout layout, out StoragePendingChoice? choice)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var status = StorageFiles.Read(layout.PendingPath, out choice);
        if (status == StorageReadStatus.Read && (choice!.Format != StoragePendingChoice.CurrentFormat ||
            choice.Root is not null && StorageDestination.Normalize(choice.Root, out _) is null))
        {
            choice = null;
            return StorageReadStatus.Unreadable;
        }
        return status;
    }
}
