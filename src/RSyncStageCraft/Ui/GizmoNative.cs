using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Bindings.ImGuizmo;
using RSyncStageCraft.Core.Furniture;

namespace RSyncStageCraft.Ui;

/// <summary>
/// Both gizmo overlays call ImGuizmo through this interface,
/// so a recording fake can stand in
/// for its native, shared state. ImGuizmo's interaction state is shared by
/// every plugin that uses Dalamud's ImGuizmo, and disabling it clears another
/// plugin's interaction, so the seam offers no way to disable input:
/// <see cref="EnableInput"/> is the existing <c>Enable(true)</c>, nothing
/// else. Only BCL types cross it, so tests need no native binding.
/// </summary>
internal interface IGizmoNative
{
    void SetId(int id);

    /// <summary>The draw list ImGuizmo draws into, as its native address.</summary>
    void SetDrawList(nint drawList);

    void SetOrthographic(bool orthographic);

    void SetRect(float x, float y, float width, float height);

    void BeginFrame();

    /// <summary>The overlays' existing <c>Enable(true)</c>, unchanged; RSC never disables ImGuizmo.</summary>
    void EnableInput();

    bool Manipulate(ref Matrix4x4 view, ref Matrix4x4 projection, int operation, ref Matrix4x4 matrix, bool local);

    bool IsUsing();

    bool IsOver();
}

/// <summary>The seam's one implementation, over Dalamud's shipped ImGuizmo binding.</summary>
internal sealed unsafe class DalamudGizmoNative : IGizmoNative
{
    internal static readonly DalamudGizmoNative Instance = new();

    private DalamudGizmoNative()
    {
    }

    public void SetId(int id) => ImGuizmo.SetID(id);

    public void SetDrawList(nint drawList) => ImGuizmo.SetDrawlist(new ImDrawListPtr((ImDrawList*)drawList));

    public void SetOrthographic(bool orthographic) => ImGuizmo.SetOrthographic(orthographic);

    public void SetRect(float x, float y, float width, float height) => ImGuizmo.SetRect(x, y, width, height);

    public void BeginFrame() => ImGuizmo.BeginFrame();

    public void EnableInput() => ImGuizmo.Enable(true);

    public bool Manipulate(ref Matrix4x4 view, ref Matrix4x4 projection, int operation, ref Matrix4x4 matrix, bool local) =>
        ImGuizmo.Manipulate(ref view.M11, ref projection.M11, (ImGuizmoOperation)operation,
            local ? ImGuizmoMode.Local : ImGuizmoMode.World, ref matrix.M11);

    public bool IsUsing() => ImGuizmo.IsUsing();

    public bool IsOver() => ImGuizmo.IsOver();
}

/// <summary>What one gizmo pass reported: <c>Manipulate</c>'s change, <c>IsUsing</c>, and whether the gizmo is used or hovered.</summary>
internal readonly record struct GizmoPassResult(bool Changed, bool InUse, bool UsedOrHovered);

/// <summary>
/// The ImGuizmo part of one overlay frame, through the seam, in the
/// overlays' existing order: id, draw list, projection, rectangle,
/// <c>BeginFrame</c>, <c>Enable(true)</c>, the optional extra drawing (a
/// light's range outline), <c>Manipulate</c>, <c>IsUsing</c>, then
/// <c>IsOver</c> only while not in use, and the id reset. The overlay keeps
/// its ImGui window, its capture of the mouse and its controller calls.
/// </summary>
internal static class GizmoPass
{
    internal static GizmoPassResult Run(IGizmoNative native, int id, nint drawList, in GizmoCamera camera, int operation,
        ref Matrix4x4 matrix, Action? beforeManipulate = null, bool local = false)
    {
        ArgumentNullException.ThrowIfNull(native);
        var view = camera.View;
        var projection = camera.Projection;
        native.SetId(id);
        try
        {
            native.SetDrawList(drawList);
            native.SetOrthographic(camera.Orthographic);
            native.SetRect(camera.ViewportPosition.X, camera.ViewportPosition.Y, camera.ViewportSize.X, camera.ViewportSize.Y);
            native.BeginFrame();
            native.EnableInput();
            beforeManipulate?.Invoke();
            var changed = native.Manipulate(ref view, ref projection, operation, ref matrix, local);
            var inUse = native.IsUsing();
            var usedOrHovered = inUse || native.IsOver();
            return new GizmoPassResult(changed, inUse, usedOrHovered);
        }
        finally { native.SetId(-1); }
    }
}
