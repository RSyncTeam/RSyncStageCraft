using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using RSyncStageCraft.Adapters;
using RSyncStageCraft.Core.Connection;
using RSyncStageCraft.Core.Furniture;
using RSyncStageCraft.Core.Lights;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Ui;

/// <summary>
/// Lists furniture and lights at the current location. Draw only visible rows and icons. Edits go to the
/// server and return through the same event stream used for other players.
/// <para>Object controls calls <see cref="DrawSelectedHere"/> for the selection. Reset delete confirmation
/// when the selection or scene changes or the target leaves.</para>
/// </summary>
internal sealed partial class FurnitureWindow
{
    private static float PlacedRow => UiText.Scaled(28f);
    private const float PropertiesIcon = 56f;
    private static readonly Vector4 Waiting = new(0.95f, 0.8f, 0.35f, 1f);
    private static readonly Vector4 Bad = new(0.95f, 0.45f, 0.4f, 1f);

    private readonly PluginConnection connection;
    private readonly FurnitureIcons icons;
    private readonly Func<ClientPlace?> location;
    private readonly Func<PlayerPose?> pose;
    private readonly FurnitureCatalogBrowser browser;
    private readonly SceneSearch dyeSearch = new();
    private EditContext? dyeContext;
    private readonly PlacedFurnitureRows placedRows = new();
    private readonly SceneSearch placedSearch = new();
    private readonly SceneSearch catalogSearch = new();
    private readonly Lazy<FurnitureCategories> categories = new(() => FurnitureCategories.Load(Plugin.DataManager));
    private bool previewInitialized;
    private FurnitureSourceFilter sourceFilter = FurnitureSourceFilter.All;
    private FurnitureSupport? selectedSupport;
    private FurnitureCatalogRow? checkingPreview;
    private readonly FurnitureTransformDraft draft = new();
    private readonly LightDraft lightDraft = new();
    private readonly ActorDeleteConfirmation deletion = new();
    // Apply-on-release for the selected item's or light's fields (one edit at a time).
    private readonly EditCommitSession edits = new();
    private string? draftMessage;
    private volatile ActionFeedback? message;
    private volatile SceneCommandIssue? commandIssue;
    private int pending;
    // The one selection, and the list's scroll to a selection made elsewhere.
    private readonly SelectionCoordinator selection;
    private readonly DistanceOrder<AuthoritativeObjectState> distanceOrder = new(a => a);
    private readonly ListFollow follow = new();

    internal FurnitureWindow(
        PluginConnection connection,
        FurnitureIcons icons,
        Func<ClientPlace?> location,
        Func<PlayerPose?> pose,
        SelectionCoordinator selection)
    {
        this.connection = connection;
        this.icons = icons;
        this.location = location;
        this.pose = pose;
        this.selection = selection;
        connection.Configuration.Building ??= new();
        Preferences.Favorites ??= [];
        if (!BuildingPreferences.Distances.Contains(Preferences.Distance))
            Preferences.Distance = .1f;
        if (!BuildingPreferences.Angles.Contains(Preferences.Degrees))
            Preferences.Degrees = 15;
        browser = new FurnitureCatalogBrowser(connection.Resolver,
            new FurniturePickerCache(connection.Storage.Layout.ConfigDirectory, connection.GameVersion, FurnitureAssetStamp.Read));
    }

    /// <summary>Draws the tab's content. The main window handles scrolling over scrub fields.</summary>
    internal void Draw(ObjectRowMenu menu)
    {
        var connected = connection.Service.Status.IsConnected;
        var here = location()?.Scene;
        DrawMessages();

        ImGui.Spacing();
        ImGui.Separator();
        DrawPlaced(here, menu);
        ImGui.Spacing();
        ImGui.Separator();
        DrawCatalogue(connected, here);
        DrawNotDrawnLink();
    }

    /// <summary>
    /// The selected furniture item's or light's editor at
    /// this place, drawn by Object controls only. False when none here is selected.
    /// </summary>
    internal bool DrawSelectedHere()
    {
        if (location()?.Scene is not { } place || connection.Gizmo.View.Selected is not { } chosen)
            return false;
        var selected = SelectedHere(chosen, place);
        if (selected is null)
            return false;
        if (selected is FurnitureState && connection.Runtime.Visibility is { } visibility && visibility.IsHidden(chosen))
        {
            DiscardEdits();
            if (!visibility.RetirementUncertain(chosen) && ImGui.Button("Show locally to edit"))
                visibility.ToggleLocalVisibility(selected);
            return true;
        }
        var connected = connection.Service.Status.IsConnected;
        DrawBuildingTools(selected);
        if (selected is LightState light)
            DrawLightProperties(connected, light, connection.Gizmo.View, pose());
        else
            DrawProperties(connected, (FurnitureState)selected, connection.Gizmo.View, pose());
        return true;
    }

    /// <summary>
    /// Every frame from the plugin's draw, whether or not an editor is
    /// drawn: a selection or scene change, or an armed item or light that is
    /// no longer in this scene's desired objects, disarms Confirm delete.
    /// </summary>
    internal void StopCatalogue() => browser.Dispose();

    internal void ObserveSelection()
    {
        var scene = location()?.Scene;
        ObserveDuplicate(scene);
        var selected = connection.Gizmo.View.Selected;
        // A session or account change also disarms, even while the object is still desired.
        deletion.ObserveSelection(selected, scene, deletion.Armed is null || PlacedHere(selected, scene), connection.Service.SessionSerial);
        // Before any commit, even while the editor is hidden: a selection, scene, connection,
        // session or history change, or a newer revision of the item, cancels an open field edit.
        // Every frame, so an edit whose editor was not drawn (another tab, closed, locked) is discarded too.
        if (edits.Observe(EditControls.ContextOf(connection, SelectedHere(selected, scene), scene)))
            ResetDrafts();
    }

    internal bool ActionPending => Volatile.Read(ref pending) > 0 || edits.IsOpen;

    internal void RunFurnitureAction(FurnitureState furniture, RowAction action, PlayerPose? player)
    {
        DiscardEdits();
        deletion.Disarm();
        if (action == RowAction.Duplicate)
        {
            Duplicate(furniture);
            return;
        }
        if (action == RowAction.Delete)
        {
            var name = connection.Resolver.Catalog.Find(furniture.FurnitureIdentity).Row?.Name ?? furniture.FurnitureIdentity;
            Send(connection.Editor.DeleteAsync(furniture), $"Deleted {name}.", furniture.ObjectId);
            return;
        }
        if (!EditControls.TryTransform(connection.History, furniture, action, player?.Position, (target, origin) =>
            connection.Gizmo.ApplyTransform(furniture, target.Position, target.Rotation, origin)))
            draftMessage = "No change applied. Check the current position and edit history.";
    }

    internal void RunLightAction(LightState light, RowAction action, PlayerPose? player)
    {
        DiscardEdits();
        deletion.Disarm();
        if (action == RowAction.Duplicate)
        {
            Duplicate(light);
            return;
        }
        if (action == RowAction.Delete)
        {
            Send(connection.Editor.DeleteAsync(light), "Deleted the light.", light.ObjectId);
            return;
        }
        if (!EditControls.TryTransform(connection.History, light, action, player?.Position, (target, origin) =>
            connection.Gizmo.ApplyLight(light, PositionPatch(target.Position), origin)))
            draftMessage = "No change applied. Check the current position and edit history.";
    }

    /// <summary>Drop unfinished fields without sending an edit.</summary>
    internal void DiscardEdits()
    {
        edits.Close();
        ResetDrafts();
    }

    private void ResetDrafts()
    {
        draft.Reset();
        lightDraft.Reset();
    }

    /// <summary>The selected desired furniture item or light of this scene, if any.</summary>
    private AuthoritativeObjectState? SelectedHere(RscObjectId? objectId, SceneLocation? scene) =>
        objectId is { } id && scene is { } place && connection.Runtime.DesiredLocalObject(id) is { } state &&
        state is FurnitureState or LightState && state.Location == place ? state : null;

    private bool PlacedHere(RscObjectId? objectId, SceneLocation? scene) => SelectedHere(objectId, scene) is not null;

    private void DrawMessages()
    {
        if (Volatile.Read(ref pending) > 0)
            ImGui.TextDisabled("Sending...");
        if (message is { } feedback && feedback.Visible(Environment.TickCount64))
            ImGui.TextWrapped(feedback.Text);
    }

    private void DrawCatalogue(bool connected, SceneLocation? here)
    {
        var chair = previewInitialized ? null : DefaultPreview(connection.Resolver.Catalog);
        browser.Poll(checkingPreview?.Identity ?? chair?.Identity);
        if (checkingPreview is { } requested && browser.Inspected(requested.Identity) != null)
            SelectCatalogue(requested);
        if (!previewInitialized && (chair == null || browser.Selected != null || browser.Inspected(chair.Identity) != null))
        {
            previewInitialized = true;
            if (chair != null && browser.Selected == null) SelectCatalogue(chair);
        }

        ImGui.TextUnformatted("Furniture preview");
        HumanLookControls.Info("Choose an item from the thumbnail. Only Place furniture adds it to the shared scene.");
        var preview = browser.Selected;
        var iconSize = PropertiesIcon * ImGuiHelpers.GlobalScale;
        var start = ImGui.GetCursorScreenPos();
        icons.Draw(preview?.IconId ?? 0, iconSize);
        ImGui.SetCursorScreenPos(start);
        if (ImGui.InvisibleButton("##choose-furniture", new Vector2(iconSize)))
            ImGui.OpenPopup("##furniture-picker");
        if (ImGui.IsItemHovered())
        {
            ImGui.GetWindowDrawList().AddRect(start, start + new Vector2(iconSize), ImGui.GetColorU32(ImGuiCol.ButtonHovered), 4f);
            ImGui.SetTooltip("Choose furniture");
        }
        ImGui.SameLine();
        using (ImRaii.Group())
        {
            if (ImGui.Button("Choose furniture..."))
                ImGui.OpenPopup("##furniture-picker");
            if (preview is not null)
                ImGui.TextUnformatted(preview.Name);
        }
        DrawPicker();
        DrawCatalogueSelection(connected, here);
    }

    // The stable outdoor item ID works in every client language. Never guess a replacement model.
    internal static FurnitureCatalogRow? DefaultPreview(FurnitureCatalog catalog) =>
        catalog.Find(FurnitureSource.Outdoor, 15157).Row;

    private void DrawPicker()
    {
        var scale = ImGuiHelpers.GlobalScale;
        if (!ImGui.IsPopupOpen("##furniture-picker"))
            return;
        var size = Vector2.Min(new Vector2(380, 390) * scale, ImGui.GetMainViewport().Size * 0.9f);
        ImGui.SetNextWindowSize(size, ImGuiCond.Always);
        using var popup = ImRaii.Popup("##furniture-picker");
        if (!popup.Success)
            return;
        if (ImGui.IsWindowAppearing())
            ImGui.SetKeyboardFocusHere();
        catalogSearch.Draw("catalogue", "Search furniture",compact:true);
        SourceRadio("All", FurnitureSourceFilter.All);
        ImGui.SameLine();
        SourceRadio("Indoor", FurnitureSourceFilter.Indoor);
        ImGui.SameLine();
        SourceRadio("Outdoor", FurnitureSourceFilter.Outdoor);
        using (ImRaii.PushColor(ImGuiCol.Text,favoritesOnly ? AppearanceTools.Gold : ImGui.GetStyle().Colors[(int)ImGuiCol.Text]))
            if (AppearanceTools.Icon(Dalamud.Interface.FontAwesomeIcon.Star,"favorite-filter",
                favoritesOnly ? "Favorites only. Click to show all." : "Show favorites only"))
                favoritesOnly=!favoritesOnly;
        ImGui.SameLine();
        if (ImGui.SmallButton("Rescan"))
        {
            checkingPreview ??= browser.Selected;
            browser.Rescan();
            selectedSupport = null;
            previewInitialized = checkingPreview != null;
        }
        if (!savedPreferences)
            ImGui.TextColored(Bad, "Could not save preferences.");
        var changed = browser.SetFilter(catalogSearch.Query, sourceFilter, favoritesOnly ? Preferences.Favorites : null);
        var rows = browser.Rows;
        if (browser.Remaining > 0)
            ImGui.TextDisabled($"Checking compatibilityâ€¦ {browser.Remaining} left");
        if (rows.Count == 0)
        {
            if (browser.Remaining > 0) return;
            ImGui.TextDisabled("No matches. Try another name or switch to All.");
            return;
        }
        using var list = ImRaii.Child("##furniture-catalogue", new Vector2(-1, 0), true);
        if (!list.Success)
            return;
        if (changed)
            ImGui.SetScrollY(0);
        var height = MathF.Max(44 * scale, ImGui.GetTextLineHeightWithSpacing() * 2);
        VirtualList.Draw(rows.Count, height, index =>
        {
            var row = rows[index];
            var detail = categories.Value.For(row) is { } category
                ? $"{category} / {SourceName(row.Source)}" : SourceName(row.Source);
            if (browser.SoundUnavailable(row.Identity))
                detail += " Â· Sound unavailable";
            DrawStar(row.Identity);
            ImGui.SameLine();
            if (RowSelectable(row.Identity, browser.Selected == row, height, row.IconId, row.Name, detail))
            {
                SelectCatalogue(row);
                ImGui.CloseCurrentPopup();
            }
        });
    }

    private void SourceRadio(string label, FurnitureSourceFilter value)
    {
        if (ImGui.RadioButton(label, sourceFilter == value))
            sourceFilter = value;
    }

    private void SelectCatalogue(FurnitureCatalogRow row)
    {
        previewInitialized = true;
        selectedSupport = browser.Inspected(row.Identity);
        checkingPreview = selectedSupport == null ? row : null;
        if (!browser.Select(row)) browser.Select(null);
    }

    private void DrawCatalogueSelection(bool connected, SceneLocation? here)
    {
        var selected = browser.Selected;
        var target = pose()?.NewPlacement(here);
        var blocked = checkingPreview != null ? "Checking furnitureâ€¦"
            : selected is null || selectedSupport is null
            ? "Choose an item to preview."
            : PlaceBlock.Reason(connected, target is not null,
                selectedSupport.IsSupported ? null : selectedSupport.Describe(), connection.Gizmo.View.CanEdit);
        if (selectedSupport is { IsSupported: false } unsupported)
            ImGui.TextWrapped(unsupported.Describe() + " Choose a different item.");
        else if (blocked is not null)
            ImGui.TextWrapped(blocked);
        if (selected is not null && selectedSupport is { IsSupported: true, SoundUnavailable: true })
            ImGui.TextDisabled("Sound unavailable");
        using (ImRaii.Disabled(blocked is not null || Volatile.Read(ref pending) > 0))
        {
            if (ImGui.Button("Place furniture") && selected is not null && target is { } placement)
                Send(connection.Editor.PlaceAsync(here, selected.Identity, placement.Position, placement.Rotation),
                    $"Placed {selected.Name}.");
        }
        HumanLookControls.ItemTooltip(blocked ?? "Places the previewed item two yalms ahead, facing you.");
        PanelWidgets.NextButton("Place light");
        DrawPlaceLight(connected, here);
    }

    private void DrawPlaceLight(bool connected, SceneLocation? here)
    {
        var target = pose()?.NewPlacement(here, pointLight: true);
        var blocked = PlaceBlock.Reason(connected, target is not null, null,
            connection.Gizmo.View.CanEdit);
        using (ImRaii.Disabled(blocked is not null || Volatile.Read(ref pending) > 0))
        {
            if (ImGui.Button("Place light") && target is { } placement)
                Send(connection.Editor.PlaceLightAsync(here, placement.Position), "Placed a light.");
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(blocked ??
                $"A white point light two yalms ahead and 1.5 yalms above your feet (brightness {LightLimits.DefaultIntensity:0.##}, range {LightLimits.DefaultRange:0.##} yalms).");
    }

    private string PlacedName(AuthoritativeObjectState state) =>
        state is FurnitureState item ? connection.Resolver.Catalog.Find(item.FurnitureIdentity).Row?.Name ?? item.FurnitureIdentity
            : "Point light";

    private bool MatchesSearch(AuthoritativeObjectState state) => state.CustomName is { } label && placedSearch.Matches(label) || state switch
    {
        LightState => placedSearch.Matches("Point light"),
        FurnitureState item => placedSearch.Matches(
            connection.Resolver.Catalog.Find(item.FurnitureIdentity).Row?.Name ?? item.FurnitureIdentity, "Furniture"),
        _ => false,
    };

    private void DrawPlaced(SceneLocation? here, ObjectRowMenu menu)
    {
        if (here is not { } place)
        {
            ImGui.TextUnformatted("Furniture and lights here");
            ImGui.TextDisabled("Unknown location.");
            return;
        }

        var snapshot=connection.Runtime.DesiredLocalObjects();
        var placed=placedRows.Read(snapshot,place,placedSearch.Query,MatchesSearch);
        var lights=placedRows.Lights;
        var total=placedRows.Total;
        PanelWidgets.Heading("Furniture and lights here",$"Furniture {total-lights} Â· Lights {lights}",
            $"{connection.Objects.OwnedCount} drawn on this client.");
        menu.DrawOrder();
        placedSearch.Draw("furniture-here", "Search furniture and lights",compact:true);
        if (placedSearch.Changed)
            follow.Recheck();
        if (placedSearch.Active && SelectedHere(selection.Selected, place) is { } selected && !MatchesSearch(selected)
            && PanelWidgets.Reveal(PlacedName(selected), "furniture-here"))
        {
            placedSearch.Clear();
            follow.Recheck();
        }
        if (placedSearch.Changed)
            placed=placedRows.Read(snapshot,place,placedSearch.Query,MatchesSearch);
        if (placed.Length<total) ImGui.TextDisabled($"{placed.Length} shown");
        menu.DrawVisibilitySummary();
        if (placed.Length == 0)
        {
            ImGui.TextDisabled(SceneSearch.Empty(total, "No furniture or lights here."));
            ObjectControlsPlaceholder.Draw(selection);
            return;
        }

        var player = pose();
        placed = (AuthoritativeObjectState[])menu.Order(distanceOrder, placed, player, s=>s.CustomName ?? PlacedName(s));
        var pitch = PlacedRow + ImGui.GetStyle().ItemSpacing.Y;
        var height = Math.Min(placed.Length, ActorWindow.VisibleRows) * pitch + ImGui.GetStyle().WindowPadding.Y * 2;
        using (var list = ImRaii.Child("##furniture-placed", new Vector2(-1, height), true))
        {
            if (list.Success)
            {
                var chosen = selection.Selected;
                var at = chosen is { } target ? Array.FindIndex(placed, state => state.ObjectId == target) : -1;
                if (!distanceOrder.PendingMembership &&
                    follow.Due(selection.Changes, at, pitch, ImGui.GetScrollY(), height - ImGui.GetStyle().WindowPadding.Y * 2, awaitingRow: chosen.HasValue) is { } scroll)
                    ImGui.SetScrollY(scroll);
                VirtualList.Draw(placed.Length, PlacedRow, index =>
                {
                    var isSelected = chosen == placed[index].ObjectId;
                    if (placed[index] is LightState light)
                    {
                        using var id = ImRaii.PushId(light.ObjectId.Value.ToString("N"));
                        var distance = player is null ? (float?)null : Vector3.Distance(player.Position, LightLocalObjectHost.PositionOf(light));
                        PanelWidgets.LightSwatch(light, PlacedRow);
                        var range = $"{light.Range:0.##} y range";
                        if (menu.Row(light, isSelected, "Point light", distance is { } d ? $"Light Â· {d:0.0} y" : "Light", range,
                                PlacedRow, $"{PanelWidgets.LightDetail(light, distance)} Â· {PanelWidgets.LightTooltip(light)}",PanelWidgets.Category(SceneHere.LightKind)))
                            selection.Select(isSelected ? null : light.ObjectId);
                        return;
                    }
                    var furniture = (FurnitureState)placed[index];
                    var row = connection.Resolver.Catalog.Find(furniture.FurnitureIdentity).Row;
                    var detail = player is null
                        ? $"facing {FurnitureEditor.YawDegrees(furniture.Rotation):0} deg"
                        : $"{Vector3.Distance(player.Position, PositionOf(furniture)):0.0} y away";
                    using var scope = ImRaii.PushId(furniture.ObjectId.Value.ToString("N"));
                    icons.Draw(row?.IconId ?? 0, PlacedRow);
                    ImGui.SameLine();
                    if (menu.Row(furniture, isSelected, row?.Name ?? furniture.FurnitureIdentity, "Furniture", detail, PlacedRow, categoryColor:PanelWidgets.Category(SceneHere.FurnitureKind)))
                        selection.Select(isSelected ? null : furniture.ObjectId);
                });
            }
        }

        ImGui.Spacing();
        if (!ObjectControlsPlaceholder.Draw(selection))
            ImGui.TextDisabled("Select an item or light above to edit it.");
    }

    /// <summary>
    /// Keep coordinates and facing in one <see cref="FurnitureTransformDraft"/>. Commit once through the
    /// gizmo path on completion. Cancel on Esc or a scene or selection change.
    /// <para>Disable edits during drags and pending updates because the displayed revision is about to
    /// change.</para>
    /// </summary>
    private void DrawProperties(bool connected, FurnitureState furniture, FurnitureGizmoView gizmo, PlayerPose? player)
    {
        var row = connection.Resolver.Catalog.Find(furniture.FurnitureIdentity).Row;

        using var id = ImRaii.PushId(furniture.ObjectId.Value.ToString("N"));
        var locked = !connected || !gizmo.CanEdit || Volatile.Read(ref pending) > 0;
        if (draft.ObjectId != furniture.ObjectId)
            draftMessage = null;
        draft.Sync(furniture, locked);

        var scene = location()?.Scene;
        using (ImRaii.Disabled(locked))
        {
            if (player is not null)
            {
                if (ImGui.Button("Move to me"))
                    RunFurnitureAction(furniture, RowAction.Move, player);
                ImGui.SameLine();
            }
            if (connection.Configuration.ConfirmPropDeletion ? deletion.Draw(furniture.ObjectId, scene) : ImGui.Button("Delete"))
                RunFurnitureAction(furniture, RowAction.Delete, player);
        }
        if (EditControls.DrawHistory(connection, furniture, locked) is { } action)
            RunFurnitureAction(furniture, action, player);
        EditControls.DrawNotice(connection, furniture.ObjectId);
        if (commandIssue is { } issue && issue.Target == furniture.ObjectId)
            ImGui.TextWrapped(issue.Text);

        // Scrubbing, scrolling or typing changes only the local draft until the edit is finished.
        float x = draft.X, y = draft.Y, z = draft.Z, facing = draft.Facing;
        EditControls.BeginFields();
        ScrubControls.PositionHeader(connection.ShowGizmo, locked);
        using (ImRaii.Disabled(locked))
            ScrubControls.Position(connection.ShowGizmo.Locks, connection.Configuration.Building.Distance, "position", ref x, ref y, ref z, ImGui.GetContentRegionAvail().X);
        DrawGizmoControls(gizmo, canRotate: true);
        using var disabled = ImRaii.Disabled(locked);
        ImGui.TextUnformatted("Facing (degrees)");
        ScrubControls.FacingBar("transform", ref facing, ImGui.GetContentRegionAvail().X, connection.Configuration.Building.Degrees);
        if (!locked)
        {
            // Only the edited field's own change goes into the draft; its own completion commits it.
            var step = StepEdit(furniture, scene, EditControls.EndFields());
            if (step.ApplyChange)
                draft.Edit(x, y, z, facing);
            if (step.Decision == EditDecision.Commit)
                CommitDraft();
        }
        if (draftMessage is { } note)
            ImGui.TextColored(Waiting, note);

        DrawDye(furniture, row);
    }

    /// <summary>
    /// After the fields were drawn: cancellation first
    /// (context, then Escape), then the edited field's completion. The caller
    /// puts the change in its draft only when it belongs to the edit, then
    /// makes the one apply call on Commit.
    /// </summary>
    private EditStep StepEdit(AuthoritativeObjectState state, SceneLocation? scene, EditSignals signals)
    {
        if (EditControls.ContextOf(connection, state, scene) is not { } context)
        {
            if (edits.IsOpen)
                DiscardEdits();
            return EditStep.Nothing;
        }
        var step = edits.Step(context, signals);
        if (step.Decision == EditDecision.Discard)
        {
            ResetDrafts();
            draftMessage = null;
        }
        return step;
    }

    /// <summary>
    /// The selected light: the gizmo (Move only), and position, colour,
    /// brightness and range as one draft (<see cref="LightDraft"/>). A
    /// finished edit sends exactly one light update from the shown
    /// revision and locks all editing until the server's event, like a dye
    /// change. Move to me, Delete, Undo and Redo as for furniture.
    /// </summary>
    private void DrawLightProperties(bool connected, LightState light, FurnitureGizmoView gizmo, PlayerPose? player)
    {
        using var id = ImRaii.PushId(light.ObjectId.Value.ToString("N"));
        var locked = !connected || !gizmo.CanEdit || Volatile.Read(ref pending) > 0;
        if (lightDraft.ObjectId != light.ObjectId)
            draftMessage = null;
        lightDraft.Sync(light, locked);

        var scene = location()?.Scene;
        using (ImRaii.Disabled(locked))
        {
            if (player is not null)
            {
                if (ImGui.Button("Move to me"))
                    RunLightAction(light, RowAction.Move, player);
                ImGui.SameLine();
            }
            if (connection.Configuration.ConfirmPropDeletion ? deletion.Draw(light.ObjectId, scene) : ImGui.Button("Delete"))
                RunLightAction(light, RowAction.Delete, player);
        }
        if (EditControls.DrawHistory(connection, light, locked) is { } action)
            RunLightAction(light, action, player);
        EditControls.DrawNotice(connection, light.ObjectId);
        if (commandIssue is { } issue && issue.Target == light.ObjectId)
            ImGui.TextWrapped(issue.Text);

        // Scrubbing, scrolling, picking or typing changes only the local draft.
        var draftPosition = lightDraft.Position;
        float x = draftPosition.X, y = draftPosition.Y, z = draftPosition.Z;
        EditControls.BeginFields();
        ScrubControls.PositionHeader(connection.ShowGizmo, locked);
        using (ImRaii.Disabled(locked))
            ScrubControls.Position(connection.ShowGizmo.Locks, connection.Configuration.Building.Distance, "light-position", ref x, ref y, ref z, ImGui.GetContentRegionAvail().X);
        DrawGizmoControls(gizmo, canRotate: false);
        using var disabled = ImRaii.Disabled(locked);

        var color = new Vector3(lightDraft.Color.R, lightDraft.Color.G, lightDraft.Color.B);
        ImGui.TextUnformatted("Colour");
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
        var colourChanged = ImGui.ColorEdit3("##light-colour", ref color,
            ImGuiColorEditFlags.Float | ImGuiColorEditFlags.DisplayRgb | ImGuiColorEditFlags.InputRgb);
        // The colour picker opens a popup; while the mouse is held there, the colour edit is still going.
        EditControls.RecordField("light-colour", colourChanged,
            ImGui.IsItemActive() || ImGui.IsMouseDown(ImGuiMouseButton.Left), ImGui.IsItemHovered(), wheel: false);

        float intensity = lightDraft.Intensity, range = lightDraft.Range;
        // Value bars like Facing, each with an exact typed value; the draft validates the limits, as before.
        ImGui.TextUnformatted("Brightness");
        ScrubControls.Bar("light-brightness", ref intensity, LightLimits.MinimumIntensity, LightLimits.MaximumIntensity, "%.2f",
            $"Brightness ({LightLimits.MinimumIntensity} to {LightLimits.MaximumIntensity})", ImGui.GetContentRegionAvail().X);
        ImGui.TextUnformatted("Range (yalms)");
        ScrubControls.Bar("light-range", ref range, LightLimits.MinimumRange, LightLimits.MaximumRange, "%.2f",
            $"Range in yalms ({LightLimits.MinimumRange} to {LightLimits.MaximumRange})", ImGui.GetContentRegionAvail().X);
        if (!locked)
        {
            var step = StepEdit(light, scene, EditControls.EndFields());
            if (step.ApplyChange)
                lightDraft.Edit(new Vector3(x, y, z), new LightColor(color.X, color.Y, color.Z), intensity, range);
            if (step.Decision == EditDecision.Commit)
                CommitLightDraft();
        }
        if (draftMessage is { } note)
            ImGui.TextColored(Waiting, note);
    }

    private static LightPointPatch PositionPatch(Vector3 position) =>
        new(new Vector3State(position.X, position.Y, position.Z), null, null, null);

    /// <summary>A finished light edit: the existing validated draft, then one ApplyLight (origin Edit).</summary>
    private void CommitLightDraft()
    {
        var result = lightDraft.TryApply();
        switch (result.Status)
        {
            case FurnitureDraftApplyStatus.Ready:
                draftMessage = null;
                if (!connection.Gizmo.ApplyLight(result.Basis!, result.Patch!))
                {
                    lightDraft.Reset();
                    draftMessage = "Another change is in progress; not applied.";
                }
                break;
            case FurnitureDraftApplyStatus.NothingChanged:
                draftMessage = null;
                break;
            default:
                lightDraft.Reset();
                draftMessage = result.Message;
                break;
        }
    }

    /// <summary>
    /// The dye selector, styled after Brio's (idea only): the current
    /// dye as a swatch and name; a popup lists Default and the housing dyes
    /// this client can draw. Opening, hovering or scrolling sends nothing;
    /// picking a different dye sends exactly one stain update through the
    /// controller, which then locks all editing until the server's event.
    /// </summary>
    private void DrawDye(FurnitureState furniture, FurnitureCatalogRow? row)
    {
        ImGui.TextUnformatted("Dye");
        var dyeable = row is { IsDyeable: true };
        if (!dyeable && furniture.Stain == 0)
        {
            ImGui.SameLine();
            ImGui.TextDisabled("This item cannot be dyed.");
            return;
        }

        var known = connection.Stains.TryGet(furniture.Stain, out var current);
        if (!dyeable)
        {
            // A dye on an item this client cannot dye (from another client,
            // changed game data or bad data): it is not drawn here. Offer
            // only the way back to Default, never another dye.
            ImGui.SameLine();
            ImGui.TextColored(Bad, known ? current.Name : $"Dye {furniture.Stain}");
            ImGui.SameLine();
            ImGui.TextDisabled("(this item cannot be dyed here; not drawn)");
            if (ImGui.Button("Reset to Default##dye-reset"))
                PickDye(furniture, 0, fromPicker: false);
            return;
        }

        ImGui.SameLine();
        var size = new Vector2(ImGui.GetFrameHeight());
        var clicked = ImGui.InvisibleButton("##dye-current", size);
        DrawSwatch(ImGui.GetItemRectMin(), size, furniture.Stain == 0 ? null : known ? current.Swatch : 0u);
        HumanLookControls.ItemTooltip("Choose a dye by name or ID.");
        ImGui.SameLine();
        var label = furniture.Stain == 0 ? "Default" : known ? current.Name : $"Unknown dye {furniture.Stain}";
        if (ImGui.Button($"{label}##dye-open") || clicked)
        {
            dyeSearch.Clear();
            dyeContext = EditControls.ContextOf(connection, furniture, location()?.Scene);
            ImGui.OpenPopup("##dye-popup");
        }
        if (row is { DyeCount: > 1 })
            HumanLookControls.Info("Only the primary dye can be changed.");

        if (!ImGui.IsPopupOpen("##dye-popup"))
            return;
        PanelWidgets.PickerSize();
        using var popup = ImRaii.Popup("##dye-popup");
        if (!popup.Success)
            return;
        if (dyeContext is null || dyeContext != EditControls.ContextOf(connection, furniture, location()?.Scene))
        {
            ImGui.CloseCurrentPopup();
            return;
        }

        var opening = ImGui.IsWindowAppearing();
        if (opening)
            ImGui.SetKeyboardFocusHere();
        dyeSearch.Draw("dye-search", "Search dyes by name or ID",compact:true);
        if (DyeEntry("##dye-0", null, "Default (undyed)", furniture.Stain == 0))
        {
            PickDye(furniture, 0);
            return;
        }
        ImGui.Separator();
        using var list = ImRaii.Child("##dye-list", new Vector2(-1, 0), false);
        if (!list.Success)
            return;
        if (opening || dyeSearch.Changed)
            ImGui.SetScrollY(0);
        var any = false;
        foreach (var entry in connection.Stains.Entries)
        {
            if (!MatchesDye(entry, dyeSearch.Query))
                continue;
            any = true;
            if (DyeEntry($"##dye-{entry.Id}", entry.Swatch, $"{entry.Name} ({entry.Id})", furniture.Stain == entry.Id))
            {
                PickDye(furniture, entry.Id);
                return;
            }
        }
        if (!any)
            ImGui.TextDisabled(dyeSearch.Active ? "No matches. Try another name or ID." : "No dyes available.");
    }

    internal static bool MatchesDye(FurnitureStainEntry entry, string query)
    {
        var text = query.AsSpan().Trim();
        var number = text.StartsWith("#") ? text[1..] : text;
        return entry.Name.AsSpan().Contains(text, StringComparison.OrdinalIgnoreCase) ||
            (byte.TryParse(number, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id)
                && id == entry.Id);
    }

    private bool PickDye(FurnitureState furniture, byte stain, bool fromPicker = true)
    {
        if (fromPicker)
        {
            ImGui.CloseCurrentPopup();
            if (dyeContext is null || dyeContext != EditControls.ContextOf(connection, furniture, location()?.Scene))
                return false;
        }
        if (connection.Current(furniture.ObjectId) != furniture || selection.Selected != furniture.ObjectId ||
            !connection.Service.Status.IsConnected || !connection.Gizmo.View.CanEdit || Volatile.Read(ref pending) > 0)
        {
            draftMessage = "The item or connection changed. Check the current dye.";
            return false;
        }
        if (furniture.Stain == stain)
            return false; // The dye it already has: nothing to send.
        if (connection.Gizmo.ApplyStain(furniture, stain))
            return true;
        draftMessage = "Another change is in progress; the dye was not changed.";
        return false;
    }

    private static bool DyeEntry(string id, uint? swatch, string name, bool selected)
    {
        var size = new Vector2(ImGui.GetFrameHeight());
        var start = ImGui.GetCursorScreenPos();
        var clicked = ImGui.Selectable(id, selected, ImGuiSelectableFlags.DontClosePopups, new Vector2(0, size.Y));
        if (ImGui.IsItemVisible())
        {
            // The whole row owns the click, including its swatch.
            DrawSwatch(start, size, swatch);
            var textAt = start + new Vector2(size.X + ImGui.GetStyle().ItemSpacing.X, (size.Y - ImGui.GetTextLineHeight()) / 2);
            ImGui.GetWindowDrawList().AddText(textAt, ImGui.GetColorU32(ImGuiCol.Text), name);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(name);
        }
        return clicked;
    }

    private static void DrawSwatch(Vector2 min, Vector2 size, uint? swatch)
    {
        var draw = ImGui.GetWindowDrawList();
        var max = min + size;
        if (swatch is { } rgb)
            draw.AddRectFilled(min, max, ImGui.GetColorU32(Swatch(rgb)), 2f);
        else
            draw.AddLine(min + new Vector2(3, size.Y - 3), min + new Vector2(size.X - 3, 3), ImGui.GetColorU32(ImGuiCol.TextDisabled));
        draw.AddRect(min, max, ImGui.GetColorU32(ImGuiCol.TextDisabled), 2f);
    }

    private static Vector4 Swatch(uint rgb) =>
        new(((rgb >> 16) & 0xFF) / 255f, ((rgb >> 8) & 0xFF) / 255f, (rgb & 0xFF) / 255f, 1f);

    /// <summary>A finished furniture edit: the existing validated draft, then one ApplyTransform (origin Edit).</summary>
    private void CommitDraft()
    {
        var result = draft.TryApply();
        switch (result.Status)
        {
            case FurnitureDraftApplyStatus.Ready:
                draftMessage = null;
                if (!connection.Gizmo.ApplyTransform(result.Basis!, result.Position, result.Rotation))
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

    private void DrawGizmoControls(FurnitureGizmoView gizmo, bool canRotate)
    {
        GizmoModes.Toggle(connection.ShowGizmo, canRotate);
        if (gizmo.Phase != FurnitureGizmoPhase.Idle)
            ImGui.TextDisabled(gizmo.Phase switch
            {
                FurnitureGizmoPhase.Dragging => "Dragging (only you see this until you let go).",
                FurnitureGizmoPhase.Committing => "Saving (waiting for the server)...",
                _ => "Drag the gizmo in the world.",
            });
        if (gizmo.Message is { } note)
        {
            using var color = ImRaii.PushColor(ImGuiCol.Text, Waiting);
            ImGui.TextWrapped(note);
        }
    }

    /// <summary>
    /// What is not drawn is listed in Scene here; this tab keeps one
    /// line with the furniture and light count.
    /// </summary>
    private void DrawNotDrawnLink()
    {
        var count = connection.Objects.Furniture.TerminalCount + connection.Objects.Lights.Unsupported.Count;
        if (SceneHere.NotDrawnLink(count) is { } link)
        {
            ImGui.Spacing();
            ImGui.TextColored(Bad, link);
        }
    }

    /// <summary>
    /// One list row: a full-width selectable with the icon, the name and a
    /// dimmed detail line drawn over it. Returns true when clicked.
    /// </summary>
    private bool RowSelectable(string id, bool selected, float height, uint iconId, string name, string detail)
    {
        using var scope = ImRaii.PushId(id);
        var start = ImGui.GetCursorPos();
        var clicked = ImGui.Selectable("##row", selected, ImGuiSelectableFlags.None, new Vector2(0, height));
        var end = ImGui.GetCursorPos();
        if (ImGui.IsItemVisible())
        {
            ImGui.SetCursorPos(start);
            icons.Draw(iconId, height);
            ImGui.SameLine();
            using (ImRaii.Group())
            {
                ImGui.TextUnformatted(name);
                if (height >= ImGui.GetTextLineHeightWithSpacing() * 2)
                    ImGui.TextDisabled(detail);
                else
                {
                    ImGui.SameLine();
                    ImGui.TextDisabled(detail);
                }
            }
            ImGui.SetCursorPos(end);
        }
        return clicked;
    }

    private static string SourceName(FurnitureSource source) =>
        source == FurnitureSource.Outdoor ? "Outdoor" : "Indoor";

    private static Vector3 PositionOf(FurnitureState furniture) =>
        new(furniture.Position.X, furniture.Position.Y, furniture.Position.Z);

    private void Send(Task<ServerCommandResult> command, string? success, RscObjectId? target = null)
    {
        Interlocked.Increment(ref pending);
        _ = command.ContinueWith(task =>
        {
            var result = task.IsCompletedSuccessfully ? task.Result : null;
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
/// A virtualized list body: ImGui's list clipper asks only for the rows that
/// are visible, so only those rows (and their icons) are processed.
/// </summary>
internal static class VirtualList
{
    internal static unsafe void Draw(int count, float rowHeight, Action<int> drawRow)
    {
        if (count <= 0)
            return;
        var pitch = rowHeight + ImGui.GetStyle().ItemSpacing.Y;
        var clipper = new ImGuiListClipperPtr(ImGuiNative.ImGuiListClipper());
        try
        {
            clipper.Begin(count, pitch);
            while (clipper.Step())
            {
                for (var index = clipper.DisplayStart; index < clipper.DisplayEnd; index++)
                    drawRow(index);
            }
            clipper.End();
        }
        finally
        {
            clipper.Destroy();
        }
    }
}
