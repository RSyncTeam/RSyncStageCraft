using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Bindings.ImGuizmo;
using RSyncStageCraft.Core.Furniture;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Ui;

/// <summary>
/// Share one visibility toggle across editors. Combine movement and facing, except for lights, which can only
/// move. Hiding the gizmo cancels a drag without sending it or affecting updates already sent.
/// </summary>
internal static class GizmoModes
{
    internal const string ShowGizmoLabel = "Show gizmo";
    internal const string HiddenText = "The gizmo is hidden. The typed fields still work.";
    internal const string HiddenDuringDrag = "The gizmo was hidden; the move was discarded.";

    /// <summary>The mode every gizmo controller is composed with: arrows and the facing ring together.</summary>
    internal const FurnitureGizmoMode ComposedMode = FurnitureGizmoMode.MoveAndTurn;

    /// <summary>The Show gizmo checkbox and what the shown gizmo does.</summary>
    internal static void Toggle(GizmoToggle toggle, bool canRotate)
    {
        var shown = toggle.Shown;
        if (ImGui.Checkbox(ShowGizmoLabel, ref shown))
            toggle.Shown = shown;
        HumanLookControls.Info(!toggle.Shown ? HiddenText
            : canRotate ? "Arrows move it; the ring turns it." : "Arrows move it (a light has no facing).");
        if (toggle.Shown && canRotate)
        {
            ImGui.TextUnformatted("Axes");
            ImGui.SameLine();
            if (ImGui.RadioButton("World##axes", !toggle.LocalAxes))
                toggle.LocalAxes = false;
            ImGui.SameLine();
            if (ImGui.RadioButton("Local##axes", toggle.LocalAxes))
                toggle.LocalAxes = true;
            HumanLookControls.Info("Local follows the object's facing. Axis locks always use world coordinates.");
        }
    }

    /// <summary>The ImGuizmo operation: arrows, the vertical-axis ring, or both; a light only moves.</summary>
    internal static ImGuizmoOperation Operation(FurnitureGizmoMode mode, bool canRotate) =>
        !canRotate ? ImGuizmoOperation.Translate : mode switch
        {
            FurnitureGizmoMode.Rotate => ImGuizmoOperation.RotateY,
            FurnitureGizmoMode.MoveAndTurn => ImGuizmoOperation.Translate | ImGuizmoOperation.RotateY,
            _ => ImGuizmoOperation.Translate,
        };
}

/// <summary>Whether the gizmo overlays are drawn (UI state only; shown by default, for this session).</summary>
internal sealed class GizmoToggle
{
    private volatile bool shown = true;
    private (RscObjectId? Id, int Selection, long Session) context;
    internal bool LocalAxes { get; set; }
    internal AxisLocks Locks { get; set; }

    internal void Observe(RscObjectId? id, int selection, long session)
    {
        var next = (id, selection, session);
        if (context != next)
        {
            context = next;
            Locks = default;
        }
    }

    internal bool Shown
    {
        get => shown;
        set => shown = value;
    }
}

internal readonly record struct AxisLocks(bool X, bool Y, bool Z)
{
    internal Vector3 Apply(Vector3 start, Vector3 edited) =>
        new(X ? start.X : edited.X, Y ? start.Y : edited.Y, Z ? start.Z : edited.Z);
}
