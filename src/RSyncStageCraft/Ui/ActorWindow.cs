using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using RSyncStageCraft.Adapters;
using RSyncStageCraft.Core.Actors;
using RSyncStageCraft.Core.Connection;
using RSyncStageCraft.Core.Furniture;
using RSyncStageCraft.Core.Protocol;
using RSyncStageCraft.Core.Receiver;
using RSyncStageCraft.Core.Actors.Humans;

namespace RSyncStageCraft.Ui;

/// <summary>
/// Lists humans and creatures against the same scene limit. Only the owner may edit an actor. The server
/// validates changes and the event stream supplies the state drawn on every client.
/// <para>Target selection only reads the current target. Animation controls accept allowlisted loops and
/// clearing the loop. <see cref="SelectionCoordinator"/> drops actors that leave the scene. Object controls
/// calls <see cref="DrawSelectedHere"/> once for the selection.</para>
/// </summary>
internal sealed class ActorWindow
{
    private static float CatalogueRow => UiText.Scaled(22f);
    private static float PlacedRow => UiText.Scaled(22f);
    /// <summary>The rows a spawned-object list shows before it scrolls.</summary>
    internal const int VisibleRows = 5;
    internal const string ActorsHereTitle = "Actors here";
    internal const string NonHumanKind = "Creature";
    private static readonly Vector4 Good = new(0.45f, 0.85f, 0.45f, 1f);
    private static readonly Vector4 Waiting = new(0.95f, 0.8f, 0.35f, 1f);
    private static readonly Vector4 Bad = new(0.95f, 0.45f, 0.4f, 1f);

    private readonly PluginConnection connection;
    private readonly Func<ClientPlace?> location;
    private readonly Func<PlayerPose?> pose;
    private readonly ActorDraft draft = new();
    private readonly ActorDeleteConfirmation deletion = new();
    private readonly EditCommitSession edits = new();
    private readonly MainWindowNavigation navigation;
    private (RscUserId? Self, long Session) pickerContext;
    private readonly SceneSearch creatureSearch = new();
    private string? appliedSearch;
    private bool favoritesOnly;
    private int creatureCategory;
    private ActorCatalogEntry[] rows;
    private uint? selectedBase;
    private string? targetMessage;
    private string? draftMessage;
    private volatile ActionFeedback? message;
    private volatile SceneCommandIssue? commandIssue;
    private int pending;
    private string creatureName = "";
    private readonly HumanActorsSection humans;
    // The one selection, and the list's scroll to a selection made elsewhere.
    private readonly SelectionCoordinator selection;
    private readonly SceneSearch placedSearch = new();
    private readonly DistanceOrder<ActorState> creatureOrder = new(a => a);
    private readonly DistanceOrder<HumanActorState> humanOrder = new(a => a);
    private readonly ListFollow follow = new();

    internal ActorWindow(PluginConnection connection, Func<ClientPlace?> location, Func<PlayerPose?> pose, SelectionCoordinator selection, MainWindowNavigation navigation, FurnitureIcons icons)
    {
        this.navigation = navigation;
        this.connection = connection;
        this.location = location;
        this.pose = pose;
        this.selection = selection;
        rows = connection.ActorCatalog.Entries.ToArray();
        humans = new HumanActorsSection(connection, pose, selection, icons);
    }

    /// <summary>Draws the tab's content. The main window handles scrolling over scrub fields.</summary>
    internal void Draw(ObjectRowMenu menu)
    {
        var connected = connection.Service.Status.IsConnected;
        var here = location()?.Scene;
        var now = (connection.Service.SelfUserId, connection.Service.SessionSerial);
        if (pickerContext != now)
        {
            pickerContext = now;
            creatureName="";
            humans.SyncPickerContext();
            selectedBase = null;
            targetMessage = null;
            creatureSearch.Clear();
            navigation.HumanPlacement = true;
        }
        humans.Begin();
        DrawMessages();

        ImGui.Spacing();
        ImGui.Separator();
        DrawPlaced(here, menu);
        ImGui.Spacing();
        ImGui.Separator();
        ImGui.TextUnformatted("Place actor");
        ImGui.SameLine();
        if (ImGui.RadioButton("Human", navigation.HumanPlacement))
            navigation.HumanPlacement = true;
        ImGui.SameLine();
        if (ImGui.RadioButton("Creature", !navigation.HumanPlacement))
            navigation.HumanPlacement = false;
        if (navigation.HumanPlacement)
        {
            humans.DrawPlace(connected, here, CreaturesHere(here));
            PanelWidgets.NextButton("Open Appearances");
            if (ImGui.SmallButton("Open Appearances"))
                navigation.Request(MainTab.Appearances);
            HumanLookControls.ItemTooltip("Save your current look on this PC or manage your saved appearances.");
        }
        else
            DrawCatalogue(connected, here);
        DrawNotDrawnLink();
    }

    /// <summary>
    /// The selected actor's editor at this place (a
    /// non-human or a human, the human's weapon controls included), drawn by
    /// Object controls only, with the same ownership rule. False when no
    /// actor here is selected.
    /// </summary>
    internal bool DrawSelectedHere()
    {
        var connected = connection.Service.Status.IsConnected;
        if (location()?.Scene is not { } place)
            return false;
        // The human gizmo's pump, as the tab's draw did (idempotent; the overlay also pumps every frame).
        humans.Begin();
        IReadOnlyList<HumanActorState> humanRows = humans.Available ? humans.Here(place) : Array.Empty<HumanActorState>();
        var anyHuman = humans.Selected(humanRows) is not null;
        var placed = ActorsAt(place);
        if (!anyHuman && placed.All(actor => actor.ObjectId != connection.Gizmo.View.Selected))
        {
            deletion.Disarm();
            return false;
        }
        return DrawSelection(connected, place, placed, humanRows, pose());
    }

    /// <summary>
    /// Every frame, from the plugin's draw whether or not any editor
    /// is drawn: a selection or scene change disarms Confirm delete (the
    /// non-human's and, in Debug, the human's). So does an armed
    /// target that is no longer in this scene's desired actors (checked only
    /// while armed).
    /// </summary>
    internal void ObserveSelection()
    {
        var scene = location()?.Scene;
        var selected = connection.Gizmo.View.Selected;
        // A session or account change also disarms, even while the object is still desired.
        deletion.ObserveSelection(selected, scene, deletion.Armed is null || NonHumanHere(selected, scene), connection.Service.SessionSerial);
        // Before any commit, even while the editor is hidden: a selection, scene, connection,
        // session or history change, or a newer revision of the actor, cancels an open field edit.
        // Every frame, so an edit whose editor was not drawn (closed, locked or no longer selected) is discarded too.
        if (edits.Observe(EditControls.ContextOf(connection, NonHumanStateHere(selected, scene), scene)))
            draft.Reset();
        humans.ObserveSelection(scene);
    }

    internal bool ActionPending => Volatile.Read(ref pending) > 0 || edits.IsOpen || humans.ActionPending;

    internal HumanActorsSection Humans => humans;

    internal void RunActorAction(ActorState actor, RowAction action, PlayerPose? player)
    {
        DiscardEdits();
        deletion.Disarm();
        if (action == RowAction.Duplicate)
        {
            if (actor.OwnerId!=connection.Service.SelfUserId || actor.Location==null) return;
            var copy=new ActorCreatePayload(actor.SceneId,actor.BNpcBaseId,actor.Position,actor.Yaw,actor.Scale,actor.Location)
            { CopyFrom=actor.ObjectId, CopyRevision=actor.Revision, CustomName=actor.CustomName };
            Send(connection.Service.SubmitAsync(new CreateObjectRequest(Guid.NewGuid(),copy)),"Creature duplicated.");
            return;
        }
        if (action == RowAction.Delete)
        {
            Send(connection.Editor.DeleteAsync(actor), "Deleted the actor.", actor.ObjectId);
            return;
        }
        if (!EditControls.TryTransform(connection.History, actor, action, player?.Position, (target, origin) =>
            connection.Gizmo.ApplyActor(actor, new ActorTransformPatch(
                new Vector3State(target.Position.X, target.Position.Y, target.Position.Z),
                origin == EditOrigin.Edit ? null : target.Yaw, origin == EditOrigin.Edit ? null : target.Scale), origin)))
            draftMessage = "No change applied. Check the current position and edit history.";
    }

    /// <summary>Drop unfinished fields without sending an edit.</summary>
    internal void DiscardEdits()
    {
        edits.Close();
        draft.Reset();
        humans.DiscardEdits();
    }

    private ActorState? NonHumanStateHere(RscObjectId? objectId, SceneLocation? scene) =>
        objectId is { } id && scene is { } place &&
        connection.Runtime.DesiredLocalObject(id) is ActorState actor && actor.Location == place ? actor : null;

    /// <summary>Whether this id is a desired non-human of this scene (the same snapshot the list reads).</summary>
    private bool NonHumanHere(RscObjectId? objectId, SceneLocation? scene) =>
        NonHumanStateHere(objectId, scene) is not null;

    private void DrawMessages()
    {
        if (Volatile.Read(ref pending) > 0)
            ImGui.TextDisabled("Sending...");
        if (message is { } feedback && feedback.Visible(Environment.TickCount64))
            ImGui.TextWrapped(feedback.Text);
        humans.DrawStatus(navigation.HumanPlacement);
    }

    private ActorState[] ActorsAt(SceneLocation place) => connection.Runtime.DesiredLocalObjects()
        .OfType<ActorState>()
        .Where(actor => actor.Location == place)
        .OrderBy(actor => actor.ObjectId.Value)
        .ToArray();

    private ActorDot DotOf(ActorState actor) => ActorStatusDots.ForNonHuman(
        connection.Objects.IsDrawn(actor.ObjectId),
        ActorStatusDots.ReportFor(connection.Objects.Actors?.Unsupported, actor.ObjectId),
        ActorNotices.Hidden(connection.CurrentSuppression));

    /// <summary>The creatures at this place, for the coexistence checks (the shared limit of actors).</summary>
    private int CreaturesHere(SceneLocation? here) =>
        here is not { } place ? 0 : connection.Runtime.DesiredLocalObjects().OfType<ActorState>().Count(actor => actor.Location == place);

    private void DrawCatalogue(bool connected, SceneLocation? here)
    {
        if (ImGui.Button("Choose creature…"))
            ImGui.OpenPopup("##creatures");
        PanelWidgets.NextButton("Use my target");
        if (ImGui.Button("Use my target"))
        {
            // Read-only: reads the current target, never changes it.
            var picked = connection.ReadTargetCreature();
            if (picked.Plan is { } plan)
            {
                selectedBase = plan.BNpcBaseId;
                targetMessage = null;
            }
            else
            {
                targetMessage = picked.NotDrawnReason;
            }
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Selects the creature you have targeted (a supported monster or demihuman).\nYour target is only read, never changed.");
        if (targetMessage is { } note)
            ImGui.TextColored(Waiting, note);

        DrawCatalogueSelection(connected, here);
        if (!ImGui.IsPopupOpen("##creatures"))
            return;
        PanelWidgets.PickerSize();
        using var popup = ImRaii.Popup("##creatures");
        if (!popup.Success)
            return;
        if (ImGui.IsWindowAppearing())
            ImGui.SetKeyboardFocusHere();
        creatureSearch.Draw("creature-search", "Name, model (m0024) or #row",true);
        var search = creatureSearch.Query;
        var changed=ImGui.Checkbox("Favorites",ref favoritesOnly);
        for(int i=0;i<3;i++)
        {
            ImGui.SameLine();
            if(ImGui.RadioButton(i switch {1=>"Monsters",2=>"Demihumans",_=>"All"},creatureCategory==i))
            { creatureCategory=i; changed=true; }
        }
        if (changed || search != appliedSearch)
        {
            appliedSearch = search;
            rows = connection.ActorCatalog.Search(search)
                .Where(x=>!favoritesOnly || connection.Configuration.FavoriteCreatures?.Contains(x.BNpcBaseId)==true)
                .Where(x=>creatureCategory==0 || x.Kind==(creatureCategory==1 ? ActorModelKind.Monster : ActorModelKind.Demihuman))
                .ToArray();
        }
        ImGui.TextDisabled(rows.Length == 0 ? "No matching creatures." : rows.Length == 1 ? "1 creature" : $"{rows.Length} creatures");
        HumanLookControls.Info("Base-game monsters and demihumans. Search by name, model or row number.");
        using var list = ImRaii.Child("##actor-catalogue", new Vector2(-1, 0), true);
        if (!list.Success)
            return;
        if (changed || creatureSearch.Changed)
            ImGui.SetScrollY(0);
        VirtualList.Draw(rows.Length, CatalogueRow, index =>
        {
            var row = rows[index];
            using var id = ImRaii.PushId(row.BNpcBaseId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (PanelWidgets.Row(selectedBase == row.BNpcBaseId, (connection.Configuration.FavoriteCreatures?.Contains(row.BNpcBaseId)==true ? "* " : "")+row.DisplayName, string.Empty, $"#{row.BNpcBaseId}",
                    CatalogueRow, $"{row.DisplayName} · {row.Label}"))
            {
                selectedBase = row.BNpcBaseId;
                targetMessage = null;
                ImGui.CloseCurrentPopup();
            }
        });
    }

    private void DrawCatalogueSelection(bool connected, SceneLocation? here)
    {
        if (selectedBase is not { } baseId)
        {
            ImGui.TextDisabled("Choose a creature or use your current target.");
            return;
        }
        var resolved = connection.ActorResolver.Resolve(baseId);
        if (resolved.Plan is not { } chosen)
        {
            ImGui.TextUnformatted($"Selected: #{baseId}");
            ImGui.TextColored(Bad, resolved.NotDrawnReason ?? ActorAppearanceResolver.UnknownCreature);
            return;
        }
        var name = connection.ActorCatalog.TryGet(baseId, out var entry) ? entry.DisplayName : chosen.KindName;
        ImGui.TextUnformatted($"Selected: {name} (#{baseId})");
        HumanLookControls.Info($"{chosen.KindName} · {chosen.ModelCode} · #{baseId}");
        ImGui.SameLine();
        if(ImGui.SmallButton(connection.Configuration.FavoriteCreatures?.Contains(baseId)==true ? "Unfavorite" : "Favorite"))
        {
            connection.ToggleCreatureFavorite(baseId);
            appliedSearch=null;
        }

        var target = pose()?.NewPlacement(here);
        var blocked = PlaceBlock.Reason(connected, target is not null, null,
            connection.Gizmo.View.CanEdit);
        // Coexistence: with a human here, humans and creatures share the actor limit; nothing is sent when it is full (the server refuses it anyway).
        var coexistence = blocked is null ? HumanCoexistence.CreaturePlaceRefusal(humans.Here(here).Count, CreaturesHere(here)) : null;
        blocked ??= coexistence;
        using (ImRaii.Disabled(blocked is not null || Volatile.Read(ref pending) > 0))
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted("Actor name:");
            if (ImGui.GetContentRegionAvail().X>UiText.Scaled(240)) ImGui.SameLine();
            ImGui.SetNextItemWidth(-1);
            ImGui.InputTextWithHint("##creatureName","Optional",ref creatureName,256);
            var proposed=creatureName;
            var label=string.IsNullOrWhiteSpace(proposed) ? null : proposed.Trim();
            if (!ObjectNamePatch.ValidName(label))
                ImGui.TextColored(Bad,"Choose up to 48 characters without ## or control characters.");
            else if (ImGui.Button("Place creature",new Vector2(Math.Max(UiText.Scaled(96),ImGui.CalcTextSize("Place creature").X+2*ImGui.GetStyle().FramePadding.X),0)) && target is { } placement)
            {
                Send(connection.Editor.PlaceActorAsync(here, baseId, placement.Position, placement.Rotation, customName:label),
                    $"Placed {name}.", submittedName:proposed);
            }
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(blocked ??
                $"Two yalms ahead, facing you, at scale 1. At most {ActorCapacityPolicy.ActiveMaximumActorsPerScene} actors per scene.");
        if (blocked is not null)
            ImGui.TextColored(Waiting, blocked);
    }

    private void DrawPlaced(SceneLocation? here, ObjectRowMenu menu)
    {
        var end=ImGui.GetCursorPosX()+ImGui.GetContentRegionAvail().X;
        ImGui.TextUnformatted(ActorsHereTitle);
        if (here is not { } place)
        {
            ImGui.TextDisabled("Unknown location.");
            return;
        }

        var placed = ActorsAt(place);
        var humansHere = humans.Here(here);
        // Rows only with the human host composed (as before); the count is the scene's either way.
        IReadOnlyList<HumanActorState> humanRows = humans.Available ? humansHere : Array.Empty<HumanActorState>();
        HumanLookControls.Info($"{ActorsHereCounts.Text(humansHere.Count,placed.Length)}\n{connection.Objects.Actors?.OwnedCount ?? 0} creatures drawn on this client.");
        var count=$"{humansHere.Count+placed.Length} / {ActorCapacityPolicy.ActiveMaximumActorsPerScene}";
        var countX=end-ImGui.CalcTextSize(count).X;
        if (countX>ImGui.GetCursorPosX()+UiText.Scaled(135)) ImGui.SameLine(countX);
        ImGui.TextDisabled(count);
        if (ActorNotices.Hidden(connection.CurrentSuppression) is { } hidden)
            ImGui.TextColored(Waiting, hidden);
        if (ActorNotices.LeftUntouched(connection.Objects.Actors?.Abandoned.Count ?? 0) is { } orphaned)
            ImGui.TextColored(new Vector4(1f, 0.75f, 0.3f, 1f), orphaned);
        var total = humanRows.Count + placed.Length;
        menu.DrawOrder();
        placedSearch.Draw("actors-here", "Search actors",true);
        if (placedSearch.Changed)
            follow.Recheck();
        if (placedSearch.Active)
        {
            var selected = selection.Selected;
            var activeHuman = humanRows.FirstOrDefault(h => h.ObjectId == selected);
            var activeCreature = placed.FirstOrDefault(a => a.ObjectId == selected);
            var name = activeHuman is not null ? activeHuman.CustomName ?? SceneHere.HumanLabel(activeHuman)
                : activeCreature is not null ? activeCreature.CustomName ?? NameOf(activeCreature) : null;
            if (name is not null && !placedSearch.Matches(name, activeHuman is not null ? "Human" : NonHumanKind)
                && PanelWidgets.Reveal(name, "actors-here"))
            {
                placedSearch.Clear();
                follow.Recheck();
            }
            humanRows = humanRows.Where(actor =>
                placedSearch.Matches(SceneHere.HumanLabel(actor), "Human") || actor.CustomName is { } label && placedSearch.Matches(label)).ToArray();
            placed = placed.Where(actor => placedSearch.Matches(NameOf(actor), NonHumanKind) || actor.CustomName is { } label && placedSearch.Matches(label)).ToArray();
        }
        var lines = humanRows.Count + placed.Length;
        if (lines > 0 && lines < total)
            ImGui.TextDisabled($"{lines} shown");
        if (lines == 0)
        {
            if (total == 0)
                deletion.Disarm();
            ImGui.TextDisabled(SceneSearch.Empty(total, "No actors here."));
            ObjectControlsPlaceholder.Draw(selection);
            return;
        }

        var player = pose();
        humanRows = menu.Order(humanOrder, humanRows, player, h=>h.CustomName ?? SceneHere.HumanLabel(h));
        placed = (ActorState[])menu.Order(creatureOrder, placed, player, a=>a.CustomName ?? NameOf(a));
        var self = connection.Service.SelfUserId;
        // Five rows, scrolling beyond five, virtualized; humans first, then non-humans.
        var pitch = PlacedRow + ImGui.GetStyle().ItemSpacing.Y;
        var height = ListHeight(lines);
        using (var list = ImRaii.Child("##actor-placed", new Vector2(-1, height), true))
        {
            if (list.Success)
            {
                var chosen = selection.Selected;
                var index = chosen is null ? -1 : IndexOf(humanRows, placed, chosen.Value);
                if (!creatureOrder.PendingMembership && !humanOrder.PendingMembership &&
                    follow.Due(selection.Changes, index, pitch, ImGui.GetScrollY(), height - ImGui.GetStyle().WindowPadding.Y * 2, awaitingRow: chosen.HasValue) is { } scroll)
                    ImGui.SetScrollY(scroll);
                VirtualList.Draw(lines, PlacedRow, row =>
                {
                    if (row < humanRows.Count)
                        humans.DrawRow(humanRows[row], player, menu);
                    else
                        DrawNonHumanRow(placed[row - humanRows.Count], player, self, menu);
                });
            }
        }

        ImGui.Spacing();
        if (!ObjectControlsPlaceholder.Draw(selection))
            ImGui.TextDisabled("Select an actor above to edit it.");
    }

    /// <summary>A list's height for its rows, five at most.</summary>
    internal static float ListHeight(int lines) =>
        Math.Min(lines, VisibleRows) * (PlacedRow + ImGui.GetStyle().ItemSpacing.Y) + ImGui.GetStyle().WindowPadding.Y * 2;

    private static int IndexOf(IReadOnlyList<HumanActorState> humanRows, ActorState[] placed, RscObjectId chosen)
    {
        for (var index = 0; index < humanRows.Count; index++)
        {
            if (humanRows[index].ObjectId == chosen)
                return index;
        }
        var actor = Array.FindIndex(placed, candidate => candidate.ObjectId == chosen);
        return actor < 0 ? -1 : humanRows.Count + actor;
    }

    /// <summary>One non-human row of Actors here: its dot, name, kind, distance and owner; a click selects through the coordinator.</summary>
    private void DrawNonHumanRow(ActorState actor, PlayerPose? player, RscUserId? self, ObjectRowMenu menu)
    {
        using var id = ImRaii.PushId(actor.ObjectId.Value.ToString("N"));
        var isSelected = selection.Selected == actor.ObjectId;
        var detail = player is null
            ? $"facing {ActorDraft.FacingOf(actor):0} deg"
            : $"{Vector3.Distance(player.Position, PositionOf(actor)):0.0} y away";
        var owner = IsMine(actor, self) ? "yours" : $"owned by {OwnerLabel(actor)}";
        var dot = DotOf(actor);
        ActorStatusDots.Draw(dot, PlacedRow);
        var name = NameOf(actor);
        if (menu.Row(actor, isSelected, name, NonHumanKind, IsMine(actor, self) ? "Yours" : "Read only", PlacedRow,
                $"{name} · {detail} · {owner}\n{dot.Reason}",new Vector4(.73f,.9f,.65f,1)))
            selection.Select(isSelected ? null : actor.ObjectId);
    }

    /// <summary>
    /// The selected actor's part (Object controls): the selected human's, or
    /// the selected non-human's (OC: one selection, so never both); another
    /// owner's actor is read-only. False when no actor is selected.
    /// </summary>
    private bool DrawSelection(bool connected, SceneLocation place, ActorState[] placed, IReadOnlyList<HumanActorState> humanRows, PlayerPose? player)
    {
        var gizmo = connection.Gizmo.View;
        var self = connection.Service.SelfUserId;
        var humanShown = humans.DrawSelected(connected, humanRows, player, place);
        var selected = placed.FirstOrDefault(actor => actor.ObjectId == gizmo.Selected);
        // A pending Confirm delete is only for the selected actor in this scene.
        deletion.Sync(selected?.ObjectId, place);
        if (selected is null)
            return humanShown;
        if (humanShown)
            ImGui.Spacing();
        if (!IsMine(selected, self))
        {
            ImGui.TextDisabled($"Owned by {OwnerLabel(selected)}: read-only (only its owner can change it).");
            return true;
        }
        DrawProperties(connected, place, selected, gizmo, player);
        return true;
    }

    /// <summary>
    /// Commit a finished edit once against the displayed revision. Lock further edits until the server event.
    /// Cancel on Esc or a selection or scene change.
    /// </summary>
    private void DrawProperties(bool connected, SceneLocation place, ActorState actor, FurnitureGizmoView gizmo, PlayerPose? player)
    {
        using var id = ImRaii.PushId(actor.ObjectId.Value.ToString("N"));

        var locked = !connected || !gizmo.CanEdit || Volatile.Read(ref pending) > 0;
        if (draft.ObjectId != actor.ObjectId)
            draftMessage = null;
        draft.Sync(actor, locked);

        // Handle actions before a field loses focus so a discarded edit cannot also commit.
        using (ImRaii.Disabled(locked))
        {
            if (player is not null)
            {
                if (ImGui.Button("Move to me"))
                    RunActorAction(actor, RowAction.Move, player);
                ImGui.SameLine();
            }
            if (deletion.Draw(actor.ObjectId, place))
                RunActorAction(actor, RowAction.Delete, player);
        }
        if (EditControls.DrawHistory(connection, actor, locked) is { } action)
            RunActorAction(actor, action, player);
        EditControls.DrawNotice(connection, actor.ObjectId);
        if (commandIssue is { } issue && issue.Target == actor.ObjectId)
            ImGui.TextWrapped(issue.Text);
        if (draftMessage is { } note)
            ImGui.TextColored(Waiting, note);

        var position = draft.Position;
        float x = position.X, y = position.Y, z = position.Z, facing = draft.Facing, scale = draft.Scale;
        EditControls.BeginFields();
        ScrubControls.PositionHeader(connection.ShowGizmo, locked);
        using (ImRaii.Disabled(locked))
            ScrubControls.Position(connection.ShowGizmo.Locks, connection.Configuration.Building.Distance, "actor-position", ref x, ref y, ref z, ImGui.GetContentRegionAvail().X);
        DrawGizmoControls(gizmo);
        using (ImRaii.Disabled(locked))
        {
            ImGui.TextUnformatted("Scale");
            ScrubControls.Bar("actor-scale", ref scale, ActorLimits.MinimumScale, ActorLimits.MaximumScale, "%.3f",
                $"Scale ({ActorLimits.MinimumScale} to {ActorLimits.MaximumScale})", ImGui.GetContentRegionAvail().X);
            ImGui.TextUnformatted("Facing (degrees)");
            ScrubControls.FacingBar("actor", ref facing, ImGui.GetContentRegionAvail().X, connection.Configuration.Building.Degrees);
            if (!locked)
            {
                // Only the edited field's own change goes into the draft; its own completion commits it.
                var step = StepEdit(actor, place, EditControls.EndFields());
                if (step.ApplyChange)
                    draft.Edit(new Vector3(x, y, z), facing, scale);
                if (step.Decision == EditDecision.Commit)
                    CommitDraft();
            }
        }
        using (ImRaii.PushId("controls"))
            DrawControls(connected, actor);
    }

    // The row's ActionTimeline key from this client's game data, or its number.
    private string Describe(ushort timelineId) =>
        connection.Objects.Actors?.TimelineKey(timelineId) ?? $"row {timelineId}";

    /// <summary>
    /// Offer only verified loops for this creature and game version, plus clearing the loop. Explain disabled
    /// controls. Send each change against the displayed revision for server validation.
    /// </summary>
    private void DrawControls(bool connected, ActorState actor)
    {
        ImGui.Spacing();
        ImGui.TextUnformatted("Controls");
        // The same verified availability synchronized actors use.
        var offer = connection.Objects.Actors?.ControlOfferFor(actor.BNpcBaseId) ??
            ActorControlOffer.None(ActorLocalObjectHost.ControlsUnavailableReason);
        var busy = !connected || !connection.Gizmo.View.CanEdit || Volatile.Read(ref pending) > 0;
        var controls = actor.Controls;

        // Animation: verified (allowlisted) loops for this creature only.
        // One-shots are not supported and never offered.
        ImGui.TextUnformatted("Animation");
        ImGui.SameLine();
        var allowed = offer.Animations;
        var current = controls.TimelineId is { } row
            ? allowed.FirstOrDefault(entry => entry.TimelineId == row) is { } known
                ? $"{Describe(known.TimelineId)} (#{row}, loop)"
                : $"#{row}"
            : "none";
        ImGui.TextDisabled(current);
        if (offer.AnimationUnavailable is { } why)
            ImGui.TextDisabled(why + ".");
        else if (allowed.Count == 0)
            ImGui.TextDisabled("No verified animations for this creature.");
        foreach (var entry in allowed)
        {
            using var rowId = ImRaii.PushId($"anim-{entry.TimelineId}");
            using (ImRaii.Disabled(busy))
            {
                if (ImGui.SmallButton("Loop"))
                    Send(connection.Editor.SetActorControlsAsync(actor,
                            new ActorControlPatch(null, null, false, entry.TimelineId, false)),
                        $"Playing {Describe(entry.TimelineId)}.", actor.ObjectId);
            }
            ImGui.SameLine();
            ImGui.TextUnformatted($"{Describe(entry.TimelineId)} (#{entry.TimelineId}, loop)");
        }
        using (ImRaii.Disabled(busy || controls.TimelineId is null))
        {
            if (ImGui.Button("Clear animation"))
                Send(connection.Editor.SetActorControlsAsync(actor, new ActorControlPatch(null, null, false, null, true)),
                    "Animation cleared.", actor.ObjectId);
        }
    }

    /// <summary>
    /// After the fields were drawn: cancellation first (context,
    /// then Escape), then completion, which makes the one apply call.
    /// </summary>
    private EditStep StepEdit(ActorState actor, SceneLocation place, EditSignals signals)
    {
        if (EditControls.ContextOf(connection, actor, place) is not { } context)
        {
            if (edits.IsOpen)
                DiscardEdits();
            return EditStep.Nothing;
        }
        var step = edits.Step(context, signals);
        if (step.Decision == EditDecision.Discard)
        {
            draft.Reset();
            draftMessage = null;
        }
        return step;
    }

    /// <summary>A finished actor edit: the existing validated draft, then one ApplyActor (origin Edit).</summary>
    private void CommitDraft()
    {
        var result = draft.TryApply();
        switch (result.Status)
        {
            case FurnitureDraftApplyStatus.Ready:
                draftMessage = null;
                if (!connection.Gizmo.ApplyActor(result.Basis!, result.Patch!))
                {
                    draft.Reset();
                    draftMessage = "Another change is in progress; not applied.";
                }
                break;
            case FurnitureDraftApplyStatus.NothingChanged:
                draftMessage = null;
                break;
            default:
                draft.Reset();
                draftMessage = result.Message;
                break;
        }
    }

    private void DrawGizmoControls(FurnitureGizmoView gizmo)
    {
        GizmoModes.Toggle(connection.ShowGizmo, canRotate: true);
        if (gizmo.Phase != FurnitureGizmoPhase.Idle)
            ImGui.TextDisabled(gizmo.Phase switch
            {
                FurnitureGizmoPhase.Dragging => "Dragging (only you see this until you let go).",
                FurnitureGizmoPhase.Committing => "Saving (waiting for the server)...",
                _ => "Drag the gizmo in the world.",
            });
        if (gizmo.Message is { } note)
            ImGui.TextColored(Waiting, note);
    }

    /// <summary>
    /// What is not drawn is listed in Scene here; this tab keeps one
    /// line with the actor count.
    /// </summary>
    private void DrawNotDrawnLink()
    {
        if (SceneHere.NotDrawnLink(connection.Objects.Actors?.Unsupported.Count ?? 0) is { } link)
        {
            ImGui.Spacing();
            ImGui.TextColored(Bad, link);
        }
    }

    // Editable strictly by stable id; the display name is only the label.
    private static bool IsMine(ActorState actor, RscUserId? self) => ActorOwnership.IsEditableBy(actor, self);

    private string OwnerLabel(ActorState actor) => ActorOwnership.OwnerLabel(actor, connection.Service.OwnerDisplayName);

    private string NameOf(ActorState actor) =>
        connection.ActorCatalog.TryGet(actor.BNpcBaseId, out var entry) ? entry.DisplayName : $"Creature #{actor.BNpcBaseId}";

    private static Vector3 PositionOf(ActorState actor) => new(actor.Position.X, actor.Position.Y, actor.Position.Z);

    private void Send(Task<ServerCommandResult> command, string? success, RscObjectId? target = null, string? submittedName=null)
    {
        Interlocked.Increment(ref pending);
        _ = command.ContinueWith(task =>
        {
            var result = task.IsCompletedSuccessfully ? task.Result : null;
            if(result?.Completed==true && submittedName!=null) Interlocked.CompareExchange(ref creatureName,"",submittedName);
            var issue = SceneCommandIssue.For(result, target);
            commandIssue = issue;
            message = ActionFeedback.Create(issue?.Text ?? (result?.Completed == true ? success : "Cancelled."),
                result?.Completed == true, Environment.TickCount64);
            if (issue is not null)
                connection.Notices.Post(issue.Event);
            Interlocked.Decrement(ref pending);
        }, TaskScheduler.Default);
    }
}

/// <summary>
/// The Actors here count line. The scene's desired actors only (humans
/// and creatures share the actor limit, in any mix: there is no separate human
/// cap); this client's drawing, pending or
/// unresolved places are reported separately and never change these numbers.
/// </summary>
internal static class ActorsHereCounts
{
    internal static string Text(int humans, int nonHumans) =>
        $"{humans + nonHumans} / {ActorCapacityPolicy.ActiveMaximumActorsPerScene} · Human {humans} · Creature {nonHumans}";
}
