using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using RSyncStageCraft.Core.Furniture;

namespace RSyncStageCraft.Ui;

/// <summary>
/// Compact, colour-coded numeric scrub fields in the style of Brio's XYZ
/// controls (idea only, no code copied): a coloured bar on the left of each
/// field, horizontal drag to adjust, Ctrl + wheel for configured increments
/// and a double-click (or Ctrl+click) to type an exact value. Alt makes a
/// drag finer, Shift coarser. These controls only change the
/// values passed in; they never send anything.
/// </summary>
internal static class ScrubControls
{
    internal static readonly Vector4 XColor = new(0.88f, 0.30f, 0.30f, 1f);
    internal static readonly Vector4 YColor = new(0.38f, 0.78f, 0.34f, 1f);
    internal static readonly Vector4 ZColor = new(0.32f, 0.55f, 0.95f, 1f);
    internal static readonly Vector4 FacingColor = new(0.90f, 0.72f, 0.30f, 1f);

    private const float BarWidth = 3f;
    private const float BarValueWidth = 80f;
    internal const float FacingBarMaximum = 359.99f;
    private const string Help = "Drag sideways to adjust. Alt for finer movement, Shift for coarser. Double-click or Ctrl + click to type.";
    private static readonly WheelGesture Wheel = new();

    internal static void BeginFrame(EditContext? context, int selection) =>
        Wheel.BeginFrame(context, selection, ImGui.GetFrameCount());

    internal static void EndFrame() => Wheel.EndFrame();

    internal static void PositionHeader(GizmoToggle toggle, bool locked)
    {
        ImGui.TextUnformatted("Position");
        HumanLookControls.Info(EditControls.EditHint + "\nLocks hold world coordinates for field and gizmo edits until selection changes. Other commands and shared updates still apply.");
        ImGui.SameLine();
        ImGui.TextUnformatted("Lock");
        var (x, y, z) = toggle.Locks;
        using var disabled = ImRaii.Disabled(locked);
        ImGui.SameLine();
        ImGui.Checkbox("X##lock", ref x);
        ImGui.SameLine();
        ImGui.Checkbox("Y##lock", ref y);
        ImGui.SameLine();
        ImGui.Checkbox("Z##lock", ref z);
        toggle.Locks = new(x, y, z);
    }

    /// <summary>X, Y and Z in one row. Returns true when any value changed.</summary>
    internal static bool Position(AxisLocks locks, float step, string id, ref float x, ref float y, ref float z, float totalWidth)
    {
        var spacing = ImGui.GetStyle().ItemSpacing.X;
        var width = MathF.Max(60f, (totalWidth - spacing * 2) / 3);
        var changed = Field($"{id}-x", ref x, XColor, width, step, locks.X, "X");
        ImGui.SameLine();
        changed |= Field($"{id}-y", ref y, YColor, width, step, locks.Y, "Y (height)");
        ImGui.SameLine();
        changed |= Field($"{id}-z", ref z, ZColor, width, step, locks.Z, "Z");
        return changed;
    }

    /// <summary>
    /// A value bar in the style of Brio's animation-speed control (the
    /// idea only, no code copied): a horizontal bar to drag across
    /// <paramref name="min"/> to <paramref name="max"/>, and beside it an
    /// editable box for an exact value. The bar never goes past its range; a
    /// typed value is passed through and the caller's draft validates or
    /// normalizes it, as before. Returns true when the value changed.
    /// </summary>
    internal static bool Bar(string id, ref float value, float min, float max, string format, string tooltip, float totalWidth,
        int wheelDegrees = 0, WheelGesture? preview = null)
    {
        var changed = false;
        using (ImRaii.PushId($"{id}-bar"))
        {
            var spacing = ImGui.GetStyle().ItemSpacing.X;
            var valueWidth = UiText.Scaled(BarValueWidth);
            var barWidth = MathF.Max(40f, totalWidth - valueWidth - spacing);
            var shown = Math.Clamp(float.IsFinite(value) ? value : min, min, max);
            ImGui.SetNextItemWidth(barWidth);
            if (ImGui.SliderFloat("##bar", ref shown, min, max, format, ImGuiSliderFlags.AlwaysClamp | ImGuiSliderFlags.NoInput))
            {
                value = shown;
                changed = true;
            }
            // The bar and its box are one field for apply-on-release.
            var active = ImGui.IsItemActive();
            var wheeled = false;
            var hovered = false;
            if (ImGui.IsItemHovered())
            {
                hovered = wheelDegrees > 0 && TryWheel(id, ref value, wheelDegrees, true, out wheeled, preview);
                ImGui.SetTooltip($"{tooltip}\nDrag the bar, or type an exact value in the box.");
            }
            ImGui.SameLine();
            ImGui.SetNextItemWidth(valueWidth);
            changed |= ImGui.InputFloat("##value", ref value, 0f, 0f, format);
            active |= ImGui.IsItemActive();
            if (ImGui.IsItemHovered())
            {
                hovered = wheelDegrees > 0 && TryWheel(id, ref value, wheelDegrees, true, out wheeled, preview);
                ImGui.SetTooltip(tooltip);
            }
            changed |= wheeled;
            if (preview == null) EditControls.RecordField(id, changed, active, hovered, wheeled);
            else preview.FieldActive |= active;
        }
        return changed;
    }

    /// <summary>Facing (0 to 359.99 degrees) as a value bar; the caller normalizes the result, as before.</summary>
    internal static bool FacingBar(string id, ref float degrees, float totalWidth, int step) =>
        Bar($"{id}-facing", ref degrees, 0f, FacingBarMaximum, "%.2f",
            $"Facing (degrees, 0 to 359.99)\nCtrl + wheel adjusts by {step}°.", totalWidth, step);

    private static bool Field(string id, ref float value, Vector4 color, float width, float wheelStep, bool locked, string axis, WheelGesture? preview = null)
    {
        using var disabled = ImRaii.Disabled(locked);
        var io = ImGui.GetIO();
        var start = ImGui.GetCursorScreenPos();
        var height = ImGui.GetFrameHeight();
        var rounding = ImGui.GetStyle().FrameRounding;
        ImGui.GetWindowDrawList().AddRectFilled(start, start + new Vector2(BarWidth + rounding, height),
            ImGui.GetColorU32(color), rounding, ImDrawFlags.RoundCornersLeft);
        ImGui.SetCursorScreenPos(start + new Vector2(BarWidth, 0));
        ImGui.SetNextItemWidth(width - BarWidth);

        bool changed;
        // Speed 0: ImGui's own drag is off (its modifiers differ and may not
        // reach it in game); the field still gives typed entry on
        // double-click or Ctrl+click. Dragging is applied below, with RSC's
        // own Alt/Shift factors.
        using (ImRaii.PushStyle(ImGuiStyleVar.FrameBorderSize, 1f))
        using (ImRaii.PushColor(ImGuiCol.Border, color with { W = 0.6f }))
            changed = ImGui.DragFloat($"##{id}", ref value, 0f, 0f, 0f, "%.3f");

        if (!locked && ImGui.IsItemActive() && !io.WantTextInput && !io.KeyCtrl && ImGui.IsMouseDown(ImGuiMouseButton.Left))
        {
            var next = FurnitureScrub.Drag(value, io.MouseDelta.X,
                FurnitureScrub.Step(FurnitureScrub.PositionStep, fine: io.KeyAlt, coarse: io.KeyShift));
            if (next != value)
            {
                value = next;
                changed = true;
            }
        }

        var hovered = false;
        var wheeled = false;
        if (!locked && ImGui.IsItemHovered() && !ImGui.IsItemActive())
        {
            hovered = TryWheel(id, ref value, wheelStep, false, out wheeled, preview);
            changed |= wheeled;
            ImGui.SetTooltip($"{axis} (yalms)\nCtrl + wheel adjusts by {wheelStep:g} yalms.\n{Help}");
        }
        // Each scrub field is its own field for apply-on-release.
        // Only an actual wheel step counts as a wheel change.
        if (preview == null) EditControls.RecordField(id, changed, ImGui.IsItemActive(), hovered, wheeled);
        else preview.FieldActive |= ImGui.IsItemActive();
        return changed;
    }

    // Only a Ctrl-hover holds a pending wheel edit open. Release or pointer exit commits it.
    internal static bool LayoutOffset(ref Vector3 offset, float step, WheelGesture gesture)
    {
        var width = Math.Max(45, (ImGui.GetContentRegionAvail().X - 2 * ImGui.GetStyle().ItemSpacing.X) / 3);
        var changed = Field("offset-x", ref offset.X, XColor, width, step, false, "X", gesture);
        ImGui.SameLine();
        changed |= Field("offset-y", ref offset.Y, YColor, width, step, false, "Y (height)", gesture);
        ImGui.SameLine();
        changed |= Field("offset-z", ref offset.Z, ZColor, width, step, false, "Z", gesture);
        return changed;
    }

    private static bool TryWheel(string id, ref float value, float step, bool facing, out bool changed,
        WheelGesture? preview = null)
    {
        changed = false;
        var io = ImGui.GetIO();
        if (!io.KeyCtrl || !io.WantCaptureMouse || io.FontAllowUserScaling || io.WantTextInput ||
            ImGuiP.GetActiveID() != 0 || ImGui.IsMouseDown(ImGuiMouseButton.Left) ||
            ImGui.IsMouseDown(ImGuiMouseButton.Right) || ImGui.IsPopupOpen("", ImGuiPopupFlags.AnyPopup) ||
            ImGui.IsKeyPressed(ImGuiKey.Escape))
            return false;
        ImGuiP.SetItemUsingMouseWheel();
        changed = (preview ?? Wheel).Adjust(id, ref value, io.MouseWheel, step, facing);
        return true;
    }
}

/// <summary>Keep fractional wheel deltas only across adjacent frames on the same field and revision.</summary>
internal sealed class WheelGesture
{
    private (EditContext? Edit, int Selection) context;
    private int lastFrame;
    private string? field;
    private bool claimed;
    private float remainder;
    private bool previewFrame;
    internal bool FieldActive { get; set; }

    internal void BeginPreviewFrame(int frame)
    {
        BeginFrame(null, 0, frame);
        FieldActive = false;
        previewFrame = true;
    }

    internal void BeginFrame(EditContext? edit, int selection, int frame)
    {
        if (context != (edit, selection) || frame != lastFrame + 1)
            field = null;
        context = (edit, selection);
        lastFrame = frame;
        previewFrame = false;
        claimed = false;
    }

    internal void EndFrame()
    {
        previewFrame = false;
        if (!claimed)
            field = null;
    }

    internal bool Adjust(string id, ref float value, float delta, float step, bool facing)
    {
        if (claimed || (!previewFrame && context.Edit is null) || !float.IsFinite(delta) || !float.IsFinite(value))
            return false;
        claimed = true;
        remainder = (field == id ? remainder : 0) + delta;
        field = id;
        var notches = MathF.Truncate(remainder);
        remainder -= notches;
        if (notches == 0)
            return false;
        var next = FurnitureScrub.Wheel(value, notches, step);
        if (facing)
            next = FurnitureTransformDraft.NormalizeDegrees(next);
        if (value == next)
            return false;
        value = next;
        return true;
    }
}
