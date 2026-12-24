using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using RSyncStageCraft.Core.Furniture;
using RSyncStageCraft.Core.Location;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Ui;

/// <summary>
/// What the furniture, light, non-human and human editors share for
/// apply-on-release and Undo/Redo. Nothing here sends anything by itself: a
/// commit, Undo or Redo is one existing apply call, made by the editor.
/// </summary>
internal static class EditControls
{
    internal const string UndoLabel = "Undo";
    internal const string RedoLabel = "Redo";
    internal const string EditHint = "Saved when you finish a field (Enter, Tab, clicking away or letting go). Esc cancels.";

    /// <summary>
    /// The selected object's edit context (<see cref="EditContext"/>), or null
    /// when nothing of this editor's kind is selected here, or not connected.
    /// </summary>
    internal static EditContext? ContextOf(PluginConnection connection, AuthoritativeObjectState? state, SceneLocation? scene)
    {
        var session = connection.Service.SessionSerial;
        return state is null || scene is null || session == 0
            ? null
            : new EditContext(state.ObjectId, scene, session, connection.History.Generation, state.Revision);
    }

    // Humans can carry a scene ID without an explicit location.
    internal static bool Here(AuthoritativeObjectState? state, SceneLocation? scene) =>
        scene is { IsValid: true } place && (state is HumanActorState
            ? state.SceneId is { } id && id == LocationScenes.SceneFor(place)
            : state?.Location == place);

    internal static EditContext? CurrentContext(PluginConnection connection, AuthoritativeObjectState? state)
    {
        var scene = connection.CurrentScene;
        return Here(state, scene) ? ContextOf(connection, state, scene) : null;
    }

    // The current editor's own fields this frame (ImGui draws on one thread).
    private static string? changedField;
    private static bool changedByWheel;
    private static readonly HashSet<string> ActiveFields = new(StringComparer.Ordinal);
    private static readonly HashSet<string> HoveredFields = new(StringComparer.Ordinal);

    internal static void BeginFields()
    {
        changedField = null;
        changedByWheel = false;
        ActiveFields.Clear();
        HoveredFields.Clear();
    }

    /// <summary>
    /// One of the editor's fields, right after it was drawn: whether
    /// its value changed, is still being edited, or is under the pointer.
    /// <paramref name="wheel"/> is true only when this frame's change
    /// came from the mouse wheel over that field.
    /// </summary>
    internal static void RecordField(string field, bool changed, bool active, bool hovered, bool wheel)
    {
        if (changed && changedField is null)
        {
            changedField = field;
            changedByWheel = wheel;
        }
        if (active)
            ActiveFields.Add(field);
        if (hovered)
            HoveredFields.Add(field);
    }

    /// <summary>
    /// This frame's signals for the editor's own fields, read right
    /// after they were drawn. Escape is read in every frame an edit can commit.
    /// </summary>
    internal static EditSignals EndFields() =>
        new(changedField, ActiveFields.ToArray(), HoveredFields.ToArray(), ImGui.IsKeyPressed(ImGuiKey.Escape),
            changedByWheel);

    /// <summary>Offer only the operations available for this exact history head.</summary>
    internal static RowAction? DrawHistory(PluginConnection connection, AuthoritativeObjectState current, bool locked)
    {
        var offer = connection.History.Offer(current);
        RowAction? action = null;
        using (ImRaii.Disabled(locked || !offer.CanUndo))
            if (ImGui.Button(UndoLabel))
                action = RowAction.Undo;
        ImGui.SameLine();
        using (ImRaii.Disabled(locked || !offer.CanRedo))
            if (ImGui.Button(RedoLabel))
                action = RowAction.Redo;
        return action;
    }

    // Both entry points use the same transform and the same one-shot history reservation.
    internal static bool TryTransform(TransformHistory history, AuthoritativeObjectState current, RowAction action,
        Vector3? position, Func<ObjectTransform, EditOrigin, bool> send)
    {
        if (action == RowAction.Move)
            return position is { } here && ObjectTransform.TryOf(current, out var existing) &&
                send(existing with { Position = here }, EditOrigin.Edit);

        if (action is not (RowAction.Undo or RowAction.Redo))
            return false;
        var origin = action == RowAction.Undo ? EditOrigin.Undo : EditOrigin.Redo;
        if (!history.TryBegin(origin, current, out var target))
            return false;
        var sent = false;
        try
        {
            sent = send(target, origin);
            return sent;
        }
        finally
        {
            if (!sent)
                history.NotSent();
        }
    }

    /// <summary>Why the selected object's history was just dropped, if it was.</summary>
    internal static void DrawNotice(PluginConnection connection, RscObjectId objectId)
    {
        if (connection.History.NoticeFor(objectId) is { } text)
            ImGui.TextDisabled(text);
    }
}
