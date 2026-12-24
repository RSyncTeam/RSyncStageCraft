using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using RSyncStageCraft.Core.Connection;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Ui;

internal sealed partial class SceneToolsPanel
{
    internal const LayoutScope DefaultScope = LayoutScope.Location;
    private readonly StorageFolderPicker library = new(new StorageFolderSource(), _ => default);
    private Func<bool>? libraryGuard;
    private string sourceName = "", librarySearch = "";
    private string? librarySelection;
    private bool focusLayouts, clearOptions;
    internal bool LayoutsOpen { get; private set; }
    internal bool Previewing => LayoutsOpen && (placing || export != null);

    internal static string PlaceName(SceneLocation place, string? name) =>
        string.IsNullOrWhiteSpace(name) ? Address(place) :
        place.Housing is { } h ? $"{name} · Ward {h.Ward}, plot {h.Plot}, room {h.Room}" : name;

    private void OpenLayouts()
    {
        LayoutsOpen = focusLayouts = true;
        librarySelection = null;
        librarySearch = message = "";
        libraryGuard = StorageCheck();
        var config = connection.Configuration;
        library.Sort = browser.Sort = new(config.LayoutSortByDate, config.LayoutSortDescending);
        library.SortChanged = browser.SortChanged = order =>
        {
            library.Sort = browser.Sort = order;
            config.LayoutSortByDate = order.ByDate;
            config.LayoutSortDescending = order.Descending;
            if (!connection.SaveBuildingPreferences()) message = "Could not remember the layout sort order.";
        };
    }

    // The main window can be collapsed or closed while a preview is active.
    internal void BeforeWindows()
    {
        if (!LayoutsOpen) return;
        if (!SameContext)
        {
            Invalidate();
            return;
        }
        if (Context != Access.Ready && CancelDrag()) PreparePlacement();
        Observe();
        ObserveFile();
        if (libraryGuard?.Invoke() != true)
        {
            Dismiss();
            ResetLayouts();
            message = "Storage changed. Open Layouts again when ready.";
        }
    }

    internal static Vector2 LayoutSize(bool compact, float scale, Vector2 screen) =>
        Vector2.Min((compact ? new Vector2(415, 376) : new Vector2(580, 360)) * scale, screen * .94f);

    private void DrawLayoutWindow()
    {
        var compact = placing;
        if (!compact && !exporting && Context == Access.Ready && libraryGuard?.Invoke() == true)
        {
            if (!library.IsOpen)
            {
                library.StorageGuard = libraryGuard;
                library.ProtectedPath = protectedPath;
                library.OpenLayout(false, SceneFolder);
            }
            library.KeepOpen();
            library.Draw();
        }

        var title = compact ? "Place layout###RSCLayoutPreview" : "Scene layouts###RSCLayoutLibrary";
        var keep = true;
        var scale = UiText.Scaled(1);
        var size = LayoutSize(compact, scale, ImGui.GetMainViewport().Size);
        if (exporting)
        {
            // Let ImGui measure the form, including localized warnings and the optional selection list.
            ImGui.SetNextWindowSizeConstraints(new Vector2(size.X, Math.Min(size.Y, 175 * scale)),
                new Vector2(size.X, ImGui.GetMainViewport().Size.Y * .94f));
            size.Y = 0;
        }
        ImGui.SetNextWindowSize(size, ImGuiCond.Always);
        if (focusLayouts && !DialogOpen) ImGui.SetNextWindowFocus();
        focusLayouts = false;
        var visible = ImGui.Begin(title, ref keep, ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoResize);
        try
        {
            if (visible && keep) DrawTools(true);
        }
        finally { ImGui.End(); }
        if (!keep)
        {
            Dismiss();
            ResetLayouts();
        }
    }

    private void DrawLayouts()
    {
        if (exporting)
        {
            DrawExport();
            return;
        }

        if (ImGui.Button("Save as…"))
        {
            ForgetLayout();
            exporting = true;
            saveName = "";
            selected.Clear();
            exportSearch.Clear();
            scope = DefaultScope;
            pivotMember = null;
            pivot = LayoutPivot.Center;
            return;
        }
        ImGui.SameLine();
        if (ImGui.Button("Browse…"))
        {
            ForgetLayout();
            Browse(null);
            return;
        }
        ImGui.SameLine();
        FolderButton();
        ImGui.SameLine();
        if (ImGui.Button("Refresh"))
        {
            ForgetLayout();
            library.Close();
            return;
        }
        ImGui.Separator();
        using (var left = ImRaii.Child("##library", new Vector2(ImGui.GetContentRegionAvail().X * .47f, -1), true))
            if (left.Success) DrawLibrary();
        ImGui.SameLine();
        using var details = ImRaii.Child("##details", new Vector2(-1, -1), false);
        if (!details.Success) return;
        if (loaded != null) DrawImport();
        else ImGui.TextDisabled(fileTask == null ? "Select a layout to preview." : "Checking layout…");
    }

    private void ForgetLayout()
    {
        librarySelection = null;
        loaded = null;
        compatibility = null;
        storageGuard = null;
        message = "";
    }

    private void DrawLibrary()
    {
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##search", "Search layouts", ref librarySearch, 128);
        if (!library.Library || library.Current != SceneFolder())
        {
            ImGui.TextWrapped("Scene folder unavailable. Refresh or Browse to choose a file.");
            return;
        }
        if (library.Filter != librarySearch)
        {
            library.Filter = librarySearch;
            library.FilterChanged();
        }
        if (library.Truncated) ImGui.TextDisabled("First 1,000 files shown.");
        StorageFolderPickerView.SortHeader(library);
        if (library.WaitingForDates)
        {
            ImGui.TextDisabled("Reading dates…");
            return;
        }
        var rows = library.Visible;
        if (rows.Count == 0) ImGui.TextDisabled(librarySearch.Length == 0 ? "No saved layouts." : "No matches.");
        string? choice = null;
        using (var list = ImRaii.Child("##files", new Vector2(-1, -1), false))
        {
            if (list.Success)
                VirtualList.Draw(rows.Count, ImGui.GetFrameHeight(), i =>
                {
                    var path = rows[i].Path;
                    using var row = ImRaii.PushId(i);
                    var label = Path.GetFileNameWithoutExtension(path);
                    if (string.IsNullOrWhiteSpace(label)) label = "(unnamed)";
                    if (StorageFolderPickerView.LayoutRow(label, library.DateOf(path), librarySelection == path,
                        ImGui.GetFrameHeight(), false)) choice = path;
                    if (ImGui.IsItemHovered()) ImGui.SetTooltip($"{Path.GetFileName(path)}\n{library.DateOf(path)}");
                });
        }
        if (choice == null || fileTask != null) return;
        ForgetLayout();
        if (library.ChooseLibraryFile(choice) is not { } verified)
        {
            message = "Cannot verify this file. Refresh and try again.";
            return;
        }
        librarySelection = verified;
        storageGuard = libraryGuard;
        RunFile(verified, null);
    }
}

internal sealed partial class StorageFolderPicker
{
    // Only a direct entry of the still-active Scene directory may bypass the external browser.
    internal string? ChooseLibraryFile(string path)
    {
        var leaf = Path.GetFileName(path);
        if (!Library || !IsOpen || Saving || AddressPending || Current == null ||
            Current != initialSceneFolder || Current != sceneFolder?.Invoke() ||
            StorageGuard?.Invoke() != true || !Leaf(leaf) || leaf.Length <= 5 ||
            !leaf.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
            path != Path.Combine(Current, leaf) || !Files.Contains(path, StringComparer.Ordinal) ||
            !Permitted(path)) return null;
        return path;
    }
}

// A closed or already minimized main window must not be reopened by the preview.
// Keep requesting restoration until the window actually draws its contents.
internal sealed class PreviewCollapse
{
    private int lastExpanded = -2;
    private bool forced;

    internal void Expanded(int frame)
    {
        lastExpanded = frame;
        forced = false;
    }

    internal bool? Update(bool preview, bool open, int frame)
    {
        if (preview && open && lastExpanded == frame - 1) forced = true;
        return forced ? preview : null;
    }
}
