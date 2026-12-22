using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using RSyncStageCraft.Core.Connection;
using RSyncStageCraft.Core.Furniture;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Ui;

internal sealed partial class SceneToolsPanel
{
    private readonly StorageFolderPicker browser = StorageFolderPicker.ForThisPc();
    private readonly HashSet<RscObjectId> selected = [];
    private LayoutScope scope = LayoutScope.Selection;
    private SharedLayout? loaded, export;
    private LayoutPreview? placement;
    private Task<SharedLayout?>? fileTask;
    private CancellationTokenSource? inspecting;
    private float radius = SharedLayout.DefaultRadius;
    private float angle;
    private bool relative, shown;
    internal bool DialogOpen => browser.IsOpen;
    private bool fileStale, saving;

    internal void Close()
    {
        Invalidate();
        // File I/O does not use plugin services. Only drain an active asset reader.
        if (inspecting != null)
        {
            try { fileTask?.GetAwaiter().GetResult(); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { }
            inspecting.Dispose();
            inspecting = null;
        }
        browser.Dispose();
        shown = false;
    }

    internal void EndFrame()
    {
        if (!SameContext)
        {
            Invalidate();
        }
        else if (!shown)
        {
            // A late preview must not arm a hidden confirmation. Keep observing submitted mutations.
            if (command != null) reviewDismissed = true;
            Dismiss();
            reviewConfirmed = false;
            browser.Close();
        }
        else if (DialogOpen && Context == Access.Ready)
        {
            browser.KeepOpen();
            browser.Draw();
            if (browser.ChosenFile is { } path && SameContext)
                RunFile(path, export);
            else if (browser.Error != null)
                message = "Could not show the layout browser.";
        }
        shown = false;
    }

    private void ResetLayouts()
    {
        browser.Close();
        inspecting?.Cancel();
        if (fileTask != null) fileStale = true;
        selected.Clear();
        loaded = null;
        relative = false;
        angle = 0;
    }

    private void Browse(SharedLayout? save)
    {
        if (DialogOpen || fileTask != null) return;
        message = "";
        browser.ProtectedPath = protectedPath;
        browser.OpenLayout(save != null, SceneFolder);
    }

    private string? SceneFolder()
    {
        var storage = connection.Storage;
        if (!storage.Ready || storage.Switching || storage.MoveRunning || storage.ActiveRoot is not { } root) return null;
        var plan = storage.Startup.Plan;
        return StorageFolderPicker.LayoutDirectory(root, storage.Layout.ConfigDirectory,
            storage.Startup.ActiveRoot, storage.Pending.Root, plan?.SourceRoot, plan?.DestinationRoot);
    }

    private void RunFile(string path, SharedLayout? save)
    {
        fileStale = false;
        saving = save != null;
        fileTask = Task.Run<SharedLayout?>(() =>
        {
            if (save == null) return SharedLayout.Read(path);
            save.Write(path);
            return null;
        });
        ObserveFailure(fileTask);
    }

    private void ObserveFile()
    {
        if (fileTask is not { IsCompleted: true } task) return;
        fileTask = null;
        var inspected = inspecting != null;
        inspecting?.Dispose();
        inspecting = null;
        if (fileStale && !saving) return;
        if (!task.IsCompletedSuccessfully)
        {
            _ = task.Exception;
            message = !saving ? "Cannot read this layout. Check its format, size and contents."
                : "Cannot save here. Choose a writable location and a new file name.";
            return;
        }
        if (task.Result is { } layout)
        {
            if (!inspected)
            {
                inspecting = new();
                var token = inspecting.Token;
                var resolver = connection.Resolver;
                fileTask = Task.Run(() => resolver.CanImport(layout.Original.Objects, token) ? layout : null, token);
                ObserveFailure(fileTask);
                return;
            }
            loaded = layout;
            relative = false;
            angle = 0;
            message = "Layout loaded locally. Review the placement before importing.";
        }
        else if (!saving)
        {
            loaded = null;
            placement = null;
            message = "This layout includes unsupported furnishings. Nothing imported. The file is unchanged.";
        }
        else
        {
            export = null;
            message = "Saved the layout.";
        }
    }

    internal static bool CanPreview(SceneLocation source, SceneLocation destination, bool relative) =>
        relative || source == destination;

    private void DrawLayouts()
    {
        ImGui.TextUnformatted("Shared layouts");
        if (loaded != null)
        {
            var source = loaded.Original.Source;
            ImGui.TextWrapped("Source: " + Address(source));
            using (ImRaii.Disabled(source != here))
                if (ImGui.RadioButton("Original", !relative && source == here)) relative = false;
            ImGui.SameLine();
            if (ImGui.RadioButton("Relative to me", relative)) relative = true;
            if (source != here)
                ImGui.TextWrapped("Original placement requires the exact source location. Select Relative to me to move it here.");
            if (relative)
                ImGui.InputFloat("Turn (degrees)", ref angle, 5, 15, "%.1f");
            using (ImRaii.Disabled(!CanPreview(source, here, relative)))
                if (ImGui.Button("Preview import"))
                {
                    var target = relative ? pose()?.Position : null;
                    placement = relative && !target.HasValue ? null : loaded.Place(here, target, angle * (MathF.PI / 180));
                    message = placement == null ? "Check your location, position and rotation." : "";
                }
            ImGui.SameLine();
            if (ImGui.Button("Close layout")) loaded = null;
            return;
        }
        if (ImGui.Button("Open JSON…"))
        {
            Browse(null);
            return;
        }
        ImGui.TextDisabled("Export furnishings and lights here");
        if (ImGui.RadioButton("Selected", scope == LayoutScope.Selection)) scope = LayoutScope.Selection;
        ImGui.SameLine();
        if (ImGui.RadioButton("Nearby", scope == LayoutScope.Nearby)) scope = LayoutScope.Nearby;
        ImGui.SameLine();
        if (ImGui.RadioButton("Entire location", scope == LayoutScope.Location)) scope = LayoutScope.Location;
        if (scope == LayoutScope.Selection)
        {
            var id = selection.Selected;
            using (ImRaii.Disabled(id is null || connection.Current(id.Value) is not (FurnitureState or LightState)))
                if (ImGui.SmallButton(id.HasValue && selected.Contains(id.Value) ? "Remove current" : "Add current selection") &&
                    id.HasValue && !selected.Remove(id.Value) && selected.Count < ProtocolLimits.MaximumObjectsPerSnapshot)
                    selected.Add(id.Value);
            ImGui.SameLine();
            if (ImGui.SmallButton("Reset selection")) selected.Clear();
            ImGui.SameLine();
            ImGui.TextDisabled($"{selected.Count} selected");
        }
        if (scope == LayoutScope.Nearby)
            ImGui.InputFloat("Radius (yalms, 3D)", ref radius, 1, 5, "%.1f");
        if (ImGui.Button("Preview export"))
        {
            export = SharedLayout.Capture(here, connection.Runtime.DesiredLocalObjects(), scope, selected,
                pose()?.Position, radius);
            message = export is null ? "No eligible objects or an invalid selection. Check the selection and radius." : "";
        }
    }

    internal static string Address(SceneLocation value) => value.Housing is { } h
        ? $"Territory {value.TerritoryId}, world {h.WorldId}, ward {h.Ward}, plot {h.Plot}, room {h.Room}, division {h.Division}" +
            (h.Workshop ? ", workshop" : "")
        : $"Territory {value.TerritoryId}";

    private void DrawPreview()
    {
        var preview = placement ?? export!.Original;
        int items = preview.Objects.Count(x => x is FurnitureCreatePayload);
        Counts(items, preview.Objects.Count - items);
        ImGui.TextWrapped(Address(preview.Destination));
        if (export != null)
        {
            var anchor = export.Anchor;
            if (scope == LayoutScope.Nearby)
                ImGui.TextWrapped("Nearby saves your exact in-game position as the pivot.");
            ImGui.TextWrapped($"File includes the source address and objects from any player. Relative pivot: {anchor.X:F2}, {anchor.Y:F2}, {anchor.Z:F2}.");
            if (ImGui.Button("Save as new JSON…")) Browse(export);
        }
        else
        {
            ImGui.TextWrapped(preview.IsRelative ? "Relative placement is fixed at the preview position." : "Using original coordinates.");
            ImGui.TextColored(Warning, "New objects may overlap existing work.");
            if (ImGui.Button("Confirm import"))
                Start(t => Operations.ImportFromPreviewAsync(here, preview, true, serial, t));
        }
        CancelButton();
        if (FurnitureGizmoOverlay.TryReadCamera(out var camera))
        {
            var draw = ImGui.GetBackgroundDrawList();
            var blue = ImGui.GetColorU32(new Vector4(.2f, .88f, 1, .95f));
            var gold = ImGui.GetColorU32(Warning);
            foreach (var obj in preview.Objects)
                if (GizmoCameraMath.TryProject(camera, SharedLayout.Position(obj), out var screen))
                    draw.AddCircleFilled(screen, 4, obj is FurnitureCreatePayload ? blue : gold, 8);
            ImGui.TextDisabled("Blue marks furnishings. Gold marks lights.");
        }
        else ImGui.TextDisabled("Camera unavailable. World markers are hidden.");
    }
}
