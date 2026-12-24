using System.Numerics;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Ui;

/// <summary>Only the visible part changes. ImGui keeps one window across selections and renames.</summary>
internal static class ObjectControlsTitle
{
    private const string Label = "Object controls";
    private const string WindowId = "###RSyncStageCraftObjectControls";
    internal const string Default = Label + WindowId;

    internal static string For(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return Default;

        // A look name is data. Keep it on one line and prevent embedded ImGui label delimiters.
        var text = name.ReplaceLineEndings(" ").Replace('\0', ' ').Replace('\t', ' ').Trim();
        if (text.Length == 0)
            return Default;
        if (text.Contains("##", StringComparison.Ordinal))
            text = text.Replace("#", "# ", StringComparison.Ordinal).TrimEnd();
        return $"{Label} - ({text}){WindowId}";
    }
}

/// <summary>A screen rectangle in ImGui's absolute coordinates.</summary>
internal readonly record struct ScreenRect(Vector2 Min, Vector2 Max)
{
    internal static ScreenRect Of(Vector2 position, Vector2 size) => new(position, position + size);

    internal Vector2 Size => Max - Min;

    internal Vector2 Center => (Min + Max) / 2;

    internal bool Contains(Vector2 point) => point.X >= Min.X && point.X <= Max.X && point.Y >= Min.Y && point.Y <= Max.Y;

    internal ScreenRect Expand(float margin) => new(Min - new Vector2(margin), Max + new Vector2(margin));

    internal Vector2 ClampPoint(Vector2 point) => Vector2.Clamp(point, Min, Max);
}

/// <summary>
/// Restore Object controls or place it beside the first target, clear of its gizmo.
/// Thereafter the window stays in screen space across camera, target and
/// selection changes. Only a window drag or a viewport fit changes its position.
/// </summary>
internal sealed class ObjectControlsPlacement
{
    /// <summary>Space kept between the gizmo's area and the window.</summary>
    internal const float Margin = 24f;

    /// <summary>A window that ends a drag within this distance of where it started was only clicked.</summary>
    internal const float ClickTolerance = 0.5f;

    private RscObjectId? target;
    private Vector2? last;
    private Vector2? dragStart;

    internal Vector2? Last => last;

    internal static Vector2? Restore(Configuration.PanelPosition? saved, Vector2 origin)
    {
        if (saved == null) return null;
        var point = origin + new Vector2(saved.X, saved.Y);
        return float.IsFinite(point.X) && float.IsFinite(point.Y) ? point : null;
    }

    internal Configuration.PanelPosition? Capture(Vector2 origin)
    {
        if (last is not { } point) return null;
        var offset = point - origin;
        return float.IsFinite(offset.X) && float.IsFinite(offset.Y) ? new(offset.X, offset.Y) : null;
    }

    /// <summary>True while the target is behind the camera or outside the viewport.</summary>
    internal bool OffScreen { get; private set; }

    internal bool Dragging => dragStart is not null;

    internal RscObjectId? TargetId => target;

    /// <summary>Reset only target-specific state. Keep the window where the player left it.</summary>
    internal void Select(RscObjectId? objectId)
    {
        if (objectId == target)
            return;
        target = objectId;
        dragStart = null;
        OffScreen = false;
    }

    /// <summary>
    /// The gizmo's reach plus the margin. <paramref name="gizmoRadius"/> is
    /// the reach measured for this frame's camera and target
    /// (<see cref="GizmoScreenExtent.Radius"/>); without one, the reach of
    /// the widest gizmo RSC draws, facing the camera, at the viewport's width
    /// (ImGuizmo's default size scales with the width, not the height).
    /// </summary>
    internal static float Clearance(ScreenRect viewport, float? gizmoRadius = null) =>
        (gizmoRadius is { } radius && float.IsFinite(radius) && radius > 0
            ? radius
            : GizmoScreenExtent.Fallback(viewport.Size.X, GizmoScreenExtent.AnyOperation)) + Margin;

    /// <summary>
    /// This frame's position. <paramref name="targetScreen"/> is the target's
    /// projected point (null when it is behind the camera or cannot be
    /// projected); <paramref name="held"/> is true while the window is
    /// hovered, one of its items is active or one of its popups is open;
    /// <paramref name="gizmoRadius"/> is the gizmo's measured reach, if any.
    /// </summary>
    internal Vector2 Place(Vector2? targetScreen, bool cameraReady, ScreenRect viewport, Vector2 size, bool held,
        float? gizmoRadius = null, Vector2? restored = null)
    {
        if (cameraReady)
            OffScreen = targetScreen is not { } point || !viewport.Contains(point);

        // Defer fitting during interaction so the current click still lands on the drawn rectangle.
        if (held && last is { } kept)
            return kept;

        var position = last ?? restored ?? (!cameraReady ? viewport.Center - size / 2
            : targetScreen is { } projected ? Beside(viewport.ClampPoint(projected), viewport, size, gizmoRadius)
            : new Vector2(viewport.Max.X - size.X, viewport.Center.Y - size.Y / 2));
        last = Clamp(position, viewport, size);
        return last.Value;
    }

    /// <summary>Right of the gizmo's area, or left of it when the right does not fit; vertically centred on the target.</summary>
    internal static Vector2 Beside(Vector2 point, ScreenRect viewport, Vector2 size, float? gizmoRadius = null)
    {
        var clearance = Clearance(viewport, gizmoRadius);
        var x = point.X + clearance;
        if (x + size.X > viewport.Max.X)
            x = point.X - clearance - size.X;
        return new Vector2(x, point.Y - size.Y / 2);
    }

    /// <summary>Keeps the whole window inside the viewport (its top-left corner when it is larger).</summary>
    internal static Vector2 Clamp(Vector2 position, ScreenRect viewport, Vector2 size)
    {
        var max = Vector2.Max(viewport.Min, viewport.Max - size);
        return Vector2.Clamp(position, viewport.Min, max);
    }

    /// <summary>ImGui's moving window became Object controls: the drag starts where the window is.</summary>
    internal void BeginDrag(Vector2 windowPosition) => dragStart ??= windowPosition;

    /// <summary>A title click also starts an ImGui drag. Record only an actual move.</summary>
    internal bool EndDrag(Vector2 windowPosition)
    {
        if (dragStart is not { } start)
            return false;
        dragStart = null;
        if (!float.IsFinite(windowPosition.X) || !float.IsFinite(windowPosition.Y) ||
            Vector2.Distance(start, windowPosition) <= ClickTolerance)
            return false;
        last = windowPosition;
        return true;
    }
}

/// <summary>
/// Defer viewport fitting over the current input rectangle, active controls
/// and open popups. Passing through during a gizmo drag does not count as hover.
/// </summary>
internal static class ObjectControlsHold
{
    internal static bool Held(Vector2 mouse, ScreenRect? shown, bool hoveredNow, bool itemActive, bool popupOpen, bool gizmoDragging) =>
        hoveredNow || itemActive || popupOpen ||
        (!gizmoDragging && shown is { } rect && rect.Expand(GizmoInputClaim.Margin).Contains(mouse));
}

/// <summary>
/// One frame's inputs to the input
/// claim, read before the overlays. Every rectangle is from RSC's own
/// windows in the <c>WindowSystem</c>; the full-viewport gizmo overlays and
/// the loading indicator are plain <c>ImGui.Begin</c> calls and never part of
/// it.
/// </summary>
internal readonly record struct GizmoClaimInputs(
    bool Pressed,
    Vector2 Mouse,
    bool HoveredRscWindow,
    bool RscItemActive,
    bool RscPopupOpen,
    bool RscWindowFirstFrame,
    ScreenRect? ObjectControlsNow,
    ScreenRect? ObjectControlsLast,
    IReadOnlyList<ScreenRect> OtherWindowsLast);

/// <summary>
/// Whether this frame's left press is
/// claimed by RSC's windows, and whether an overlay skips its gizmo call for
/// it. A claimed press while the overlay is idle skips every ImGuizmo call
/// that frame, so no RSC drag starts from it; nothing native is ever
/// disabled. A drag already in progress is never skipped: it runs until
/// release or one of the overlays' existing end paths.
/// </summary>
internal static class GizmoInputClaim
{
    /// <summary>The margin around Object controls' rectangles (a growing or moving window is covered).</summary>
    internal const float Margin = 12f;

    internal static bool Claimed(in GizmoClaimInputs inputs)
    {
        if (!inputs.Pressed)
            return false;
        // The whole viewport: an RSC popup open (the click that closes it lands while it is open), or an RSC
        // window that is open now and was not drawn last frame.
        if (inputs.RscPopupOpen || inputs.RscWindowFirstFrame || inputs.HoveredRscWindow || inputs.RscItemActive)
            return true;
        if (inputs.ObjectControlsNow is { } now && now.Expand(Margin).Contains(inputs.Mouse))
            return true;
        if (inputs.ObjectControlsLast is { } before && before.Expand(Margin).Contains(inputs.Mouse))
            return true;
        foreach (var window in inputs.OtherWindowsLast)
        {
            if (window.Contains(inputs.Mouse))
                return true;
        }
        return false;
    }

    /// <summary>The frames of an opening during which a window not drawn yet claims the whole viewport.</summary>
    internal const int OpeningFrames = 2;

    /// <summary>
    /// Whether an RSC window that has been open for <paramref name="openFrames"/>
    /// frames (this one included) and was not drawn last frame is opening:
    /// it may appear this frame. A window that stays undrawn (collapsed) stops
    /// claiming after the opening frames.
    /// </summary>
    internal static bool Opening(int openFrames, bool drawnLast) => openFrames is > 0 and <= OpeningFrames && !drawnLast;

    /// <summary>The overlay's decision: skip RSC's gizmo call only on a claimed press while it is not dragging.</summary>
    internal static bool SkipGizmo(bool claimedPress, bool dragging) => claimedPress && !dragging;
}

/// <summary>
/// The rectangles and ImGui window handles RSC's <c>WindowSystem</c>
/// windows were drawn with, kept for the next frame's claim and placement.
/// Each window records its bounds in <c>Draw</c>. Dalamud skips this call for
/// collapsed windows. After drawing all windows, the plugin checks which
/// ones ImGui began this
/// frame and that did not record itself (<see cref="ObserveBegun"/>): a
/// collapsed window is kept as its title bar, never as the whole viewport.
/// </summary>
internal sealed class RscWindowTracker
{
    internal const string Main = "main";
    internal const string ObjectControls = "object-controls";

    private Dictionary<string, (nint Handle, ScreenRect Rect)> current = new(StringComparer.Ordinal);
    private Dictionary<string, (nint Handle, ScreenRect Rect)> last = new(StringComparer.Ordinal);

    /// <summary>At the start of the plugin's draw: this frame's records start empty, the last frame's are kept.</summary>
    internal void BeginFrame()
    {
        (last, current) = (current, last);
        current.Clear();
    }

    internal void Record(string window, nint handle, Vector2 position, Vector2 size) =>
        current[window] = (handle, ScreenRect.Of(position, size));

    internal bool RecordedNow(string window) => current.ContainsKey(window);

    /// <summary>
    /// After the windows were drawn: a window ImGui began this frame
    /// (<paramref name="begun"/>: its handle, position and current size, which
    /// for a collapsed window is its title bar) is recorded if its <c>Draw</c>
    /// did not run. A window that recorded itself, or was not begun, is left as it is.
    /// </summary>
    internal void ObserveBegun(string window, (nint Handle, Vector2 Position, Vector2 Size)? begun)
    {
        if (begun is not { } seen || seen.Handle == 0 || RecordedNow(window))
            return;
        Record(window, seen.Handle, seen.Position, seen.Size);
    }

    internal bool DrawnLast(string window) => last.ContainsKey(window);

    internal ScreenRect? LastRect(string window) => last.TryGetValue(window, out var record) ? record.Rect : null;

    internal nint LastHandle(string window) => last.TryGetValue(window, out var record) ? record.Handle : 0;

    /// <summary>The handles of every RSC window drawn last frame.</summary>
    internal IReadOnlyCollection<nint> LastHandles => last.Values.Select(record => record.Handle).Where(handle => handle != 0).ToArray();

    /// <summary>The last-frame rectangles of every RSC window except <paramref name="window"/>.</summary>
    internal IReadOnlyList<ScreenRect> LastRectsExcept(string window) =>
        last.Where(pair => pair.Key != window).Select(pair => pair.Value.Rect).ToArray();
}

/// <summary>
/// A five-row list scrolls the selected row into
/// view once when the selection changed from elsewhere (with the clipper the
/// row may not be drawn).
/// </summary>
internal sealed class ListFollow
{
    private int seen = -1;

    // A cleared filter should bring the still-selected row back into view.
    internal void Recheck() => seen = -1;

    /// <summary>
    /// The scroll that brings row <paramref name="index"/> into view, once per
    /// selection change, or null when nothing is due (no change, the row is
    /// not in this list, or it is already fully visible).
    /// </summary>
    internal float? Due(int changes, int index, float pitch, float scrollY, float visibleHeight, bool awaitingRow = false)
    {
        if (changes == seen)
            return null;
        if (index < 0)
        {
            if (!awaitingRow) seen = changes;
            return null;
        }
        seen = changes;
        return Into(index, pitch, scrollY, visibleHeight);
    }

    internal static float? Into(int index, float pitch, float scrollY, float visibleHeight)
    {
        var top = index * pitch;
        var bottom = top + pitch;
        return top >= scrollY && bottom <= scrollY + visibleHeight ? null : top;
    }
}

/// <summary>One stable height per editor. Transient status lines use the window's normal overflow.</summary>
internal static class ObjectPanel
{
    internal static Vector2 Size(RscObjectKind? kind, float scale, Vector2 viewport)
    {
        var height = kind switch
        {
            RscObjectKind.Furniture => 312,
            RscObjectKind.Light => 396,
            RscObjectKind.Human => 372,
            _ => 468,
        };
        return Vector2.Min(new Vector2(408, height) * scale, viewport);
    }
}

/// <summary>Logical heights survive scale changes. A new selection starts in automatic mode.</summary>
internal sealed class ObjectPanelHeight
{
    private int selection = -1;
    private float? measured;
    private float? manual;

    internal Vector2 Size(int current, RscObjectKind? kind, float scale, Vector2 viewport, float? top = null)
    {
        var size = ObjectPanel.Size(kind, scale, viewport);
        if (selection == current && (manual ?? measured) is { } height)
            size.Y = Math.Min(viewport.Y, MathF.Ceiling(Math.Max(140, height) * scale));
        // Prefer scrolling over moving the window when content expands near the bottom.
        if (top is { } y && y >= 0 && viewport.Y - y >= 140 * scale)
            size.Y = Math.Min(size.Y, viewport.Y - y);
        return size;
    }

    internal void Measure(int current, float pixels, float scale)
    {
        if (current != selection) manual = null;
        selection = current;
        measured = pixels / scale;
    }

    internal void Resize(float pixels, float scale, float viewportHeight) =>
        manual = Math.Clamp(pixels / scale, 140, Math.Max(140, viewportHeight / scale));

    internal void Automatic() => manual = null;
}
