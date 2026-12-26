using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using RSyncStageCraft.Adapters;
using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Furniture;
using RSyncStageCraft.Core.Lights;
using RSyncStageCraft.Core.Protocol;
using RSyncStageCraft.Core.Receiver;

namespace RSyncStageCraft.Ui;

/// <summary>
/// Draw the selected editor once per frame through <see cref="ActorWindow.DrawSelectedHere"/> or
/// <see cref="FurnitureWindow.DrawSelectedHere"/>. The same ownership rules and send path apply when the main
/// window is closed.
/// <para>Cancel the edit before closing so focus loss cannot commit a field. <see cref="OnClose"/> clears
/// selection when Esc closes the editor.</para>
/// <para>Clear the gizmo on first placement. Camera and object motion update only the off-screen notice.
/// Input handling and drawing must use the same rectangle.</para>
/// </summary>
internal sealed class ObjectControlsWindow : Window
{
    internal const string OffScreenText = "The selected object is off screen.";
    internal const string NothingSelected = "Nothing is selected.";

    // The input pre-pass needs the restored position before ImGui.Begin. Use one
    // position authority and leave the adaptive height out of ImGui's settings.
    private const ImGuiWindowFlags BaseFlags =
        ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoCollapse;

    private readonly ObjectPanelHeight height = new();
    private readonly PluginConnection connection;
    private readonly SelectionCoordinator selection;
    private readonly ActorWindow actors;
    private readonly FurnitureWindow furniture;
    private readonly RscWindowTracker windows;
    private readonly ObjectControlsPlacement placement = new();
    private AuthoritativeObjectState? selectedState;
    private string? selectedName;
    private int lastSelection = -1;
    private (RscObjectId Target, Vector2 Position)? prepared;
    private int cameraFrame = -1;
    private RscObjectId? cameraTarget;
    private (Vector2? Screen, bool Ready, ScreenRect Viewport, float? Radius) projected;

    internal ObjectControlsWindow(PluginConnection connection, SelectionCoordinator selection, ActorWindow actors,
        FurnitureWindow furniture, RscWindowTracker windows)
        : base(ObjectControlsTitle.Default, BaseFlags)
    {
        this.connection = connection;
        this.selection = selection;
        this.actors = actors;
        this.furniture = furniture;
        this.windows = windows;
        ShowCloseButton = true;
        RespectCloseHotkey = true;
        AllowPinning = false;
        // A click-through window could not be focused or clicked.
        AllowClickthrough = false;
        AllowBackgroundBlur = false;
        SizeCondition = ImGuiCond.Always;
        PositionCondition = ImGuiCond.Always;
    }

    /// <summary>The overlays' visibility, from this window's open state only (<see cref="GizmoVisibility"/>).</summary>
    internal bool GizmoShown => GizmoVisibility.Shown(IsOpen && !Suppressed);
    internal bool Suppressed { get; set; }
    public override bool DrawConditions() => !Suppressed;

    /// <summary>The placement model (tests and the pre-pass read it).</summary>
    internal ObjectControlsPlacement Placement => placement;

    /// <summary>This frame's rectangle, as the pre-pass fixed it, or null (closed, being dragged, or not prepared).</summary>
    internal ScreenRect? PreparedRect => prepared is { } fixedHere ? ScreenRect.Of(fixedHere.Position, PlacementSize()) : null;

    /// <summary>
    /// The plugin's pre-pass, after the per-frame checks and before the
    /// overlays: fixes this frame's position for the selected target, so the
    /// input claim tests the rectangle that is drawn.
    /// </summary>
    internal void Prepare()
    {
        connection.ShowGizmo.Observe(selection.Selected, selection.Changes, connection.Service.SessionSerial);
        prepared = null;
        if (!IsOpen || selection.Selected is not { } target)
            return;
        RefreshIdentity(target);
        placement.Select(target);
        if (ObserveDrag())
            return;
        prepared = (target, PlaceNow(target));
    }

    public override void PreDraw()
    {
        connection.ShowGizmo.Observe(selection.Selected, selection.Changes, connection.Service.SessionSerial);
        if (prepared is null || prepared.Value.Target != selection.Selected)
            RefreshIdentity(selection.Selected);
        Size = PlacementSize() / ImGuiHelpers.GlobalScale;
        PositionCondition = ImGuiCond.Always;
        if (selection.Selected is not { } target)
        {
            Position = null;
            return;
        }
        placement.Select(target);
        // A stored Position with Always is applied every frame and would pin the window while the player drags it.
        if (ObserveDrag())
        {
            Position = null;
            return;
        }
        // Opened by a row click during the windows' draw, or the target changed after the pre-pass: place it here.
        Position = prepared is { } fixedHere && fixedHere.Target == target ? fixedHere.Position : PlaceNow(target);
    }

    public override void Draw()
    {
        windows.Record(RscWindowTracker.ObjectControls, ImGuiWindowState.CurrentWindow(), ImGui.GetWindowPos(), ImGui.GetWindowSize());
        ScrubControls.BeginFrame(EditControls.CurrentContext(connection, selectedState), selection.Changes);
        try
        {
            // Handle the press before the editor sees an inactive field and commits it.
            if (ImGuiWindowState.TitleBarClosePressed())
            {
                CloseNow();
                return;
            }
            // Re-checked here: the main window's tab change can clear the selection in this frame.
            if (selection.Selected is not { } target)
            {
                ImGui.TextDisabled(NothingSelected);
                return;
            }
            if (lastSelection != selection.Changes)
            {
                ImGui.SetScrollY(0);
                lastSelection = selection.Changes;
            }
            var human = selection.SelectedIsHuman;
            var state = selectedState;
            var current = selection.Changes;
            DrawHeightGrip();
            DrawIdentity(target, human, state);
            if (positionSaveFailed)
                ImGui.TextWrapped("Window position could not be saved.");
            if (placement.OffScreen)
                ImGui.TextDisabled(OffScreenText);
            using var id = ImRaii.PushId("rsc-object-controls-editor");
            if (human || state is ActorState)
                actors.DrawSelectedHere();
            else
                furniture.DrawSelectedHere();
            // Cursor position already includes scrolling. Measure after all optional building rows.
            height.Measure(current, ImGui.GetCursorPos().Y + ImGui.GetStyle().WindowPadding.Y, ImGuiHelpers.GlobalScale);
        }
        finally
        {
            ScrubControls.EndFrame();
        }
    }

    /// <summary>Esc and gamepad cancellation follow the same discard path as the title bar X.</summary>
    public override void OnClose()
    {
        if (selection.Selected is not null)
            CloseNow();
        prepared = null;
        base.OnClose();
    }

    /// <summary>The owning editor's open edit is cancelled and its draft reset, then the selection is cleared.</summary>
    private void CloseNow()
    {
        if (selection.Selected is { } target)
        {
            if (selection.SelectedIsHuman || StateOf(target) is ActorState)
                actors.DiscardEdits();
            else
                furniture.DiscardEdits();
        }
        selection.Select(null);
    }

    private void RefreshIdentity(RscObjectId? selected)
    {
        selectedState = selected is not { } target ? null
            : selection.SelectedIsHuman
                ? connection.Runtime.HumanActors.Read().Humans.FirstOrDefault(candidate => candidate.ObjectId == target)
                : StateOf(target);
        var name = selectedState?.CustomName ?? selectedState switch
        {
            HumanActorState human => SceneHere.HumanLabel(human),
            ActorState actor => connection.ActorCatalog.TryGet(actor.BNpcBaseId, out var entry)
                ? entry.DisplayName : $"Creature #{actor.BNpcBaseId}",
            FurnitureState item => connection.Resolver.Catalog.Find(item.FurnitureIdentity).Row?.Name ?? item.FurnitureIdentity,
            LightState => "Point light",
            _ => null,
        };
        if (name == selectedName)
            return;
        selectedName = name;
        WindowName = ObjectControlsTitle.For(name);
    }

    private static void Heading(string text)
    {
        ImGui.PushTextWrapPos(0);
        ImGui.TextUnformatted(text);
        ImGui.PopTextWrapPos();
    }

    private void DrawIdentity(RscObjectId target, bool human, AuthoritativeObjectState? state)
    {
        var self = connection.Service.SelfUserId;
        if (human)
        {
            var shown = state as HumanActorState;
            var status = connection.HumanShared?.HostStatus.Find(target);
            var dot = ActorStatusDots.ForHuman(status);
            ActorStatusDots.Draw(dot, ImGui.GetTextLineHeight());
            var owner = shown is null ? string.Empty
                : HumanActorsHere.IsEditableBy(shown, self) ? " · yours" : $" · owned by {HumanActorsHere.OwnerLabel(shown)}";
            Heading($"Human · {selectedName ?? "?"}{owner}");
            if (status is { Kind: HumanHostStatusKind.Preparing, Download: { } download })
                DrawDownload(download);
            ActorStatusDots.DrawReason(dot);
            return;
        }
        switch (state)
        {
            case ActorState actor:
            {
                var dot = ActorStatusDots.ForNonHuman(connection.Objects.IsDrawn(actor.ObjectId),
                    ActorStatusDots.ReportFor(connection.Objects.Actors?.Unsupported, actor.ObjectId), ActorNotices.Hidden(connection.CurrentSuppression));
                ActorStatusDots.Draw(dot, ImGui.GetTextLineHeight());
                var owner = ActorOwnership.IsEditableBy(actor, self) ? "yours" : $"owned by {ActorOwnership.OwnerLabel(actor, connection.Service.OwnerDisplayName)}";
                Heading($"{selectedName} (#{actor.BNpcBaseId}) · {owner}");
                ActorStatusDots.DrawReason(dot);
                break;
            }
            case FurnitureState item:
            {
                var dot = ActorStatusDots.ForNonHuman(connection.Objects.IsDrawn(item.ObjectId),
                    connection.Furniture.ReportFor(item), LocalVisibilityReason(target));
                ActorStatusDots.Draw(dot, ImGui.GetTextLineHeight());
                Heading($"Furnishing · {selectedName} · {SceneOwnership.ForShared(item.CreatorId, self)}");
                ActorStatusDots.DrawReason(dot);
                break;
            }
            case LightState light:
            {
                var dot = ActorStatusDots.ForNonHuman(connection.Objects.IsDrawn(light.ObjectId),
                    ActorStatusDots.ReportFor(connection.Objects.Unsupported, light.ObjectId), LocalVisibilityReason(target));
                ActorStatusDots.Draw(dot, ImGui.GetTextLineHeight());
                Heading($"Light · {selectedName} · {SceneOwnership.ForShared(light.CreatorId, self)}");
                ActorStatusDots.DrawReason(dot);
                break;
            }
            default:
                ImGui.TextDisabled(SelectionCoordinator.GoneNotice);
                break;
        }
    }

    private string? LocalVisibilityReason(RscObjectId id) =>
        connection.Runtime.Visibility?.RetirementUncertain(id) == true ? "Local cleanup unconfirmed. Reveal blocked for this session."
        : connection.Runtime.IsHidden(id) ? "Hidden locally. Shared edits still apply." : null;

    /// <summary>
    /// The Download bar while a reliable total exists
    /// (files finished, plus the current file's part while it downloads with a
    /// declared length, and the whole file once received and verifying), labelled with the download only, never Ready. Before the
    /// manifest there is no total: the stage text below stands alone, because
    /// the bundled ImGui's progress bar has no indeterminate mode.
    /// </summary>
    internal static void DrawDownload(HumanDownloadStatus download)
    {
        if (download.Fraction is { } fraction)
            ImGui.ProgressBar((float)fraction, new Vector2(-1, 0), download.BarLabel);
    }

    /// <summary>
    /// ImGui's moving window being this window is the player's drag (never
    /// just an active item: every field here is one). When it ends, the
    /// screen position is kept only if the window moved. True while it is dragged.
    /// </summary>
    private bool ObserveDrag()
    {
        var handle = windows.LastHandle(RscWindowTracker.ObjectControls);
        var lastRect = windows.LastRect(RscWindowTracker.ObjectControls);
        if (ImGuiWindowState.Moving(handle))
        {
            if (lastRect is { } rect)
                placement.BeginDrag(rect.Min);
            return true;
        }
        if (placement.Dragging && lastRect is { } moved && placement.EndDrag(moved.Min))
            RememberPosition();
        return false;
    }

    private Vector2 PlaceNow(RscObjectId target)
    {
        var (screen, ready, viewport, radius) = Project(target);
        var first = placement.Last == null;
        var restored = first ? ObjectControlsPlacement.Restore(connection.Configuration.ObjectControlsPosition,
            ImGui.GetMainViewport().Pos) : null;
        var position = placement.Place(screen, ready, viewport, PlacementSize(restored), Held(), radius, restored);
        if (first && restored == null && viewport.Size.X > 0 && viewport.Size.Y > 0)
            RememberPosition();
        return position;
    }

    private void RememberPosition()
    {
        var saved = placement.Capture(ImGui.GetMainViewport().Pos);
        if (saved == null || connection.Configuration.ObjectControlsPosition == saved) return;
        connection.Configuration.ObjectControlsPosition = saved;
        positionSaveFailed = !connection.SaveBuildingPreferences();
    }

    private bool positionSaveFailed;

    /// <summary>Screen pixels for both the placement model and the input claim.</summary>
    private Vector2 PlacementSize(Vector2? restored = null) =>
        height.Size(selection.Changes, selectedState?.Kind, ImGuiHelpers.GlobalScale,
            ImGui.GetMainViewport().Size, (placement.Last ?? restored)?.Y - ImGui.GetMainViewport().Pos.Y);

    // Keep native corner resizing disabled. Changes are applied in the next pre-pass so
    // the overlay and window always use the same rectangle.
    private void DrawHeightGrip()
    {
        var scale = ImGuiHelpers.GlobalScale;
        var start = ImGui.GetCursorScreenPos();
        var size = new Vector2(Math.Max(1, ImGui.GetContentRegionAvail().X), 10 * scale);
        ImGui.InvisibleButton("##controls-height", size);
        var middle = start + size / 2;
        var line = new Vector2(Math.Min(26 * scale, size.X / 2), 0);
        ImGui.GetWindowDrawList().AddLine(middle - line, middle + line,
            ImGui.GetColorU32(ImGui.IsItemHovered() ? ImGuiCol.Text : ImGuiCol.TextDisabled), 2 * scale);
        if (ImGui.IsItemHovered())
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeNs);
            ImGui.SetTooltip("Drag vertically to resize. Double-click for automatic height.");
            if (ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
            {
                height.Automatic();
                return;
            }
        }
        if (ImGui.IsItemActive() && ImGui.IsMouseDragging(ImGuiMouseButton.Left))
            height.Resize(ImGui.GetWindowSize().Y + ImGui.GetIO().MouseDelta.Y, scale, ImGui.GetMainViewport().Size.Y);
    }

    private bool Held()
    {
        var handle = windows.LastHandle(RscWindowTracker.ObjectControls);
        if (handle == 0)
            return false;
        nint[] own = [handle];
        var gizmoDragging = connection.Gizmo.View.Phase == FurnitureGizmoPhase.Dragging ||
            connection.HumanGizmo?.View.Phase == HumanGizmoPhase.Dragging;
        return ObjectControlsHold.Held(ImGuiWindowState.Mouse(), windows.LastRect(RscWindowTracker.ObjectControls),
            ImGuiWindowState.Hovered(own), ImGuiWindowState.ItemActive(own), ImGuiWindowState.PopupOpen(own), gizmoDragging);
    }

    /// <summary>
    /// The target projection drives the off-screen notice. Only the initial
    /// placement needs to measure the gizmo's reach.
    /// </summary>
    private (Vector2? Screen, bool Ready, ScreenRect Viewport, float? Radius) Project(RscObjectId target)
    {
        var frame = ImGui.GetFrameCount();
        if (frame == cameraFrame && cameraTarget == target)
            return projected;
        cameraFrame = frame;
        cameraTarget = target;
        var main = ImGui.GetMainViewport();
        var viewport = ScreenRect.Of(main.Pos, main.Size);
        if (!FurnitureGizmoOverlay.TryReadCamera(out var camera))
            return projected = (null, false, viewport, null);
        viewport = ScreenRect.Of(camera.ViewportPosition, camera.ViewportSize);
        if (TargetWorld(target) is not { } world || !GizmoCameraMath.TryProject(camera, world, out var screen))
            return projected = (null, true, viewport, null);
        var yaw = connection.ShowGizmo.LocalAxes ? selectedState switch
        {
            HumanActorState human => human.Yaw,
            ActorState actor => actor.Yaw,
            FurnitureState item => FurnitureTransforms.Yaw(FurnitureLocalObjectHost.ToQuaternion(item.Rotation)),
            _ => 0f,
        } : 0f;
        var radius = placement.Last is null ? GizmoScreenExtent.Radius(camera, world, GizmoScreenExtent.AnyOperation, yaw) : null;
        return projected = (screen, true, viewport, radius);
    }

    /// <summary>Where the target is: a drag's preview while it is dragged, else its desired position (a human not drawn yet included).</summary>
    private Vector3? TargetWorld(RscObjectId target)
    {
        if (selection.SelectedIsHuman)
        {
            if (connection.HumanGizmo?.View is { Phase: HumanGizmoPhase.Dragging, HandlePosition: { } handle })
                return handle;
            return connection.Runtime.HumanActors.Read().Humans.FirstOrDefault(human => human.ObjectId == target) is { } shared
                ? new Vector3(shared.Position.X, shared.Position.Y, shared.Position.Z)
                : null;
        }
        var view = connection.Gizmo.View;
        if (view.Busy == target && view.PreviewPosition is { } preview)
            return preview;
        return StateOf(target) switch
        {
            LightState light => LightLocalObjectHost.PositionOf(light),
            ActorState actor => FurnitureLocalObjectHost.ToVector(actor.Position),
            FurnitureState item => FurnitureLocalObjectHost.ToVector(item.Position),
            _ => null,
        };
    }

    private AuthoritativeObjectState? StateOf(RscObjectId target) => connection.Runtime.DesiredLocalObject(target);
}

internal static class ObjectControlsPlaceholder
{
    internal const string EditingText = "Editing in Object controls";
    internal const string BringToFrontLabel = "Bring to front";

    /// <summary>
    /// With an object selected, "Editing in Object controls" and Bring to
    /// front, and true (the tab draws no editor). Otherwise the here rule's
    /// notice, if any, and false.
    /// </summary>
    internal static bool Draw(SelectionCoordinator selection)
    {
        if (selection.Selected is null)
        {
            if (selection.Notice is { } notice)
                ImGui.TextDisabled(notice);
            return false;
        }
        ImGui.TextDisabled(EditingText);
        ImGui.SameLine();
        if (ImGui.SmallButton(BringToFrontLabel + "##rsc-object-controls-front"))
            selection.BringToFront();
        return true;
    }
}
