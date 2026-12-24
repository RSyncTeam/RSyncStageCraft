using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using RSyncStageCraft.Adapters;
using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Furniture;
using RSyncStageCraft.Core.Location;
using RSyncStageCraft.Core.Protocol;
using RSyncStageCraft.Core.Receiver;

namespace RSyncStageCraft.Ui;

internal enum RowAction { Duplicate, Move, Undo, Redo, Delete }

/// <summary>Keep a popup tied to the row the player actually saw, independent of editor selection.</summary>
internal sealed record RowTarget(AuthoritativeObjectState State, string Name, SceneLocation? Place,
    RscUserId? Account, long Session, long HistoryGeneration)
{
    internal bool Matches(AuthoritativeObjectState? current, SceneLocation? here, RscUserId? user, long serial, long generation) =>
        current == State && Place == here && Account == user && Session == serial && HistoryGeneration == generation;

    internal bool Here => Place is { IsValid: true } place && (State is HumanActorState
        ? State.SceneId is { } scene && scene == LocationScenes.SceneFor(place)
        : State.Location == place);

    internal string? Refusal(bool connected, bool busy, bool humanAvailable)
    {
        if (!connected || Session == 0 || Account is not { IsValid: true })
            return "Connect to edit this object.";
        if (!Here)
            return "This object is no longer here.";
        if ((State is HumanActorState h && !HumanActorsHere.IsEditableBy(h, Account)) ||
            (State is ActorState a && !ActorOwnership.IsEditableBy(a, Account)))
            return "Only the owner can edit this actor.";
        if (State is HumanActorState && !humanAvailable)
            return "Human actor controls are unavailable.";
        if (State is not (FurnitureState or LightState or ActorState or HumanActorState))
            return "Unsupported object.";
        return busy ? "Finish the current edit and wait for the server." : null;
    }

    internal static string? Block(RowAction action, string? refusal, bool hasPose, HistoryOffer history) =>
        refusal ?? action switch
        {
            RowAction.Move when !hasPose => "Your character's position is unavailable.",
            RowAction.Undo when !history.CanUndo => "No move, rotation or scale change to undo.",
            RowAction.Redo when !history.CanRedo => "No move, rotation or scale change to redo.",
            RowAction.Duplicate or RowAction.Move or RowAction.Undo or RowAction.Redo or RowAction.Delete => null,
            _ => "Unavailable action.",
        };

    internal static bool Allows(RowAction action, bool confirmed, string? refusal, bool hasPose, HistoryOffer history) =>
        (action != RowAction.Delete || confirmed) && Block(action, refusal, hasPose, history) is null;

    internal string Details(Vector3? player)
    {
        var kind = State switch
        {
            ActorState => "Creature",
            HumanActorState => "Human",
            LightState => "Light",
            _ => "Furniture",
        };
        if (!ObjectTransform.TryOf(State, out var t))
            return kind;
        var distance = player is { } p ? Vector3.Distance(t.Position, p) : (float?)null;
        var detail = State is LightState light
            ? $"{PanelWidgets.LightDetail(light, distance)} · {PanelWidgets.LightTooltip(light)}"
            : distance is { } d ? $"{kind} · {d:0.0} y away" : kind;
        return $"{detail}\nPosition {t.Position.X:0.0}, {t.Position.Y:0.0}, {t.Position.Z:0.0}";
    }
}

/// <summary>The main tab owns one popup, outside its clipped row lists. No world input handler.</summary>
internal sealed class ObjectRowMenu(PluginConnection connection, Func<ClientPlace?> location, Func<PlayerPose?> pose,
    SelectionCoordinator selection, ActorWindow actors, FurnitureWindow furniture)
{
    private const string Popup = "##object-row-actions";
    private readonly ActorDeleteConfirmation deletion = new();
    private RowTarget? target;
    private bool opening;
    private bool nearest;
    private bool seen;
    private int lastFrame = -2;
    private MainTab tab;
    private RscObjectId? committing;

    internal void DrawOrder()
    {
        ImGui.Checkbox("Nearest first", ref nearest);
        HumanLookControls.ItemTooltip("Sort within each category by distance from you. Applies to all placed lists.");
    }

    internal IReadOnlyList<T> Order<T>(DistanceOrder<T> order, IReadOnlyList<T> items, PlayerPose? player) =>
        order.Apply(items, nearest ? player?.Position : null, Environment.TickCount64,
            target != null || ImGui.IsMouseReleased(ImGuiMouseButton.Left) || ImGui.IsMouseDown(ImGuiMouseButton.Left) ||
            ImGui.IsMouseDown(ImGuiMouseButton.Right));

    internal void DrawVisibilitySummary()
    {
        if (connection.Runtime.Visibility is not { } visibility) return;
        var (hidden, uncertain) = visibility.VisibilityCounts;
        if (hidden == 0) return;
        ImGui.TextDisabled($"Hidden locally · {hidden}");
        ImGui.SameLine();
        using (ImRaii.Disabled(hidden == uncertain))
            if (ImGui.SmallButton("Show all"))
                visibility.RevealAll();
        HumanLookControls.ItemTooltip("Reveal hidden furnishings and lights across all locations, including filtered rows.");
        if (uncertain != 0)
            ImGui.TextWrapped($"Local cleanup unconfirmed for {uncertain}. Reveal blocked for this session.");
    }

    internal void DrawEye(AuthoritativeObjectState state, float size)
    {
        if (state is not (FurnitureState or LightState) || connection.Runtime.Visibility is not { } visibility)
            return;
        var id = state.ObjectId;
        var hidden = visibility.IsHidden(id);
        var blocked = visibility.RetirementUncertain(id);
        var saving = committing == id;
        var icon = hidden ? FontAwesomeIcon.EyeSlash : FontAwesomeIcon.Eye;
        using (ImRaii.Disabled(blocked || saving))
        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            if (ImGui.Button(icon.ToIconString() + "###local-eye", new Vector2(size, size)) &&
                !Saving(id) &&
                visibility.ToggleLocalVisibility(state) && !hidden)
            {
                if (selection.Selected == id) furniture.DiscardEdits();
                if (connection.Gizmo.View.Busy == id)
                    connection.Gizmo.Cancel("Hidden locally. Unfinished move discarded.");
            }
        }
        HumanLookControls.ItemTooltip(blocked ? "Local cleanup unconfirmed. Reveal blocked for this session."
            : saving ? "Wait for the current edit to finish."
            : hidden ? "Show on this client." : "Hide on this client until revealed or disconnected. Other players still see it.");
        ImGui.SameLine();
    }

    internal void Begin(MainTab active)
    {
        committing = SavingTarget();
        var frame = ImGui.GetFrameCount();
        if (lastFrame != frame - 1 || tab != active || !ImGui.IsPopupOpen(Popup))
            Clear();
        lastFrame = frame;
        tab = active;
        seen = false;
    }

    private RscObjectId? SavingTarget() =>
        connection.Gizmo.View is { Phase: FurnitureGizmoPhase.Committing } current ? current.Busy : null;

    private bool Saving(RscObjectId id) => SavingTarget() == id;

    private bool NeedsReveal(RowTarget row, RowAction action) =>
        row.State is FurnitureState && action is (RowAction.Move or RowAction.Undo or RowAction.Redo)
        && connection.Runtime.IsHidden(row.State.ObjectId);

    internal void Clear()
    {
        deletion.Disarm();
        target = null;
        seen = false;
        opening = false;
    }

    internal bool Row(AuthoritativeObjectState state, bool selected, string name, string middle, string right,
        float height, string? tooltip = null)
    {
        // Include any status dot, icon or light swatch drawn at the start of the same list row.
        if (!opening && ImGui.IsMouseClicked(ImGuiMouseButton.Right) && !ImGui.IsMouseDown(ImGuiMouseButton.Left) &&
            ImGui.IsWindowHovered() && Hovered(height))
        {
            deletion.Disarm();
            target = new(state, name, location()?.Scene, connection.Service.SelfUserId,
                connection.Service.SessionSerial, connection.History.Generation);
            opening = true;
        }

        var highlighted = target?.State == state;
        seen |= highlighted;
        var clicked = PanelWidgets.Row(target is null ? selected : highlighted, name, middle, right, height,
            tooltip, actions: true);
        return target is null && clicked;
    }

    private static bool Hovered(float height)
    {
        var start = ImGui.GetCursorScreenPos();
        var left = ImGui.GetWindowPos().X + ImGui.GetStyle().WindowPadding.X;
        var end = start + new Vector2(ImGui.GetContentRegionAvail().X, height);
        return ImGui.IsMouseHoveringRect(new Vector2(left, start.Y), end);
    }

    private bool Current(RowTarget row) => row.Matches(connection.Current(row.State.ObjectId),
        location()?.Scene, connection.Service.SelfUserId, connection.Service.SessionSerial, connection.History.Generation);

    private string? Refusal(RowTarget row) => row.Refusal(connection.Service.Status.IsConnected,
        connection.EditInFlight || actors.ActionPending || furniture.ActionPending, actors.Humans.Available);

    internal void Draw()
    {
        if (opening)
        {
            ImGui.OpenPopup(Popup);
            opening = false;
        }
        if (!ImGui.IsPopupOpen(Popup))
            return;
        var width = Math.Min(UiText.Scaled(240), ImGui.GetMainViewport().Size.X * .9f);
        ImGui.SetNextWindowSize(new Vector2(width, 0), ImGuiCond.Always);
        using var popup = ImRaii.Popup(Popup);
        if (!popup.Success)
        {
            Clear();
            return;
        }
        if (!seen || target is not { } row || !Current(row))
        {
            Close();
            return;
        }

        var player = pose();
        var reason = Refusal(row);
        var offer = connection.History.Offer(row.State);
        ImGui.PushTextWrapPos(0f);
        ImGui.TextUnformatted(row.Name);
        if (deletion.Armed is not null)
            ImGui.TextUnformatted(row.Details(player?.Position));
        ImGui.PopTextWrapPos();
        ImGui.Separator();

        if (deletion.Armed is not null)
        {
            if (reason is not null)
            {
                Close();
                return;
            }
            ImGui.TextWrapped("Delete this object? This cannot be undone.");
            if (deletion.Draw(row.State.ObjectId, row.Place))
                Execute(row, RowAction.Delete, confirmed: true);
            else if (deletion.Armed is null)
                Close();
            return;
        }

        bool Item(RowAction action, string label, string hint)
        {
            var blocked = RowTarget.Block(action, reason, player is not null, offer);
            if (NeedsReveal(row, action)) blocked ??= "Show this furnishing locally before moving it.";
            if (action == RowAction.Duplicate) blocked ??= furniture.DuplicateBlock(row.State);
            using var disabled = ImRaii.Disabled(blocked is not null);
            var pressed = ImGui.Selectable(label, false, ImGuiSelectableFlags.DontClosePopups);
            HumanLookControls.ItemTooltip(blocked ?? hint);
            return pressed && blocked is null;
        }

        if (row.State is FurnitureState or LightState &&
            Item(RowAction.Duplicate, "Duplicate", "Create your own copy in exactly the same place."))
            Execute(row, RowAction.Duplicate);
        else if (Item(RowAction.Move, "Move to me", "Move this object to your character and keep its facing."))
            Execute(row, RowAction.Move);
        else if (Item(RowAction.Undo, EditControls.UndoLabel, "Undo the last move, rotation or scale change. This leaves dye and colour alone."))
            Execute(row, RowAction.Undo);
        else if (Item(RowAction.Redo, EditControls.RedoLabel, "Redo the last move, rotation or scale change you undid."))
            Execute(row, RowAction.Redo);
        else
        {
            ImGui.Separator();
            if (Item(RowAction.Delete, "Delete…", "Confirm removal first. Undo cannot restore a deleted object."))
                deletion.Arm(row.State.ObjectId, row.Place);
        }
    }

    private void Close()
    {
        ImGui.CloseCurrentPopup();
        Clear();
    }

    private void Execute(RowTarget row, RowAction action, bool confirmed = false)
    {
        // Never queue a command for a later frame or use the previously selected object's identity.
        Close();
        var player = pose();
        if (!Current(row) || NeedsReveal(row, action) || !RowTarget.Allows(action, confirmed, Refusal(row), player is not null,
                connection.History.Offer(row.State)))
            return;
        if (action == RowAction.Duplicate && furniture.DuplicateBlock(row.State) != null) return;
        selection.Select(row.State.ObjectId);
        if (selection.Selected != row.State.ObjectId || !Current(row) || Refusal(row) is not null)
            return;
        switch (row.State)
        {
            case FurnitureState item: furniture.RunFurnitureAction(item, action, player); break;
            case LightState light: furniture.RunLightAction(light, action, player); break;
            case ActorState actor: actors.RunActorAction(actor, action, player); break;
            case HumanActorState human: actors.Humans.RunHumanActorAction(human, action, player); break;
        }
    }
}
