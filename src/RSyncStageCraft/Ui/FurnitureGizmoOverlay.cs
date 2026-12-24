using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using RSyncStageCraft.Core.Actors;
using RSyncStageCraft.Core.Furniture;
using RSyncStageCraft.Core.Lights;
using RSyncStageCraft.Core.Protocol;
using SceneCameraManager = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CameraManager;

namespace RSyncStageCraft.Ui;

/// <summary>
/// Draws the move/rotate gizmo on the selected furniture, or the move gizmo
/// and range outline on the selected light, over the game view. Overlay layout and camera math follow Stagehand, the defensive
/// camera checks follow Izzy's Furniture; only
/// Dalamud's shipped ImGuizmo binding is used. This class never touches a
/// game object: it reports drag input to the gizmo controller, and the
/// furniture host applies it on the game thread.
/// <para>
/// It is shown while Object controls is open on the
/// selected object (<see cref="GizmoVisibility"/>). It reaches ImGuizmo only
/// through <see cref="IGizmoNative"/>, and on a press claimed by RSC's own
/// windows while it is not dragging it makes no ImGuizmo call at all that
/// frame (<see cref="GizmoInputClaim"/>); it never disables ImGuizmo, whose
/// state other plugins share. A drag in progress is never skipped.
/// </para>
/// </summary>
internal sealed unsafe class FurnitureGizmoOverlay
{
    private readonly PluginConnection connection;
    private readonly Func<bool> windowOpen;
    private readonly Func<bool> claimedPress;
    private readonly IGizmoNative native;
    private bool dragging;
    private Vector3 dragStart;
    private Quaternion dragFacing;
    private AxisLocks locks;
    private bool localAxes;
    private EditContext? dragContext;
    private Matrix4x4? rawDrag;
    private bool lastBypass;

    internal static bool ReapplyModifier(bool inUse, bool hasRawDrag, bool previous, bool current) =>
        inUse && hasRawDrag && previous != current;

    internal static bool ShiftBypass(bool shift, bool typing, bool popup) => shift && !typing && !popup;

    /// <param name="windowOpen">Whether the gizmo is shown (Object controls open on the selection).</param>
    /// <param name="claimedPress">Whether this frame's left press is claimed by RSC's windows (the plugin's pre-pass).</param>
    internal FurnitureGizmoOverlay(PluginConnection connection, Func<bool> windowOpen, Func<bool> claimedPress, IGizmoNative? native = null)
    {
        this.connection = connection;
        this.windowOpen = windowOpen;
        this.claimedPress = claimedPress;
        this.native = native ?? DalamudGizmoNative.Instance;
    }

    internal void Draw()
    {
        var gizmo = connection.Gizmo;
        var view = gizmo.View;
        // Hidden by Show gizmo: an unfinished drag is discarded, never committed (a sent update keeps its outcome).
        if (!connection.ShowGizmo.Shown)
        {
            if (dragging)
            {
                dragging = false;
                gizmo.Cancel(GizmoModes.HiddenDuringDrag);
            }
            return;
        }
        if (!windowOpen() || view.Selected is not { } selected)
        {
            StopDragging();
            return;
        }

        // Drawn only on the selected item while idle, or on the dragged item
        // while dragging; hidden while an update is saving. The preview
        // transform belongs to the busy item and is never used for another.
        if (!view.ShowsGizmoOn(selected))
        {
            StopDragging();
            return;
        }
        var state = connection.Runtime.DesiredLocalObject(selected);
        var context = EditControls.CurrentContext(connection, state);
        if (state is null || context is null || connection.Runtime.IsHidden(selected) ||
            (dragging && dragContext != context) ||
            (view.Phase == FurnitureGizmoPhase.Idle && !connection.Objects.IsDrawn(selected)))
        {
            if (dragging)
            {
                dragging = false;
                gizmo.Cancel("The selected object changed or is hidden. The move was discarded.");
            }
            return;
        }

        // No camera, no gizmo: nothing is drawn or applied.
        if (!TryReadCamera(out var camera))
        {
            if (dragging)
            {
                dragging = false;
                gizmo.Cancel("The camera is unavailable; the move was discarded.");
            }
            return;
        }

        // A press claimed by RSC's windows while idle makes no ImGuizmo call this frame, so no
        // drag starts from it; returned before the style push and the next-window calls, so nothing leaks to another
        // window. Nothing native is disabled. While dragging, a press is never claimed: the drag runs to its end.
        if (GizmoInputClaim.SkipGizmo(claimedPress(), dragging))
            return;

        var ownPreview = view.Busy == selected;
        var light = state as LightState;
        var position = (ownPreview ? view.PreviewPosition : null) ?? state switch
        {
            LightState lit => LightLocalObjectHost.PositionOf(lit),
            ActorState actor => FurnitureLocalObjectHost.ToVector(actor.Position),
            _ => FurnitureLocalObjectHost.ToVector(((FurnitureState)state).Position),
        };
        // A point light has no rotation: its gizmo is always Move, axis-aligned.
        // An actor turns around the vertical axis only (yaw).
        var rotation = light is not null
            ? Quaternion.Identity
            : (ownPreview ? view.PreviewRotation : null) ?? state switch
            {
                ActorState actor => ActorLocalObjectHost.RotationOf(actor),
                _ => FurnitureLocalObjectHost.ToQuaternion(((FurnitureState)state).Rotation),
            };
        var local = light is null && (dragging ? localAxes : connection.ShowGizmo.LocalAxes);
        var orientation = local ? Quaternion.CreateFromAxisAngle(Vector3.UnitY, FurnitureTransforms.Yaw(rotation)) : rotation;
        var matrix = dragging && rawDrag is { } raw
            ? raw : GizmoCameraMath.Compose(position, orientation);

        using (ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, Vector2.Zero))
        {
            ImGuiHelpers.ForceNextWindowMainViewport();
            ImGui.SetNextWindowPos(camera.ViewportPosition);
            ImGui.SetNextWindowSize(camera.ViewportSize);
            const ImGuiWindowFlags flags =
                ImGuiWindowFlags.NoInputs | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoDecoration |
                ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoSavedSettings |
                ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoBringToFrontOnFocus;
            if (ImGui.Begin("RSyncStageCraft furniture gizmo###RSyncStageCraftGizmo", flags))
            {
                // A stable ID from the full object ID, within this window's ID scope.
                var gizmoId = (int)ImGui.GetID($"rsc-furniture-{selected.Value:N}");
                var operation = GizmoModes.Operation(view.Mode, canRotate: light is null);
                // The same calls as before, in the same order, through the seam (the range outline before Manipulate).
                var pass = GizmoPass.Run(native, gizmoId, (nint)ImGui.GetBackgroundDrawList().Handle, camera, (int)operation, ref matrix,
                    light is null ? null : () => DrawRangeOutline(camera, position, light.Range), local);
                var changed = pass.Changed;
                var inUse = pass.InUse;

                // Keep the drag from also turning the game camera.
                if (pass.UsedOrHovered)
                    ImGui.SetNextFrameWantCaptureMouse(true);

                if ((changed || inUse) && !dragging && view.Phase == FurnitureGizmoPhase.Idle)
                {
                    dragStart = position;
                    dragFacing = rotation;
                    dragContext = context;
                    localAxes = local;
                    locks = connection.ShowGizmo.Locks;
                    rawDrag = null;
                    dragging = true;
                    gizmo.BeginDrag(state);
                }
                // Apply a modifier change even when the gizmo reports no pointer movement.
                var bypass = dragging && state is (FurnitureState or LightState) &&
                    ShiftBypass(ImGui.GetIO().KeyShift, ImGui.GetIO().WantTextInput,
                        ImGui.IsPopupOpen("", ImGuiPopupFlags.AnyPopup));
                var modifierChanged = ReapplyModifier(inUse, rawDrag.HasValue, lastBypass, bypass);
                if (dragging && (changed || modifierChanged) &&
                    GizmoCameraMath.TryDecompose(matrix, out var newPosition, out var newRotation))
                {
                    rawDrag = matrix;
                    if (state is FurnitureState or LightState)
                    {
                        lastBypass = bypass;
                        var prefs = connection.Configuration.Building;
                        (newPosition, newRotation) = prefs.Snap(dragStart, dragFacing, newPosition, newRotation, bypass, localAxes);
                    }
                    gizmo.Drag(locks.Apply(dragStart, newPosition), newRotation);
                }
                if (dragging && !inUse)
                    StopDragging();
            }
            ImGui.End();
        }
    }

    /// <summary>
    /// The selected light's range (three circles, after Izzy's overlay).
    /// ImGui only; nothing native is written. Uses the camera that already
    /// passed the gizmo's fail-closed checks; a segment whose ends cannot be
    /// projected (behind the camera, non-finite) is skipped.
    /// </summary>
    private static void DrawRangeOutline(in GizmoCamera camera, Vector3 center, float range)
    {
        var draw = ImGui.GetBackgroundDrawList();
        var color = ImGui.GetColorU32(new Vector4(1f, 0.85f, 0.4f, 0.55f));
        foreach (var (from, to) in GizmoCameraMath.RangeOutline(center, range))
        {
            if (GizmoCameraMath.TryProject(camera, from, out var a) &&
                GizmoCameraMath.TryProject(camera, to, out var b))
                draw.AddLine(a, b, color, 1.5f);
        }
    }

    internal void CancelForLayouts()
    {
        if (!dragging) return;
        dragging = false;
        rawDrag = null;
        connection.Gizmo.Cancel(GizmoModes.HiddenDuringDrag);
    }

    private void StopDragging()
    {
        if (!dragging)
            return;
        dragging = false;
        connection.Gizmo.EndDrag();
    }

    /// <summary>Izzy-style null checks on every pointer; Stagehand's math on the values.</summary>
    internal static bool TryReadCamera(out GizmoCamera camera)
    {
        camera = default;
        try
        {
            var manager = SceneCameraManager.Instance();
            if (manager == null)
                return false;
            var current = manager->CurrentCamera;
            if (current == null)
                return false;
            var render = current->RenderCamera;
            if (render == null)
                return false;
            var viewport = ImGui.GetMainViewport();
            return GizmoCameraMath.TryPrepare(
                render->ViewMatrix,
                render->ProjectionMatrix,
                render->NearPlane,
                render->FarPlane,
                render->IsOrtho,
                viewport.Pos,
                viewport.Size,
                out camera);
        }
        catch (Exception)
        {
            return false;
        }
    }
}
