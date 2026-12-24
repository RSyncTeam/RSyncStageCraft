using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using RSyncStageCraft.Core.Storage;

namespace RSyncStageCraft.Ui;

/// <summary>The folder reads the picker makes (a seam, so the picker is tested without a file system).</summary>
internal interface IStorageFolderSource
{
    bool Exists(string path);

    /// <summary>This PC's ready fixed drives, as root folders. May throw.</summary>
    IReadOnlyList<string> Drives();

    /// <summary>The folder's subfolders (full paths, sorted), at most <paramref name="maximum"/>. May throw.</summary>
    IReadOnlyList<string> Folders(string path, int maximum, out bool truncated);
}

/// <summary>What the owner did in one frame of the picker's window; applied after the window has ended.</summary>
internal enum StoragePickerActionKind
{
    None,
    /// <summary>Open the folder (a double click).</summary>
    Enter,
    /// <summary>Select the folder (a single click).</summary>
    Select,
    /// <summary>Up to the parent folder, or to the drives from a drive.</summary>
    Up,
    Drives,
    Refresh,
    Go, Create, File, Replace, Copy, Back, PickFile,
    /// <summary>"Use this folder": the selected folder, or else the shown one.</summary>
    Choose,
    /// <summary>"Cancel" or the window's close button.</summary>
    Cancel,
}

internal readonly record struct StoragePickerAction(StoragePickerActionKind Kind, string? Path = null);

/// <summary>
/// Read folders outside ImGui scopes so an I/O failure cannot unbalance the window stack. Opening schedules
/// the first read for the next draw. <see cref="StorageFolderPickerView"/> uses cached entries and returns an
/// action to apply after End.
/// <para>Keep the last listing on read failure. Try alternate starting folders before falling back to drives.
/// Close on unexpected exceptions after unwinding scopes, report the error once and leave ImGui recovery
/// alone.</para>
/// <para>Only the opening generation can consume a choice, once, on its next draw. The choice fills the
/// draft. Hiding the section, replacing the picker or unloading discards pending results. Claim left presses
/// from both gizmos while open.</para>
/// </summary>
internal sealed partial class StorageFolderPicker : IDisposable
{
    internal const string Title = "Choose Storage Directory";
    /// <summary>The most subfolders listed at once (a folder with more says so).</summary>
    internal const int MaximumFolders = 1000;
    internal const string DrawFailed =
        "The folder picker stopped ({0}) and was closed; Root directory was not changed. Type or paste the folder instead, or open the picker again.";
    internal const string ReadFailed = "That folder could not be read ({0}); choose another.";
    internal const string DrivesFailed = "The drives could not be listed ({0}). Type or paste the folder in Root directory instead.";

    private readonly IStorageFolderSource source;
    private readonly Func<StorageFolderPicker, StoragePickerAction> view;
    private bool open;
    private bool starting;
    private string? startDraft;
    private bool shownThisFrame;
    private int generation;
    private (int Generation, string Folder)? result;
    private bool disposed;
    private IReadOnlyList<string> entries = [];

    /// <param name="source">The folder reads (made only by this class, outside any ImGui scope).</param>
    /// <param name="view">Draws the window from this picker's state and returns what the owner did (no file system call).</param>
    internal StorageFolderPicker(IStorageFolderSource source, Func<StorageFolderPicker, StoragePickerAction> view)
    {
        this.source = source ?? throw new ArgumentNullException(nameof(source));
        this.view = view ?? throw new ArgumentNullException(nameof(view));
    }

    /// <summary>The picker on the real file system and its ImGui window.</summary>
    internal static StorageFolderPicker ForThisPc() => new(new StorageFolderSource(), StorageFolderPickerView.Draw);

    internal bool IsOpen => open;
    internal bool Library { get; private set; }
    internal void BrowseFolders()
    {
        Library = false;
        Filter = "";
        FilterChanged();
    }

    /// <summary>The generation of the last open (0 before any).</summary>
    internal int Generation => generation;

    /// <summary>The last failure that closed the picker, as one line for the section; cleared by the next open.</summary>
    internal string? Error { get; private set; }

    /// <summary>The folder shown; null for the list of drives.</summary>
    internal string? Current { get; private set; }

    /// <summary>The cached listing of <see cref="Current"/> (or the drives).</summary>
    internal IReadOnlyList<string> Entries => entries;

    /// <summary>The folder had more subfolders than <see cref="MaximumFolders"/>.</summary>
    internal bool Truncated { get; private set; }

    /// <summary>The folder selected in the listing, if any.</summary>
    internal string? Selected { get; private set; }

    /// <summary>Why the last read failed, shown in the window; cleared by the next read that succeeds.</summary>
    internal string? ListError { get; private set; }

    /// <summary>The folder "Use this folder" would choose.</summary>
    internal string? Target => Selected ?? Current;
    internal bool AddressPending => Address != (Current ?? "");
    internal void SelectFile(string name)
    {
        Selected = null;
        FileName = name;
        ResetReview();
        if (!Saving && Current != null && Leaf(name) && source is StorageFolderSource)
        {
            var path = Path.Combine(Current, name);
            if (Files.Contains(path, StringComparer.OrdinalIgnoreCase)) Inspect(path, false);
        }
    }

    internal StoragePickerAction ActivateFolder(string path, bool doubleClick) =>
        new(doubleClick && (!LayoutMode || Selected == path) ? StoragePickerActionKind.Enter : StoragePickerActionKind.Select, path);

    /// <summary>Whether this frame's left press is claimed from the gizmos: always while the picker is open.</summary>
    internal static bool ClaimsPress(bool pickerOpen, bool pressed) => pickerOpen && pressed;

    /// <summary>
    /// On the owner's click: records an open at <paramref name="draft"/>.
    /// Nothing is read here (the first read is at the next draw). Returns the
    /// new generation, or 0 after unload.
    /// </summary>
    internal int Open(string? draft)
    {
        Close();
        Error = null;
        if (disposed)
            return 0;
        DirectSave = false;
        LayoutMode = false;
        open = true;
        starting = true;
        startDraft = draft;
        shownThisFrame = true;
        return ++generation;
    }

    /// <summary>The section that opened the picker was drawn this frame; without it the picker closes at its next draw.</summary>
    internal void KeepOpen()
    {
        if (open)
            shownThisFrame = true;
    }

    /// <summary>
    /// The plugin's draw, after every window and outside every ImGui scope:
    /// closes the picker (dropping a result not taken) when its section was
    /// not drawn this frame; otherwise makes the pending reads, draws the
    /// window once, and applies what the owner did after the window has ended.
    /// </summary>
    internal void Draw()
    {
        var present = shownThisFrame;
        shownThisFrame = false;
        if (!present)
        {
            Close();
            return;
        }
        if (!open)
            return;
        if (starting)
        {
            starting = false;
            if (LayoutMode && DirectSave)
            {
                StartDirectSave();
                if (!open || Collision == null) return;
            }
            else Start(startDraft);
            if (LayoutMode && !DirectSave)
            {
                Library = !StartInFolders && !Saving && Current != null && Current == initialSceneFolder;
                AddLayoutShortcuts(Current == initialSceneFolder ? Current : null);
            }
        }
        if (LayoutMode) PollLayout();
        StoragePickerAction action;
        try
        {
            action = view(this);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The window's scopes were closed by its own finally blocks; only the picker is dropped.
            Close();
            Error = string.Format(System.Globalization.CultureInfo.InvariantCulture, DrawFailed, exception.GetType().Name);
            return;
        }
        Apply(action);
    }

    /// <summary>The folder chosen in the open of <paramref name="openedAs"/>, once; false for any other generation.</summary>
    internal bool TryTake(int openedAs, out string folder)
    {
        folder = string.Empty;
        if (openedAs == 0 || result is not { } taken || taken.Generation != openedAs)
            return false;
        result = null;
        folder = taken.Folder;
        return true;
    }

    /// <summary>Closes the picker and drops any result not taken yet.</summary>
    internal void Close()
    {
        result = null;
        shownThisFrame = false;
        EndOpen();
    }

    public void Dispose()
    {
        disposed = true;
        Close();
    }

    internal const string ShowingNext = "Showing the next folder instead.";
    internal const string ShowingDrives = "Showing the drives instead.";

    /// <summary>
    /// The first read: the draft's nearest existing folder, then the
    /// default's drive, then the drives. The
    /// first start that could not be read stays a visible line after the
    /// fallback.
    /// </summary>
    private void Start(string? draft)
    {
        if (source is StorageFolderSource real)
            Shortcuts = real.Shortcuts();
        string? failed = null;
        IReadOnlyList<string> starts;
        try
        {
            if (LayoutMode && sceneFolder?.Invoke() is { } folder)
            {
                initialSceneFolder = folder;
                if (StartSceneFolder(folder)) return;
                failed = ListError;
            }
            starts = StartFolders(draft, source.Exists).ToArray();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            starts = [];
            failed = Format(ReadFailed, exception);
        }
        foreach (var start in starts)
        {
            if (Navigate(start))
            {
                if (failed is not null)
                    ListError = failed + " " + ShowingNext;
                return;
            }
            failed ??= ListError;
        }
        if (ShowDrives())
        {
            if (failed is not null)
                ListError = failed + " " + ShowingDrives;
        }
        else if (failed is not null)
        {
            ListError = failed + " " + ListError;
        }
    }

    /// <summary>After the window has ended: what the owner did (reads happen here, outside every ImGui scope).</summary>
    private void Apply(StoragePickerAction action)
    {
        if (AddressPending && action.Kind is StoragePickerActionKind.File or StoragePickerActionKind.Choose)
        {
            ListError = "Open the typed path with Go before confirming.";
            return;
        }
        switch (action.Kind)
        {
            case StoragePickerActionKind.PickFile when action.Path is { } leaf:
                SelectFile(leaf);
                break;
            case StoragePickerActionKind.Back:
                if (DirectSave) Close();
                else ResetReview();
                break;
            case StoragePickerActionKind.Copy when Collision != null && CopyName is { } name:
                SelectFile(name);
                ChooseFile();
                break;
            case StoragePickerActionKind.Replace when Collision is { } path && CanReplace:
                CompleteChoice(path, reviewed);
                break;
            case StoragePickerActionKind.Go:
                if (StorageDestination.Normalize(action.Path, out var why) is { } address) Navigate(address);
                else ListError = why;
                break;
            case StoragePickerActionKind.File when LayoutMode:
                if (Selected != null) Navigate(Selected);
                else ChooseFile();
                break;
            case StoragePickerActionKind.Create:
                MakeFolder();
                break;
            case StoragePickerActionKind.Enter when action.Path is { } path:
                Navigate(path);
                break;
            case StoragePickerActionKind.Select when action.Path is { } path:
                ResetReview();
                Selected = !LayoutMode && string.Equals(Selected, path, StringComparison.OrdinalIgnoreCase) ? null : path;
                break;
            case StoragePickerActionKind.Up:
                if (Current is { } shown && Path.GetDirectoryName(shown) is { Length: > 0 } parent)
                    Navigate(parent);
                else
                    ShowDrives();
                break;
            case StoragePickerActionKind.Drives:
                ShowDrives();
                break;
            case StoragePickerActionKind.Refresh:
                if (Current is { } again)
                    Navigate(again);
                else
                    ShowDrives();
                break;
            case StoragePickerActionKind.Choose:
                if (Target is not { } chosen)
                {
                    ListError = "Select a drive or a folder first.";
                    break;
                }
                var opened = generation;
                EndOpen();
                result = (opened, chosen);
                break;
            case StoragePickerActionKind.Cancel:
                Close();
                break;
        }
    }

    /// <summary>Reads a folder; on success it is shown, otherwise the listing stays and the window says why.</summary>
    private bool Navigate(string path)
    {
        try
        {
            if (!source.Exists(path))
                throw new DirectoryNotFoundException();
            var listed = source.Folders(path, MaximumFolders, out var truncated);
            var files = Array.Empty<string>();
            if (LayoutMode && source is StorageFolderSource real)
            {
                files = real.JsonFiles(path, MaximumFolders, out var more);
                truncated |= more;
            }
            ChangePath(path);
            Files = files;
            ReadDates(files);
            Current = path;
            entries = listed;
            Truncated = truncated;
            Selected = null;
            ListError = null;
            return true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Log only the exception type. Messages may expose local paths.
            ListError = Format(ReadFailed, exception);
            return false;
        }
    }

    private bool ShowDrives()
    {
        try
        {
            var drives = source.Drives();
            ChangePath(null);
            Current = null;
            entries = drives;
            Truncated = false;
            Selected = null;
            ListError = null;
            return true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ListError = Format(DrivesFailed, exception);
            return false;
        }
    }

    private void EndOpen()
    {
        Library = false;
        open = false;
        starting = false;
        startDraft = null;
        ChangePath(null);
        Shortcuts = [];
        Replacement = null;
        WriteGuard = null;
        ChosenFile = null;
        Current = null;
        entries = [];
        Truncated = false;
        Selected = null;
        ListError = null;
    }

    private static string Format(string text, Exception exception) =>
        string.Format(System.Globalization.CultureInfo.InvariantCulture, text, exception.GetType().Name);

    /// <summary>
    /// The start folders, best first: the draft's nearest existing folder
    /// (when the draft is a valid local path), then the configured default's
    /// drive. Read when the picker first draws, never inside an ImGui scope.
    /// </summary>
    internal static IEnumerable<string> StartFolders(string? draft, Func<string, bool> exists)
    {
        if (StorageDestination.Normalize(draft, out _) is { } full)
        {
            for (var folder = full; !string.IsNullOrEmpty(folder); folder = Path.GetDirectoryName(folder))
            {
                if (exists(folder))
                {
                    yield return folder;
                    break;
                }
            }
        }
        if (Path.GetPathRoot(StorageLayout.NewInstallationRoot) is { Length: > 0 } drive)
            yield return drive;
    }
}

/// <summary>The real folder reads (hidden, system and link folders are not listed).</summary>
internal sealed partial class StorageFolderSource : IStorageFolderSource
{
    /// <summary>
    /// The listing options. Inaccessible
    /// folders are not ignored, so a folder that cannot be listed throws (and
    /// is shown as an error) instead of looking empty; the listing is not
    /// recursive, so this applies to the folder itself only.
    /// </summary>
    internal static readonly EnumerationOptions Listing = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = false,
        ReturnSpecialDirectories = false,
        AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint,
    };

    public bool Exists(string path) => OperatingSystem.IsWindows()
        ? LocalFolder(path)
        : Path.IsPathFullyQualified(path) && Directory.Exists(path) && !Core.Storage.StorageFiles.LinkInPath(path);

    public IReadOnlyList<string> Drives() =>
        DriveInfo.GetDrives().Where(drive => drive.DriveType == DriveType.Fixed && drive.IsReady)
            .Select(drive => drive.RootDirectory.FullName).ToArray();

    public IReadOnlyList<string> Folders(string path, int maximum, out bool truncated)
    {
        var listed = Directory.EnumerateDirectories(path, "*", Listing).Take(maximum + 1).ToList();
        truncated = listed.Count > maximum;
        return listed.Take(maximum).Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }
}

/// <summary>
/// The picker's window. It draws the picker's cached state
/// only (no file system call) and returns what the owner did. Its window is
/// ended in a finally block and its child and other scopes are disposed
/// scopes, so every scope it opens is closed whatever happens inside.
/// </summary>
internal static class StorageFolderPickerView
{
    private const string Conflict = "File already exists###rsc-layout-conflict";

    private static bool conflictShown;

    // ImGui keeps modal state independently of the picker, even after a scene change.
    internal static void DismissConflict()
    {
        if (!conflictShown) return;
        conflictShown = false;
        if (!ImGui.IsPopupOpen(Conflict)) return;
        using var popup = ImRaii.PopupModal(Conflict, ImGuiWindowFlags.NoResize);
        if (popup.Success) ImGui.CloseCurrentPopup();
    }

    internal static StoragePickerAction Draw(StorageFolderPicker picker)
    {
        var action = default(StoragePickerAction);
        if (picker.Collision != null)
        {
            if (!ImGui.IsPopupOpen(Conflict))
            {
                if (ImGui.IsPopupOpen("", ImGuiPopupFlags.AnyPopup)) return default;
                ImGui.OpenPopup(Conflict);
            }
            conflictShown = true;
            ImGui.SetNextWindowSize(new Vector2(UiText.Scaled(430), 0), ImGuiCond.Always);
            using var modal = ImRaii.PopupModal(Conflict, ImGuiWindowFlags.NoResize);
            if (!modal.Success) return new(StoragePickerActionKind.Back);
            action = Content(picker);
            if (action.Kind != StoragePickerActionKind.None) ImGui.CloseCurrentPopup();
            return action;
        }
        var keepOpen = true;
        ImGui.SetNextWindowSize(new Vector2(760, 460) * ImGuiHelpers.GlobalScale, ImGuiCond.FirstUseEver);
        var visible = ImGui.Begin(picker.WindowTitle, ref keepOpen, ImGuiWindowFlags.NoCollapse);
        try
        {
            if (visible)
                action = Content(picker);
        }
        finally
        {
            ImGui.End();
        }
        return keepOpen ? action : new(StoragePickerActionKind.Cancel);
    }

    internal static void SortHeader(StorageFolderPicker picker)
    {
        var order = picker.Sort;
        var arrow = order.Descending ? "  ↓" : "  ↑";
        var width = ImGui.GetContentRegionAvail().X;
        if (ImGui.Button(order.ByDate ? "Name" : "Name" + arrow, new Vector2(width * .45f, 0)))
            Change(false);
        ImGui.SameLine();
        if (ImGui.Button(order.ByDate ? "Date modified" + arrow : "Date modified", new Vector2(-1, 0)))
            Change(true);

        void Change(bool date)
        {
            picker.Sort = order.Toggle(date);
            picker.SortChanged?.Invoke(picker.Sort);
        }
    }

    internal static bool LayoutRow(string label, string? date, bool selected, float height, bool doubleClick)
    {
        var origin = ImGui.GetCursorScreenPos();
        var width = ImGui.GetContentRegionAvail().X;
        var clicked = ImGui.Selectable("##file-row", selected,
            doubleClick ? ImGuiSelectableFlags.AllowDoubleClick : ImGuiSelectableFlags.None, new Vector2(0, height));
        var draw = ImGui.GetWindowDrawList();
        var y = (height - ImGui.GetTextLineHeight()) * .5f;
        var split = width * .46f;
        draw.PushClipRect(origin, origin + new Vector2(split - 3, height), true);
        draw.AddText(origin + new Vector2(0, y), ImGui.GetColorU32(ImGuiCol.Text), label);
        draw.PopClipRect();
        if (date != null)
            draw.AddText(origin + new Vector2(split, y), ImGui.GetColorU32(ImGuiCol.TextDisabled), date);
        return clicked;
    }

    private static StoragePickerAction Content(StorageFolderPicker picker)
    {
        var action = default(StoragePickerAction);
        using var id = ImRaii.PushId("rsc-storage-folder");
        if (picker.Collision is { } existing)
        {
            ImGui.TextUnformatted("Choose how to save this layout.");
            ImGui.TextWrapped(Path.GetFileName(existing));
            ImGui.TextWrapped(Path.GetDirectoryName(existing)!);
            if (picker.Checking) ImGui.TextDisabled("Checking layout…");
            if (picker.Details != null) ImGui.TextWrapped(picker.Details);
            if (ImGui.Button("Cancel")) return new(StoragePickerActionKind.Back);
            if (picker.CopyName is { } copy)
            {
                ImGui.SameLine();
                if (ImGui.Button("Save a copy")) return new(StoragePickerActionKind.Copy);
                ImGui.TextWrapped($"Copy name: {copy}");
            }
            if (picker.CanReplace)
            {
                ImGui.Separator();
                ImGui.TextWrapped("Replace this layout with the reviewed selection? This overwrites the current file.");
                if (ImGui.Button("Replace this layout")) return new(StoragePickerActionKind.Replace);
            }
            return default;
        }
        if (picker.Library)
        {
            ImGui.TextUnformatted("Saved layouts");
            ImGui.SameLine();
            if (ImGui.Button("Browse…")) picker.BrowseFolders();
            ImGui.SameLine();
            if (ImGui.Button("Refresh")) action = new(StoragePickerActionKind.Refresh);
            ImGui.SetNextItemWidth(-1);
            if (ImGui.InputTextWithHint("##filter", "Search layouts", ref picker.Filter, 128)) picker.FilterChanged();
        }
        else
        {
            if (picker.LayoutMode && ImGui.Button(picker.EditingPath ? "Back" : "Path"))
            {
                picker.EditingPath = !picker.EditingPath;
                picker.Address = picker.Current ?? "";
            }
            if (picker.LayoutMode) ImGui.SameLine();
            if (picker.LayoutMode && picker.EditingPath)
            {
                AddressInput();
            }
            else
            {
                if (ImGui.Button("Drives")) action = new(StoragePickerActionKind.Drives);
                if (picker.Current is { } path)
                {
                    foreach (var part in StorageFolderPicker.Breadcrumbs(path))
                    {
                        ImGui.SameLine();
                        using var crumb = ImRaii.PushId(part);
                        var name = Path.GetFileName(part);
                        if (ImGui.SmallButton(name.Length == 0 ? part : name))
                            action = new(StoragePickerActionKind.Enter, part);
                    }
                }
            }
            if (ImGui.Button("Up")) action = new(StoragePickerActionKind.Up);
            ImGui.SameLine();
            if (ImGui.Button("Refresh")) action = new(StoragePickerActionKind.Refresh);
            ImGui.SameLine();
            using (ImRaii.Disabled(!picker.CanCreate))
                if (ImGui.Button("New folder")) picker.Creating = !picker.Creating;
            ImGui.SameLine();
            ImGui.SetNextItemWidth(-1);
            if (ImGui.InputTextWithHint("##filter", "Search folders and files", ref picker.Filter, 128))
                picker.FilterChanged();
            if (picker.Creating)
            {
                var create = ImGui.InputTextWithHint("##new", "Folder name", ref picker.NewFolder, 128,
                    ImGuiInputTextFlags.EnterReturnsTrue);
                ImGui.SameLine();
                using (ImRaii.Disabled(!picker.CanCreate))
                    if ((ImGui.Button("Create") || create) && picker.CanCreate) action = new(StoragePickerActionKind.Create);
            }
        }
        if (picker.ListError is { } failed)
            ImGui.TextColored(new Vector4(.95f, .65f, .35f, 1f), failed);
        if (picker.Truncated)
            ImGui.TextDisabled("Listing limited to the first 1,000 entries of each type.");
        if (picker.LayoutMode) SortHeader(picker);
        var footer = ImGui.GetFrameHeightWithSpacing() * (picker.LayoutMode ? 3.5f : 2.5f);
        var height = Math.Max(UiText.Scaled(60), ImGui.GetContentRegionAvail().Y - footer);
        if (!picker.Library)
        {
            using (var side = ImRaii.Child("##places", new Vector2(UiText.Scaled(138), height), true))
                if (side.Success)
                    foreach (var (label, target) in picker.Shortcuts)
                        if (ImGui.Selectable(label, picker.Current == target)) action = new(StoragePickerActionKind.Enter, target);
            ImGui.SameLine();
        }
        using (var list = ImRaii.Child("##folders", new Vector2(-1, height), true))
        {
            if (list.Success && picker.WaitingForDates) ImGui.TextDisabled("Reading dates…");
            else if (list.Success)
            {
                var visible = picker.Visible;
                if (visible.Count == 0)
                    ImGui.TextDisabled(picker.Filter.Length > 0 ? "No matches." : "No entries here.");
                VirtualList.Draw(visible.Count, ImGui.GetTextLineHeight(), index =>
                {
                    var (entry, file) = visible[index];
                    var name = picker.Current is null ? entry : Path.GetFileName(entry);
                    var leaf = Path.GetFileName(entry);
                    var selected = file ? picker.Selected == null && picker.FileName == leaf : picker.Selected == entry;
                    using var row = ImRaii.PushId(index);
                    var clicked = file
                        ? LayoutRow(name, picker.DateOf(entry), selected, ImGui.GetTextLineHeight(), true)
                        : ImGui.Selectable(">  " + name.Replace("##", "# #"), selected, ImGuiSelectableFlags.AllowDoubleClick);
                    if (file && ImGui.IsItemHovered()) ImGui.SetTooltip(name);
                    if (clicked)
                    {
                        if (file)
                        {
                            var activate = !picker.Saving && picker.Selected == null && picker.FileName == leaf &&
                                ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left);
                            action = activate ? new(StoragePickerActionKind.File) : new(StoragePickerActionKind.PickFile, leaf);
                        }
                        else action = picker.ActivateFolder(entry, ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left));
                    }
                });
            }
        }
        if (!picker.LayoutMode) AddressInput();
        else if (!picker.Library)
        {
            ImGui.TextUnformatted("File name");
            ImGui.SameLine();
            ImGui.SetNextItemWidth(-1);
            if (ImGui.InputTextWithHint("##file", "Layout.json", ref picker.FileName, 256))
                action = new(StoragePickerActionKind.PickFile, picker.FileName);
        }
        if (picker.Checking) ImGui.TextDisabled("Checking layout…");
        else if (picker.Details != null) ImGui.TextUnformatted(picker.Details);
        var labelText = !picker.LayoutMode ? "Use this folder" : picker.Selected != null ? "Open folder" :
            picker.Saving ? "Save as…" : "Open layout";
        using (ImRaii.Disabled(picker.Target is null || picker.AddressPending))
            if (ImGui.Button(labelText))
                action = new(picker.LayoutMode ? StoragePickerActionKind.File : StoragePickerActionKind.Choose);
        if (!picker.LayoutMode && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
            using var tip = ImRaii.Tooltip();
            ImGui.TextUnformatted("Fills Root directory only. Press Use folder there to check, scan and apply it.");
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel")) action = new(StoragePickerActionKind.Cancel);

        if (!picker.LayoutMode)
        {
            ImGui.SameLine();
            ImGui.TextUnformatted(picker.Selected ?? picker.Current ?? "Choose a drive");
        }
        return action;

        void AddressInput()
        {
            ImGui.SetNextItemWidth(-UiText.Scaled(50));
            var enter = ImGui.InputTextWithHint("##address", "Local folder path", ref picker.Address, 1024,
                ImGuiInputTextFlags.EnterReturnsTrue);
            ImGui.SameLine();
            if (ImGui.Button("Go") || enter) action = new(StoragePickerActionKind.Go, picker.Address);
        }
    }
}
