using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using RSyncStageCraft.Core.Connection;
using RSyncStageCraft.Core.Furniture;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Ui;

internal sealed partial class FurnitureWindow
{
    private BuildingPreferences Preferences => connection.Configuration.Building;
    private bool favoritesOnly;
    private bool savedPreferences = true;
    private BuildingCopy? clipboard;
    private long clipboardSession;
    internal bool BuildingFocused { get; private set; }
    private PasteFields fields = new();
    private EditContext? pasteTarget;
    private bool pasteUnchanged;
    private int pasteSelection;
    private PendingCopy? duplicate;

    private sealed record PendingCopy(Task<ServerCommandResult> Request, EditContext Source, int Selection, long Deadline);

    private void DrawStar(string identity)
    {
        using var id = ImRaii.PushId(identity);
        var favorite = Preferences.Favorites.Contains(identity);
        using (ImRaii.PushFont(UiBuilder.IconFont))
        using (ImRaii.PushColor(ImGuiCol.Text, favorite ? new Vector4(1, .8f, .25f, 1) : new Vector4(.55f, .55f, .55f, 1)))
        {
            if (ImGui.Button(FontAwesomeIcon.Star.ToIconString()))
            {
                if (!Preferences.Favorites.Add(identity))
                    Preferences.Favorites.Remove(identity);
                browser.RefreshFavorites();
                savedPreferences = connection.SaveBuildingPreferences();
            }
        }
        HumanLookControls.ItemTooltip(favorite ? "Remove from favorites" : "Add to favorites");
    }

    private bool Ready(AuthoritativeObjectState target) =>
        !ActionPending && connection.Service.Status.IsConnected && connection.Gizmo.View.CanEdit &&
        selection.Selected == target.ObjectId && connection.Current(target.ObjectId) == target &&
        location()?.Scene == target.Location;

    // The popup and editor share the same check. Polling never queues a future mutation.
    internal string? DuplicateBlock(AuthoritativeObjectState source) =>
        DuplicateBlock(source, browser, connection.Resolver.Catalog);

    internal static string? DuplicateBlock(AuthoritativeObjectState source, FurnitureCatalogBrowser browser,
        FurnitureCatalog catalog)
    {
        if (source is LightState) return null;
        const string unavailable = "This furnishing cannot be drawn on this client.";
        if (source is not FurnitureState furniture) return unavailable;
        var id = furniture.FurnitureIdentity;
        if (catalog.Find(id).Row == null) return unavailable;
        if (browser.Inspected(id) == null) browser.Poll(id, scan: false);
        return browser.Inspected(id)?.IsSupported switch
        {
            true => null,
            false => unavailable,
            null => "Checking compatibility…",
        };
    }

    private void Duplicate(AuthoritativeObjectState source)
    {
        if (!Ready(source) || DuplicateBlock(source) != null || EditControls.ContextOf(connection, source, location()?.Scene) is not { } context)
            return;
        deletion.Disarm();
        var request = connection.Editor.DuplicateAsync(context.Scene, source);
        duplicate = new(request, context, selection.Changes, Environment.TickCount64 + 30000);
        Send(request, "Duplicated in place.");
    }

    internal static bool CanSelectDuplicate(EditContext source, int initialSelection, EditContext? current, int changes) =>
        changes == initialSelection && current == source && source.Session != 0;

    // Selection belongs to the UI thread. A successful reply can precede the scene event.
    private void ObserveDuplicate(SceneLocation? scene)
    {
        if (clipboardSession != connection.Service.SessionSerial || !connection.Service.Status.IsConnected)
            clipboard = null;
        if (duplicate is not { } copy)
            return;
        var current = EditControls.ContextOf(connection, SelectedHere(selection.Selected, scene), scene);
        if (!CanSelectDuplicate(copy.Source, copy.Selection, current, selection.Changes) || !connection.Service.Status.IsConnected ||
            Environment.TickCount64 > copy.Deadline || !connection.Gizmo.View.CanEdit || edits.IsOpen)
        {
            duplicate = null;
            return;
        }
        if (!copy.Request.IsCompleted)
            return;
        if (!copy.Request.IsCompletedSuccessfully ||
            copy.Request.Result is not { Completed: true, Completion: { Kind: ObjectMutationCompletionKind.Create, State: { } created } }
            || created.Location != scene || created.ObjectId == copy.Source.ObjectId)
        {
            duplicate = null;
            return;
        }
        if (SelectedHere(created.ObjectId, scene) != created)
            return;
        duplicate = null;
        selection.Select(created.ObjectId);
        selection.BringToFront();
    }

    internal static bool CanUseShortcut(bool enabled, bool focused, bool typing, bool active, bool popup) =>
        enabled && focused && !typing && !active && !popup;

    private void DrawBuildingTools(AuthoritativeObjectState target)
    {
        DrawMessages();
        var io = ImGui.GetIO();
        BuildingFocused = CanUseShortcut(Preferences.Shortcuts, ImGui.IsWindowFocused(), io.WantTextInput,
            edits.IsOpen, ImGui.IsPopupOpen("", ImGuiPopupFlags.AnyPopup));
        var keys = BuildingFocused && io.KeyCtrl && !io.KeyShift && !io.KeyAlt && !io.KeySuper &&
            !ImGui.IsMouseDown(ImGuiMouseButton.Left);
        var ready = Ready(target);
        using (ImRaii.Disabled(!ready))
        {
            var blocked = DuplicateBlock(target);
            var supported = blocked == null;
            using (ImRaii.Disabled(!supported))
                if (ImGui.Button("Duplicate") || (supported && ready && keys && ImGui.IsKeyPressed(ImGuiKey.D, false)))
                    Duplicate(target);
            HumanLookControls.ItemTooltip(blocked ?? "Creates a new copy at the exact same position.");
            ImGui.SameLine();
            if (ImGui.Button("Copy") || (ready && keys && ImGui.IsKeyPressed(ImGuiKey.C, false)))
            {
                clipboard = BuildingCopy.From(target);
                clipboardSession = connection.Service.SessionSerial;
                message = ActionFeedback.Create("Properties copied.", true, Environment.TickCount64);
            }
            HumanLookControls.ItemTooltip("Copy properties inside RSC.");
            ImGui.SameLine();
            using var unavailable = ImRaii.Disabled(clipboard is null);
            var open = ImGui.Button("Paste…") || (ready && keys && ImGui.IsKeyPressed(ImGuiKey.V, false));
            if (clipboard is not null && open)
            {
                fields = new PasteFields { Dye = CanDye(target, clipboard) };
                pasteTarget = EditControls.ContextOf(connection, target, location()?.Scene);
                pasteUnchanged = false;
                pasteSelection = selection.Changes;
                ImGui.OpenPopup("Paste properties");
            }
        }
        DrawPaste(target);
        if (ImGui.CollapsingHeader("Building options"))
            DrawOptions();
        if (!savedPreferences)
            ImGui.TextColored(Bad, "Could not save building preferences.");
    }

    private bool CanDye(AuthoritativeObjectState target, BuildingCopy copy) =>
        target is FurnitureState item && copy.Dye is { } dye &&
        connection.Resolver.Catalog.Find(item.FurnitureIdentity).Row is { IsDyeable: true } &&
        (dye == 0 || connection.Stains.TryGet(dye, out _));

    private void DrawPaste(AuthoritativeObjectState target)
    {
        using var popup = ImRaii.Popup("Paste properties");
        if (!popup.Success)
            return;
        if (clipboard is not { } copy || !Ready(target) || pasteSelection != selection.Changes ||
            pasteTarget is null || pasteTarget != EditControls.ContextOf(connection, target, location()?.Scene))
        {
            ImGui.CloseCurrentPopup();
            return;
        }
        ImGui.Checkbox("Position", ref fields.Position);
        if (target is FurnitureState && copy.Rotation.HasValue)
        {
            ImGui.Checkbox("Rotation", ref fields.Rotation);
            if (CanDye(target, copy))
                ImGui.Checkbox("Dye", ref fields.Dye);
            else
                fields.Dye = false;
            if (fields.Dye && (fields.Position || fields.Rotation))
                ImGui.TextDisabled("Dye saves separately after movement.");
        }
        if (target is LightState && copy.Color.HasValue)
        {
            ImGui.Checkbox("Colour", ref fields.Color);
            ImGui.Checkbox("Brightness", ref fields.Intensity);
            ImGui.Checkbox("Range", ref fields.Range);
        }
        ImGui.TextDisabled("Undo covers movement and rotation only.");
        if (ImGui.Button("Paste") && Ready(target))
        {
            deletion.Disarm();
            if (Paste(target, copy))
                ImGui.CloseCurrentPopup();
            else
                pasteUnchanged = true;
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel"))
            ImGui.CloseCurrentPopup();
        if (pasteUnchanged)
            ImGui.TextDisabled("No change sent. Check the selection and values.");
    }

    private bool Paste(AuthoritativeObjectState target, BuildingCopy copy)
    {
        if (target is LightState light)
        {
            var patch = copy.LightPatch(light, fields);
            return patch.IsValid && connection.Gizmo.ApplyLight(light, patch);
        }
        var item = (FurnitureState)target;
        var (position, rotation, dye) = copy.FurniturePatch(item, fields);
        if (FurnitureTransforms.SameTransform(PositionOf(item), FurnitureLocalObjectHost.ToQuaternion(item.Rotation), position, rotation))
            return dye is { } stain && PickDye(item, stain, fromPicker: false);
        return connection.Gizmo.ApplyTransform(item, position, rotation, stainAfterTransform: dye);
    }

    private void DrawOptions()
    {
        var p = Preferences;
        var position = p.SnapPosition;
        var rotation = p.SnapRotation;
        var shortcuts = p.Shortcuts;
        var changed = ImGui.Checkbox("Snap position", ref position);
        using (var distance = ImRaii.Combo("Yalms", $"{p.Distance:g}"))
            if (distance.Success)
                foreach (var value in BuildingPreferences.Distances)
                    if (ImGui.Selectable($"{value:g}", p.Distance == value))
                    {
                        p.Distance = value;
                        changed = true;
                    }
        changed |= ImGui.Checkbox("Snap rotation", ref rotation);
        using (var angle = ImRaii.Combo("Degrees", $"{p.Degrees}"))
            if (angle.Success)
                foreach (var value in BuildingPreferences.Angles)
                    if (ImGui.Selectable($"{value}", p.Degrees == value))
                    {
                        p.Degrees = value;
                        changed = true;
                    }
        if (ImGui.RadioButton("Relative", !p.World))
        {
            p.World = false;
            changed = true;
        }
        ImGui.SameLine();
        if (ImGui.RadioButton("World", p.World))
        {
            p.World = true;
            changed = true;
        }
        changed |= ImGui.Checkbox("Building shortcuts", ref shortcuts);
        ImGui.TextWrapped("Ctrl+D duplicate, Ctrl+C copy, Ctrl+V paste options. Hold Shift while dragging to bypass snapping.");
        if (!changed)
            return;
        p.SnapPosition = position;
        p.SnapRotation = rotation;
        p.Shortcuts = shortcuts;
        savedPreferences = connection.SaveBuildingPreferences();
    }
}
