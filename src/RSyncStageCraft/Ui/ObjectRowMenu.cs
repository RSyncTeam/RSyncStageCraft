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
            ? $"{PanelWidgets.LightDetail(light, distance)} Â· {PanelWidgets.LightTooltip(light)}"
            : distance is { } d ? $"{kind} Â· {d:0.0} y away" : kind;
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
    private bool renaming;
    private string draft = "";
    private Task<Core.Connection.ServerCommandResult>? rename;
    private string? renameError;
    private int SortMode => connection.Configuration.SceneSort;
    private Vector3? distanceOrigin;
    private bool seen;
    private int lastFrame = -2;
    private MainTab tab;
    private RscObjectId? committing;

    internal void DrawOrder()
    {
        if (rename is { IsCompleted:true } result)
        {
            rename=null;
            renameError=result.IsCompletedSuccessfully
                ? result.Result.Completed ? null : result.Result.Describe()
                : "Rename not confirmed. Check Scene here.";
        }
        if (renameError!=null) ImGui.TextWrapped(renameError);
        DrawSortButton();
    }

    internal void DrawSortButton()
    {
        var order=SortMode switch { 1=>"Alphabetical",2=>"Nearest first",_=>"Default" };
        if (AppearanceTools.Icon(FontAwesomeIcon.Sort,"sort","Sort placed lists within each category. Current order: "+order))
            ImGui.OpenPopup("actor-order");
        using (var popup=ImRaii.Popup("actor-order"))
        {
            if (popup.Success)
                for (var i=0;i<3;i++)
                    if (ImGui.Selectable(i switch { 1=>"Alphabetical",2=>"Nearest first",_=>"Default" },SortMode==i))
                        connection.SaveScenePreferences(sort:i);
        }
        ImGui.SameLine();
    }

    internal IReadOnlyList<T> Order<T>(DistanceOrder<T> order, IReadOnlyList<T> items, PlayerPose? player, Func<T,string> label)
    {
        distanceOrigin=SortMode==2 ? player?.Position : null;
        return order.Apply(items, distanceOrigin, Environment.TickCount64,
            target != null || ImGui.IsMouseReleased(ImGuiMouseButton.Left) || ImGui.IsMouseDown(ImGuiMouseButton.Left) ||
            ImGui.IsMouseDown(ImGuiMouseButton.Right), SortMode==1 ? label : null);
    }

    internal void DrawVisibilitySummary()
    {
        if (connection.Runtime.Visibility is not { } visibility) return;
        var (hidden, uncertain) = visibility.VisibilityCounts;
        if (hidden == 0) return;
        ImGui.TextDisabled($"Hidden locally Â· {hidden}");
        ImGui.SameLine();
        using (ImRaii.Disabled(hidden == uncertain))
            if (ImGui.SmallButton("Show all"))
                visibility.RevealAll();
        HumanLookControls.ItemTooltip("Reveal hidden furnishings and lights across all locations, including filtered rows.");
        if (uncertain != 0)
            ImGui.TextWrapped($"Local cleanup unconfirmed for {uncertain}. Reveal blocked for this session.");
    }

    private bool LocalVisibilityItem(RowTarget row)
    {
        if (row.State is not (FurnitureState or LightState) || connection.Runtime.Visibility is not { } visibility)
            return false;

        var id = row.State.ObjectId;
        var hidden = visibility.IsHidden(id);
        var blocked = visibility.RetirementUncertain(id);
        var saving = committing == id;
        bool pressed;
        using (ImRaii.Disabled(blocked || saving))
        {
            pressed = ImGui.Selectable(hidden ? "Show locally" : "Hide locally", false, ImGuiSelectableFlags.DontClosePopups);
            HumanLookControls.ItemTooltip(blocked ? "Local cleanup unconfirmed. Reveal blocked for this session."
                : saving ? "Wait for the current edit to finish."
                : hidden ? "Show on this client." : "Hide on this client until revealed or disconnected. Other players still see it.");
        }
        if (!pressed) return false;

        if (!blocked && !saving && Current(row) && !Saving(id) &&
            visibility.ToggleLocalVisibility(row.State) && !hidden)
        {
            if (selection.Selected == id) furniture.DiscardEdits();
            if (connection.Gizmo.View.Busy == id)
                connection.Gizmo.Cancel("Hidden locally. Unfinished move discarded.");
        }
        Close();
        return true;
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
        float height, string? tooltip = null, Vector4? categoryColor=null)
    {
        if(distanceOrigin is { } origin && ObjectTransform.TryOf(state,out var transform) &&
            Vector3.Distance(origin,transform.Position) is var distance && float.IsFinite(distance))
            middle+=$" Â· {distance:F1}y";
        // Include any status dot, icon or light swatch drawn at the start of the same list row.
        var editName=ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left) && ObjectNamePatch.OwnedBy(state,connection.Service.SelfUserId);
        if (!opening && (editName || ImGui.IsMouseClicked(ImGuiMouseButton.Right) && !ImGui.IsMouseDown(ImGuiMouseButton.Left)) &&
            ImGui.IsWindowHovered() && Hovered(height))
        {
            deletion.Disarm();
            renaming=editName;
            draft=state.CustomName ?? "";
            target = new(state, name, location()?.Scene, connection.Service.SelfUserId,
                connection.Service.SessionSerial, connection.History.Generation);
            opening = true;
        }

        var highlighted = target?.State == state;
        seen |= highlighted;
        var clicked = PanelWidgets.Row(target is null ? selected : highlighted, state.CustomName ?? name, middle, right, height,
            state.CustomName==null ? tooltip : $"{state.CustomName} Â· {name}\n{tooltip}", actions: true, categoryColor:categoryColor);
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
        connection.EditInFlight || actors.ActionPending || furniture.ActionPending || connection.Service.Scenes.IsTargetBusy(row.State.ObjectId), actors.Humans.Available);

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
        if (row.State.CustomName is { } custom) ImGui.TextUnformatted(custom);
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

        if (ObjectNamePatch.OwnedBy(row.State,row.Account) && reason==null && rename==null)
        {
            if (!renaming && ImGui.Selectable("Renameâ€¦",false,ImGuiSelectableFlags.DontClosePopups)) renaming=true;
            if (renaming)
            {
                ImGui.SetNextItemWidth(-1);
                var enter=ImGui.InputTextWithHint("##rename","Blank restores default",ref draft,256,ImGuiInputTextFlags.EnterReturnsTrue);
                var next=string.IsNullOrWhiteSpace(draft) ? null : draft.Trim();
                if (!ObjectNamePatch.ValidName(next))
                    ImGui.TextWrapped("Use up to 48 characters without ## or control characters.");
                else if (ImGui.Button(next==null ? "Reset name" : "Save name") || enter)
                {
                    if (Current(row) && Refusal(row)==null && next!=row.State.CustomName)
                        rename=connection.Service.SubmitAsync(new UpdateObjectRequest(Guid.NewGuid(),
                            row.State.ObjectId,row.State.Revision,new ObjectNamePatch(row.State.Kind,next)));
                    Close();
                    return;
                }
                if (ImGui.Button("Cancel")) Close();
                return;
            }
        }

        bool Item(RowAction action, string label, string hint)
        {
            var blocked = RowTarget.Block(action, reason, player is not null, offer);
            if (NeedsReveal(row, action)) blocked ??= "Show this furnishing locally before moving it.";
            if (action == RowAction.Duplicate && row.State is not ActorState) blocked ??= furniture.DuplicateBlock(row.State);
            using var disabled = ImRaii.Disabled(blocked is not null);
            var pressed = ImGui.Selectable(label, false, ImGuiSelectableFlags.DontClosePopups);
            HumanLookControls.ItemTooltip(blocked ?? hint);
            return pressed && blocked is null;
        }

        if (row.State is FurnitureState or LightState or ActorState &&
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
            if (LocalVisibilityItem(row)) return;
            var confirm=row.State is not (FurnitureState or LightState) || connection.Configuration.ConfirmPropDeletion;
            if (Item(RowAction.Delete, confirm ? "Deleteâ€¦" : "Delete", "Undo cannot restore a deleted object."))
            {
                if (confirm) deletion.Arm(row.State.ObjectId, row.Place);
                else Execute(row,RowAction.Delete,confirmed:true);
            }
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
        if (action == RowAction.Duplicate && row.State is not ActorState && furniture.DuplicateBlock(row.State) != null) return;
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
