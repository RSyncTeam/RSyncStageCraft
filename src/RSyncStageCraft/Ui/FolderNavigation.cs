using RSyncStageCraft.Core.Storage;

namespace RSyncStageCraft.Ui;

internal readonly record struct LayoutOrder(bool ByDate, bool Descending)
{
    internal LayoutOrder Toggle(bool date) => new(date, date == ByDate ? !Descending : date);

    internal IEnumerable<string> Apply(IEnumerable<string> files, IReadOnlyDictionary<string, DateTime>? dates)
    {
        var names = StringComparer.OrdinalIgnoreCase;
        if (!ByDate) return Descending ? files.OrderDescending(names) : files.Order(names);
        // Unknown dates stay last in either direction. Resolve ties consistently by name.
        var known = files.OrderBy(path => dates?.ContainsKey(path) != true);
        DateTime Stamp(string path) => dates?.GetValueOrDefault(path) ?? default;
        return (Descending ? known.ThenByDescending(Stamp) : known.ThenBy(Stamp)).ThenBy(path => path, names);
    }
}

internal sealed partial class StorageFolderPicker
{
    internal bool EditingPath, StartInFolders;
    internal bool DirectSave { get; private set; }

    internal void SaveInScene(string name, Func<string?> folder)
    {
        OpenLayout(true, folder);
        DirectSave = true;
        FileName = name;
    }

    // Never fall back to a different directory for an inline save.
    private void StartDirectSave()
    {
        try
        {
            var folder = sceneFolder?.Invoke();
            if (folder != null && StorageGuard?.Invoke() == true && source is StorageFolderSource real)
            {
                initialSceneFolder = folder;
                if (!real.Exists(folder) && Path.GetDirectoryName(folder) is { } root)
                    real.CreateChild(root, "Scene");
                if (real.Exists(folder) && folder == sceneFolder?.Invoke())
                {
                    Current = Address = folder;
                    ChooseFile();
                    return;
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
        ListError = "Cannot verify the Scene folder. Check storage or choose Browse.";
    }
    internal bool LayoutMode { get; private set; }
    internal bool Saving { get; private set; }
    internal string? ChosenFile { get; private set; }
    internal string WindowTitle => LayoutMode ? (Saving ? "Save scene layout" : "Open scene layout") +
        "###rsc-layout-file" : Title + "###rsc-storage-folder";
    internal IReadOnlyList<(string Label, string Target)> Shortcuts { get; private set; } = [];
    internal string[] Files { get; private set; } = [];
    internal Func<string, bool>? ProtectedPath;
    internal bool Creating;
    internal string Filter = "", Address = "", NewFolder = "", FileName = "";
    private LayoutOrder sort;
    internal Action<LayoutOrder>? SortChanged;
    internal LayoutOrder Sort
    {
        get => sort;
        set
        {
            if (sort == value) return;
            sort = value;
            visible = null;
        }
    }

    private IReadOnlyList<(string Path, bool File)>? visible;
    internal IReadOnlyList<(string Path, bool File)> Visible => visible ??= (Library ? Array.Empty<string>() : entries).Select(p => (Path: p, File: false))
        .Concat(Sort.Apply(Files, modified).Select(p => (Path: p, File: true)))
        .Where(row => (Current == null ? row.Path : Path.GetFileName(row.Path)).Contains(Filter, StringComparison.OrdinalIgnoreCase)).ToArray();

    private Func<string?>? sceneFolder;
    private string? initialSceneFolder;

    internal static string? LayoutDirectory(string root, string config, params string?[] otherRoots)
    {
        var folder = Path.Combine(root, "Scene");
        if (!Path.IsPathFullyQualified(root) || StorageDestination.Overlaps(folder, config)) return null;
        foreach (var other in otherRoots)
            if (other != null && !StorageLayout.SameRoot(root, other) && StorageDestination.Overlaps(folder, other))
                return null;
        return folder;
    }

    internal void OpenLayout(bool save, Func<string?>? sceneFolder = null, bool folders = false)
    {
        Open(null);
        DirectSave = false;
        StartInFolders = folders;
        this.sceneFolder = sceneFolder;
        initialSceneFolder = null;
        LayoutMode = true;
        Saving = save;
        FileName = save ? "Scene.json" : "";
    }

    // Do the first filesystem access during Draw, after all ImGui windows have ended.
    private bool StartSceneFolder(string folder)
    {
        try
        {
            if (source is StorageFolderSource real && !real.Exists(folder) &&
                Path.GetDirectoryName(folder) is { } root)
                real.CreateChild(root, "Scene");
            return Navigate(folder);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ListError = "Cannot open the Scene folder.";
            return false;
        }
    }

    internal void FilterChanged()
    {
        ResetReview();
        Selected = null;
        visible = null;
        if (LayoutMode && !Saving) FileName = "";
    }

    private void ChangePath(string? path)
    {
        CancelListing();
        EditingPath = false;
        Creating = false;
        Address = path ?? "";
        NewFolder = Filter = "";
        Files = [];
        FilterChanged();
    }

    internal static IEnumerable<string> Breadcrumbs(string path)
    {
        var chain = new Stack<string>();
        for (string? current = path; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
            chain.Push(current);
        return chain;
    }

    internal static bool Leaf(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name != name.Trim() || name.EndsWith('.') ||
            name.Any(c => c < 32 || "<>:\"/\\|?*".Contains(c))) return false;
        var stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        return stem is not ("CON" or "PRN" or "NUL" or "AUX" or "CONIN$" or "CONOUT$") &&
            !(stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) ||
            stem.StartsWith("LPT", StringComparison.Ordinal)) && "0123456789¹²³".Contains(stem[3]));
    }

    internal bool CanCreate => Current != null && Address == Current;

    private void MakeFolder()
    {
        if (!CanCreate)
        {
            ListError = "Open the typed path with Go before creating a folder.";
            return;
        }
        if (Current == null || !Leaf(NewFolder) || source is not StorageFolderSource real)
        {
            ListError = "Enter a single valid folder name.";
            return;
        }
        if (ProtectedPath == null || ProtectedPath(Path.Combine(Current, NewFolder)))
        {
            ListError = "Choose a location outside plugin settings and active storage.";
            return;
        }
        try { Navigate(real.CreateChild(Current, NewFolder)); }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            ListError = "Cannot create this folder. Check the name and permissions.";
        }
    }

    private void ChooseFile()
    {
        var name = FileName;
        if (Saving && !Path.HasExtension(name)) name += ".json";
        if (Current == null || !Leaf(name) || !name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
            name.Length <= 5 || (!Saving && !Files.Contains(Path.Combine(Current, name), StringComparer.OrdinalIgnoreCase)))
        {
            ListError = "Choose a JSON file in this folder.";
            return;
        }
        var path = Path.Combine(Current, name);
        // Only direct JSON files in the current Scene directory are exempt. Recheck on
        // confirmation because the active storage location can change while browsing.
        var startedHere = string.Equals(Current, initialSceneFolder, StringComparison.OrdinalIgnoreCase);
        if (ProtectedPath == null || ((startedHere || ProtectedPath(path)) &&
            !string.Equals(Current, sceneFolder?.Invoke(), StringComparison.OrdinalIgnoreCase)))
        {
            ListError = "Use the Scene folder or choose a location outside plugin settings and active storage.";
            return;
        }
        if (Saving && source is StorageFolderSource)
        {
            if (File.Exists(path))
            {
                Inspect(path, true);
                return;
            }
            try { CompleteChoice(path, new Adapters.LayoutWriteTicket(path, false)); }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                ListError = "Cannot verify the destination. Try another local folder.";
            }
            return;
        }
        CompleteChoice(path, null);
    }
}

internal sealed partial class StorageFolderSource
{
    private static bool LocalFolder(string path) =>
        Path.GetPathRoot(path) is { Length: 3 } root && char.IsAsciiLetter(root[0]) && root[1] == ':' &&
        new DriveInfo(root).DriveType == DriveType.Fixed && !StorageFiles.LinkInPath(path) && Directory.Exists(path);

    internal IReadOnlyList<(string, string)> Shortcuts()
    {
        var places = new List<(string, string)>();
        try
        {
            foreach (var drive in Drives()) places.Add((drive, drive));
            foreach (var special in new[] { Environment.SpecialFolder.UserProfile, Environment.SpecialFolder.DesktopDirectory,
                Environment.SpecialFolder.MyDocuments, Environment.SpecialFolder.MyPictures })
            {
                var folder = Environment.GetFolderPath(special, Environment.SpecialFolderOption.DoNotVerify);
                if (!string.IsNullOrEmpty(folder) && LocalFolder(folder))
                    places.Add((special == Environment.SpecialFolder.UserProfile ? "Home" : Path.GetFileName(folder), folder));
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { /* Navigation is still available. */ }
        return places;
    }

    internal string CreateChild(string parent, string name)
    {
        if (!StorageFolderPicker.Leaf(name) || !LocalFolder(parent)) throw new IOException();
        var path = Path.Combine(parent, name);
        if (Directory.Exists(path) || File.Exists(path)) throw new IOException();
        Directory.CreateDirectory(path);
        return path;
    }

    internal string[] JsonFiles(string path, int maximum, out bool truncated)
    {
        var files = Directory.EnumerateFiles(path, "*.json", Listing).Take(maximum + 1).ToArray();
        truncated = files.Length > maximum;
        return files.Take(maximum).Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }
}
