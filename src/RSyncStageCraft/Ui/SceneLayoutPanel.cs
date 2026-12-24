using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using RSyncStageCraft.Adapters;
using RSyncStageCraft.Core.Connection;
using RSyncStageCraft.Core.Furniture;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Ui;

internal sealed partial class SceneToolsPanel
{
    private readonly StorageFolderPicker browser = StorageFolderPicker.ForThisPc();
    private readonly HashSet<RscObjectId> selected = [];
    private LayoutScope scope = DefaultScope;
    private SharedLayout? loaded;
    private LayoutExport? export;
    private LayoutCompatibility? compatibility;
    private LayoutGeometry? geometry;
    private readonly LayoutOffsetDraft offsets = new();
    private bool placing;
    private bool exporting;
    private string fileName = "";
    private Func<bool>? storageGuard;
    private LayoutPreview? placement;
    private sealed record FileResult(SharedLayout File, LayoutCompatibility? Review = null);
    private Task<FileResult?>? fileTask;
    private CancellationTokenSource? inspecting;
    private float radius = SharedLayout.DefaultRadius;
    private float angle;
    private bool relative, shown;
    internal bool DialogOpen => browser.IsOpen;
    private bool fileStale, saving;

    internal void Close()
    {
        Invalidate();
        // Drain the active reader or writer before disposing any plugin services.
        if (fileTask != null)
        {
            try { fileTask?.GetAwaiter().GetResult(); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { }
            inspecting?.Dispose();
            inspecting = null;
        }
        browser.Dispose();
        library.Dispose();
        shown = false;
    }

    internal void EndFrame()
    {
        try { DrawDialogs(); }
        finally
        {
            if (!DialogOpen || browser.Collision == null || Context != Access.Ready)
                StorageFolderPickerView.DismissConflict();
            shown = false;
        }
    }

    private void DrawDialogs()
    {
        if (LayoutsOpen && SameContext) DrawLayoutWindow();
        if (!SameContext)
        {
            Invalidate();
        }
        else if (!shown && !LayoutsOpen)
        {
            // A late preview must not arm a hidden confirmation. Keep observing submitted mutations.
            if (command != null) reviewDismissed = true;
            Dismiss();
            reviewConfirmed = false;
            browser.Close();
            if (!saving && fileTask != null)
            {
                fileStale = true;
                inspecting?.Cancel();
            }
        }
        else if (DialogOpen && Context == Access.Ready)
        {
            if (storageGuard?.Invoke() != true)
            {
                browser.Close();
                message = "Storage changed. Choose a file again.";
                return;
            }
            browser.KeepOpen();
            browser.Draw();
            if (browser.ChosenFile is { } path && Context == Access.Ready)
            {
                if (!browser.Saving) RunFile(path, null);
                else if (ValidateExport()) RunFile(path, export!.File);
                // The writer now owns its ticket, which can include an entire previous file.
                browser.Close();
            }
            else if (browser.DirectSave && browser.IsOpen && browser.Collision == null)
            {
                message = browser.ListError ?? "Cannot verify the destination. Check the file name.";
                browser.Close();
            }
            else if (browser.Error != null)
                message = "Could not show the layout browser.";
            if (!DialogOpen)
            {
                browser.StorageGuard = null;
                if (fileTask == null) storageGuard = null;
            }
        }
    }

    private void ResetLayouts()
    {
        LayoutsOpen = clearOptions = false;
        library.Close();
        libraryGuard = null;
        browser.Close();
        inspecting?.Cancel();
        if (fileTask != null) fileStale = true;
        selected.Clear();
        visibleRows.Clear();
        exporting = false;
        exportSearch.Clear();
        pivotMember = null;
        compatibility = null;
        storageGuard = null;
        browser.StorageGuard = null;
        library.StorageGuard = null;
        loaded = null;
        relative = false;
        angle = 0;
    }

    private Func<bool> StorageCheck()
    {
        var storage = connection.Storage;
        var current = storage.Sessions.Current;
        var root = storage.ActiveRoot;
        return () => current != null && ReferenceEquals(current, storage.Sessions.Current) &&
            root == storage.ActiveRoot && !storage.Switching && !storage.MoveRunning;
    }

    private void Browse(SharedLayout? save, bool direct = false)
    {
        if (DialogOpen || fileTask != null) return;
        storageGuard = StorageCheck();
        if (!storageGuard())
        {
            message = "Wait for storage to become available, then try again.";
            return;
        }
        message = "";
        browser.StorageGuard = storageGuard;
        browser.ProtectedPath = protectedPath;
        if (direct) browser.SaveInScene(saveName, SceneFolder);
        else
        {
            browser.OpenLayout(save != null, SceneFolder, folders: true);
            if (save != null && !string.IsNullOrWhiteSpace(saveName)) browser.FileName = saveName;
        }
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
        fileName = Path.GetFileName(path);
        var ticket = browser.Replacement;
        var guard = browser.WriteGuard;
        if (save != null && (ticket == null || guard == null))
        {
            message = "Cannot verify this destination. Choose the file again.";
            return;
        }
        var valid = storageGuard;
        var sessions = connection.Storage.Sessions;
        fileTask = Task.Run<FileResult?>(() =>
        {
            using var held = sessions.Capture();
            if (held == null || valid?.Invoke() != true) throw new IOException();
            if (save == null) return new FileResult(SharedLayout.Read(path));
            save.Write(path, ticket, guard);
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
        // Report storage failures even after a disconnect, without dismissing a new scene's controls.
        if (fileStale && task.IsCompletedSuccessfully)
        {
            message = $"Saved {fileName}.";
            return;
        }
        if (saving || !task.IsCompletedSuccessfully) storageGuard = null;
        if (!task.IsCompletedSuccessfully)
        {
            var error = task.Exception?.InnerException;
            message = saving ? error is LayoutRecoveryException recovery ? recovery.Message :
                "Could not save. Check the destination and permissions, or save a copy."
                : inspected ? "Compatibility check interrupted. Reopen the layout."
                : error switch
                {
                    LayoutTooLargeException => "This file exceeds the 16 MiB layout limit.",
                    InvalidDataException or System.Text.Json.JsonException => "Invalid or unsupported RSC layout. Nothing imported.",
                    _ => "Cannot read this file. Check its location and permissions.",
                };
            return;
        }
        if (task.Result is { } result)
        {
            if (storageGuard?.Invoke() != true)
            {
                message = "Storage changed. Reopen the layout.";
                return;
            }
            if (result.Review == null)
            {
                inspecting = new();
                var token = inspecting.Token;
                var resolver = connection.Resolver;
                fileTask = Task.Run<FileResult?>(() => new FileResult(result.File,
                    LayoutCompatibility.Inspect(result.File.Original, resolver, token)), token);
                ObserveFailure(fileTask);
                return;
            }
            loaded = result.File;
            sourceName = PlaceName(loaded.Original.Source, layoutZone(loaded.Original.Source.TerritoryId));
            compatibility = result.Review;
            relative = false;
            angle = 0;
            message = "";
        }
        else
        {
            Dismiss();
            exporting = false;
            library.Close();
            message = $"Saved {fileName}.";
        }
    }

    internal static bool CanPreview(SceneLocation source, SceneLocation destination, bool relative) =>
        relative || source == destination;

    internal static Vector3? LayoutPlayer(PlayerPose? sample, SceneLocation location) =>
        location.IsValid && sample != null && sample.Scene == location &&
        FurnitureTransforms.IsValidPosition(sample.Position) ? sample.Position : null;


    private void FolderButton()
    {
        if (ImGui.Button("Scene folder"))
        {
            try
            {
                var directory = SceneFolder();
                if (directory == null || !new StorageFolderSource().Exists(directory))
                {
                    message = "Scene folder unavailable. Open the layout browser to initialize it.";
                    return;
                }
                using var held = LayoutWriteTicket.HoldSceneDirectory(directory);
                if (SceneFolder() != directory) throw new IOException();
                message = StorageSection.OpenFolder(directory) ?? "";
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                message = "Cannot verify the Scene folder.";
            }
        }
    }

    private bool ImportReady => compatibility?.Ready(connection.Resolver) == true && storageGuard?.Invoke() == true;

    private void DrawImport()
    {
        var source = loaded!.Original.Source;
        var summary = compatibility!;
        ImGui.TextUnformatted(fileName);
        Counts(summary.Furniture, summary.Lights);
        ImGui.TextWrapped(sourceName);
        HumanLookControls.Info(Address(source));
        if (summary.Silent != 0) ImGui.TextDisabled($"Sound unavailable for {summary.Silent} furnishing(s).");
        if (!ImportReady)
        {
            if (summary.Unsupported != 0)
            {
                ImGui.TextColored(Warning, $"{summary.Unsupported} unsupported on this client. Import blocked.");
                foreach (var reason in summary.Reasons) ImGui.TextWrapped(reason);
            }
            else ImGui.TextWrapped("Storage or compatibility changed. Reopen the file.");
        }
        else
        {
            ImGui.TextDisabled("Supported on this client");
            using (ImRaii.Disabled(source != here))
                if (ImGui.RadioButton("Original", !relative && source == here)) relative = false;
            ImGui.SameLine();
            if (ImGui.RadioButton("Relative to me", relative)) relative = true;
            if (source != here)
                ImGui.TextWrapped("Original requires the exact source location. Use Relative to me here.");

            using (ImRaii.Disabled(!CanPreview(source, here, relative)))
                if (ImGui.Button("Preview"))
                {
                    placing = true;
                    offsets.Capture(relative ? LayoutPlayer(pose(), here) : null);
                    PreparePlacement();
                }
            ImGui.SameLine();
        }
        if (ImGui.Button("Deselect"))
        {
            ForgetLayout();
        }
    }

    private void PreparePlacement()
    {
        moving = false;
        drag = null;
        placement = offsets.Place(loaded!, here, relative, angle);
        geometry = placement == null ? null : new(placement, relative ? offsets.Target!.Value : loaded!.Anchor);
        message = placement == null ? "Check your location, position and rotation." : "";
    }

    private bool DrawTurns()
    {
        ImGui.TextUnformatted("Turn (degrees)");
        var changed = ScrubControls.Bar("layout-turn", ref angle, 0, 360, "%.2f",
            "Turn around the layout pivot. 360° matches 0°.", ImGui.GetContentRegionAvail().X,
            connection.Configuration.Building.Degrees, offsets.Wheel);
        if (ImGui.SmallButton("−90°")) { angle = LayoutGeometry.Turn(angle, -1); changed = true; }
        ImGui.SameLine();
        if (ImGui.SmallButton("−15°")) { angle = LayoutGeometry.Turn(angle - 15, 0); changed = true; }
        ImGui.SameLine();
        if (ImGui.SmallButton("Reset turn")) { angle = 0; changed = true; }
        ImGui.SameLine();
        if (ImGui.SmallButton("+15°")) { angle = LayoutGeometry.Turn(angle + 15, 0); changed = true; }
        ImGui.SameLine();
        if (ImGui.SmallButton("+90°")) { angle = LayoutGeometry.Turn(angle, 1); changed = true; }
        if (changed && float.IsFinite(angle) && (angle < 0 || angle > 360))
            angle = FurnitureTransformDraft.NormalizeDegrees(angle);
        return changed;
    }

    internal static string Address(SceneLocation value) => value.Housing is { } h
        ? $"Territory {value.TerritoryId}, world {h.WorldId}, ward {h.Ward}, plot {h.Plot}, room {h.Room}, division {h.Division}" +
            (h.Workshop ? ", workshop" : "")
        : $"Territory {value.TerritoryId}";

    private void DrawPreview()
    {
        if (export != null)
        {
            ImGui.TextUnformatted("Save layout");
            DrawSaveName();
            ImGui.TextWrapped(PlaceName(here, location()?.Names.Zone));
            if (pivot == LayoutPivot.Player)
                ImGui.TextColored(Warning, "The pivot saves your exact in-game position.");
            ImGui.TextWrapped("Includes the source address and may include objects placed by other players.");
            if (hiddenAtPreview > 0) ImGui.TextDisabled($"Hidden when previewed: {hiddenAtPreview}");
            using (ImRaii.Disabled(string.IsNullOrWhiteSpace(saveName)))
                if (ImGui.Button("Save") && ValidateExport())
                {
                    Browse(export.File, direct: true);
                    return;
                }
            ImGui.SameLine();
            if (ImGui.Button("Browse…") && ValidateExport())
            {
                Browse(export.File);
                return;
            }
        }
        else
        {
            ImGui.TextUnformatted(fileName);
            using (ImRaii.Disabled(loaded!.Original.Source != here))
                if (ImGui.RadioButton("Original", !relative) && relative)
                {
                    relative = false;
                    offsets.Capture(null);
                    angle = 0;
                    PreparePlacement();
                }
            ImGui.SameLine();
            if (ImGui.RadioButton("Relative to me", relative) && !relative)
            {
                relative = true;
                offsets.Capture(LayoutPlayer(pose(), here));
                PreparePlacement();
            }
            if (relative)
            {
                var gizmoChanged = DragPivot();
                using var disabled = ImRaii.Disabled(drag != null);
                offsets.Wheel.BeginPreviewFrame(ImGui.GetFrameCount());
                ImGui.TextUnformatted("Position offset");
                HumanLookControls.Info("World axes from the captured position. Y adjusts height. Moving your character leaves the pivot fixed.");
                var changed = ScrubControls.LayoutOffset(ref offsets.Value, connection.Configuration.Building.Distance, offsets.Wheel);
                if (ImGui.SmallButton("Move pivot to me"))
                {
                    offsets.Capture(LayoutPlayer(pose(), here));
                    changed = true;
                }
                ImGui.SameLine();
                if (ImGui.SmallButton("Reset position"))
                {
                    offsets.Reset();
                    changed = true;
                }
                if (ImGui.Checkbox("Show gizmo", ref showPivot)) gizmoUnavailable = false;
                HumanLookControls.Info("Drag the arrows to move or the ring to turn the preview. Hold Shift to bypass snapping.");
                if (gizmoUnavailable) ImGui.TextColored(Warning, "Gizmo unavailable. Use position and turn.");
                ImGui.Separator();
                changed |= DrawTurns();
                offsets.Wheel.EndFrame();
                if (changed || gizmoChanged || moving || drag != null)
                {
                    if (drag != null || offsets.Wheel.FieldActive)
                    {
                        moving = true;
                        placement = null;
                        geometry = null;
                        motion ??= new(new LayoutGeometry(loaded.Original, loaded.Anchor));
                        if (offsets.Target is { } target && motion.Update(target, angle))
                            DrawMarkers(motion.Markers, motion.Outline, target);
                        else ImGui.TextColored(Warning, "Outside valid placement range.");
                        return;
                    }
                    PreparePlacement();
                }
            }
            if (placement == null)
            {
                if (ImGui.Button("Cancel")) Dismiss();
                return;
            }
            ImGui.TextColored(Warning, "New objects may overlap existing work.");
            if (!ImportReady)
            {
                Dismiss();
                return;
            }
            var preview = placement;
            if (ImGui.Button($"Place {preview.Objects.Count} objects"))
            {
                Start(t => Operations.ImportFromPreviewAsync(here, preview, true, serial, t));
                return;
            }
        }
        CancelButton();
        if (geometry is not { } shape) return;
        Counts(shape.Furniture, shape.Markers.Length - shape.Furniture);
        HumanLookControls.Info($"Pivot: {shape.Pivot.X:F2}, {shape.Pivot.Y:F2}, {shape.Pivot.Z:F2}\n{Address(here)}\n" +
            "Cyan arrows show facing, gold squares mark lights and the cross marks the pivot. The outline covers object origins only.");
        DrawMarkers(shape.Markers, shape.Outline, shape.Pivot);
    }
}

// Rotation always acts around the translated pivot. Moving the player does not move a reviewed layout.
internal sealed class LayoutOffsetDraft
{
    private Vector3? origin;
    internal Vector3 Value;
    internal WheelGesture Wheel { get; private set; } = new();
    internal Vector3? Target => origin + Value is { } point && FurnitureTransforms.IsValidPosition(point) ? point : null;

    internal void Capture(Vector3? position)
    {
        origin = position;
        Reset();
    }

    internal void Reset()
    {
        Value = Vector3.Zero;
        Wheel = new();
    }

    internal LayoutPreview? Place(SharedLayout layout, SceneLocation here, bool relative, float degrees)
    {
        if (!relative) return layout.Place(here, null, 0);
        if (Target is not { } target || !float.IsFinite(degrees)) return null;
        return layout.Place(here, target, LayoutGeometry.Turn(degrees, 0) * (MathF.PI / 180));
    }
}
