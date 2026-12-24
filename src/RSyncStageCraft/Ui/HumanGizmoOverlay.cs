using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Furniture;

namespace RSyncStageCraft.Ui;

/// <summary>
/// Report drags to <see cref="HumanGizmoController"/> and send one update on release. Only the host moves the
/// actor after the server event. Require a visible, idle human selected in Object controls.
/// <para>Use the camera and <see cref="IGizmoNative"/> path from <see cref="FurnitureGizmoOverlay"/>. Check
/// stop conditions first. Skip a claimed press unless dragging and never disable shared ImGuizmo
/// state.</para>
/// </summary>
internal sealed unsafe class HumanGizmoOverlay
{
    private readonly PluginConnection connection;
    private readonly Func<bool> windowOpen;
    private readonly Func<bool> claimedPress;
    private readonly IGizmoNative native;
    private bool dragging;
    private AxisLocks locks;
    private bool localAxes;
    private Vector3 dragStart;
    private EditContext? dragContext;
    private Matrix4x4? rawDrag;

    /// <param name="windowOpen">Whether the gizmo is shown (Object controls open on the selection).</param>
    /// <param name="claimedPress">Whether this frame's left press is claimed by RSC's windows (the plugin's pre-pass).</param>
    internal HumanGizmoOverlay(PluginConnection connection, Func<bool> windowOpen, Func<bool> claimedPress, IGizmoNative? native = null)
    {
        this.connection = connection;
        this.windowOpen = windowOpen;
        this.claimedPress = claimedPress;
        this.native = native ?? DalamudGizmoNative.Instance;
    }

    internal void Draw()
    {
        if (connection.HumanGizmo is not { } gizmo || connection.HumanShared is not { } run)
            return;
        gizmo.Pump();
        var view = gizmo.View;
        // Show gizmo off hides it like a closed window (an unfinished drag is discarded; nothing is sent).
        if (!connection.ShowGizmo.Shown || !windowOpen() || view.Selected is not { } selected || view.Phase == HumanGizmoPhase.Saving)
        {
            Stop(gizmo, GizmoModes.HiddenDuringDrag);
            return;
        }
        var human = connection.Runtime.HumanActors.Read().Humans.FirstOrDefault(candidate => candidate.ObjectId == selected);
        var context = EditControls.CurrentContext(connection, human);
        if (human is null || context is null || !HumanActorsHere.IsEditableBy(human, connection.Service.SelfUserId) ||
            (dragging && dragContext != context) ||
            run.HostStatus.Find(selected)?.Kind != HumanHostStatusKind.Visible)
        {
            Stop(gizmo, "The human is no longer shown here; the move was discarded.");
            return;
        }
        if (!FurnitureGizmoOverlay.TryReadCamera(out var camera))
        {
            Stop(gizmo, "The camera is unavailable; the move was discarded.");
            return;
        }
        // A claimed press while idle makes no ImGuizmo call this frame (the pump and every
        // stop and cancel check above have run); returned before the style push and the next-window calls.
        if (GizmoInputClaim.SkipGizmo(claimedPress(), dragging))
            return;

        var position = (view.Phase == HumanGizmoPhase.Dragging ? view.HandlePosition : null) ??
            new Vector3(human.Position.X, human.Position.Y, human.Position.Z);
        var yaw = (view.Phase == HumanGizmoPhase.Dragging ? view.HandleYaw : null) ?? human.Yaw;
        var local = dragging ? localAxes : connection.ShowGizmo.LocalAxes;
        var matrix = dragging && rawDrag is { } raw
            ? raw : GizmoCameraMath.Compose(position, Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw));

        using (ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, Vector2.Zero))
        {
            ImGuiHelpers.ForceNextWindowMainViewport();
            ImGui.SetNextWindowPos(camera.ViewportPosition);
            ImGui.SetNextWindowSize(camera.ViewportSize);
            const ImGuiWindowFlags flags =
                ImGuiWindowFlags.NoInputs | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoDecoration |
                ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoSavedSettings |
                ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoBringToFrontOnFocus;
            if (ImGui.Begin("RSyncStageCraft human gizmo###RSyncStageCraftHumanGizmo", flags))
            {
                var gizmoId = (int)ImGui.GetID($"rsc-human-{selected.Value:N}");
                // A human turns around the vertical axis only (yaw).
                var operation = GizmoModes.Operation(view.Mode, canRotate: true);
                // The same calls as before, in the same order, through the seam.
                var pass = GizmoPass.Run(native, gizmoId, (nint)ImGui.GetBackgroundDrawList().Handle, camera, (int)operation, ref matrix, local: local);
                var changed = pass.Changed;
                var inUse = pass.InUse;
                if (pass.UsedOrHovered)
                    ImGui.SetNextFrameWantCaptureMouse(true);
                if ((changed || inUse) && !dragging && view.Phase == HumanGizmoPhase.Idle)
                {
                    dragging = true;
                    localAxes = local;
                    dragContext = context;
                    dragStart = position;
                    locks = connection.ShowGizmo.Locks;
                    rawDrag = null;
                    gizmo.BeginDrag(human);
                }
                if (changed && dragging && GizmoCameraMath.TryDecompose(matrix, out var newPosition, out var newRotation))
                {
                    rawDrag = matrix;
                    gizmo.Drag(locks.Apply(dragStart, newPosition), newRotation);
                }
                if (dragging && !inUse)
                {
                    dragging = false;
                    gizmo.EndDrag();
                }
            }
            ImGui.End();
        }
    }

    /// <summary>Discards a drag in progress (nothing is sent).</summary>
    internal void Cancel(string reason)
    {
        dragging = false;
        connection.HumanGizmo?.Cancel(reason);
    }

    private void Stop(HumanGizmoController gizmo, string reason)
    {
        if (!dragging)
            return;
        dragging = false;
        gizmo.Cancel(reason);
    }
}
