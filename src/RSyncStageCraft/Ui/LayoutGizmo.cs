using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using RSyncStageCraft.Core.Connection;
using RSyncStageCraft.Core.Furniture;

namespace RSyncStageCraft.Ui;

// The layout editor never owns an object controller. A drag edits only its local offset and yaw.
internal sealed class LayoutDrag(Vector3 start, float degrees, Vector3 initialOffset, bool local)
{
    internal readonly bool Local = local;
    internal readonly Vector3 Initial = initialOffset;
    internal readonly float Angle = degrees;
    private readonly Quaternion facing = Facing(degrees);
    internal Matrix4x4 Raw { get; private set; } = GizmoCameraMath.Compose(start, Facing(degrees));

    internal static Quaternion Facing(float turn) =>
        Quaternion.CreateFromAxisAngle(Vector3.UnitY, LayoutGeometry.Turn(turn, 0) * (MathF.PI / 180));

    internal bool Update(Matrix4x4 matrix, BuildingPreferences preferences, bool bypass,
        out Vector3 offset, out float turn)
    {
        offset = Initial;
        turn = Angle;
        if (!GizmoCameraMath.TryDecompose(matrix, out var position, out var rotation)) return false;
        Raw = matrix;
        var snapped = preferences.Snap(start, facing, position, rotation, bypass, Local);
        offset = Initial + (snapped.Position - start);
        var yaw = FurnitureTransforms.Yaw(snapped.Rotation);
        if (MathF.Abs(FurnitureTransforms.WrapAngle(yaw - FurnitureTransforms.Yaw(facing))) >= FurnitureTransforms.AngleEpsilon)
            turn = FurnitureTransformDraft.NormalizeDegrees(yaw * (180 / MathF.PI));
        return true;
    }
}

// Reuse marker buffers while scrubbing. Only a settled, fully validated LayoutPreview is eligible to submit.
internal sealed class LayoutMotion(LayoutGeometry source)
{
    internal readonly LayoutGeometry.Marker[] Markers = new LayoutGeometry.Marker[source.Markers.Length];
    internal readonly Vector3[] Outline = new Vector3[8];

    internal bool Update(Vector3 pivot, float angle)
    {
        if (!FurnitureTransforms.IsValidPosition(pivot) || !float.IsFinite(angle)) return false;
        var rotation = LayoutDrag.Facing(angle);
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        for (int i = 0; i < Markers.Length; i++)
        {
            var marker = source.Markers[i];
            var p = pivot + Vector3.Transform(marker.Position - source.Pivot, rotation);
            if (!FurnitureTransforms.IsValidPosition(p)) return false;
            Markers[i] = new(p, marker.Tip is { } tip ? pivot + Vector3.Transform(tip - source.Pivot, rotation) : null);
            min = Vector3.Min(min, p);
            max = Vector3.Max(max, p);
        }
        for (int i = 0; i < 8; i++)
            Outline[i] = new((i & 3) is 1 or 2 ? max.X : min.X, i < 4 ? min.Y : max.Y,
                (i & 2) == 0 ? min.Z : max.Z);
        return true;
    }
}

internal sealed partial class SceneToolsPanel
{
    private LayoutMotion? motion;
    private bool moving, gizmoUnavailable, showPivot = true;
    private LayoutDrag? drag;

    private bool CancelDrag()
    {
        if (drag == null) return false;
        offsets.Value = drag.Initial;
        angle = drag.Angle;
        drag = null;
        return true;
    }

    private bool DragPivot()
    {
        try { return DragPivotCore(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            showPivot = false;
            gizmoUnavailable = true;
            return CancelDrag();
        }
    }

    private unsafe bool DragPivotCore()
    {
        if (!showPivot || !ImportReady || offsets.Target is not { } target || !float.IsFinite(angle) ||
            ImGui.IsPopupOpen("", ImGuiPopupFlags.AnyPopup) || ImGui.IsKeyPressed(ImGuiKey.Escape) ||
            !FurnitureGizmoOverlay.TryReadCamera(out var camera)) return CancelDrag();

        var io = ImGui.GetIO();
        // Hover requests next-frame mouse capture itself. Gate starts on windows and fresh clicks.
        if (drag == null && (ImGui.IsWindowHovered(ImGuiHoveredFlags.AnyWindow) ||
            io.WantTextInput || (ImGui.IsMouseDown(ImGuiMouseButton.Left) && !ImGui.IsMouseClicked(ImGuiMouseButton.Left))))
            return false;

        var local = drag?.Local ?? connection.ShowGizmo.LocalAxes;
        var matrix = drag?.Raw ?? GizmoCameraMath.Compose(target, LayoutDrag.Facing(angle));
        using var padding = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        ImGuiHelpers.ForceNextWindowMainViewport();
        ImGui.SetNextWindowPos(camera.ViewportPosition);
        ImGui.SetNextWindowSize(camera.ViewportSize);
        const ImGuiWindowFlags flags = ImGuiWindowFlags.NoInputs | ImGuiWindowFlags.NoNav |
            ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoSavedSettings |
            ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoBringToFrontOnFocus;
        var visible = ImGui.Begin("##rsc-layout-gizmo", flags);
        try
        {
            if (!visible) return CancelDrag();
            var pass = GizmoPass.Run(DalamudGizmoNative.Instance, (int)ImGui.GetID("layout-pivot"),
                (nint)ImGui.GetBackgroundDrawList().Handle, camera,
                (int)GizmoModes.Operation(GizmoModes.ComposedMode, true), ref matrix, local: local);
            if (pass.UsedOrHovered) ImGui.SetNextFrameWantCaptureMouse(true);
            if (drag == null)
            {
                if (!pass.InUse || !ImGui.IsMouseClicked(ImGuiMouseButton.Left)) return false;
                drag = new(target, angle, offsets.Value, local);
            }
            var bypass = FurnitureGizmoOverlay.ShiftBypass(io.KeyShift, io.WantTextInput, false);
            if (!drag.Update(pass.Changed ? matrix : drag.Raw, connection.Configuration.Building, bypass,
                    out var value, out var degrees)) return CancelDrag();
            var changed = offsets.Value != value || angle != degrees;
            offsets.Value = value;
            angle = degrees;
            if (!pass.InUse || !ImGui.IsMouseDown(ImGuiMouseButton.Left)) drag = null;
            return changed;
        }
        finally { ImGui.End(); }
    }
}
