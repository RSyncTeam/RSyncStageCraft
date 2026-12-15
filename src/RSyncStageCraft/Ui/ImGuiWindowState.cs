using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace RSyncStageCraft.Ui;

/// <summary>
/// The few ImGui context reads the input claim and
/// Object controls' placement need, by window handle: the hovered window,
/// the window of the active item and the open popups, each by its popup tree
/// root (a popup's own root window is the popup itself), and ImGui's moving
/// window. ImGui state only; nothing is written and no game object is read.
/// <c>io.WantCaptureMouse</c> is not used: the overlays set it themselves
/// whenever their gizmo is hovered.
/// </summary>
internal static unsafe class ImGuiWindowState
{
    /// <summary>The current window's handle (call inside a window's <c>Draw</c>).</summary>
    internal static nint CurrentWindow() => (nint)ImGuiP.GetCurrentWindow().Handle;

    /// <summary>The left button's press frame (the mouse-down frame).</summary>
    internal static bool Pressed() => ImGui.IsMouseClicked(ImGuiMouseButton.Left);

    /// <summary>
    /// Call just after Begin, before pushing any editor IDs. ImGui activates its title-bar X
    /// (#CLOSE) on mouse-down but reports the close on release. Use the active ID so a covered
    /// or popup-blocked button cannot cancel another window's edit.
    /// </summary>
    internal static bool TitleBarClosePressed() => Pressed() && ImGuiP.GetActiveID() == ImGui.GetID("#CLOSE");

    internal static Vector2 Mouse() => ImGui.GetMousePos();

    /// <summary>Whether ImGui's hovered window (computed from last frame's rectangles) belongs to one of these windows.</summary>
    internal static bool Hovered(IReadOnlyCollection<nint> windows) => BelongsTo(ImGui.GetCurrentContext().HoveredWindow, windows);

    /// <summary>Whether an item is active in one of these windows or their popups.</summary>
    internal static bool ItemActive(IReadOnlyCollection<nint> windows)
    {
        var context = ImGui.GetCurrentContext();
        return context.ActiveId != 0 && BelongsTo(context.ActiveIdWindow, windows);
    }

    /// <summary>Whether a popup of one of these windows is open (its popup tree root is one of them).</summary>
    internal static bool PopupOpen(IReadOnlyCollection<nint> windows)
    {
        var stack = ImGui.GetCurrentContext().OpenPopupStack;
        for (var index = 0; index < stack.Size; index++)
        {
            ImGuiWindowPtr popup = stack[index].Window;
            if (BelongsTo(popup, windows))
                return true;
        }
        return false;
    }

    /// <summary>
    /// The ImGui window of this name if
    /// it was begun this frame (collapsed included), with its position and
    /// current size (a collapsed window's is its title bar); otherwise null.
    /// </summary>
    internal static (nint Handle, Vector2 Position, Vector2 Size)? BegunThisFrame(string name)
    {
        var window = ImGuiP.FindWindowByName(name);
        if (window.IsNull || window.LastFrameActive != ImGui.GetFrameCount())
            return null;
        return ((nint)window.Handle, window.Pos, window.Size);
    }

    /// <summary>Whether ImGui's moving window is this window (the player drags it by its title or background).</summary>
    internal static bool Moving(nint window)
    {
        if (window == 0)
            return false;
        var moving = ImGui.GetCurrentContext().MovingWindow;
        return !moving.IsNull && ((nint)moving.Handle == window || (nint)moving.RootWindowPopupTree.Handle == window);
    }

    private static bool BelongsTo(ImGuiWindowPtr window, IReadOnlyCollection<nint> windows)
    {
        if (window.IsNull || windows.Count == 0)
            return false;
        var root = window.RootWindowPopupTree;
        return windows.Contains((nint)window.Handle) || (!root.IsNull && windows.Contains((nint)root.Handle));
    }
}
